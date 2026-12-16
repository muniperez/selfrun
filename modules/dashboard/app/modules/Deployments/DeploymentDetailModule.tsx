import { getEnvironmentDetail } from "@/api/environmentsApi";
import { CollectionToolbar } from "@/core/components/CollectionToolbar";
import { CopyButton } from "@/core/components/CopyButton";
import { RecordToolbar } from "@/core/components/RecordToolbar";
import { useRecordCollection } from "@/core/components/useRecordCollection";
import { options } from "@/core/components/collectionQuery";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { Tabs, TabsContent, TabsList, TabsTrigger } from "@/components/ui/tabs";
import { RotateCw } from "lucide-react";
import { useEffect, useMemo, useState } from "react";
import { PageScaffold } from "../../core/components/PageScaffold";
import {
  dashboardRoutes,
} from "../../core/routing/dashboardRoutes";
import { StatusBadge } from "../../core/components/StatusBadge";
import { isActiveDeployment } from "./deploymentDetailPresentation";
import { deploymentAttemptTiming } from "./deploymentProgressPresentation";
import type {
  DeploymentEventResponse,
  DeploymentResponse,
} from "@/models/controlPlane";
import { useDeploymentDetail } from "./useDeploymentDetail";
import { useDeploymentScope } from "./useDeploymentScope";
import { deploymentKey } from "./deploymentRoutes";
import { DeploymentProgressPanel } from "./components/DeploymentProgressPanel";
import { DeploymentServicesTable } from "./components/DeploymentServicesTable";
import { DeploymentTargetsPanel } from "./components/DeploymentTargetsPanel";

export function DeploymentDetailModule() {
  const scope = useDeploymentScope();
  const scopeKey = scope.ref ? deploymentKey(scope.ref) : "";
  const [appName, setAppName] = useState<string | null>(null);
  const {
    snapshot,
    error,
    refreshing: isRefreshing,
    dispatching: isDispatching,
    canceling: isCanceling,
    cancel: handleCancel,
    refresh: handleRefresh,
    dispatch: handleManualDispatch,
  } = useDeploymentDetail(scope.ref);
  const deployment = snapshot?.deployment;
  const events = snapshot?.events ?? [];
  const logs = snapshot?.logs ?? [];
  useEffect(() => {
    setAppName(null);
    if (!deployment?.appId) return;
    let canceled = false;
    void getEnvironmentDetail(deployment.appId)
      .then((app) => {
        if (!canceled) setAppName(app.name);
      })
      .catch(() => {
        if (!canceled) setAppName("App unavailable");
      });
    return () => {
      canceled = true;
    };
  }, [scopeKey, deployment?.appId]);

  const sources = useMemo(
    () => ["all", ...Array.from(new Set(logs.map((log) => log.source)))],
    [logs],
  );
  const logCollection = useRecordCollection(
    `${scopeKey}:logs`,
    logs,
    {
      createdAt: (item) => item.createdAt,
      source: (item) => item.source,
      content: (item) => item.content,
    },
    (item) => item.id,
  );
  const filteredLogs = logCollection.records;
  const activeDeployment = isActiveDeployment(deployment?.status);

  if (scope.status === "not_found" || !deployment) {
    const title = scope.number ? `Deployment ${scope.number}` : "Deployment";
    return (
      <PageScaffold title={title} breadcrumbs={[
        { label: "Deployments", to: dashboardRoutes.deployments.path },
        { label: title },
      ]}>
        {scope.status === "not_found" ? (
          <p role="alert" className="text-sm text-destructive">Deployment not found.</p>
        ) : error ? (
          <p role="alert" className="text-sm text-destructive">{error}</p>
        ) : (
          <p role="status" className="text-sm text-muted-foreground">Loading deployment...</p>
        )}
      </PageScaffold>
    );
  }

  return (
    <PageScaffold
      breadcrumbs={[
        { label: "Deployments", to: dashboardRoutes.deployments.path },
        { label: `Deployment ${deployment.number}` },
      ]}
      header={
        <RecordToolbar
          title={`Deployment ${deployment.number}`}
          status={<StatusBadge status={activeDeployment && deployment.cancellationRequestedAt ? "canceling" : deployment.status} />}
          metadata={
            <>
              <span>{appName ?? "Loading app..."}</span>
              <span className="inline-flex items-center gap-1">
                <span className="font-mono">{deployment.number}</span>
                <CopyButton value={deployment.number} label="Copy number" ariaLabel={`Copy deployment number ${deployment.number}`} />
              </span>
              <span>{formatTiming(deployment, events)}</span>
            </>
          }
          refreshLabel={`Refresh deployment ${deployment.number}`}
          onRefresh={handleRefresh}
          loading={isRefreshing}
          secondary={activeDeployment ? {
            id: "cancel",
            label: isCanceling || deployment.cancellationRequestedAt ? "Canceling..." : "Cancel deployment",
            disabled: isCanceling || Boolean(deployment.cancellationRequestedAt),
            onClick: () => void handleCancel(),
          } : undefined}
          primary={{
            id: "redeploy",
            label: isDispatching ? "Dispatching..." : "Redeploy",
            icon: <RotateCw className="h-4 w-4" />,
            disabled: isDispatching || activeDeployment || deployment.services.length === 0,
            loading: isDispatching,
            onClick: () => void handleManualDispatch(),
          }}
        />
      }
      title={`Deployment ${deployment.number}`}
    >
      {activeDeployment && deployment.cancellationRequestedAt ? (
        <p role="status" className="text-sm text-muted-foreground">Cancellation requested. Waiting for execution to stop. Changes already applied are not restored.</p>
      ) : null}
      {error ? (
        <p role="alert" className="text-destructive">
          {error}
        </p>
      ) : null}
      <Tabs defaultValue="progress">
        <TabsList className="h-auto max-w-full justify-start overflow-x-auto">
          <TabsTrigger value="progress">Progress</TabsTrigger>
          <TabsTrigger value="services">Services</TabsTrigger>
          <TabsTrigger value="logs">Logs</TabsTrigger>
        </TabsList>
        <TabsContent value="progress" className="space-y-4">
          <DeploymentProgressPanel
            deployment={deployment}
            events={events}
            logs={logs}
            observedAt={snapshot!.observedAt}
          />
          {scope.ref ? <DeploymentTargetsPanel key={scopeKey} {...scope.ref} observedAt={snapshot!.observedAt} /> : null}
        </TabsContent>
        <TabsContent value="services">
          <DeploymentServicesTable services={deployment.services} />
        </TabsContent>
        <TabsContent value="logs">
          <Card>
            <CardHeader>
              <div className="flex flex-wrap items-center justify-between gap-3">
                <CardTitle>Logs</CardTitle>
                <CollectionToolbar
                  label="logs"
                  {...logCollection.toolbar}
                  onRefresh={() => handleRefresh()}
                  loading={isRefreshing}
                  filters={[
                    {
                      id: "source",
                      label: "Source",
                      options: options(
                        sources.filter((value) => value !== "all"),
                      ),
                    },
                  ]}
                />
              </div>
            </CardHeader>
            <CardContent>
              <pre className="max-h-[460px] overflow-auto rounded-md bg-muted p-4 text-xs text-muted-foreground">
                {filteredLogs.length > 0
                  ? filteredLogs
                      .map((log) => `[${log.source}] ${log.content}`)
                      .join("\n")
                  : "No logs recorded yet."}
              </pre>
            </CardContent>
          </Card>
        </TabsContent>
      </Tabs>
    </PageScaffold>
  );
}

function formatDate(value: string) {
  return new Intl.DateTimeFormat(undefined, {
    dateStyle: "medium",
    timeStyle: "short",
  }).format(new Date(value));
}

function formatTiming(
  deployment: DeploymentResponse,
  events: DeploymentEventResponse[],
) {
  if (deployment.completedAt)
    return `Completed ${formatDate(deployment.completedAt)}`;
  return `Started ${formatDate(deploymentAttemptTiming(deployment, events).totalStartedAt)}`;
}
