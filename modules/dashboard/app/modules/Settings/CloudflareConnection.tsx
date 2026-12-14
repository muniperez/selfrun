import { useEffect, useState, type FormEvent, type ReactNode } from "react";
import { Button } from "@/components/ui/button";
import { Card, CardContent } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import {
  checkCloudflare, getCloudflare, removeCloudflareToken, saveCloudflareToken, setCloudflareDns, setCloudflareRelay,
  type CloudflareAccount, type CloudflareConnection as Connection,
} from "@/api/cloudflareApi";
import { ApiError } from "@/models/controlPlane";

// Cloudflare token template URLs (developers.cloudflare.com/fundamentals/api/how-to/account-owned-token-template/).
const templatePermissions = encodeURIComponent(JSON.stringify([
  { key: "workers_r2", type: "edit" },
  { key: "zone", type: "read" },
  { key: "dns", type: "edit" },
]));
export const accountTokenTemplateUrl =
  `https://dash.cloudflare.com/?to=/:account/api-tokens&permissionGroupKeys=${templatePermissions}&name=Selfrun`;
export const userTokenTemplateUrl =
  `https://dash.cloudflare.com/profile/api-tokens?permissionGroupKeys=${templatePermissions}&accountId=*&zoneId=all&name=Selfrun`;

export const r2Permission = "Account → Workers R2 Storage → Edit";
export const r2OverviewUrl = "https://dash.cloudflare.com/?to=/:account/r2/overview";
export const zonePermissions = "Zone → Zone → Read and Zone → DNS → Edit";

const selectClass = "h-10 w-full rounded-md border bg-background px-3 text-sm";

const validationMessages: Record<string, string> = {
  cloudflare_token_invalid: "Cloudflare rejected the stored API token.",
  cloudflare_token_inactive: "The stored Cloudflare API token is not active.",
  cloudflare_account_invalid: "The Cloudflare account is invalid.",
  cloudflare_r2_permission_missing: `The token is missing ${r2Permission}.`,
  cloudflare_r2_not_enabled: "R2 isn't enabled on the Cloudflare account.",
  cloudflare_r2_bucket_invalid: "The relay bucket name is invalid.",
  cloudflare_r2_bucket_unavailable: "The R2 bucket could not be created or used.",
  cloudflare_r2_lifecycle_failed: "Cloudflare rejected the bucket lifecycle rule.",
  cloudflare_r2_storage_probe_failed: "R2 rejected the storage keys derived from the token.",
};

export function cloudflareErrorMessage(error: unknown) {
  if (error instanceof ApiError) {
    switch (error.code) {
      case "revision_conflict": return "The settings changed in the meantime. They have been reloaded; try again.";
      case "managed_dns_validation_unavailable": return "Cloudflare could not be reached. Try again later.";
      case "cloudflare_credentials_unavailable": return "The secret store is unavailable. Try again later.";
      case "forbidden": return "You do not have permission to change the Cloudflare settings.";
    }
    if (/^(cloudflare_|managed_dns_|image_relay_)/.test(error.code)) return error.message;
  }
  return "Unable to update the Cloudflare settings. Try again.";
}

export function CloudflareTokenGuidance() {
  return (
    <div className="grid gap-2 text-sm">
      <p>Create a Cloudflare API token with:</p>
      <ul className="list-disc pl-5">
        <li><strong>{r2Permission}</strong> — for the image upload relay</li>
        <li><strong>Zone → Zone → Read</strong> and <strong>Zone → DNS → Edit</strong> (for your app domain's zone) — for managed DNS</li>
      </ul>
      <p className="text-muted-foreground">
        Account API tokens and user API tokens both work. Include only the permissions for the features you want.
      </p>
      <p className="flex flex-wrap gap-x-4 gap-y-1">
        <a className="underline" href={accountTokenTemplateUrl} target="_blank" rel="noreferrer">Create token in Cloudflare</a>
        <a className="underline" href={userTokenTemplateUrl} target="_blank" rel="noreferrer">Create a user token instead</a>
      </p>
    </div>
  );
}

function Toggle({ label, checked, disabled, onChange }: {
  label: string; checked: boolean; disabled: boolean; onChange: (value: boolean) => void;
}) {
  return (
    <label className="flex items-center gap-3 text-sm font-medium">
      <input type="checkbox" role="switch" className="h-4 w-4" checked={checked} disabled={disabled}
        onChange={event => onChange(event.target.checked)} />
      {label}
    </label>
  );
}

function when(value: string | null) {
  return value ? new Date(value).toLocaleString() : null;
}

const tokenStatusText: Record<string, string> = {
  connected: "Connected",
  invalid: "Invalid — Cloudflare rejected the token or it is not active.",
  account_required: "Cloudflare did not list the token's account.",
  unreachable: "Cloudflare could not be reached. Showing what is stored.",
};

/** Explains, from Cloudflare's reported reason, why the token cannot use R2 in an account. */
function R2Reason({ account, named }: { account: CloudflareAccount; named: boolean }) {
  const where = named ? ` (${account.name})` : "";
  switch (account.r2Reason) {
    case "r2_not_enabled":
      return <>R2 isn't enabled on account {account.name}. Enable R2 in the Cloudflare dashboard{" "}
        (<a className="underline" href={r2OverviewUrl} target="_blank" rel="noreferrer">R2 Object Storage</a>), then click Check now.</>;
    case "permission_missing":
      return <>Not available{where} — add {r2Permission} to the token.</>;
    case "account_not_found":
      return <>Cloudflare could not find account {account.name} for R2.</>;
    case "unavailable":
      return <>Cloudflare could not be reached to check R2{where}. Click Check now to retry.</>;
    default: {
      const detail = [account.r2ErrorCode !== null ? `code ${account.r2ErrorCode}` : null, account.r2ErrorMessage].filter(Boolean).join(": ");
      return <>Cloudflare refused R2 access{where}{detail ? ` (${detail})` : ""}.</>;
    }
  }
}

function R2Unavailable({ accounts }: { accounts: CloudflareAccount[] }) {
  if (accounts.length === 0) return <>Not available — add {r2Permission} to the token.</>;
  if (accounts.length === 1) return <R2Reason account={accounts[0]} named={false} />;
  return <ul className="list-disc pl-5">{accounts.map(account =>
    <li key={account.id}><R2Reason account={account} named /></li>)}</ul>;
}

function dnsAvailability(status: Connection) {
  const covering = status.zones.filter(zone => zone.coversManagedDomain);
  if (covering.some(zone => zone.dnsAvailable)) return { available: true, hint: null };
  if (status.zones.length === 0)
    return { available: false, hint: `Not available — the token has no zone permissions. Add ${zonePermissions} for the zone of ${status.managedDomainSuffix}.` };
  if (covering.length === 0)
    return { available: false, hint: `Not available — the token cannot read the zone of ${status.managedDomainSuffix}. Add Zone → Zone → Read and Zone → DNS → Edit for that zone.` };
  return { available: false, hint: "Not available — add Zone → DNS → Edit for this zone." };
}

/**
 * The single Cloudflare connection: one token, then an on/off switch for the R2 image relay and for managed DNS.
 * Everything else (account, zone candidates, bucket) is discovered or derived by the API.
 */
export function CloudflareConnection({ organizationId, canManage, header, footer }: {
  organizationId: string;
  canManage: boolean;
  header?: ReactNode;
  footer?: (status: Connection) => ReactNode;
}) {
  const [status, setStatus] = useState<Connection | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [replacing, setReplacing] = useState(false);
  const [needsAccount, setNeedsAccount] = useState(false);
  const [zoneId, setZoneId] = useState("");
  const [relayAccount, setRelayAccount] = useState("");

  useEffect(() => {
    const controller = new AbortController();
    void getCloudflare(controller.signal).then(result => {
      if (!controller.signal.aborted && result.ownerOrganizationId === organizationId) setStatus(result);
    }).catch(() => {});
    return () => controller.abort();
  }, [organizationId]);

  if (!status) return null;
  const current = status;

  async function run(action: () => Promise<Connection>, success: string | null) {
    setBusy(true);
    setError(null);
    setNotice(null);
    try {
      const result = await action();
      setStatus(result);
      setNotice(success);
      return true;
    } catch (err) {
      setError(cloudflareErrorMessage(err));
      if (err instanceof ApiError && err.code === "revision_conflict")
        await getCloudflare().then(setStatus).catch(() => {});
      return false;
    } finally {
      setBusy(false);
    }
  }

  async function submitToken(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const form = event.currentTarget;
    const input = form.elements.namedItem("apiToken") as HTMLInputElement;
    const account = (form.elements.namedItem("accountId") as HTMLInputElement | null)?.value.trim() || null;
    const token = input.value.trim();
    setBusy(true);
    setError(null);
    setNotice(null);
    try {
      setStatus(await saveCloudflareToken(token, account, current.token.revision));
      input.value = "";
      setReplacing(false);
      setNeedsAccount(false);
      setNotice("Token saved.");
    } catch (err) {
      if (err instanceof ApiError && err.code === "cloudflare_account_required") setNeedsAccount(true);
      setError(cloudflareErrorMessage(err));
    } finally {
      setBusy(false);
    }
  }

  const tokenStored = current.token.stored;
  const legacy = current.token.source === "legacy_configuration";
  const showTokenForm = canManage && !legacy && (!tokenStored || replacing);
  const r2Accounts = current.accounts.filter(account => account.r2Available);
  const r2Available = r2Accounts.length > 0;
  const dns = dnsAvailability(current);
  // The most specific zone covering the app domain comes first and is preselected.
  const eligibleZones = current.zones.filter(zone => zone.coversManagedDomain && zone.dnsAvailable)
    .sort((left, right) => right.name.length - left.name.length);
  const selectedZone = zoneId || (eligibleZones.length >= 1 ? eligibleZones[0].id : "");
  const relay = current.relay;
  const relayValidationFailed = relay.enabled && relay.validationStatus === "invalid" && relay.validationError;
  const discovered = tokenStored && current.token.status === "connected";

  return (
    <Card className="mb-6">
      <CardContent className="grid gap-6 p-6">
        {header}
        <section className="grid gap-3">
          <h2 id="cloudflare-token-heading" className="text-base font-semibold">Cloudflare API token</h2>
          <CloudflareTokenGuidance />
          {legacy && (
            <p className="text-sm text-muted-foreground">
              Managed DNS uses a Cloudflare token from server configuration. Import it with the managed DNS API before managing it here.
            </p>
          )}
          {tokenStored && (
            <div className="grid gap-1 text-sm" role="status">
              <p>Status: {tokenStatusText[current.token.status ?? ""] ?? "Not checked"}</p>
              {current.token.checkedAt && <p className="text-muted-foreground">Last checked {when(current.token.checkedAt)}</p>}
              {discovered && (
                <ul className="text-muted-foreground">
                  <li>Image upload relay (R2): {r2Available ? "available" : "not available"}</li>
                  <li>Managed DNS: {dns.available ? "available" : "not available"}</li>
                </ul>
              )}
            </div>
          )}
          {showTokenForm && (
            <form className="grid gap-3" onSubmit={event => void submitToken(event)} autoComplete="off">
              <div className="grid gap-1.5">
                <Label htmlFor="cloudflare-token">{tokenStored ? "New Cloudflare API token" : "Cloudflare API token"}</Label>
                <Input id="cloudflare-token" name="apiToken" type="password" autoComplete="new-password" required disabled={busy} />
              </div>
              {needsAccount && (
                <div className="grid gap-1.5">
                  <Label htmlFor="cloudflare-account">Cloudflare account ID</Label>
                  <Input id="cloudflare-account" name="accountId" required disabled={busy} />
                  <p className="text-xs text-muted-foreground">
                    Account API tokens (starting with cfat_) are verified through their account. Find the account ID in the Cloudflare dashboard overview.
                  </p>
                </div>
              )}
              <div className="flex flex-wrap gap-2">
                <Button type="submit" disabled={busy}>{busy ? "Checking…" : "Save token"}</Button>
                {replacing && <Button type="button" variant="outline" disabled={busy} onClick={() => { setReplacing(false); setNeedsAccount(false); }}>Cancel</Button>}
              </div>
            </form>
          )}
          {canManage && tokenStored && !replacing && (
            <div className="flex flex-wrap gap-2">
              <Button type="button" variant="outline" disabled={busy} onClick={() => setReplacing(true)}>Replace token</Button>
              <Button type="button" variant="outline" disabled={busy} onClick={() => void run(checkCloudflare, "Checked with Cloudflare.")}>Check now</Button>
              <Button type="button" variant="outline" disabled={busy}
                onClick={() => void run(() => removeCloudflareToken(current.token.revision), "Token removed. Managed DNS and the image relay are off.")}>
                Remove token
              </Button>
            </div>
          )}
        </section>

        <section className="grid gap-2">
          <h2 id="cloudflare-relay-heading" className="text-base font-semibold">Image upload relay</h2>
          {relay.source === "installer" ? (
            <p className="text-sm">Configured by the server installer{relay.bucket ? ` (bucket ${relay.bucket})` : ""}. It cannot be changed here.</p>
          ) : !relay.registryEnabled ? (
            <p className="text-sm text-muted-foreground">The built-in registry is disabled, so the image relay cannot be used.</p>
          ) : (
            <>
              <p className="text-sm text-muted-foreground">
                Large image uploads go to a Selfrun-owned R2 bucket first and expire automatically after import.
              </p>
              {r2Accounts.length > 1 && !relay.enabled && canManage && (
                <div className="grid gap-1.5">
                  <Label htmlFor="cloudflare-relay-account">Cloudflare account for the relay</Label>
                  <select id="cloudflare-relay-account" className={selectClass} value={relayAccount || r2Accounts[0].id}
                    disabled={busy} onChange={event => setRelayAccount(event.target.value)}>
                    {r2Accounts.map(account => <option key={account.id} value={account.id}>{account.name}</option>)}
                  </select>
                </div>
              )}
              <Toggle label="Upload images through Cloudflare R2" checked={relay.enabled}
                disabled={!canManage || busy || !tokenStored || (!relay.enabled && !r2Available)}
                onChange={value => void run(
                  () => setCloudflareRelay(value, value && r2Accounts.length > 1 ? relayAccount || r2Accounts[0].id : null, relay.revision),
                  value ? "Image upload relay is on." : "Image upload relay is off.")} />
              <div className="text-sm text-muted-foreground">
                {!tokenStored ? "Save a token first."
                  : relay.enabled && relay.bucket ? `Using R2 bucket ${relay.bucket}.`
                  : r2Available ? "R2 available."
                  : discovered ? <R2Unavailable accounts={current.accounts} />
                  : "R2 availability is unknown until Cloudflare can check the token."}
              </div>
              {relayValidationFailed && (
                <p className="text-sm text-destructive">
                  Last check failed: {validationMessages[relay.validationError!] ?? "Cloudflare rejected the relay settings."}
                </p>
              )}
            </>
          )}
        </section>

        <section className="grid gap-2">
          <h2 id="cloudflare-dns-heading" className="text-base font-semibold">Managed DNS</h2>
          {legacy ? (
            <p className="text-sm">Managed DNS is on and uses the server configuration token.</p>
          ) : (
            <>
              <p className="text-sm text-muted-foreground">
                Selfrun creates DNS records for app domains under {current.managedDomainSuffix}.
              </p>
              {!current.dns.enabled && eligibleZones.length > 1 && canManage && (
                <div className="grid gap-1.5">
                  <Label htmlFor="cloudflare-zone">Zone</Label>
                  <select id="cloudflare-zone" className={selectClass} value={selectedZone} disabled={busy}
                    onChange={event => setZoneId(event.target.value)}>
                    {eligibleZones.map(zone => <option key={zone.id} value={zone.id}>{zone.name}</option>)}
                  </select>
                </div>
              )}
              <Toggle label="Manage DNS records in Cloudflare" checked={current.dns.enabled}
                disabled={!canManage || busy || !tokenStored || (!current.dns.enabled && !selectedZone)}
                onChange={value => void run(
                  () => setCloudflareDns(value, value ? selectedZone : null, current.token.revision),
                  value ? "Managed DNS is on." : "Managed DNS is off.")} />
              <p className="text-sm text-muted-foreground">
                {!tokenStored ? "Save a token first."
                  : current.dns.enabled ? `Using zone ${current.dns.zoneName ?? current.dns.zoneId}.`
                  : dns.available ? `DNS available${eligibleZones.length === 1 ? ` in zone ${eligibleZones[0].name}` : ""}.`
                  : discovered ? dns.hint
                  : "DNS availability is unknown until Cloudflare can check the token."}
              </p>
              {current.dns.enabled && current.dns.validationStatus === "invalid" && (
                <p className="text-sm text-destructive">Last check failed: the token can no longer manage DNS in this zone.</p>
              )}
            </>
          )}
        </section>

        {error && <p role="alert" className="text-sm text-destructive">{error}</p>}
        {notice && <p role="status" className="text-sm">{notice}</p>}
        {footer?.(current)}
      </CardContent>
    </Card>
  );
}
