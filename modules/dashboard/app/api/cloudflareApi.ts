import { apiRequest } from "./apiClient";

export type CloudflareTokenStatus = "connected" | "invalid" | "account_required" | "unreachable";

export type CloudflareR2Reason =
  | "available" | "r2_not_enabled" | "permission_missing" | "account_not_found" | "unavailable" | "refused";

export type CloudflareAccount = {
  id: string;
  name: string;
  r2Available: boolean;
  r2Reason: CloudflareR2Reason;
  r2ErrorCode: number | null;
  r2ErrorMessage: string | null;
};

export type CloudflareConnection = {
  ownerOrganizationId: string | null;
  token: {
    stored: boolean;
    source: "stored" | "legacy_configuration" | "none";
    status: CloudflareTokenStatus | null;
    checkedAt: string | null;
    revision: number | null;
  };
  accounts: CloudflareAccount[];
  zones: { id: string; name: string; coversManagedDomain: boolean; dnsAvailable: boolean }[];
  managedDomainSuffix: string;
  dns: {
    enabled: boolean;
    source: "stored" | "legacy_configuration" | "none";
    zoneId: string | null;
    zoneName: string | null;
    validationStatus: string | null;
    lastValidatedAt: string | null;
  };
  relay: {
    source: "installer" | "cloudflare" | "none";
    enabled: boolean;
    effective: boolean;
    registryEnabled: boolean;
    accountId: string | null;
    bucket: string | null;
    validationStatus: string | null;
    validationError: string | null;
    lastValidatedAt: string | null;
    revision: number | null;
    endpoint: string | null;
  };
};

const base = "/api/instance/cloudflare";

export function getCloudflare(signal?: AbortSignal) {
  return apiRequest<CloudflareConnection>(base, { signal });
}

export function saveCloudflareToken(apiToken: string, accountId: string | null, revision: number | null) {
  return apiRequest<CloudflareConnection>(`${base}/token`, { method: "PUT", body: { apiToken, accountId, revision } });
}

export function removeCloudflareToken(revision: number | null) {
  const query = revision === null ? "" : `?revision=${encodeURIComponent(String(revision))}`;
  return apiRequest<CloudflareConnection>(`${base}/token${query}`, { method: "DELETE" });
}

export function setCloudflareDns(enabled: boolean, zoneId: string | null, revision: number | null) {
  return apiRequest<CloudflareConnection>(`${base}/dns`, { method: "PUT", body: { enabled, zoneId, revision } });
}

export function setCloudflareRelay(enabled: boolean, accountId: string | null, revision: number | null) {
  return apiRequest<CloudflareConnection>(`${base}/relay`, { method: "PUT", body: { enabled, accountId, revision } });
}

export function checkCloudflare() {
  return apiRequest<CloudflareConnection>(`${base}/check`, { method: "POST" });
}
