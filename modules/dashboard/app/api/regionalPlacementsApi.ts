import { apiRequest } from "./apiClient";

export type PlacementInput = { name: string; planId: string; planRevision: number; desiredCount: number };
export type Placement = PlacementInput & {
  id: string;
  providerAccountId: string;
  providerType: string;
  region: string;
  sku: string;
  image: string | null;
  buildPlatform: string;
};
export type PlacementConfiguration = { revision: number; placements: Placement[] };

function placementPath(environmentId: string) {
  return `/api/environments/${encodeURIComponent(environmentId)}/placements`;
}

export function getPlacements(environmentId: string, signal?: AbortSignal) {
  return apiRequest<PlacementConfiguration>(placementPath(environmentId), { signal });
}

function loadBalancerPath(environmentId: string) {
  return `/api/environments/${encodeURIComponent(environmentId)}/load-balancers`;
}

export function getLoadBalancers(environmentId: string, signal?: AbortSignal) {
  return apiRequest<string[]>(loadBalancerPath(environmentId), { signal });
}

export function removeLoadBalancers(environmentId: string, signal?: AbortSignal) {
  return apiRequest<void>(loadBalancerPath(environmentId), { method: "DELETE", signal });
}

export function replacePlacements(environmentId: string, body: { revision: number; placements: PlacementInput[] }, signal?: AbortSignal) {
  return apiRequest<PlacementConfiguration>(placementPath(environmentId), { method: "PUT", body, signal });
}

export type ReleaseTarget = {
  targetId: string;
  placementId: string;
  placementName: string;
  ordinal: number;
  providerType: string;
  region: string;
  status: string;
  failureCode: string | null;
  serverInstanceId: string | null;
  servingDeploymentId: string | null;
  health: string;
};
