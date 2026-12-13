import { expect, it, vi } from "vitest";
import { apiRequest } from "./apiClient";
import { listDeployments } from "./deploymentsApi";

vi.mock("./apiClient", () => ({ apiRequest: vi.fn() }));

it("uses the paged list and URL-encodes the app scope and continuation", () => {
  const { signal } = new AbortController();
  listDeployments({ organizationId: "org" }, signal);
  expect(apiRequest).toHaveBeenLastCalledWith("/api/deployments/page?organizationId=org", { signal });
  listDeployments({ organizationId: "org", appId: "app/&", before: "opaque=/" }, signal);
  expect(apiRequest).toHaveBeenLastCalledWith("/api/deployments/page?organizationId=org&appId=app%2F%26&before=opaque%3D%2F", { signal });
});
