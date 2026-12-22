import type { CloudflareConnection } from "../api/cloudflareApi";

export const zoneId = "0123456789abcdef0123456789abcdef";
export const accountId = "fedcba9876543210fedcba9876543210";

/** Cloudflare connection status with no stored token. Override nested parts with {@link connected}. */
export function cloudflareStatus(ownerOrganizationId = "org-1"): CloudflareConnection {
  return {
    ownerOrganizationId,
    token: { stored: false, source: "none", status: null, checkedAt: null, revision: null },
    accounts: [],
    zones: [],
    managedDomainSuffix: "apps.example.com",
    dns: { enabled: false, source: "none", zoneId: null, zoneName: null, validationStatus: null, lastValidatedAt: null },
    relay: {
      source: "none", enabled: false, effective: false, registryEnabled: true, accountId: null, bucket: null,
      validationStatus: null, validationError: null, lastValidatedAt: null, revision: null, endpoint: null,
    },
  };
}

export function connected(features: { r2?: boolean; dns?: boolean }, ownerOrganizationId = "org-1"): CloudflareConnection {
  const base = cloudflareStatus(ownerOrganizationId);
  return {
    ...base,
    token: { stored: true, source: "stored", status: "connected", checkedAt: "2026-12-01T10:00:00Z", revision: 1 },
    accounts: [features.r2
      ? { id: accountId, name: "Example account", r2Available: true, r2Reason: "available", r2ErrorCode: null, r2ErrorMessage: null }
      : { id: accountId, name: "Example account", r2Available: false, r2Reason: "permission_missing", r2ErrorCode: 10000, r2ErrorMessage: "Authentication error" }],
    zones: features.dns ? [{ id: zoneId, name: "example.com", coversManagedDomain: true, dnsAvailable: true }] : [],
  };
}
