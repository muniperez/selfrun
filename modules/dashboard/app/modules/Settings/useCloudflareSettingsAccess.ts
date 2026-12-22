import { useEffect, useState } from "react";
import { getCloudflare } from "@/api/cloudflareApi";

/**
 * Cloudflare settings are instance-wide; only the workspace that owns the instance can read them.
 * Returns null while checking, then whether the selected workspace owns the instance.
 */
export function useCloudflareSettingsAccess(organizationId: string | undefined) {
  const [result, setResult] = useState<{ organizationId: string; allowed: boolean } | null>(null);
  useEffect(() => {
    if (!organizationId) return;
    const controller = new AbortController();
    const done = (allowed: boolean) => { if (!controller.signal.aborted) setResult({ organizationId, allowed }); };
    void getCloudflare(controller.signal)
      .then(status => done(status.ownerOrganizationId === organizationId))
      .catch(() => done(false));
    return () => controller.abort();
  }, [organizationId]);
  if (!organizationId) return false;
  return result?.organizationId === organizationId ? result.allowed : null;
}
