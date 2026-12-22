import { useEffect, useState } from "react";
import { getReleaseTargets, type DeploymentRef } from "@/api/deploymentsApi";
import type { ReleaseTarget } from "@/api/regionalPlacementsApi";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from "@/components/ui/table";
import { ApiError } from "@/models/controlPlane";

export function DeploymentTargetsPanel({ organizationId, number, observedAt }: DeploymentRef & { observedAt: number }) {
  const [targets, setTargets] = useState<ReleaseTarget[]>([]);
  const [unavailable, setUnavailable] = useState(false);
  useEffect(() => {
    const controller = new AbortController();
    void getReleaseTargets({ organizationId, number }, controller.signal).then(rows => {
      if (controller.signal.aborted) return;
      setTargets(rows);
      setUnavailable(false);
    }).catch(error => {
      if (controller.signal.aborted) return;
      if (!(error instanceof ApiError && error.status === 404)) setUnavailable(true);
      else {
        setTargets([]);
        setUnavailable(false);
      }
    });
    return () => controller.abort();
  }, [organizationId, number, observedAt]);

  if (!targets.length && !unavailable) return null;
  const groups = new Map<string, ReleaseTarget[]>();
  for (const target of targets) {
    const group = groups.get(target.placementId);
    if (group) group.push(target);
    else groups.set(target.placementId, [target]);
  }
  const mixed = new Set(targets.map(target => target.servingDeploymentId).filter(Boolean)).size > 1;
  return (
    <Card>
      <CardHeader>
        <CardTitle>Regional targets</CardTitle>
        <p className="text-sm text-muted-foreground">Targets in this release, not current environment capacity. Serving deployment IDs are the latest reported per target, not per service.</p>
      </CardHeader>
      <CardContent className="space-y-4">
        {unavailable ? <p role="alert" className="text-sm text-destructive">Regional target status couldn’t be refreshed.{targets.length ? " Showing last reported data." : ""}</p> : null}
        {mixed ? <p role="status" className="text-sm font-medium">Partial rollout: targets are serving different deployments.</p> : null}
        {[...groups].map(([id, rows]) => (
          <section key={id} aria-label={rows[0].placementName}>
            <h3 className="text-sm font-medium">{rows[0].placementName} · {rows[0].providerType} · {rows[0].region}</h3>
            <p className="text-sm text-muted-foreground">{rows.filter(row => row.health === "healthy" && row.servingDeploymentId).length}/{rows.length} healthy serving (release targets)</p>
            <Table>
              <TableHeader><TableRow>
                <TableHead>Target / VPS</TableHead><TableHead>Rollout status</TableHead><TableHead>Health</TableHead><TableHead>Serving deployment</TableHead><TableHead>Failure</TableHead>
              </TableRow></TableHeader>
              <TableBody>
                {rows.map(row => (
                  <TableRow key={row.targetId}>
                    <TableCell>#{row.ordinal} · {row.targetId}<br />VPS: {row.serverInstanceId ?? "Not assigned"}</TableCell>
                    <TableCell>{row.status}</TableCell>
                    <TableCell>{row.health === "healthy" ? "Healthy" : row.health === "unhealthy" ? "Unhealthy" : "Unknown"}</TableCell>
                    <TableCell>{row.servingDeploymentId ?? "Not reported"}</TableCell>
                    <TableCell>{row.failureCode || "—"}</TableCell>
                  </TableRow>
                ))}
              </TableBody>
            </Table>
          </section>
        ))}
      </CardContent>
    </Card>
  );
}
