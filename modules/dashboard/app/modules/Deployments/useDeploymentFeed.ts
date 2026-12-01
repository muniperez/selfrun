import { useCallback, useLayoutEffect, useRef, useState } from "react";
import { listDeployments } from "@/api/deploymentsApi";
import { usePolling } from "@/core/hooks/usePolling";
import type { DeploymentResponse } from "@/models/controlPlane";

type Feed = {
  scope: string;
  deployments: DeploymentResponse[];
  nextCursor: string | null;
  paged: boolean;
  error: string | null;
  pageError: string | null;
  loading: boolean;
  loadingMore: boolean;
  observed: boolean;
};

function initialFeed(scope: string, loading: boolean): Feed {
  return {
    scope, deployments: [], nextCursor: null, paged: false,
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
  const pageRequest = useRef<AbortController | null>(null);
  const activeScope = useRef<string | null>(scope);
  useLayoutEffect(() => {
    activeScope.current = scope;
    setFeed((previous) => previous.scope === scope ? previous : initialFeed(scope, !!organizationId));
    return () => {
      activeScope.current = null;
      pageRequest.current?.abort();
      pageRequest.current = null;
    };
  }, [scope, organizationId]);

  const readHead = usePolling(async (signal) => {
    if (!organizationId) return;
    try {
      const { deployments, nextCursor } = await listDeployments({ organizationId, appId }, signal);
      if (signal.aborted) return;
      setFeed((current) => ({
        ...current,
        deployments: mergeDeployments(deployments, current.deployments),
        // The continuation belongs to the oldest loaded page, not the refreshed head.
        nextCursor: current.paged ? current.nextCursor : current.nextCursor ?? nextCursor,
        error: null,
        loading: false,
        observed: true,
      }));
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
  async function loadMore() {
    if (!organizationId || !before || pageRequest.current || activeScope.current !== scope) return;
    const request = new AbortController();
    pageRequest.current = request;
    setFeed((previous) => ({ ...previous, loadingMore: true, pageError: null }));
    try {
      const { deployments, nextCursor } = await listDeployments({ organizationId, appId, before }, request.signal);
      if (request.signal.aborted) return;
      setFeed((previous) => ({
        ...previous,
        deployments: mergeDeployments(previous.deployments, deployments),
        nextCursor,
        paged: true,
        loadingMore: false,
      }));
    } catch (error) {
      if (request.signal.aborted) return;
      setFeed((previous) => ({
        ...previous,
        loadingMore: false,
        pageError: error instanceof Error ? error.message : "Unable to load more deployments.",
      }));
    } finally {
      if (pageRequest.current === request) pageRequest.current = null;
    }
  }

  return { ...current, hasMore: before !== null, loadMore, refresh, replaceDeployment };
}
