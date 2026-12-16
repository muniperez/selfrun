import { apiRequest } from "./apiClient";
import type { ReleaseTarget } from "./regionalPlacementsApi";
import type {
  DeploymentCancellationResponse,
  DeploymentEventResponse,
  DeploymentLogResponse,
  DeploymentResponse,
} from "../models/controlPlane";

// Customer deployment routes resolve only by organization and deployment number.
export type DeploymentRef = { organizationId: string; number: string };

function deploymentPath(ref: DeploymentRef, suffix = "") {
  const search = new URLSearchParams({ organizationId: ref.organizationId });
  return `/api/deployments/${encodeURIComponent(ref.number)}${suffix}?${search.toString()}`;
}

export type DeploymentPage = { deployments: DeploymentResponse[]; nextCursor: string | null };

export function listDeployments(params: { organizationId: string; appId?: string; before?: string }, signal?: AbortSignal) {
  const search = new URLSearchParams({ organizationId: params.organizationId });
  if (params.appId) {
    search.set("appId", params.appId);
  }
  if (params.before) {
    search.set("before", params.before);
  }

  return apiRequest<DeploymentPage>(`/api/deployments/page?${search.toString()}`, { signal });
}

export function getDeployment(ref: DeploymentRef, signal?: AbortSignal) {
  return apiRequest<DeploymentResponse>(deploymentPath(ref), { signal });
}

export function getReleaseTargets(ref: DeploymentRef, signal?: AbortSignal) {
  return apiRequest<ReleaseTarget[]>(deploymentPath(ref, "/targets"), { signal });
}

export function dispatchDeployment(ref: DeploymentRef) {
  return apiRequest<DeploymentResponse>(deploymentPath(ref, "/dispatch"), { method: "POST" });
}

export function cancelDeployment(ref: DeploymentRef) {
  return apiRequest<DeploymentCancellationResponse>(deploymentPath(ref, "/cancel"), { method: "POST" });
}

export function refreshDeployment(ref: DeploymentRef) {
  return apiRequest<DeploymentResponse>(deploymentPath(ref, "/refresh"), { method: "POST" });
}

type DeploymentRead = { since?: string; afterId?: string };
type DeploymentLogRead = DeploymentRead & { runtimeSince?: string; includeRuntimeFlag?: boolean };
export type DeploymentLogRow = DeploymentLogResponse & { runtime?: boolean };

function detailReadPath(ref: DeploymentRef, suffix: string, query: DeploymentLogRead) {
  const search = new URLSearchParams();
  if (query.since) search.set("since", query.since);
  if (query.afterId) search.set("afterId", query.afterId);
  if (query.runtimeSince) search.set("runtimeSince", query.runtimeSince);
  if (query.includeRuntimeFlag) search.set("includeRuntimeFlag", "true");
  const encoded = search.toString();
  return deploymentPath(ref, suffix) + (encoded ? `&${encoded}` : "");
}

export function listDeploymentEvents(ref: DeploymentRef, signal?: AbortSignal, query: DeploymentRead = {}) {
  return apiRequest<DeploymentEventResponse[]>(detailReadPath(ref, "/events", query), { signal });
}

export function listDeploymentLogs(ref: DeploymentRef, signal?: AbortSignal, query: DeploymentLogRead = {}) {
  return apiRequest<DeploymentLogRow[]>(detailReadPath(ref, "/logs", query), { signal });
}
