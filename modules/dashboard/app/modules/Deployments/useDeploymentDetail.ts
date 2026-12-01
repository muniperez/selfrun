import { useCallback, useLayoutEffect, useRef, useState } from "react";
import {
  dispatchDeployment,
  cancelDeployment,
  getDeployment,
  listDeploymentEvents,
  listDeploymentLogs,
  refreshDeployment,
  type DeploymentLogRow,
  type DeploymentRef,
} from "@/api/deploymentsApi";
import { usePolling, waitForPollingBatch } from "@/core/hooks/usePolling";
import type { DeploymentEventResponse, DeploymentResponse } from "@/models/controlPlane";
import { isActiveDeployment } from "./deploymentDetailPresentation";
import { deploymentKey } from "./deploymentRoutes";

type Row = { id: string; createdAt: string };
type Cursor = { since: string; afterId?: string };
type Positions = { events?: string; logs?: string; runtime?: string };
type Snapshot = {
  deployment: DeploymentResponse;
  events: DeploymentEventResponse[];
  logs: DeploymentLogRow[];
  observedAt: number;
  positions: Positions;
};

const start = "0001-01-01T00:00:00Z";
const pageSize = 1000;
const runtimeReadLimit = 2000;
const runtimeTailSize = 500;

function compareTime(a: string, b: string) {
  if (a === b) return 0;
  // Use UTC instants, preserving the sub-millisecond digits discarded by Date.parse.
  const fraction = (value: string) => Number((value.match(/\.(\d+)/)?.[1] ?? "").padEnd(7, "0"));
  return Date.parse(a) - Date.parse(b) || fraction(a) - fraction(b);
}

function latest<T extends Row>(rows: T[], previous?: string) {
  return rows.reduce<string | undefined>((cursor, row) =>
    !cursor || compareTime(row.createdAt, cursor) > 0 ? row.createdAt : cursor, previous);
}

function merge<T extends Row>(previous: T[], incoming: T[]) {
  const byId = new Map(previous.map((row) => [row.id, row]));
  for (const row of incoming) if (!byId.has(row.id)) byId.set(row.id, row);
  if (byId.size === previous.length) return previous;
  return [...byId.values()].sort((a, b) => compareTime(a.createdAt, b.createdAt) || (a.id < b.id ? -1 : a.id > b.id ? 1 : 0));
}

async function readPages<T extends Row>(
  read: (cursor: Cursor) => Promise<T[]>,
  cursor: Cursor,
  signal: AbortSignal,
  pagedRow: (row: T) => boolean = () => true,
) {
  const rows: T[] = [];
  for (;;) {
    signal.throwIfAborted();
    const page = await read(cursor);
    rows.push(...page);
    const paged = page.filter(pagedRow);
    if (paged.length < pageSize) return rows;
    const last = paged[paged.length - 1];
    cursor = { since: last.createdAt, afterId: last.id };
  }
}

async function readDetail(ref: DeploymentRef, signal: AbortSignal, previous?: Snapshot): Promise<Snapshot> {
  const deployment = await getDeployment(ref, signal);
  signal.throwIfAborted();
  const positions = previous?.positions ?? {};
  const active = isActiveDeployment(deployment.status);
  // Observe terminal status before requesting the full drain, so it cannot race the terminal write.
  const [events, logs] = await waitForPollingBatch(active
    ? [
      readPages((cursor) => listDeploymentEvents(ref, signal, cursor), {
        since: positions.events ? new Date(Date.parse(positions.events) - 30_000).toISOString() : start,
      }, signal),
      readPages((cursor) => listDeploymentLogs(ref, signal, {
        ...cursor,
        runtimeSince: cursor.afterId ? undefined : positions.runtime ?? start,
      }), { since: positions.logs ?? start }, signal, (log) => !log.runtime),
    ] as const
    : [listDeploymentEvents(ref, signal), listDeploymentLogs(ref, signal, { includeRuntimeFlag: true })] as const);

  const deploymentRows = logs.filter((log) => !log.runtime);
  const runtimeRows = logs.filter((log) => log.runtime);
  const held = previous?.logs ?? [];
  // A full slice may have skipped rows. Like the terminal read, it replaces the previous runtime tail.
  const replaysTail = active && runtimeRows.length < runtimeReadLimit;
  const runtimeTail = merge(replaysTail ? held.filter((log) => log.runtime) : [], runtimeRows).slice(-runtimeTailSize);

  return {
    deployment,
    events: merge(previous?.events ?? [], events),
    logs: merge(merge(held.filter((log) => !log.runtime), deploymentRows), runtimeTail),
    observedAt: Date.now(),
    positions: active ? {
      events: latest(events, positions.events),
      logs: latest(deploymentRows, positions.logs),
      runtime: latest(runtimeTail, replaysTail ? positions.runtime : undefined),
    } : { ...positions, runtime: latest(runtimeTail) },
  };
}

type Action = "read" | "refresh" | "dispatch" | "cancel";
type Session = {
  key: string;
  controller: AbortController;
  pending: Promise<Snapshot | undefined> | null;
  snapshot?: Snapshot;
};
type Scoped<T> = { key: string; value: T };

// Every request, pending action and observation is owned by one organization+number scope.
export function useDeploymentDetail(ref?: DeploymentRef) {
  const organizationId = ref?.organizationId;
  const number = ref?.number;
  const key = organizationId && number ? deploymentKey({ organizationId, number }) : null;
  const [snapshot, setSnapshot] = useState<Scoped<Snapshot> | null>(null);
  const [error, setError] = useState<Scoped<string> | null>(null);
  const [action, setAction] = useState<Scoped<Action> | null>(null);
  const session = useRef<Session | null>(null);

  const run = useCallback(
    async (nextAction: Action, readSignal?: AbortSignal): Promise<Snapshot | undefined> => {
      const owner = session.current;
      if (!key || !organizationId || !number || !owner || owner.key !== key) return;
      const signal = readSignal ?? owner.controller.signal;
      if (signal.aborted) return;
      if (owner.pending) {
        if (nextAction === "read") return owner.pending;
        await owner.pending;
        if (signal.aborted) return;
        return run(nextAction);
      }
      const target = { organizationId, number };
      setAction({ key, value: nextAction });
      const request = (async () => {
        try {
          if (nextAction === "cancel") await cancelDeployment(target);
          if (nextAction === "dispatch") await dispatchDeployment(target);
          if (nextAction === "refresh") await refreshDeployment(target);
          if (signal.aborted) return;
          const next = await readDetail(target, signal, owner.snapshot);
          if (!signal.aborted) {
            owner.snapshot = next;
            setSnapshot({ key, value: next });
            setError(null);
            return next;
          }
        } catch (failure) {
          if (!signal.aborted)
            setError({
              key,
              value: failure instanceof Error ? failure.message : "Unable to load deployment.",
            });
        } finally {
          owner.pending = null;
          if (!owner.controller.signal.aborted) setAction(null);
        }
      })();
      owner.pending = request;
      return request;
    },
    [key, organizationId, number],
  );

  useLayoutEffect(() => {
    if (!key) return;
    const owner: Session = { key, controller: new AbortController(), pending: null };
    session.current = owner;
    setSnapshot(null);
    setError(null);
    setAction(null);
    return () => {
      owner.controller.abort();
      if (session.current === owner) session.current = null;
    };
  }, [key]);

  const current = snapshot?.key === key ? snapshot.value : null;
  const currentAction = action?.key === key ? action.value : null;
  usePolling(async (signal) => { await run("read", signal); }, {
    key: key ?? undefined,
    enabled: key !== null,
    intervalMs: !current || isActiveDeployment(current.deployment.status) ? 3000 : null,
  });

  const refresh = useCallback(() => run("refresh"), [run]);
  const cancel = useCallback(() => run("cancel"), [run]);
  const dispatch = useCallback(() => run("dispatch"), [run]);
  return {
    snapshot: current,
    error: error?.key === key ? error.value : null,
    refreshing: currentAction !== null,
    dispatching: currentAction === "dispatch",
    canceling: currentAction === "cancel",
    cancel,
    refresh,
    dispatch,
  };
}
