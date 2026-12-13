import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { setCsrfToken } from "../../api/apiClient";
import { jsonResponse } from "../../test/accountFixtures";
import { ManagedDnsSection } from "./ManagedDnsSection";

const stored = {
  ownerOrganizationId: "owner-org", configured: true, provider: "cloudflare",
  zoneId: "0123456789abcdef0123456789abcdef", zoneName: "example.com",
  source: "stored", validationStatus: "valid", lastValidatedAt: "2026-12-01T00:00:00Z", revision: 3,
};

beforeEach(() => setCsrfToken("csrf"));
afterEach(() => { cleanup(); vi.unstubAllGlobals(); setCsrfToken(null); });

it("shows only the owner organization and keeps non-managers read-only", async () => {
  vi.stubGlobal("fetch", vi.fn().mockImplementation(async () => jsonResponse(stored)));
  const { rerender } = render(<ManagedDnsSection organizationId="other-org" canManage />);
  await waitFor(() => expect(fetch).toHaveBeenCalled());
  expect(screen.queryByText("Managed DNS")).not.toBeInTheDocument();
  rerender(<ManagedDnsSection key="owner" organizationId="owner-org" canManage={false} />);
  expect(await screen.findByText("Managed DNS")).toBeInTheDocument();
  expect(screen.getByText(/example.com/)).toBeInTheDocument();
  expect(screen.queryByRole("button", { name: /token|validate|remove/i })).not.toBeInTheDocument();
});

it("fails closed when the owner cannot be verified or access is forbidden", async () => {
  const fetcher = vi.fn()
    .mockResolvedValueOnce(jsonResponse({ ...stored, ownerOrganizationId: null }))
    .mockResolvedValueOnce(jsonResponse({ error: { code: "forbidden", message: "Forbidden", details: [] } }, 403));
  vi.stubGlobal("fetch", fetcher);
  const { rerender } = render(<ManagedDnsSection key="first" organizationId="owner-org" canManage />);
  await waitFor(() => expect(fetcher).toHaveBeenCalledTimes(1));
  expect(screen.queryByText("Managed DNS")).not.toBeInTheDocument();
  rerender(<ManagedDnsSection key="second" organizationId="owner-org" canManage />);
  await waitFor(() => expect(fetcher).toHaveBeenCalledTimes(2));
  expect(screen.queryByText("Managed DNS")).not.toBeInTheDocument();
});

it("imports a legacy credential and clears the token before the request completes", async () => {
  let resolveSave!: (response: Response) => void;
  const fetcher = vi.fn()
    .mockResolvedValueOnce(jsonResponse({ ...stored, source: "legacy_configuration", revision: null }))
    .mockImplementationOnce(() => new Promise<Response>(resolve => { resolveSave = resolve; }));
  vi.stubGlobal("fetch", fetcher);
  render(<ManagedDnsSection organizationId="owner-org" canManage />);
  expect(await screen.findByText(/Import the credential into the secret store/)).toBeInTheDocument();
  fireEvent.click(screen.getByRole("button", { name: "Set token" }));
  const token = screen.getByLabelText("API token");
  fireEvent.change(token, { target: { value: "synthetic-token" } });
  fireEvent.click(screen.getByRole("button", { name: "Save token" }));
  expect(token).toHaveValue("");
  expect(JSON.parse(fetcher.mock.calls[1][1].body)).toEqual({ zoneId: stored.zoneId, apiToken: "synthetic-token", revision: null });
  resolveSave(jsonResponse(stored));
  await waitFor(() => expect(screen.queryByLabelText("API token")).not.toBeInTheDocument());
  expect(screen.getByRole("button", { name: "Rotate token" })).toBeInTheDocument();
});

it("reloads the changed revision after failed validation and confirms removal", async () => {
  const invalid = { ...stored, validationStatus: "invalid", revision: 4 };
  const fetcher = vi.fn()
    .mockResolvedValueOnce(jsonResponse(stored))
    .mockResolvedValueOnce(jsonResponse({ error: { code: "managed_dns_invalid", message: "Invalid credential.", details: [] } }, 400))
    .mockResolvedValueOnce(jsonResponse(invalid))
    .mockResolvedValueOnce(new Response(null, { status: 204 }))
    .mockResolvedValueOnce(jsonResponse({ ...stored, configured: false, source: "none", revision: null }));
  vi.stubGlobal("fetch", fetcher);
  render(<ManagedDnsSection organizationId="owner-org" canManage />);
  fireEvent.click(await screen.findByRole("button", { name: "Validate" }));
  expect(await screen.findByText("invalid")).toBeInTheDocument();
  expect(screen.getByRole("alert")).toHaveTextContent("Invalid credential.");
  fireEvent.click(screen.getByRole("button", { name: "Remove" }));
  const dialog = screen.getByRole("alertdialog");
  expect(fetcher).toHaveBeenCalledTimes(3);
  fireEvent.click(within(dialog).getByRole("button", { name: "Remove credential" }));
  await waitFor(() => expect(screen.getByRole("button", { name: "Set token" })).toBeInTheDocument());
  expect(fetcher.mock.calls[3][1].method).toBe("DELETE");
});

it("clears a failed rotation token and reloads a conflicting revision", async () => {
  const fetcher = vi.fn()
    .mockResolvedValueOnce(jsonResponse(stored))
    .mockResolvedValueOnce(jsonResponse({ error: { code: "revision_conflict", message: "stale", details: [] } }, 409))
    .mockResolvedValueOnce(jsonResponse({ ...stored, revision: 4 }))
    .mockResolvedValueOnce(jsonResponse({ ...stored, revision: 5 }));
  vi.stubGlobal("fetch", fetcher);
  render(<ManagedDnsSection organizationId="owner-org" canManage />);
  fireEvent.click(await screen.findByRole("button", { name: "Rotate token" }));
  fireEvent.change(screen.getByLabelText("API token"), { target: { value: "first-token" } });
  fireEvent.click(screen.getByRole("button", { name: "Save token" }));
  expect(await screen.findByRole("alert")).toHaveTextContent("credential changed");
  expect(screen.getByLabelText("API token")).toHaveValue("");
  fireEvent.click(screen.getByRole("button", { name: "Reload status" }));
  await waitFor(() => expect(screen.queryByRole("alert")).not.toBeInTheDocument());
  fireEvent.change(screen.getByLabelText("API token"), { target: { value: "second-token" } });
  fireEvent.click(screen.getByRole("button", { name: "Save token" }));
  await waitFor(() => expect(fetcher).toHaveBeenCalledTimes(4));
  expect(JSON.parse(fetcher.mock.calls[3][1].body).revision).toBe(4);
});

it("enables managed DNS with the token stored for the image relay", async () => {
  const fetcher = vi.fn()
    .mockResolvedValueOnce(jsonResponse({
      ...stored, configured: false, zoneId: null, zoneName: null, source: "none", validationStatus: null,
      lastValidatedAt: null, revision: 2, cloudflareTokenStored: true,
    }))
    .mockResolvedValueOnce(jsonResponse({ ...stored, cloudflareTokenStored: true }));
  vi.stubGlobal("fetch", fetcher);
  render(<ManagedDnsSection organizationId="owner-org" canManage />);
  fireEvent.click(await screen.findByRole("button", { name: "Set token" }));
  expect(screen.getByLabelText("API token")).not.toBeRequired();
  fireEvent.change(screen.getByLabelText("Zone ID"), { target: { value: stored.zoneId } });
  fireEvent.click(screen.getByRole("button", { name: "Save token" }));
  await waitFor(() => expect(fetcher).toHaveBeenCalledTimes(2));
  expect(JSON.parse(fetcher.mock.calls[1][1].body)).toEqual({ zoneId: stored.zoneId, apiToken: "", revision: 2 });
});
