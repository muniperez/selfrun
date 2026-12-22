import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { MemoryRouter } from "react-router-dom";
import { setCsrfToken } from "../../api/apiClient";
import { jsonResponse } from "../../test/accountFixtures";
import { cloudflareStatus, connected } from "../../test/cloudflareFixtures";
import { CloudflareConnectStep } from "./CloudflareConnectStep";

function routed(responses: Record<string, unknown[]>) {
  return vi.fn().mockImplementation(async (url: string, init: RequestInit = {}) => {
    const key = `${init.method ?? "GET"} ${new URL(url).pathname}`;
    const next = responses[key]?.shift();
    if (next === undefined) throw new Error(`unexpected ${key}`);
    return jsonResponse(next);
  });
}

beforeEach(() => setCsrfToken("csrf"));
afterEach(() => { cleanup(); vi.unstubAllGlobals(); setCsrfToken(null); });

it("shows the permission guidance and skips without saving anything", async () => {
  const fetcher = routed({ "GET /api/instance/cloudflare": [cloudflareStatus()] });
  vi.stubGlobal("fetch", fetcher);
  const done = vi.fn();
  render(<MemoryRouter><CloudflareConnectStep organizationId="org-1" onDone={done} /></MemoryRouter>);
  expect(await screen.findByText("Connect Cloudflare (optional)")).toBeInTheDocument();
  expect(screen.getByText("Create a Cloudflare API token with:")).toBeInTheDocument();
  expect(screen.getByRole("link", { name: "Settings → Cloudflare" })).toHaveAttribute("href", "/settings/cloudflare");
  fireEvent.click(screen.getByRole("button", { name: "Skip" }));
  expect(done).toHaveBeenCalledOnce();
  expect(fetcher.mock.calls.every(([, init]) => (init?.method ?? "GET") === "GET")).toBe(true);
});

it("reuses the settings connection: save the token, switch on the relay, continue", async () => {
  const enabled = connected({ r2: true });
  enabled.relay = { ...enabled.relay, source: "cloudflare", enabled: true, effective: true, bucket: "selfrun-relay-0123456789abcdef", revision: 1 };
  vi.stubGlobal("fetch", routed({
    "GET /api/instance/cloudflare": [cloudflareStatus()],
    "PUT /api/instance/cloudflare/token": [connected({ r2: true })],
    "PUT /api/instance/cloudflare/relay": [enabled],
  }));
  const done = vi.fn();
  render(<MemoryRouter><CloudflareConnectStep organizationId="org-1" onDone={done} /></MemoryRouter>);
  fireEvent.change(await screen.findByLabelText("Cloudflare API token"), { target: { value: "cfat_synthetic" } });
  fireEvent.click(screen.getByRole("button", { name: "Save token" }));
  fireEvent.click(await screen.findByRole("switch", { name: "Upload images through Cloudflare R2" }));
  await screen.findByText("Image upload relay is on.");
  fireEvent.click(screen.getByRole("button", { name: "Continue" }));
  expect(done).toHaveBeenCalledOnce();
});
