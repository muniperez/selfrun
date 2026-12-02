import { act, cleanup, renderHook } from "@testing-library/react";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { listDeployments, type DeploymentPage } from "@/api/deploymentsApi";
import type { DeploymentResponse } from "@/models/controlPlane";
import { useDeploymentFeed } from "./useDeploymentFeed";

vi.mock("@/api/deploymentsApi", () => ({ listDeployments: vi.fn() }));
const deployment = { id: "old", status: "failed" } as DeploymentResponse;
const localBuild = { id: "new", status: "waiting_for_build" } as DeploymentResponse;
const page = (deployments: DeploymentResponse[] = [], nextCursor: string | null = null) => ({ deployments, nextCursor });
beforeEach(() => {
  vi.useFakeTimers();
  vi.resetAllMocks();
  vi.spyOn(document, "hidden", "get").mockReturnValue(false);
  vi.mocked(listDeployments).mockResolvedValue(page());
});
afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  vi.useRealTimers();
});

it.each([{ initial: [] }, { initial: [deployment] }])("discovers new CLI builds from an initially empty or terminal feed", async ({ initial }) => {
  vi.mocked(listDeployments).mockResolvedValueOnce(page(initial));
  const { result } = renderHook(() => useDeploymentFeed("org", "app"));
  await act(async () => {});
  expect(result.current.deployments).toEqual(initial);
  for (const status of ["waiting_for_build", "queued", "succeeded"] as const) {
    vi.mocked(listDeployments).mockResolvedValue(page([{ ...localBuild, status }, ...initial]));
    await act(async () => { await vi.advanceTimersByTimeAsync(5000); });
    expect(result.current.deployments[0].status).toBe(status);
  }
  expect(listDeployments).toHaveBeenLastCalledWith({ organizationId: "org", appId: "app" }, expect.any(AbortSignal));
});

it("joins an active poll, but queues a fresh read when requested after a mutation", async () => {
  let resolve!: (value: DeploymentPage) => void;
  vi.mocked(listDeployments).mockImplementationOnce(() => new Promise((done) => { resolve = done; }));
  const { result } = renderHook(() => useDeploymentFeed("org"));
  let manual!: Promise<void>;
  let row!: Promise<void>;
  act(() => {
    manual = result.current.refresh();
    row = result.current.refresh({ afterCurrent: true });
  });
  await act(async () => { await vi.advanceTimersByTimeAsync(20000); });
  expect(listDeployments).toHaveBeenCalledTimes(1);
  await act(async () => { resolve(page([deployment])); await manual; await row; });
  expect(listDeployments).toHaveBeenCalledTimes(2);
});

it("aborts old tenant/app reads, ignores stale responses and cancels on unmount", async () => {
  let resolve!: (value: DeploymentPage) => void;
  vi.mocked(listDeployments).mockImplementationOnce(() => new Promise((done) => { resolve = done; }));
  const { result, rerender, unmount } = renderHook(
    ({ org, app }) => useDeploymentFeed(org, app),
    { initialProps: { org: "old-org", app: "old-app" } },
  );
  await act(async () => {});
  const oldSignal = vi.mocked(listDeployments).mock.calls[0][1]!;
  const oldRefresh = result.current.refresh;
  rerender({ org: "new-org", app: "new-app" });
  await act(async () => {});
  expect(oldSignal.aborted).toBe(true);
  expect(result.current.deployments).toEqual([]);
  await act(async () => { resolve(page([deployment])); await oldRefresh(); });
  expect(listDeployments).toHaveBeenCalledTimes(2);
  expect(result.current.deployments).toEqual([]);
  expect(listDeployments).toHaveBeenLastCalledWith({ organizationId: "new-org", appId: "new-app" }, expect.any(AbortSignal));
  vi.mocked(listDeployments).mockImplementationOnce(() => new Promise((done) => { resolve = done; }));
  await act(async () => { void result.current.refresh(); });
  const lastSignal = vi.mocked(listDeployments).mock.calls.at(-1)![1]!;
  unmount();
  expect(lastSignal.aborted).toBe(true);
  await act(async () => { resolve(page()); });
  expect(vi.getTimerCount()).toBe(0);
});

it("pauses hidden-page polling, aborts active reads and refreshes when visible", async () => {
  const { result } = renderHook(() => useDeploymentFeed("org"));
  await act(async () => {});
  let resolve!: (value: DeploymentPage) => void;
  vi.mocked(listDeployments).mockImplementationOnce(() => new Promise((done) => { resolve = done; }));
  await act(async () => { await vi.advanceTimersByTimeAsync(5000); });
  const signal = vi.mocked(listDeployments).mock.calls.at(-1)![1]!;
  const hidden = vi.spyOn(document, "hidden", "get").mockReturnValue(true);
  act(() => document.dispatchEvent(new Event("visibilitychange")));
  expect(signal.aborted).toBe(true);
  await act(async () => { resolve(page([deployment])); await vi.advanceTimersByTimeAsync(30000); });
  expect(result.current.deployments).toEqual([]);
  expect(listDeployments).toHaveBeenCalledTimes(2);
  vi.mocked(listDeployments).mockResolvedValue(page([localBuild]));
  hidden.mockReturnValue(false);
  await act(async () => document.dispatchEvent(new Event("visibilitychange")));
  expect(result.current.deployments).toEqual([localBuild]);
  expect(listDeployments).toHaveBeenCalledTimes(3);
});

it("retains previous rows after transient failures and recovers on the next poll", async () => {
  vi.mocked(listDeployments).mockResolvedValue(page([deployment]));
  const { result } = renderHook(() => useDeploymentFeed("org"));
  await act(async () => {});
  vi.mocked(listDeployments).mockRejectedValueOnce(new Error("Offline"));
  await act(async () => { await vi.advanceTimersByTimeAsync(5000); });
  expect(result.current.deployments).toEqual([deployment]);
  expect(result.current.error).toBe("Offline");
  vi.mocked(listDeployments).mockResolvedValue(page([localBuild, deployment]));
  await act(async () => { await vi.advanceTimersByTimeAsync(5000); });
  expect(result.current.deployments).toEqual([localBuild, deployment]);
  expect(result.current.error).toBeNull();
});

it("polls only the head, keeps loaded rows and advances from the oldest fetched cursor", async () => {
  const middle = { ...deployment, id: "middle" };
  vi.mocked(listDeployments).mockResolvedValueOnce(page([middle], "first-cursor"))
    .mockResolvedValueOnce(page([deployment], "second-cursor"));
  const { result } = renderHook(() => useDeploymentFeed("org", "app"));
  await act(async () => {});
  await act(async () => { await result.current.loadMore(); });
  expect(listDeployments).toHaveBeenLastCalledWith(
    { organizationId: "org", appId: "app", before: "first-cursor" }, expect.any(AbortSignal),
  );
  const updated = { ...middle, status: "succeeded" as const };
  vi.mocked(listDeployments).mockResolvedValue(page([localBuild, updated], "new-head-cursor"));
  await act(async () => { await vi.advanceTimersByTimeAsync(5000); });
  expect(listDeployments).toHaveBeenLastCalledWith({ organizationId: "org", appId: "app" }, expect.any(AbortSignal));
  expect(result.current.deployments).toEqual([localBuild, updated, deployment]);

  const oldest = { ...deployment, id: "oldest" };
  vi.mocked(listDeployments).mockResolvedValueOnce(page([oldest]));
  await act(async () => { await result.current.loadMore(); });
  expect(listDeployments).toHaveBeenLastCalledWith(
    { organizationId: "org", appId: "app", before: "second-cursor" }, expect.any(AbortSignal),
  );
  await act(async () => { await vi.advanceTimersByTimeAsync(5000); });
  expect(result.current.deployments).toEqual([localBuild, updated, deployment, oldest]);
  expect(result.current.hasMore).toBe(false);
});

it("restarts paging after a hidden tab misses more than one head page", async () => {
  const head = Array.from({ length: 100 }, (_, i) => ({ ...localBuild, id: `new-${i}` }));
  const missed = { ...localBuild, id: "missed" };
  vi.mocked(listDeployments).mockResolvedValueOnce(page([deployment], "old-cursor"))
    .mockResolvedValueOnce(page(head, "new-cursor"))
    .mockResolvedValueOnce(page([missed], "gap-cursor"));
  const { result } = renderHook(() => useDeploymentFeed("org"));
  await act(async () => {});

  const hidden = vi.spyOn(document, "hidden", "get").mockReturnValue(true);
  act(() => document.dispatchEvent(new Event("visibilitychange")));
  await act(async () => { await vi.advanceTimersByTimeAsync(15000); });
  hidden.mockReturnValue(false);
  await act(async () => document.dispatchEvent(new Event("visibilitychange")));

  expect(result.current.deployments).toEqual(head);
  await act(async () => { await result.current.loadMore(); });
  expect(listDeployments).toHaveBeenLastCalledWith({
    organizationId: "org", appId: undefined, before: "new-cursor",
  }, expect.any(AbortSignal));
  expect(result.current.deployments).toEqual([...head, missed]);
});

it("does not reopen pagination when a growing head still overlaps a complete feed", async () => {
  const initial = Array.from({ length: 100 }, (_, i) => ({ ...deployment, id: `old-${i}` }));
  vi.mocked(listDeployments).mockResolvedValueOnce(page(initial))
    .mockResolvedValueOnce(page([localBuild, ...initial.slice(0, -1)], "head-cursor"));
  const { result } = renderHook(() => useDeploymentFeed("org"));
  await act(async () => {});
  await act(async () => { await vi.advanceTimersByTimeAsync(5000); });

  expect(result.current.deployments).toEqual([localBuild, ...initial]);
  expect(result.current.hasMore).toBe(false);
  await act(async () => { await result.current.loadMore(); });
  expect(listDeployments).toHaveBeenCalledTimes(2);
});

it("does not append a stale older request after a disjoint head restarts paging", async () => {
  let resolve!: (value: DeploymentPage) => void;
  const missed = { ...localBuild, id: "missed" };
  vi.mocked(listDeployments).mockResolvedValueOnce(page([deployment], "old-cursor"))
    .mockImplementationOnce(() => new Promise((done) => { resolve = done; }))
    .mockResolvedValueOnce(page([localBuild], "new-cursor"))
    .mockResolvedValueOnce(page([missed]));
  const { result } = renderHook(() => useDeploymentFeed("org"));
  await act(async () => {});
  act(() => { void result.current.loadMore(); });
  const oldSignal = vi.mocked(listDeployments).mock.calls[1][1]!;

  await act(async () => { await vi.advanceTimersByTimeAsync(5000); });
  expect(oldSignal.aborted).toBe(true);
  expect(result.current.loadingMore).toBe(false);
  await act(async () => { await result.current.loadMore(); });
  await act(async () => { resolve(page([{ ...deployment, id: "stale" }], "stale-cursor")); });
  expect(result.current.deployments).toEqual([localBuild, missed]);
  expect(result.current.hasMore).toBe(false);
});

it("discards a late older page after changing scope", async () => {
  let resolve!: (value: DeploymentPage) => void;
  vi.mocked(listDeployments).mockResolvedValueOnce(page([localBuild], "cursor"))
    .mockImplementationOnce(() => new Promise((done) => { resolve = done; }));
  const { result, rerender } = renderHook(({ org }) => useDeploymentFeed(org), { initialProps: { org: "old" } });
  await act(async () => {});
  act(() => { void result.current.loadMore(); });
  const signal = vi.mocked(listDeployments).mock.calls[1][1]!;
  rerender({ org: "new" });
  await act(async () => { resolve(page([deployment], "late")); });
  expect(signal.aborted).toBe(true);
  expect(result.current.deployments).toEqual([]);
  expect(result.current.hasMore).toBe(false);
  expect(result.current.loadingMore).toBe(false);
});
