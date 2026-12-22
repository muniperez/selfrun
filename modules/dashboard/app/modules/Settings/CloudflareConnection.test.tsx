import { cleanup, fireEvent, render, screen, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { setCsrfToken } from "../../api/apiClient";
import { jsonResponse } from "../../test/accountFixtures";
import { accountId, cloudflareStatus, connected, zoneId } from "../../test/cloudflareFixtures";
import type { CloudflareAccount } from "../../api/cloudflareApi";
import { CloudflareConnection, accountTokenTemplateUrl, r2OverviewUrl, userTokenTemplateUrl } from "./CloudflareConnection";

function routed(responses: Record<string, unknown[]>) {
  return vi.fn().mockImplementation(async (url: string, init: RequestInit = {}) => {
    const parsed = new URL(url);
    const key = `${init.method ?? "GET"} ${parsed.pathname}`;
    const next = responses[key]?.shift();
    if (next === undefined) throw new Error(`unexpected ${key}`);
    if (next instanceof Response) return next;
    return jsonResponse(next);
  });
}

const apiError = (status: number, code: string, message: string) =>
  jsonResponse({ error: { code, message, details: [] } }, status);

function bodies(fetcher: ReturnType<typeof routed>, method: string) {
  return fetcher.mock.calls.filter(([, init]) => init?.method === method).map(([url, init]) => ({ url: new URL(url).pathname, body: JSON.parse(init.body) }));
}

beforeEach(() => setCsrfToken("csrf"));
afterEach(() => { cleanup(); vi.unstubAllGlobals(); setCsrfToken(null); });

describe("CloudflareConnection", () => {
  it("shows the required permissions and token links before a token is stored", async () => {
    vi.stubGlobal("fetch", routed({ "GET /api/instance/cloudflare": [cloudflareStatus()] }));
    render(<CloudflareConnection organizationId="org-1" canManage />);
    const guidance = await screen.findByText("Create a Cloudflare API token with:");
    const tokenField = screen.getByLabelText("Cloudflare API token");
    expect(guidance.compareDocumentPosition(tokenField) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(screen.getByText("Account → Workers R2 Storage → Edit")).toBeInTheDocument();
    expect(screen.getByText("Zone → Zone → Read")).toBeInTheDocument();
    expect(screen.getByText("Zone → DNS → Edit")).toBeInTheDocument();
    expect(screen.getByText(/Account API tokens and user API tokens both work/)).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Create token in Cloudflare" })).toHaveAttribute("href", accountTokenTemplateUrl);
    expect(screen.getByRole("link", { name: "Create a user token instead" })).toHaveAttribute("href", userTokenTemplateUrl);
    expect(decodeURIComponent(accountTokenTemplateUrl)).toContain('{"key":"workers_r2","type":"edit"}');
    expect(screen.getByRole("switch", { name: "Upload images through Cloudflare R2" })).toBeDisabled();
    expect(screen.getByRole("switch", { name: "Manage DNS records in Cloudflare" })).toBeDisabled();
  });

  it("saves an account-owned R2-only token: relay available, DNS not available", async () => {
    const fetcher = routed({
      "GET /api/instance/cloudflare": [cloudflareStatus()],
      "PUT /api/instance/cloudflare/token": [connected({ r2: true })],
      "PUT /api/instance/cloudflare/relay": [{ ...connected({ r2: true }), relay: {
        ...cloudflareStatus().relay, source: "cloudflare", enabled: true, effective: true, accountId,
        bucket: "selfrun-relay-0123456789abcdef", validationStatus: "valid", revision: 1 } }],
    });
    vi.stubGlobal("fetch", fetcher);
    render(<CloudflareConnection organizationId="org-1" canManage />);
    const field = await screen.findByLabelText("Cloudflare API token");
    expect(field).toHaveAttribute("type", "password");
    fireEvent.change(field, { target: { value: "cfat_synthetic" } });
    fireEvent.click(screen.getByRole("button", { name: "Save token" }));
    expect(await screen.findByText("Token saved.")).toBeInTheDocument();
    expect(screen.queryByLabelText(/Cloudflare API token/)).not.toBeInTheDocument();
    expect(screen.getByText("R2 available.")).toBeInTheDocument();
    expect(screen.getByText(/not available — the token has no zone permissions\. Add Zone → Zone → Read and Zone → DNS → Edit for the zone of apps\.example\.com/i))
      .toBeInTheDocument();
    expect(screen.getByRole("switch", { name: "Manage DNS records in Cloudflare" })).toBeDisabled();
    const relay = screen.getByRole("switch", { name: "Upload images through Cloudflare R2" });
    expect(relay).toBeEnabled();
    fireEvent.click(relay);
    expect(await screen.findByText("Using R2 bucket selfrun-relay-0123456789abcdef.")).toBeInTheDocument();
    expect(bodies(fetcher, "PUT")).toEqual([
      { url: "/api/instance/cloudflare/token", body: { apiToken: "cfat_synthetic", accountId: null, revision: null } },
      { url: "/api/instance/cloudflare/relay", body: { enabled: true, accountId: null, revision: null } },
    ]);
  });

  it("asks for the account ID only when Cloudflare cannot discover it", async () => {
    const fetcher = routed({
      "GET /api/instance/cloudflare": [cloudflareStatus()],
      "PUT /api/instance/cloudflare/token": [
        apiError(400, "cloudflare_account_required", "Enter the Cloudflare account ID that owns this token."),
        connected({ r2: true }),
      ],
    });
    vi.stubGlobal("fetch", fetcher);
    render(<CloudflareConnection organizationId="org-1" canManage />);
    expect(await screen.findByLabelText("Cloudflare API token")).toBeInTheDocument();
    expect(screen.queryByLabelText("Cloudflare account ID")).not.toBeInTheDocument();
    fireEvent.change(screen.getByLabelText("Cloudflare API token"), { target: { value: "cfat_synthetic" } });
    fireEvent.click(screen.getByRole("button", { name: "Save token" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("Enter the Cloudflare account ID");
    fireEvent.change(screen.getByLabelText("Cloudflare account ID"), { target: { value: accountId } });
    fireEvent.click(screen.getByRole("button", { name: "Save token" }));
    expect(await screen.findByText("Token saved.")).toBeInTheDocument();
    expect(bodies(fetcher, "PUT")[1].body).toEqual({ apiToken: "cfat_synthetic", accountId, revision: null });
  });

  it("enables managed DNS for a zone-only token and explains the missing R2 permission", async () => {
    const fetcher = routed({
      "GET /api/instance/cloudflare": [connected({ dns: true })],
      "PUT /api/instance/cloudflare/dns": [{ ...connected({ dns: true }), token: { ...connected({}).token, revision: 2 },
        dns: { enabled: true, source: "stored", zoneId, zoneName: "example.com", validationStatus: "valid", lastValidatedAt: null } }],
    });
    vi.stubGlobal("fetch", fetcher);
    render(<CloudflareConnection organizationId="org-1" canManage />);
    expect(await screen.findByText("Not available — add Account → Workers R2 Storage → Edit to the token.")).toBeInTheDocument();
    expect(screen.getByRole("switch", { name: "Upload images through Cloudflare R2" })).toBeDisabled();
    expect(screen.getByText("DNS available in zone example.com.")).toBeInTheDocument();
    expect(screen.queryByRole("textbox", { name: /zone/i })).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole("switch", { name: "Manage DNS records in Cloudflare" }));
    expect(await screen.findByText("Using zone example.com.")).toBeInTheDocument();
    expect(bodies(fetcher, "PUT")).toEqual([{ url: "/api/instance/cloudflare/dns", body: { enabled: true, zoneId, revision: 1 } }]);
  });

  it("offers a select when several zones cover the app domain", async () => {
    const other = "11111111111111111111111111111111";
    const status = { ...connected({ dns: true }), zones: [
      { id: zoneId, name: "example.com", coversManagedDomain: true, dnsAvailable: true },
      { id: other, name: "apps.example.com", coversManagedDomain: true, dnsAvailable: true },
      { id: "22222222222222222222222222222222", name: "unrelated.test", coversManagedDomain: false, dnsAvailable: true },
    ] };
    const fetcher = routed({ "GET /api/instance/cloudflare": [status], "PUT /api/instance/cloudflare/dns": [status] });
    vi.stubGlobal("fetch", fetcher);
    render(<CloudflareConnection organizationId="org-1" canManage />);
    const select = await screen.findByLabelText("Zone");
    expect(within(select).getAllByRole("option").map(option => option.textContent)).toEqual(["apps.example.com", "example.com"]);
    expect(select).toHaveValue(other);
    fireEvent.change(select, { target: { value: zoneId } });
    fireEvent.click(screen.getByRole("switch", { name: "Manage DNS records in Cloudflare" }));
    await screen.findByText("Managed DNS is on.");
    expect(bodies(fetcher, "PUT")[0].body.zoneId).toBe(zoneId);
  });

  it.each<[Partial<CloudflareAccount>, RegExp]>([
    [{ r2Reason: "r2_not_enabled", r2ErrorCode: 10042, r2ErrorMessage: "Please enable R2 through the Cloudflare Dashboard." },
      /R2 isn't enabled on account Example account\. Enable R2 in the Cloudflare dashboard \(R2 Object Storage\), then click Check now\./],
    [{ r2Reason: "permission_missing", r2ErrorCode: 10000, r2ErrorMessage: "Authentication error" },
      /Not available — add Account → Workers R2 Storage → Edit to the token\./],
    [{ r2Reason: "unavailable", r2ErrorCode: null, r2ErrorMessage: null }, /Cloudflare could not be reached to check R2\. Click Check now/],
    [{ r2Reason: "refused", r2ErrorCode: 12345, r2ErrorMessage: "Something new" }, /Cloudflare refused R2 access \(code 12345: Something new\)\./],
  ])("explains Cloudflare's R2 refusal %#", async (account, text) => {
    const status = connected({ dns: true });
    status.accounts = [{ ...status.accounts[0], ...account }];
    vi.stubGlobal("fetch", routed({ "GET /api/instance/cloudflare": [status] }));
    render(<CloudflareConnection organizationId="org-1" canManage />);
    const relaySection = (await screen.findByRole("heading", { name: "Image upload relay" })).parentElement!;
    expect(relaySection).toHaveTextContent(text);
    expect(within(relaySection).getByRole("switch")).toBeDisabled();
    if (account.r2Reason === "r2_not_enabled") {
      expect(within(relaySection).getByRole("link", { name: "R2 Object Storage" })).toHaveAttribute("href", r2OverviewUrl);
      expect(relaySection).not.toHaveTextContent("Workers R2 Storage");
    }
  });

  it("shows an installer-configured relay as read-only", async () => {
    const status = connected({ r2: true });
    status.relay = { ...status.relay, source: "installer", enabled: true, effective: true, bucket: "operator-bucket" };
    vi.stubGlobal("fetch", routed({ "GET /api/instance/cloudflare": [status] }));
    render(<CloudflareConnection organizationId="org-1" canManage />);
    expect(await screen.findByText(/Configured by the server installer \(bucket operator-bucket\)/)).toBeInTheDocument();
    expect(screen.queryByRole("switch", { name: "Upload images through Cloudflare R2" })).not.toBeInTheDocument();
  });

  it("is read-only without manage permission", async () => {
    vi.stubGlobal("fetch", routed({ "GET /api/instance/cloudflare": [connected({ r2: true, dns: true })] }));
    render(<CloudflareConnection organizationId="org-1" canManage={false} />);
    expect(await screen.findByText("Status: Connected")).toBeInTheDocument();
    expect(screen.queryByRole("button")).not.toBeInTheDocument();
    expect(screen.queryByLabelText(/Cloudflare API token/)).not.toBeInTheDocument();
    for (const toggle of screen.getAllByRole("switch")) expect(toggle).toBeDisabled();
  });

  it("removes the stored token with its revision", async () => {
    const fetcher = routed({ "GET /api/instance/cloudflare": [connected({ r2: true })], "DELETE /api/instance/cloudflare/token": [cloudflareStatus()] });
    vi.stubGlobal("fetch", fetcher);
    render(<CloudflareConnection organizationId="org-1" canManage />);
    fireEvent.click(await screen.findByRole("button", { name: "Remove token" }));
    expect(await screen.findByLabelText("Cloudflare API token")).toBeInTheDocument();
    const call = fetcher.mock.calls.find(([, init]) => init?.method === "DELETE")!;
    expect(String(call[0])).toContain("/api/instance/cloudflare/token?revision=1");
  });

  it("renders nothing for another workspace", async () => {
    const fetcher = routed({ "GET /api/instance/cloudflare": [cloudflareStatus("org-other")] });
    vi.stubGlobal("fetch", fetcher);
    const { container } = render(<CloudflareConnection organizationId="org-1" canManage />);
    await vi.waitFor(() => expect(fetcher).toHaveBeenCalled());
    expect(container).toBeEmptyDOMElement();
  });
});
