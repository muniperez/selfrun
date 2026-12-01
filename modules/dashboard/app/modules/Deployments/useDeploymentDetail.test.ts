import { act, cleanup, renderHook, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import {
  getDeployment,
  listDeploymentEvents,
  listDeploymentLogs,
  refreshDeployment,
  dispatchDeployment,
  cancelDeployment,
} from "@/api/deploymentsApi";
import type { DeploymentResponse } from "@/models/controlPlane";
import { useDeploymentDetail } from "./useDeploymentDetail";

vi.mock("@/api/deploymentsApi", () => ({
  getDeployment: vi.fn(),
  listDeploymentEvents: vi.fn(),
  listDeploymentLogs: vi.fn(),
  refreshDeployment: vi.fn(),
  dispatchDeployment: vi.fn(),
  cancelDeployment: vi.fn(),
}));
const ref = { organizationId: "org-1", number: "20261110.1" };
const deployment = {
  id: "dep",
  number: "20261110.1",
  appId: "app",
  status: "deploying",
} as DeploymentResponse;
beforeEach(() => {
  vi.resetAllMocks();
  vi.mocked(getDeployment).mockResolvedValue(deployment);
  vi.mocked(listDeploymentEvents).mockResolvedValue([]);
  vi.mocked(listDeploymentLogs).mockResolvedValue([]);
});
afterEach(() => {
  cleanup();
  vi.useRealTimers();
});

it.each(["deploying", "waiting_for_build"] as const)("polls %s deployments, serializes refresh, preserves failed observations, and stops on completion", async (status) => {
  const activeDeployment = { ...deployment, status };
  vi.mocked(getDeployment).mockResolvedValue(activeDeployment);
  vi.useFakeTimers();
  const { result } = renderHook(() => useDeploymentDetail(ref));
  await act(async () => {});
  expect(result.current.snapshot?.deployment.id).toBe("dep");
  let resolveRead!: (value: DeploymentResponse) => void;
  vi.mocked(getDeployment).mockImplementationOnce(
    () =>
      new Promise((resolve) => {
        resolveRead = resolve;
      }),
  );
  await act(async () => {
    await vi.advanceTimersByTimeAsync(3000);
  });
  expect(getDeployment).toHaveBeenCalledTimes(2);
  let refresh!: Promise<unknown>;
  act(() => {
    refresh = result.current.refresh();
  });
  expect(refreshDeployment).not.toHaveBeenCalled();
  await act(async () => {
    resolveRead(activeDeployment);
    await refresh;
  });
  expect(refreshDeployment).toHaveBeenCalledTimes(1);
  expect(getDeployment).toHaveBeenCalledTimes(3);
  vi.mocked(listDeploymentLogs).mockRejectedValueOnce(new Error("Offline"));
  await act(async () => {
    await vi.advanceTimersByTimeAsync(3000);
  });
  expect(result.current.error).toBe("Offline");
  expect(result.current.snapshot?.deployment).toEqual(activeDeployment);
  vi.mocked(getDeployment).mockResolvedValue({
    ...deployment,
    status: "succeeded",
  });
  await act(async () => {
    await vi.advanceTimersByTimeAsync(3000);
  });
  const count = vi.mocked(getDeployment).mock.calls.length;
  expect(result.current.snapshot?.deployment.status).toBe("succeeded");
  await act(async () => {
    await vi.advanceTimersByTimeAsync(9000);
  });
  expect(getDeployment).toHaveBeenCalledTimes(count);
});

it("aborts old reads and ignores stale responses after route changes", async () => {
  let resolveOld!: (value: DeploymentResponse) => void;
  vi.mocked(getDeployment).mockImplementationOnce(
    () =>
      new Promise((resolve) => {
        resolveOld = resolve;
      }),
  );
  const { result, rerender, unmount } = renderHook(
    ({ number }) => useDeploymentDetail({ organizationId: "org-1", number }),
    { initialProps: { number: "20261110.1" } },
  );
  await waitFor(() => expect(getDeployment).toHaveBeenCalledTimes(1));
  const signal = vi.mocked(getDeployment).mock.calls[0][1]!;
  vi.mocked(getDeployment).mockResolvedValue({ ...deployment, id: "new" });
  rerender({ number: "20261110.2" });
  expect(signal.aborted).toBe(true);
  expect(result.current.snapshot).toBeNull();
  await act(async () => resolveOld({ ...deployment, id: "old" }));
  await waitFor(() =>
    expect(result.current.snapshot?.deployment.id).toBe("new"),
  );
  let finishUnmounted!: (value: DeploymentResponse) => void;
  vi.mocked(getDeployment).mockImplementationOnce(() => new Promise((resolve) => { finishUnmounted = resolve; }));
  rerender({ number: "20261110.3" });
  await waitFor(() => expect(getDeployment).toHaveBeenCalledTimes(3));
  const lastSignal = vi.mocked(getDeployment).mock.calls.at(-1)![1]!;
  unmount();
  expect(lastSignal.aborted).toBe(true);
  await act(async () => finishUnmounted(deployment));
});

it("requests cancellation, keeps polling while stopping, and stops after cancellation completes", async () => {
  vi.useFakeTimers();
  const { result } = renderHook(() => useDeploymentDetail(ref));
  await act(async () => {});
  vi.mocked(getDeployment).mockResolvedValue({ ...deployment, cancellationRequestedAt: "2026-10-27T12:00:00Z" });
  await act(async () => { await result.current.cancel(); });
  expect(cancelDeployment).toHaveBeenCalledWith(ref);
  expect(result.current.snapshot?.deployment.cancellationRequestedAt).toBeTruthy();
  const count = vi.mocked(getDeployment).mock.calls.length;
  await act(async () => { await vi.advanceTimersByTimeAsync(3000); });
  expect(getDeployment).toHaveBeenCalledTimes(count + 1);
  vi.mocked(getDeployment).mockResolvedValue({ ...deployment, status: "canceled" });
  await act(async () => { await vi.advanceTimersByTimeAsync(3000); });
  const terminalCount = vi.mocked(getDeployment).mock.calls.length;
  await act(async () => { await vi.advanceTimersByTimeAsync(9000); });
  expect(getDeployment).toHaveBeenCalledTimes(terminalCount);
});

it("never shows or targets a stale organization when both organizations contain the same number", async () => {
  let resolveOrgOne!: (value: DeploymentResponse) => void;
  vi.mocked(getDeployment).mockImplementationOnce(
    () => new Promise((resolve) => { resolveOrgOne = resolve; }),
  );
  const { result, rerender } = renderHook(
    ({ organizationId }) => useDeploymentDetail({ organizationId, number: "20261110.1" }),
    { initialProps: { organizationId: "org-1" } },
  );
  await waitFor(() => expect(getDeployment).toHaveBeenCalledTimes(1));
  const orgOneSignal = vi.mocked(getDeployment).mock.calls[0][1]!;
  expect(vi.mocked(getDeployment).mock.calls[0][0]).toEqual({ organizationId: "org-1", number: "20261110.1" });
  vi.mocked(getDeployment).mockResolvedValue({ ...deployment, id: "org-2-dep", organizationId: "org-2" });
  rerender({ organizationId: "org-2" });
  expect(result.current.snapshot).toBeNull();
  expect(orgOneSignal.aborted).toBe(true);
  await act(async () => resolveOrgOne({ ...deployment, id: "org-1-dep", organizationId: "org-1" }));
  await waitFor(() => expect(result.current.snapshot?.deployment.id).toBe("org-2-dep"));
  for (const call of [listDeploymentEvents, listDeploymentLogs]) {
    expect(vi.mocked(call).mock.calls.at(-1)![0]).toEqual({ organizationId: "org-2", number: "20261110.1" });
  }
  await act(async () => { await result.current.cancel(); });
  expect(cancelDeployment).toHaveBeenCalledTimes(1);
  expect(cancelDeployment).toHaveBeenCalledWith({ organizationId: "org-2", number: "20261110.1" });
});

it("discards a pending action response after the organization changes", async () => {
  vi.mocked(getDeployment).mockResolvedValue({ ...deployment, id: "org-1-dep" });
  let finishDispatch!: () => void;
  vi.mocked(dispatchDeployment).mockImplementationOnce(
    () => new Promise((resolve) => { finishDispatch = () => resolve(deployment); }),
  );
  const { result, rerender } = renderHook(
    ({ organizationId }) => useDeploymentDetail({ organizationId, number: "20261110.1" }),
    { initialProps: { organizationId: "org-1" } },
  );
  await waitFor(() => expect(result.current.snapshot?.deployment.id).toBe("org-1-dep"));
  let pending!: Promise<unknown>;
  act(() => { pending = result.current.dispatch(); });
  expect(dispatchDeployment).toHaveBeenCalledWith({ organizationId: "org-1", number: "20261110.1" });
  vi.mocked(getDeployment).mockResolvedValue({ ...deployment, id: "org-2-dep" });
  rerender({ organizationId: "org-2" });
  expect(result.current.dispatching).toBe(false);
  await waitFor(() => expect(result.current.snapshot?.deployment.id).toBe("org-2-dep"));
  const reads = vi.mocked(getDeployment).mock.calls.length;
  await act(async () => { finishDispatch(); await pending; });
  expect(getDeployment).toHaveBeenCalledTimes(reads);
  expect(result.current.snapshot?.deployment.id).toBe("org-2-dep");
  expect(dispatchDeployment).toHaveBeenCalledTimes(1);
});

it("does not request anything without an organization-scoped number", () => {
  const { result } = renderHook(() => useDeploymentDetail(undefined));
  expect(result.current.snapshot).toBeNull();
  expect(getDeployment).not.toHaveBeenCalled();
});

it("merges inclusive polls with independent positions and drains once after terminal status", async () => {
  vi.useFakeTimers();
  const at = "2026-11-10T12:00:00.1234567Z";
  const runtimeAt = "2026-11-10T12:02:00Z";
  const event = { id: "event-z", level: "info" as const, message: "Deploying", createdAt: at };
  const log = { id: "log-z", source: "build", content: "Built", createdAt: at };
  const runtime = { id: "runtime", source: "service:web", content: "Started", createdAt: runtimeAt, runtime: true };
  const late = { ...runtime, id: "runtime-late", createdAt: "2026-11-10T12:00:01Z" };
  const earlier = { ...log, id: "log-A" };
  vi.mocked(listDeploymentEvents).mockResolvedValueOnce([event])
    .mockResolvedValueOnce([{ ...event, id: "event-late", createdAt: "2026-11-10T11:59:51Z" }, event]);
  vi.mocked(listDeploymentLogs).mockResolvedValueOnce([log, runtime])
    .mockResolvedValueOnce([earlier, log, late, runtime]);
  const { result } = renderHook(() => useDeploymentDetail(ref));
  await act(async () => {});

  await act(async () => { await vi.advanceTimersByTimeAsync(3000); });
  expect(listDeploymentEvents).toHaveBeenLastCalledWith(ref, expect.any(AbortSignal), { since: "2026-11-10T11:59:30.123Z" });
  expect(listDeploymentLogs).toHaveBeenLastCalledWith(ref, expect.any(AbortSignal), { since: at, runtimeSince: runtimeAt });
  expect(result.current.snapshot?.events.map((row) => row.id)).toEqual(["event-late", "event-z"]);
  expect(result.current.snapshot?.logs.map((row) => row.id)).toEqual(["log-A", "log-z", "runtime-late", "runtime"]);

  let resolveStatus!: (value: DeploymentResponse) => void;
  vi.mocked(getDeployment).mockImplementationOnce(() => new Promise((resolve) => { resolveStatus = resolve; }));
  vi.mocked(listDeploymentEvents).mockResolvedValueOnce([event, { ...event, id: "event-terminal" }]);
  vi.mocked(listDeploymentLogs).mockResolvedValueOnce([log, late, { ...log, id: "log-terminal", createdAt: runtimeAt }, runtime]);
  await act(async () => { await vi.advanceTimersByTimeAsync(3000); });
  expect(listDeploymentLogs).toHaveBeenCalledTimes(2);
  await act(async () => resolveStatus({ ...deployment, status: "succeeded" }));
  expect(listDeploymentEvents).toHaveBeenLastCalledWith(ref, expect.any(AbortSignal));
  expect(listDeploymentLogs).toHaveBeenLastCalledWith(ref, expect.any(AbortSignal), { includeRuntimeFlag: true });
  expect(result.current.snapshot?.events.map((row) => row.id)).toEqual(["event-late", "event-terminal", "event-z"]);
  expect(result.current.snapshot?.logs.map((row) => row.id)).toEqual(["log-A", "log-z", "runtime-late", "log-terminal", "runtime"]);
  await act(async () => { await vi.advanceTimersByTimeAsync(9000); });
  expect(listDeploymentLogs).toHaveBeenCalledTimes(3);
});

it("walks capped same-timestamp pages without replaying runtime on continuation", async () => {
  const at = "2026-11-10T12:00:00.1234567Z";
  const log = { id: "unused", source: "build", content: "Built", createdAt: at };
  vi.mocked(listDeploymentLogs).mockResolvedValueOnce(Array.from({ length: 1000 }, (_, i) =>
    ({ ...log, id: `log-${String(i).padStart(4, "0")}` })))
    .mockResolvedValueOnce([{ ...log, id: "log-1000" }]);
  const { result } = renderHook(() => useDeploymentDetail(ref));
  await waitFor(() => expect(result.current.snapshot?.logs).toHaveLength(1001));
  expect(listDeploymentLogs).toHaveBeenCalledTimes(2);
  expect(listDeploymentLogs).toHaveBeenLastCalledWith(ref, expect.any(AbortSignal), {
    since: at, afterId: "log-0999", runtimeSince: undefined,
  });
});

function fixtureLogs(prefix: string, from: number, through: number, runtime: boolean) {
  return Array.from({ length: through - from }, (_, index) => ({
    id: `${prefix}-${String(from + index).padStart(4, "0")}`,
    source: runtime ? "service:web" : "build",
    content: prefix,
    createdAt: "2026-11-10T12:00:00Z",
    runtime,
  }));
}

it("replaces a possibly gapped runtime tail when a poll hits the server cap", async () => {
  vi.useFakeTimers();
  const old = { ...fixtureLogs("old", 0, 1, true)[0], createdAt: "2026-11-10T12:00:01Z" };
  const build = fixtureLogs("build", 0, 1, false)[0];
  const fresh = fixtureLogs("fresh", 0, 2000, true);
  vi.mocked(listDeploymentLogs).mockResolvedValueOnce([build, old]).mockResolvedValueOnce(fresh);
  const { result } = renderHook(() => useDeploymentDetail(ref));
  await act(async () => {});
  expect(result.current.snapshot?.logs).toEqual([build, old]);

  await act(async () => { await vi.advanceTimersByTimeAsync(3000); });
  expect(result.current.snapshot?.logs).toEqual([build, ...fresh.slice(-500)]);

  await act(async () => { await vi.advanceTimersByTimeAsync(3000); });
  expect(listDeploymentLogs).toHaveBeenLastCalledWith(ref, expect.any(AbortSignal), {
    since: build.createdAt, runtimeSince: fresh[0].createdAt,
  });
});

it("keeps the newest 500 replayed runtime rows independently of deployment history and replaces them on drain", async () => {
  vi.useFakeTimers();
  const build = fixtureLogs("build", 0, 600, false);
  const runtime = fixtureLogs("runtime", 0, 600, true);
  const drain = fixtureLogs("terminal", 0, 500, true);
  const events = build.map((row) => ({ id: row.id, level: "info" as const, message: row.content, createdAt: row.createdAt }));
  vi.mocked(listDeploymentEvents).mockResolvedValueOnce(events);
  vi.mocked(listDeploymentLogs).mockResolvedValueOnce([...build, ...runtime.slice(0, 300)])
    .mockResolvedValueOnce(runtime.slice(250))
    .mockResolvedValueOnce([build[0], ...drain]);
  const { result } = renderHook(() => useDeploymentDetail(ref));
  await act(async () => {});

  await act(async () => { await vi.advanceTimersByTimeAsync(3000); });
  expect(result.current.snapshot?.logs).toEqual([...build, ...runtime.slice(-500)]);
  expect(result.current.snapshot?.events).toEqual(events);

  vi.mocked(getDeployment).mockResolvedValue({ ...deployment, status: "succeeded" });
  await act(async () => { await vi.advanceTimersByTimeAsync(3000); });
  expect(result.current.snapshot?.logs).toEqual([...build, ...drain]);
  expect(result.current.snapshot?.events).toEqual(events);
});

it("pauses while hidden and resumes without overlapping pending detail requests", async () => {
  vi.useFakeTimers();
  const visibility = vi.spyOn(document, "hidden", "get").mockReturnValue(true);
  const toggle = (hidden: boolean) => {
    visibility.mockReturnValue(hidden);
    document.dispatchEvent(new Event("visibilitychange"));
  };
  renderHook(() => useDeploymentDetail(ref));
  try {
    await act(async () => { await vi.advanceTimersByTimeAsync(9000); });
    expect(getDeployment).not.toHaveBeenCalled();
    let finish!: (value: DeploymentResponse) => void;
    vi.mocked(getDeployment).mockImplementationOnce(() => new Promise((resolve) => { finish = resolve; }));
    await act(async () => { toggle(false); });
    expect(getDeployment).toHaveBeenCalledTimes(1);
    const signal = vi.mocked(getDeployment).mock.calls[0][1]!;
    await act(async () => { toggle(true); toggle(false); await vi.advanceTimersByTimeAsync(9000); });
    expect(signal.aborted).toBe(true);
    expect(getDeployment).toHaveBeenCalledTimes(1);
    expect(listDeploymentLogs).not.toHaveBeenCalled();
    await act(async () => finish(deployment));
    expect(getDeployment).toHaveBeenCalledTimes(2);
    expect(listDeploymentLogs).toHaveBeenCalledTimes(1);
  } finally {
    visibility.mockRestore();
  }
});
