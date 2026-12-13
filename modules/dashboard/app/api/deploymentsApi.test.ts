import { afterEach, expect, it, vi } from "vitest";
import { listDeploymentEvents, listDeploymentLogs } from "./deploymentsApi";

afterEach(() => vi.unstubAllGlobals());

it("sends incremental and terminal query parameters without URLSearchParams.size", async () => {
  const NativeSearchParams = URLSearchParams;
  vi.stubGlobal("URLSearchParams", class {
    private readonly search: URLSearchParams;

    constructor(init?: Record<string, string>) {
      this.search = new NativeSearchParams(init);
    }

    set(name: string, value: string) { this.search.set(name, value); }
    toString() { return this.search.toString(); }
  });
  const fetch = vi.fn(async (_url: string) => Response.json([]));
  vi.stubGlobal("fetch", fetch);
  const ref = { organizationId: "org & 1", number: "20261110.1" };
  const cursor = { since: "2026-11-10T12:00:00.1234567+01:00", afterId: "row/10" };
  const runtimeSince = "2026-11-10T11:02:00Z";
  await listDeploymentEvents(ref, undefined, cursor);
  await listDeploymentLogs(ref, undefined, { ...cursor, runtimeSince });
  await listDeploymentLogs(ref, undefined, { includeRuntimeFlag: true });

  const queries = fetch.mock.calls.map(([url]) => Object.fromEntries(new NativeSearchParams(url.split("?")[1])));
  expect(queries).toEqual([
    { organizationId: ref.organizationId, ...cursor },
    { organizationId: ref.organizationId, ...cursor, runtimeSince },
    { organizationId: ref.organizationId, includeRuntimeFlag: "true" },
  ]);
});
