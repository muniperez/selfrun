import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { setCsrfToken } from "@/api/apiClient";
import type { ProviderPlan } from "@/api/providersApi";
import { EnvironmentRegionsSettings } from "./EnvironmentRegionsSettings";

const eu: ProviderPlan = {
  id: "plan_eu", name: "Europe", organizationId: "org_1", providerName: "Hetzner",
  providerAccountId: "account_eu", providerType: "hetzner", region: "fsn1", sku: "cax21",
  image: "ubuntu", buildPlatform: "linux/arm64", revision: 3, enabled: true, accountEnabled: true, provisioningLocked: false,
};
const us: ProviderPlan = {
  ...eu, id: "plan_us", name: "US East", providerName: "DigitalOcean", providerAccountId: "account_us",
  providerType: "digital-ocean", region: "nyc1", sku: "1vcpu", buildPlatform: "linux/amd64", revision: 5,
};
const placement = {
  id: "placement_eu", name: "eu", planId: eu.id, planRevision: eu.revision, desiredCount: 2,
  providerAccountId: eu.providerAccountId, providerType: eu.providerType, region: eu.region, sku: eu.sku,
  image: eu.image, buildPlatform: eu.buildPlatform,
};

function show(name: string) {
  render(<EnvironmentRegionsSettings environmentId={`app_${name}`} name={name} canEdit catalog={{ plans: [eu, us], loading: false, error: null }} />);
}

beforeEach(() => setCsrfToken("csrf_fixture"));
afterEach(() => {
  cleanup();
  setCsrfToken(null);
  vi.unstubAllGlobals();
});

it("keeps an untouched staging environment single-server without a write", async () => {
  const fetch = vi.fn(async (url: string) => Response.json(url.endsWith("/load-balancers") ? [] : { revision: 0, placements: [] }));
  vi.stubGlobal("fetch", fetch);
  show("staging");
  expect(await screen.findByText("Single-server mode; no regional placements are configured.")).toBeTruthy();
  expect(screen.queryByRole("button", { name: /save desired/i })).toBeNull();
  expect(screen.queryByRole("option", { name: "Dynamic" })).toBeNull();
  expect(fetch.mock.calls.map(([url]) => url)).toEqual([
    expect.stringContaining("/api/environments/app_staging/placements"),
    expect.stringContaining("/api/environments/app_staging/load-balancers"),
  ]);
});

it("previews an ordered two-region configuration and sends only confirmed desired state", async () => {
  const fetch = vi.fn(async (url: string, request: RequestInit) => url.endsWith("/load-balancers") ? Response.json([]) : request.method === "GET"
    ? Response.json({ revision: 7, placements: [placement] })
    : Response.json({ revision: 8, placements: [placement] }));
  vi.stubGlobal("fetch", fetch);
  show("production");
  fireEvent.click(await screen.findByRole("button", { name: "Add placement" }));
  fireEvent.change(screen.getByLabelText("Placement 2 name"), { target: { value: "us" } });
  fireEvent.change(screen.getByLabelText("Placement 2 plan"), { target: { value: us.id } });
  fireEvent.change(screen.getByLabelText("Placement 2 servers"), { target: { value: "2" } });
  fireEvent.click(screen.getByRole("button", { name: "Move placement 2 up" }));
  fireEvent.click(screen.getByRole("button", { name: "Review placements" }));
  expect(screen.getByText(/account_us.*nyc1.*linux\/amd64/)).toBeTruthy();
  expect(screen.getByText("Desired regional servers: 2 → 4.")).toBeTruthy();
  expect(screen.getByRole("button", { name: "Save desired placements" })).toBeDisabled();
  fireEvent.click(screen.getByRole("checkbox", { name: /acknowledge separate/i }));
  fireEvent.click(screen.getByRole("button", { name: "Save desired placements" }));
  expect(await screen.findByText("Desired placements saved. No servers or traffic were changed.")).toBeTruthy();
  const [url, request] = fetch.mock.calls.find(([, request]) => request.method === "PUT")!;
  expect(url).toContain("/api/environments/app_production/placements");
  expect(request.method).toBe("PUT");
  expect(JSON.parse(String(request.body))).toEqual({ revision: 7, placements: [
    { name: "us", planId: us.id, planRevision: 5, desiredCount: 2 },
    { name: "eu", planId: eu.id, planRevision: 3, desiredCount: 2 },
  ] });
});

it("rejects invalid counts and requires separate removal confirmation before a scale-in write", async () => {
  const fetch = vi.fn(async (url: string, request: RequestInit) => url.endsWith("/load-balancers") ? Response.json([]) : request.method === "GET"
    ? Response.json({ revision: 7, placements: [placement] })
    : Response.json({ error: { code: "revision_conflict", message: "Changed" } }, { status: 409 }));
  vi.stubGlobal("fetch", fetch);
  show("production");
  const count = await screen.findByLabelText("Placement 1 servers");
  fireEvent.change(count, { target: { value: "0" } });
  fireEvent.click(screen.getByRole("button", { name: "Review placements" }));
  expect(screen.getByRole("alert")).toHaveTextContent("count of 1–16");
  expect(fetch.mock.calls.filter(([, request]) => request.method !== "GET")).toHaveLength(0);
  fireEvent.change(count, { target: { value: "1" } });
  fireEvent.click(screen.getByRole("button", { name: "Review placements" }));
  expect(screen.getByText(/Requested removal: eu, 1 server/)).toBeTruthy();
  fireEvent.click(screen.getByRole("checkbox", { name: /acknowledge separate/i }));
  const save = screen.getByRole("button", { name: "Save desired placements" });
  expect(save).toBeDisabled();
  fireEvent.click(screen.getByRole("checkbox", { name: /confirm the requested removals/i }));
  fireEvent.click(save);
  expect(await screen.findByRole("alert")).toHaveTextContent("Refresh this page");
  expect(fetch.mock.calls.filter(([, request]) => request.method === "PUT")).toHaveLength(1);
});

it("confirms taking regional hostnames offline without changing placements", async () => {
  const fetch = vi.fn(async (url: string, request: RequestInit) => {
    if (request.method === "DELETE") return new Response(null, { status: 204 });
    return Response.json(url.endsWith("/load-balancers") ? ["web.example.test"] : { revision: 7, placements: [placement] });
  });
  vi.stubGlobal("fetch", fetch);
  show("production");
  fireEvent.click(await screen.findByRole("button", { name: "Remove load balancing" }));
  expect(screen.getByText(/takes these hostnames offline/)).toBeTruthy();
  expect(fetch.mock.calls.every(([, request]) => request.method === "GET")).toBe(true);
  fireEvent.click(screen.getByRole("button", { name: "Confirm removal" }));
  expect(await screen.findByText("Load balancing removed. Servers and placements were not changed.")).toBeTruthy();
  expect(screen.queryByText(/web.example.test/)).toBeNull();
  expect(screen.getByText("2 desired regional servers (revision 7).")).toBeTruthy();
  expect(fetch.mock.calls.filter(([, request]) => request.method !== "GET")).toEqual([
    [expect.stringContaining("/api/environments/app_production/load-balancers"), expect.objectContaining({ method: "DELETE" })],
  ]);
});
