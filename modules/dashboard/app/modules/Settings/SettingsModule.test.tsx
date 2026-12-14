import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { MemoryRouter, useRoutes } from "react-router-dom";
import { AuthContext } from "@/core/auth/AuthProvider";
import { routes } from "../../routes";
import { accountProfile, authFixture, browserFlow, jsonResponse } from "../../test/accountFixtures";

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

function Dashboard() {
  return useRoutes(routes);
}

const dnsStatus = (ownerOrganizationId: string) => ({
  ownerOrganizationId, configured: false, provider: "cloudflare", zoneId: null, zoneName: null, source: "none",
  validationStatus: null, lastValidatedAt: null, revision: null, cloudflareTokenStored: false,
});
const relayStatus = (ownerOrganizationId: string) => ({
  ownerOrganizationId, source: "none", enabled: false, effective: false, registryEnabled: true,
  cloudflareTokenStored: false, cloudflareZoneConfigured: false, accountId: null, bucket: null, prefix: "selfrun-relay/",
  defaultBucket: "selfrun-relay-0123456789abcdef", validationStatus: null, validationError: null, lastValidatedAt: null,
  revision: null, credentialRevision: null, objectMaxAgeSeconds: 86400, endpoint: null,
});

function mount(path = "/settings/account", role = "owner", instanceOwner = "org-1") {
  const fetcher = vi.fn(async (url: string, _request?: RequestInit) => {
    if (url.endsWith("/api/instance/managed-dns")) return jsonResponse(dnsStatus(instanceOwner));
    if (url.endsWith("/api/instance/image-relay")) return jsonResponse(relayStatus(instanceOwner));
    if (url.includes("/api/github-apps?")) return jsonResponse({ organizationId: "org-1", status: "not_configured" });
    if (url.includes("/api/api-keys?")) return jsonResponse([]);
    if (url.includes("/api/account/flows/settings/browser?")) return jsonResponse({ flow: browserFlow("settings"), session: null });
    throw new Error(`Unexpected request: ${url}`);
  });
  vi.stubGlobal("fetch", fetcher);
  render(
    <AuthContext.Provider value={authFixture({
      selectedOrganization: { ...accountProfile.organizations[0], role }
    })}>
      <MemoryRouter initialEntries={[path]}><Dashboard /></MemoryRouter>
    </AuthContext.Provider>
  );
  return fetcher;
}

describe("Settings navigation", () => {
  it.each(["owner", "viewer"])("moves integrations into Settings and preserves %s permissions", async role => {
    const fetcher = mount("/settings/account", role);
    expect(await screen.findByRole("heading", { name: "Settings" })).toBeInTheDocument();
    expect(await screen.findByText("Sign-in session")).toBeInTheDocument();
    const settings = within(screen.getByRole("navigation", { name: "Workspace settings" }));
    fireEvent.click(settings.getByRole("link", { name: "GitHub" }));
    expect(await screen.findByRole("heading", { name: "GitHub" })).toBeInTheDocument();
    expect(await screen.findByRole("status")).toHaveTextContent("not_configured");
    const footer = screen.getByRole("navigation", { name: "Settings" });
    expect(within(footer).getByRole("link", { name: "Settings" })).toHaveAttribute("aria-current", "page");
    if (role === "owner") expect(screen.getByRole("button", { name: "Set up GitHub" })).toBeEnabled();
    else expect(screen.queryByRole("button", { name: "Set up GitHub" })).not.toBeInTheDocument();

    fireEvent.click(within(screen.getByRole("navigation", { name: "Breadcrumb" })).getByRole("link", { name: "Settings" }));
    await screen.findByRole("heading", { name: "Settings" });
    fireEvent.click(within(screen.getByRole("navigation", { name: "Workspace settings" })).getByRole("link", { name: "API Keys" }));
    expect(await screen.findByRole("heading", { name: "API Keys" })).toBeInTheDocument();
    await screen.findByText("No API keys");
    if (role === "owner") {
      for (const button of screen.getAllByRole("button", { name: "Create key" })) expect(button).toBeEnabled();
    }
    else expect(screen.queryByRole("button", { name: "Create key" })).not.toBeInTheDocument();
    expect(fetcher.mock.calls.every(([, request]) => !request || request.method === "GET")).toBe(true);
  });

  it.each([
    ["/settings/github?organizationId=org-1", "GitHub"],
    ["/settings/api-keys", "API Keys"],
    ["/settings/team", "Team"]
  ])("keeps the existing %s deep link", async (path, title) => {
    mount(path);
    expect(await screen.findByRole("heading", { name: title })).toBeInTheDocument();
  });

  it.each(["owner", "viewer"])("shows Cloudflare settings to the instance owner workspace with %s permissions", async role => {
    const fetcher = mount("/settings/account", role);
    const settings = within(screen.getByRole("navigation", { name: "Workspace settings" }));
    fireEvent.click(await settings.findByRole("link", { name: "Cloudflare" }));
    expect(await screen.findByRole("heading", { name: "Cloudflare", level: 1 })).toBeInTheDocument();
    expect(await screen.findByRole("heading", { name: "Managed DNS" })).toBeInTheDocument();
    expect(await screen.findByRole("heading", { name: "Cloudflare image relay" })).toBeInTheDocument();
    const breadcrumb = within(screen.getByRole("navigation", { name: "Breadcrumb" }));
    expect(breadcrumb.getByRole("link", { name: "Settings" })).toHaveAttribute("href", "/settings/account");
    expect(within(screen.getByRole("navigation", { name: "Settings" })).getByRole("link", { name: "Settings" }))
      .toHaveAttribute("aria-current", "page");
    if (role === "owner") {
      expect(screen.getByRole("button", { name: "Set token" })).toBeEnabled();
      expect(screen.getByRole("button", { name: "Enable relay" })).toBeEnabled();
    } else {
      expect(screen.queryByRole("button", { name: /Set token|Enable relay/ })).not.toBeInTheDocument();
    }
    expect(fetcher.mock.calls.every(([, request]) => !request || request.method === "GET")).toBe(true);
  });

  it("hides Cloudflare settings from workspaces that do not own the instance", async () => {
    const fetcher = mount("/settings/account", "owner", "org-other");
    await screen.findByText("Sign-in session");
    await waitFor(() => expect(fetcher.mock.calls.some(([url]) => url.endsWith("/api/instance/managed-dns"))).toBe(true));
    expect(within(screen.getByRole("navigation", { name: "Workspace settings" })).queryByRole("link", { name: "Cloudflare" }))
      .not.toBeInTheDocument();
    cleanup();
    mount("/settings/cloudflare", "owner", "org-other");
    expect(await screen.findByText(/available to the workspace that owns this Selfrun instance/)).toBeInTheDocument();
    expect(screen.queryByRole("heading", { name: "Managed DNS" })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Set token|Enable relay/ })).not.toBeInTheDocument();
  });
});
