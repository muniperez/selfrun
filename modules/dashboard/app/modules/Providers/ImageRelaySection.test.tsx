import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { setCsrfToken } from "../../api/apiClient";
import { jsonResponse } from "../../test/accountFixtures";
import { ImageRelaySection } from "./ImageRelaySection";

const disabled = {
  ownerOrganizationId: "owner-org", source: "none", enabled: false, effective: false, registryEnabled: true,
  cloudflareTokenStored: true, cloudflareZoneConfigured: true, accountId: null, bucket: null, prefix: "selfrun-relay/",
  defaultBucket: "selfrun-relay-0123456789abcdef", validationStatus: null, validationError: null, lastValidatedAt: null,
  revision: null, credentialRevision: 3, objectMaxAgeSeconds: 86400, endpoint: null,
};
const enabled = {
  ...disabled, source: "cloudflare", enabled: true, effective: true, accountId: "0123456789abcdef0123456789abcdef",
  bucket: disabled.defaultBucket, validationStatus: "valid", lastValidatedAt: "2026-12-01T00:00:00Z", revision: 1,
};

beforeEach(() => setCsrfToken("csrf"));
afterEach(() => { cleanup(); vi.unstubAllGlobals(); setCsrfToken(null); });

it("shows the installer relay read-only even to managers", async () => {
  vi.stubGlobal("fetch", vi.fn().mockImplementation(async () => jsonResponse({
    ...disabled, source: "installer", enabled: true, effective: true, bucket: "installer-bucket",
  })));
  render(<ImageRelaySection organizationId="owner-org" canManage />);
  expect(await screen.findByText(/configures this relay/)).toBeInTheDocument();
  expect(screen.getByText("installer-bucket")).toBeInTheDocument();
  expect(screen.getByText("Server installer")).toBeInTheDocument();
  expect(screen.queryByRole("button", { name: /enable|disable|validate|change/i })).not.toBeInTheDocument();
});

it("hides actions from non-managers and the section from other organizations", async () => {
  vi.stubGlobal("fetch", vi.fn().mockImplementation(async () => jsonResponse(enabled)));
  const { rerender } = render(<ImageRelaySection organizationId="other-org" canManage />);
  await waitFor(() => expect(fetch).toHaveBeenCalled());
  expect(screen.queryByText("Cloudflare image relay")).not.toBeInTheDocument();
  rerender(<ImageRelaySection key="owner" organizationId="owner-org" canManage={false} />);
  expect(await screen.findByText("Cloudflare image relay")).toBeInTheDocument();
  expect(screen.queryByRole("button")).not.toBeInTheDocument();
});

it("enables with the stored token and revisions, then disables with the new revision", async () => {
  const fetcher = vi.fn()
    .mockResolvedValueOnce(jsonResponse(disabled))
    .mockResolvedValueOnce(jsonResponse(enabled))
    .mockResolvedValueOnce(jsonResponse({ ...enabled, enabled: false, effective: false, source: "none", revision: 2 }));
  vi.stubGlobal("fetch", fetcher);
  render(<ImageRelaySection organizationId="owner-org" canManage />);
  fireEvent.click(await screen.findByRole("button", { name: "Enable relay" }));
  expect(screen.queryByLabelText("Cloudflare account ID")).not.toBeInTheDocument();
  expect(screen.getByLabelText("API token")).not.toBeRequired();
  fireEvent.click(screen.getAllByRole("button", { name: "Enable relay" }).at(-1)!);
  expect(await screen.findByText("Image relay enabled.")).toBeInTheDocument();
  expect(JSON.parse(fetcher.mock.calls[1][1].body)).toEqual({
    accountId: null, bucket: null, apiToken: null, revision: null, credentialRevision: 3,
  });
  fireEvent.click(screen.getByRole("button", { name: "Disable" }));
  expect(await screen.findByText("Image relay disabled.")).toBeInTheDocument();
  expect(fetcher.mock.calls[2][0]).toContain("/api/instance/image-relay?revision=1");
  expect(fetcher.mock.calls[2][1].method).toBe("DELETE");
});

it("requires an account without a zone and shows Cloudflare validation errors without the token", async () => {
  const fetcher = vi.fn()
    .mockResolvedValueOnce(jsonResponse({ ...disabled, cloudflareTokenStored: false, cloudflareZoneConfigured: false, credentialRevision: null }))
    .mockResolvedValueOnce(jsonResponse({ error: {
      code: "cloudflare_r2_permission_missing", message: "Grant it the account permission Workers R2 Storage Write.", details: [],
    } }, 400));
  vi.stubGlobal("fetch", fetcher);
  render(<ImageRelaySection organizationId="owner-org" canManage />);
  fireEvent.click(await screen.findByRole("button", { name: "Enable relay" }));
  const token = screen.getByLabelText("API token");
  expect(token).toBeRequired();
  fireEvent.change(screen.getByLabelText("Cloudflare account ID"), { target: { value: "0123456789abcdef0123456789abcdef" } });
  fireEvent.change(token, { target: { value: "synthetic-token" } });
  fireEvent.click(screen.getAllByRole("button", { name: "Enable relay" }).at(-1)!);
  expect(token).toHaveValue("");
  expect(await screen.findByRole("alert")).toHaveTextContent("Workers R2 Storage Write");
  expect(JSON.parse(fetcher.mock.calls[1][1].body)).toMatchObject({
    accountId: "0123456789abcdef0123456789abcdef", apiToken: "synthetic-token", revision: null, credentialRevision: null,
  });
  expect(document.body.textContent).not.toContain("synthetic-token");
});

it("shows a readable message for the stored validation error code", async () => {
  vi.stubGlobal("fetch", vi.fn().mockImplementation(async () => jsonResponse({
    ...enabled, effective: false, validationStatus: "invalid", validationError: "cloudflare_r2_permission_missing",
  })));
  render(<ImageRelaySection organizationId="owner-org" canManage />);
  expect(await screen.findByText(/lacks the Workers R2 Storage Write permission/)).toBeInTheDocument();
  expect(screen.queryByText("cloudflare_r2_permission_missing")).not.toBeInTheDocument();
});
