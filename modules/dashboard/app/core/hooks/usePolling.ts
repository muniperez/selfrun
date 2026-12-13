import { useCallback, useLayoutEffect, useRef } from "react";

type Reason = "initial" | "interval" | "visible" | "manual";
type Refresh = (options?: { afterCurrent?: boolean }) => Promise<void>;
type Options = {
  intervalMs: number | null;
  enabled?: boolean;
  immediate?: boolean;
  key?: string;
};

/**
 * Runs one visible-tab refresh at a time, waiting `intervalMs` after completion.
 * The first read is immediate unless `immediate: false`. Set `intervalMs: null`
 * to disable automatic ticks/resume without disabling initial or manual reads.
 * An interrupted read is retried on visibility even with no interval.
 * `enabled: false` disables all reads. Pass a `key` covering resource/filter
 * identity; callback changes alone do not restart the loop.
 *
 * Pass the signal to each request, check it before publishing results, and
 * await the entire batch. Hide, key changes and cleanup abort the signal.
 * Returning to a visible tab refreshes once, after any aborted work settles.
 * `refresh()` joins the current read; after a mutation use
 * `refresh({ afterCurrent: true })` to coalesce a fresh read behind it instead.
 * Callbacks handle their own errors; a rejected read does not stop polling.
 */
export function usePolling(
  read: (signal: AbortSignal, reason: Reason) => Promise<void>,
  { intervalMs, enabled = true, immediate = true, key }: Options,
): Refresh {
  const callback = useRef(read);
  const interval = useRef(intervalMs);
  const inFlight = useRef<Promise<void> | null>(null);
  const controls = useRef<{ refresh: Refresh; schedule: () => void } | null>(null);

  useLayoutEffect(() => { callback.current = read; }, [read]);
  useLayoutEffect(() => {
    interval.current = intervalMs;
    controls.current?.schedule();
  }, [intervalMs]);

  useLayoutEffect(() => {
    if (!enabled) return;
    let active = true;
    let hidden = document.hidden;
    let initialPending = immediate;
    let timer: ReturnType<typeof setTimeout>;
    let controller: AbortController | undefined;
    let runningReason: Reason | undefined;
    let interrupted: Reason | undefined;
    let queued: Promise<void> | undefined;

    function schedule() {
      clearTimeout(timer);
      if (active && !document.hidden && !controller && !queued && interval.current !== null) {
        timer = setTimeout(() => void run("interval"), interval.current);
      }
    }

    function run(reason: Reason, afterCurrent = false): Promise<void> {
      if (!active || document.hidden) return Promise.resolve();
      clearTimeout(timer);
      if (queued) return queued;
      if (inFlight.current) {
        if (controller && !controller.signal.aborted && !afterCurrent) return inFlight.current;
        queued = inFlight.current.then(() => {
          queued = undefined;
          return run(reason);
        });
        return queued;
      }

      const request = new AbortController();
      controller = request;
      runningReason = initialPending && reason !== "manual" ? "initial" : reason;
      const callbackReason = runningReason;
      interrupted = undefined;
      const work = Promise.resolve()
        .then(() => {
          if (!request.signal.aborted) return callback.current(request.signal, callbackReason);
        })
        .catch(() => undefined)
        .finally(() => {
          if (!request.signal.aborted) initialPending = false;
          controller = undefined;
          runningReason = undefined;
          inFlight.current = null;
          schedule();
        });
      inFlight.current = work;
      return work;
    }

    function visibilityChanged() {
      if (hidden === document.hidden) return;
      hidden = document.hidden;
      if (hidden) {
        clearTimeout(timer);
        if (controller) {
          interrupted = runningReason;
          controller.abort();
        }
      } else if (initialPending || interrupted || interval.current !== null) {
        void run(interrupted === "manual" ? "manual" : "visible");
      }
    }

    controls.current = { refresh: (options) => run("manual", options?.afterCurrent), schedule };
    document.addEventListener("visibilitychange", visibilityChanged);
    if (immediate) void run("initial");
    else schedule();
    return () => {
      active = false;
      controls.current = null;
      clearTimeout(timer);
      controller?.abort();
      document.removeEventListener("visibilitychange", visibilityChanged);
    };
  }, [enabled, immediate, key]);

  return useCallback((options) => controls.current?.refresh(options) ?? Promise.resolve(), []);
}

/** Retain the single-flight slot until every request settles, even if one fails early. */
export function waitForPollingBatch<T extends readonly unknown[]>(requests: T) {
  return Promise.all(requests).finally(() => Promise.allSettled(requests));
}
