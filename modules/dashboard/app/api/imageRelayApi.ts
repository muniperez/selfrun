import { apiRequest } from "./apiClient";

export type ImageRelayStatus = {
  source: "installer" | "cloudflare" | "none";
  enabled: boolean;
  effective: boolean;
  registryEnabled: boolean;
  cloudflareTokenStored: boolean;
  cloudflareZoneConfigured: boolean;
  accountId: string | null;
  bucket: string | null;
  prefix: string | null;
  defaultBucket: string | null;
  validationStatus: string | null;
  validationError: string | null;
  lastValidatedAt: string | null;
  revision: number | null;
  credentialRevision: number | null;
  objectMaxAgeSeconds: number;
  endpoint?: string | null;
  ownerOrganizationId: string | null;
};

export type EnableImageRelayInput = {
  accountId?: string | null;
  bucket?: string | null;
  apiToken?: string | null;
  revision: number | null;
  credentialRevision: number | null;
};

export function getImageRelay(signal?: AbortSignal) {
  return apiRequest<ImageRelayStatus>("/api/instance/image-relay", { signal });
}

export function enableImageRelay(input: EnableImageRelayInput) {
  return apiRequest<ImageRelayStatus>("/api/instance/image-relay", { method: "PUT", body: input });
}

export function validateImageRelay() {
  return apiRequest<ImageRelayStatus>("/api/instance/image-relay/validate", { method: "POST" });
}

export function disableImageRelay(revision: number | null) {
  const query = revision === null ? "" : `?revision=${encodeURIComponent(String(revision))}`;
  return apiRequest<ImageRelayStatus>(`/api/instance/image-relay${query}`, { method: "DELETE" });
}
