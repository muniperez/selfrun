import { apiRequest } from "./apiClient";
import { buildDashboardPath, dashboardRoutes } from "@/core/routing/dashboardRoutes";

export type ResourceSearchResult = {
  type: "app" | "environment" | "service";
  id: string;
  name: string;
  applicationId: string;
  applicationName: string;
  environmentId: string | null;
  environmentName: string | null;
  serviceName: string | null;
};

export function searchResources(organizationId: string, query: string, signal?: AbortSignal) {
  const params = new URLSearchParams({ organizationId, q: query, limit: "20" });
  return apiRequest<ResourceSearchResult[]>(`/api/search?${params}`, { signal });
}

export function resourceSearchPath(result: ResourceSearchResult) {
  if (result.type === "app") {
    return buildDashboardPath(dashboardRoutes.appDetail, { applicationId: result.applicationId });
  }
  const path = buildDashboardPath(dashboardRoutes.environmentDetail, {
    applicationId: result.applicationId,
    environmentId: result.environmentId!,
    tab: result.type === "service" ? "services" : "overview",
  });
  return result.type === "service"
    ? `${path}?${new URLSearchParams({ service: result.serviceName! })}`
    : path;
}
