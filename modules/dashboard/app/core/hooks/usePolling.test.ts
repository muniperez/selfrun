import { act, cleanup, renderHook } from "@testing-library/react";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { usePolling, waitForPollingBatch } from "./usePolling";

let hidden: boolean;
beforeEach(() => {
  vi.useFakeTimers();
  hidden = false;
  vi.spyOn(document, "hidden", "get").mockImplementation(() => hidden);
});
afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  vi.useRealTimers();
});

function changeVisibility(next: boolean) {
  return act(async () => {
    hidden = next;
    document.dispatchEvent(new Event("visibilitychange"));
  });
}

it("does not start while hidden, then refreshes once on visibility and keeps the interval", async () => {
  hidden = true;
  const read = vi.fn(async () => {});
  const { result } = renderHook(() => usePolling(read, { intervalMs: 3000 }));
  await act(() => vi.advanceTimersByTimeAsync(30_000));
  await result.current();
  expect(read).not.toHaveBeenCalled();

  await changeVisibility(false);
  await changeVisibility(false);
  expect(read).toHaveBeenCalledTimes(1);
  await act(() => vi.advanceTimersByTimeAsync(2999));
  expect(read).toHaveBeenCalledTimes(1);
  await act(() => vi.advanceTimersByTimeAsync(1));
  expect(read).toHaveBeenCalledTimes(2);
  await changeVisibility(true);
  await act(() => vi.advanceTimersByTimeAsync(30_000));
  expect(read).toHaveBeenCalledTimes(2);
});

it("aborts on hide and waits for the old request before reading once on resume", async () => {
  let resolve!: () => void;
  const read = vi.fn(async (_: AbortSignal) => {})
    .mockImplementationOnce(() => new Promise<void>((done) => { resolve = done; }));
  renderHook(() => usePolling(read, { intervalMs: 3000 }));
  await act(async () => {});
  const signal = read.mock.calls[0][0];
  await changeVisibility(true);
  expect(signal.aborted).toBe(true);
  await changeVisibility(false);
  await act(() => vi.advanceTimersByTimeAsync(30_000));
  expect(read).toHaveBeenCalledTimes(1);
  await act(async () => resolve());
  expect(read).toHaveBeenCalledTimes(2);
});

it("coalesces manual requests and runs one post-mutation refresh after the current read", async () => {
  let resolve!: () => void;
  const read = vi.fn(async () => {})
    .mockImplementationOnce(() => new Promise<void>((done) => { resolve = done; }));
  const { result } = renderHook(() => usePolling(read, { intervalMs: 3000 }));
  await act(async () => {});
  expect(result.current()).toBe(result.current());
  const fresh = result.current({ afterCurrent: true });
  expect(result.current({ afterCurrent: true })).toBe(fresh);
  await act(() => vi.advanceTimersByTimeAsync(30_000));
  expect(read).toHaveBeenCalledTimes(1);
  await act(async () => { resolve(); await fresh; });
  expect(read).toHaveBeenCalledTimes(2);
  await act(() => vi.advanceTimersByTimeAsync(3000));
  expect(read).toHaveBeenCalledTimes(3);
});

it("aborts on key change and unmount, without starting queued stale work", async () => {
  const pending: (() => void)[] = [];
  const read = vi.fn((_key: string, _signal: AbortSignal) => new Promise<void>((resolve) => pending.push(resolve)));
  const { rerender, unmount } = renderHook(({ key }) => usePolling((signal) => read(key, signal), { intervalMs: 3000, key }),
    { initialProps: { key: "old" } });
  await act(async () => {});
  rerender({ key: "discard" });
  rerender({ key: "new" });
  expect(read.mock.calls[0][1].aborted).toBe(true);
  expect(read).toHaveBeenCalledTimes(1);
  await act(async () => pending[0]());
  expect(read.mock.calls.map(([key]) => key)).toEqual(["old", "new"]);
  unmount();
  expect(read.mock.calls[1][1].aborted).toBe(true);
  await act(async () => pending[1]());
  await changeVisibility(true);
  await changeVisibility(false);
  await act(() => vi.advanceTimersByTimeAsync(30_000));
  expect(read).toHaveBeenCalledTimes(2);
  expect(vi.getTimerCount()).toBe(0);
});

it("waits for the rest of a batch after one request fails", async () => {
  let resolve!: () => void;
  const read = vi.fn(async () => {}).mockImplementationOnce(async () => {
    await waitForPollingBatch([
      Promise.reject(new Error("offline")),
      new Promise<void>((done) => { resolve = done; }),
    ]);
  });
  renderHook(() => usePolling(read, { intervalMs: 3000 }));
  await act(() => vi.advanceTimersByTimeAsync(30_000));
  expect(read).toHaveBeenCalledTimes(1);
  await act(async () => resolve());
  await act(() => vi.advanceTimersByTimeAsync(3000));
  expect(read).toHaveBeenCalledTimes(2);
});

it("retries an interrupted manual refresh on visibility even with automatic polling off", async () => {
  let resolve!: () => void;
  const read = vi.fn(async (_: AbortSignal, _reason: string) => {})
    .mockImplementationOnce(() => new Promise<void>((done) => { resolve = done; }));
  const { result } = renderHook(() => usePolling(read, { intervalMs: null, immediate: false }));
  const manual = result.current();
  await act(async () => {});
  await changeVisibility(true);
  await act(async () => { resolve(); await manual; });
  await changeVisibility(false);
  expect(read.mock.calls.map(([, reason]) => reason)).toEqual(["manual", "manual"]);
  await act(() => vi.advanceTimersByTimeAsync(30_000));
  expect(read).toHaveBeenCalledTimes(2);
});
