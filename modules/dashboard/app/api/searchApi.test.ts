import { afterEach, describe, expect, it, vi } from "vitest";
import { apiRequest } from "./apiClient";
import { resourceSearchPath, searchResources, type ResourceSearchResult } from "./searchApi";

vi.mock("./apiClient", () => ({ apiRequest: vi.fn() }));
afterEach(() => vi.clearAllMocks());

describe("searchApi", () => {
  it("encodes organization/query and passes cancellation", () => {
    const signal = new AbortController().signal;
    searchResources("org & one", "web & api", signal);
    expect(apiRequest).toHaveBeenCalledWith("/api/search?organizationId=org+%26+one&q=web+%26+api&limit=20", { signal });
  });

  it("encodes path identity and exact service name separately", () => {
    const result: ResourceSearchResult = {
      type: "service", id: "env/name", name: "web&api", applicationId: "app/1", applicationName: "Shop",
      environmentId: "env/1", environmentName: "production", serviceName: "web&api",
    };
    expect(resourceSearchPath(result)).toBe("/apps/app%2F1/environments/env%2F1/services?service=web%26api");
  });
});
