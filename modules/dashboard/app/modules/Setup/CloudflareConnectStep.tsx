import { Link } from "react-router-dom";
import { dashboardRoutes } from "@/core/routing/dashboardRoutes";
import { Button } from "@/components/ui/button";
import { CloudflareConnection } from "../Settings/CloudflareConnection";

/**
 * Optional onboarding step after first-operator setup. It reuses the Settings → Cloudflare connection: one token,
 * then switches for the image upload relay and managed DNS. Skipping leaves both features off.
 */
export function CloudflareConnectStep({ organizationId, onDone }: { organizationId: string; onDone: () => void }) {
  return (
    <CloudflareConnection
      organizationId={organizationId}
      canManage
      header={<div>
        <h2 className="text-lg font-semibold">Connect Cloudflare (optional)</h2>
        <p className="text-sm text-muted-foreground">
          One Cloudflare API token can upload large images through R2 and manage DNS for app domains.
          You can skip this and connect later in{" "}
          <Link className="underline" to={dashboardRoutes.cloudflareSettings.path}>Settings → Cloudflare</Link>.
        </p>
      </div>}
      footer={status => (
        <div className="flex flex-wrap gap-2">
          {status.token.stored
            ? <Button type="button" onClick={onDone}>Continue</Button>
            : <Button type="button" variant="outline" onClick={onDone}>Skip</Button>}
        </div>
      )}
    />
  );
}
