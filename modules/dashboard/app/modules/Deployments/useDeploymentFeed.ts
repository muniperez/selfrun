import { useCallback, useLayoutEffect, useRef, useState } from "react";
import { listDeployments } from "@/api/deploymentsApi";
import { usePolling } from "@/core/hooks/usePolling";
import type { DeploymentResponse } from "@/models/controlPlane";

type Feed = {
  scope: string;
  deployments: DeploymentResponse[];
  nextCursor: string | null;
  error: string | null;
  pageError: string | null;
  loading: boolean;
  loadingMore: boolean;
  observed: boolean;
};

function initialFeed(scope: string, loading: boolean): Feed {
  return {
    scope, deployments: [], nextCursor: null,
    error: null, pageError: null, loading, loadingMore: false, observed: false,
  };
}

function mergeDeployments(first: DeploymentResponse[], second: DeploymentResponse[]) {
  const ids = new Set(first.map((deployment) => deployment.id));
  return [...first, ...second.filter((deployment) => !ids.has(deployment.id))];
}

export function useDeploymentFeed(organizationId?: string, appId?: string) {
  const scope = JSON.stringify([organizationId, appId]);
  const [feed, setFeed] = useState(() => initialFeed(scope, !!organizationId));
  const pageRequest = useRef<{ before: string; controller: AbortController } | null>(null);
  const activeScope = useRef<string | null>(scope);
  useLayoutEffect(() => {
    activeScope.current = scope;
    setFeed((previous) => previous.scope === scope ? previous : initialFeed(scope, !!organizationId));
    return () => {
      activeScope.current = null;
      pageRequest.current?.controller.abort();
      pageRequest.current = null;
    };
  }, [scope, organizationId]);

  const readHead = usePolling(async (signal) => {
    if (!organizationId) return;
    try {
      const { deployments, nextCursor } = await listDeployments({ organizationId, appId }, signal);
      if (signal.aborted) return;
      const headIds = new Set(deployments.map(({ id }) => id));
      setFeed((current) => {
        const older = current.deployments.filter(({ id }) => !headIds.has(id));
        if (!current.observed || (nextCursor !== null && older.length === current.deployments.length)) {
          // A disjoint full head would leave an unreachable gap if merged.
          return { ...initialFeed(scope, false), deployments, nextCursor, observed: true };
        }
        return { ...current, deployments: [...deployments, ...older], error: null };
      });
    } catch (error) {
      if (signal.aborted) return;
      setFeed((current) => ({
        ...current,
        loading: false,
        error: error instanceof Error ? error.message : "Unable to load deployments.",
      }));
    }
  }, { intervalMs: 5000, enabled: !!organizationId, key: scope });

  const refresh = useCallback((options?: { afterCurrent?: boolean }) =>
    activeScope.current === scope ? readHead(options) : Promise.resolve(), [scope, readHead]);
  const replaceDeployment = useCallback((deployment: DeploymentResponse) => {
    setFeed((current) => current.scope === scope ? {
      ...current,
      deployments: current.deployments.map((row) => row.id === deployment.id ? deployment : row),
    } : current);
  }, [scope]);

  const current = feed.scope === scope ? feed : initialFeed(scope, !!organizationId);
  const before = current.nextCursor;
  useLayoutEffect(() => {
    const request = pageRequest.current;
    if (request && request.before !== before) {
      request.controller.abort();
      pageRequest.current = null;
    }
  }, [before]);

  async function loadMore() {
    if (!organizationId || !before || pageRequest.current || activeScope.current !== scope) return;
    const request = { before, controller: new AbortController() };
    const { signal } = request.controller;
    pageRequest.current = request;
    setFeed((previous) => ({ ...previous, loadingMore: true, pageError: null }));
    try {
      const { deployments, nextCursor } = await listDeployments({ organizationId, appId, before }, signal);
      if (signal.aborted) return;
      setFeed((previous) => previous.nextCursor === before && previous.scope === scope ? {
        ...previous,
        deployments: mergeDeployments(previous.deployments, deployments),
        nextCursor,
        loadingMore: false,
      } : previous);
    } catch (error) {
      if (signal.aborted) return;
      setFeed((previous) => previous.nextCursor === before && previous.scope === scope ? {
        ...previous,
        loadingMore: false,
        pageError: error instanceof Error ? error.message : "Unable to load more deployments.",
      } : previous);
    } finally {
      if (pageRequest.current === request) pageRequest.current = null;
    }
  }

  return { ...current, hasMore: before !== null, loadMore, refresh, replaceDeployment };
}
