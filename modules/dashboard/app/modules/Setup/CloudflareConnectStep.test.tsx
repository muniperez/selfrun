import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { MemoryRouter } from "react-router-dom";
import { setCsrfToken } from "../../api/apiClient";
import { jsonResponse } from "../../test/accountFixtures";
import { CloudflareConnectStep } from "./CloudflareConnectStep";

const dnsNone = {
  ownerOrganizationId: "org-1", configured: false, provider: "cloudflare", zoneId: null, zoneName: null,
  source: "none", validationStatus: null, lastValidatedAt: null, revision: null, cloudflareTokenStored: false,
};
const relayNone = {
  ownerOrganizationId: "org-1", source: "none", enabled: false, effective: false, registryEnabled: true,
  cloudflareTokenStored: false, cloudflareZoneConfigured: false, accountId: null, bucket: null, prefix: "selfrun-relay/",
  defaultBucket: "selfrun-relay-0123456789abcdef", validationStatus: null, validationError: null, lastValidatedAt: null,
  revision: null, credentialRevision: null, objectMaxAgeSeconds: 86400,
};
const zone = "0123456789abcdef0123456789abcdef";
const account = "fedcba9876543210fedcba9876543210";

function routed(responses: Record<string, unknown[]>) {
  return vi.fn().mockImplementation(async (url: string, init: RequestInit) => {
    const key = `${init.method ?? "GET"} ${new URL(url).pathname}`;
    const next = responses[key]?.shift();
    if (next === undefined) throw new Error(`unexpected ${key}`);
    return jsonResponse(next);
  });
}

beforeEach(() => setCsrfToken("csrf"));
afterEach(() => { cleanup(); vi.unstubAllGlobals(); setCsrfToken(null); });

it("skips without saving anything", async () => {
  const fetcher = routed({ "GET /api/instance/managed-dns": [dnsNone], "GET /api/instance/image-relay": [relayNone] });
  vi.stubGlobal("fetch", fetcher);
  const done = vi.fn();
  render(<MemoryRouter><CloudflareConnectStep organizationId="org-1" onDone={done} /></MemoryRouter>);
  fireEvent.click(await screen.findByRole("button", { name: "Skip" }));
  expect(done).toHaveBeenCalledOnce();
  expect(fetcher.mock.calls.every(([, init]) => (init.method ?? "GET") === "GET")).toBe(true);
});

it("connects one token for managed DNS and the relay, sending the token once", async () => {
  const fetcher = routed({
    "GET /api/instance/managed-dns": [dnsNone],
    "GET /api/instance/image-relay": [relayNone],
    "PUT /api/instance/managed-dns": [{ ...dnsNone, configured: true, source: "stored", zoneId: zone, revision: 1, cloudflareTokenStored: true }],
    "PUT /api/instance/image-relay": [{ ...relayNone, enabled: true, effective: true, source: "cloudflare", revision: 1 }],
  });
  vi.stubGlobal("fetch", fetcher);
  render(<MemoryRouter><CloudflareConnectStep organizationId="org-1" onDone={vi.fn()} /></MemoryRouter>);
  fireEvent.change(await screen.findByLabelText("Cloudflare API token"), { target: { value: "synthetic-token" } });
  fireEvent.change(screen.getByLabelText("Zone ID"), { target: { value: zone } });
  fireEvent.click(screen.getByLabelText("Use for the image upload relay"));
  expect(screen.queryByLabelText("Cloudflare account ID")).not.toBeInTheDocument();
  fireEvent.click(screen.getByRole("button", { name: "Connect Cloudflare" }));
  expect(await screen.findByText(/managed DNS and the image relay/)).toBeInTheDocument();
  expect(screen.getByRole("link", { name: "Settings → Cloudflare" })).toHaveAttribute("href", "/settings/cloudflare");
  const bodies = fetcher.mock.calls.filter(([, init]) => init.method === "PUT").map(([, init]) => JSON.parse(init.body));
  expect(bodies[0]).toEqual({ zoneId: zone, apiToken: "synthetic-token", revision: null });
  expect(bodies[1]).toEqual({ accountId: null, bucket: null, apiToken: null, revision: null, credentialRevision: 1 });
});

it("connects only the relay with an account ID and leaves managed DNS off", async () => {
  const fetcher = routed({
    "GET /api/instance/managed-dns": [dnsNone],
    "GET /api/instance/image-relay": [relayNone],
    "PUT /api/instance/image-relay": [{ ...relayNone, enabled: true, effective: true, source: "cloudflare", revision: 1 }],
  });
  vi.stubGlobal("fetch", fetcher);
  render(<MemoryRouter><CloudflareConnectStep organizationId="org-1" onDone={vi.fn()} /></MemoryRouter>);
  fireEvent.click(await screen.findByLabelText("Use for managed DNS"));
  fireEvent.click(screen.getByLabelText("Use for the image upload relay"));
  fireEvent.change(screen.getByLabelText("Cloudflare API token"), { target: { value: "synthetic-token" } });
  fireEvent.change(screen.getByLabelText("Cloudflare account ID"), { target: { value: account } });
  fireEvent.click(screen.getByRole("button", { name: "Connect Cloudflare" }));
  expect(await screen.findByText(/for the image relay\./)).toBeInTheDocument();
  expect(fetcher.mock.calls.some(([url, init]) => init.method === "PUT" && String(url).includes("managed-dns"))).toBe(false);
  const relayPut = fetcher.mock.calls.find(([, init]) => init.method === "PUT")!;
  expect(JSON.parse(relayPut[1].body)).toEqual({ accountId: account, bucket: null, apiToken: "synthetic-token", revision: null, credentialRevision: null });
});
