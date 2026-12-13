import { apiRequest } from "./apiClient";

export type ManagedDnsStatus = {
  ownerOrganizationId: string | null;
  configured: boolean;
  provider: string;
  zoneId: string | null;
  zoneName: string | null;
  source: "stored" | "legacy_configuration" | "none";
  validationStatus: string | null;
  lastValidatedAt: string | null;
  revision: number | null;
  /** True when a Cloudflare token is stored, including one stored only for the image relay. */
  cloudflareTokenStored?: boolean;
};

export function getManagedDns(signal?: AbortSignal) {
  return apiRequest<ManagedDnsStatus>("/api/instance/managed-dns", { signal });
}

export function setManagedDns(zoneId: string, apiToken: string, revision: number | null) {
  return apiRequest<ManagedDnsStatus>("/api/instance/managed-dns", {
    method: "PUT", body: { zoneId, apiToken, revision },
  });
}

export function validateManagedDns() {
  return apiRequest<ManagedDnsStatus>("/api/instance/managed-dns/validate", { method: "POST" });
}

export function removeManagedDns() {
  return apiRequest<void>("/api/instance/managed-dns", { method: "DELETE" });
}
