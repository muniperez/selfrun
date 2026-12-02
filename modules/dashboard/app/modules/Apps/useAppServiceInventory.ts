import { useLayoutEffect, useState } from "react";
import { listAppServices } from "@/api/environmentsApi";
import { usePolling } from "@/core/hooks/usePolling";
import type { AppServiceInventoryResponse } from "@/models/controlPlane";

export function useAppServiceInventory(
  appId?: string,
  organizationId?: string,
) {
  const [services, setServices] = useState<AppServiceInventoryResponse[]>([]);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(false);
  const [now, setNow] = useState(Date.now());
  useLayoutEffect(() => {
    setServices([]);
    setError(null);
    setLoading(false);
  }, [appId, organizationId]);

  const refresh = usePolling(async (signal) => {
    if (!appId || !organizationId) return;
    setLoading(true);
    try {
      const next = await listAppServices(appId, signal);
      if (!signal.aborted) {
        setServices(next);
        setError(null);
      }
    } catch (error) {
      if (!signal.aborted)
        setError(error instanceof Error ? error.message : "Service status could not be refreshed.");
    } finally {
      if (!signal.aborted) {
        setLoading(false);
        setNow(Date.now());
      }
    }
  }, { intervalMs: 15_000, enabled: Boolean(appId && organizationId), key: JSON.stringify([organizationId, appId]) });
  return { services, error, loading, now, refresh };
}
