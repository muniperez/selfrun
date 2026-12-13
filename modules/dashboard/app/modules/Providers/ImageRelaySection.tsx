import { useEffect, useState, type FormEvent } from "react";
import { Button } from "@/components/ui/button";
import { Card, CardContent } from "@/components/ui/card";
import {
  Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle,
} from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import {
  disableImageRelay, enableImageRelay, getImageRelay, validateImageRelay, type ImageRelayStatus,
} from "../../api/imageRelayApi";
import { ApiError } from "../../models/controlPlane";

export function imageRelayErrorMessage(error: unknown) {
  if (error instanceof ApiError) {
    switch (error.code) {
      case "revision_conflict": return "The settings changed. Reload the status before saving.";
      case "image_relay_externally_managed": return "The image relay is configured by the server installer.";
      case "image_relay_registry_disabled": return "The built-in registry is disabled, so the image relay cannot be used.";
      case "cloudflare_token_required": return "Enter a Cloudflare API token.";
      case "managed_dns_validation_unavailable": return "Cloudflare could not be reached. Try again later.";
      case "cloudflare_credentials_unavailable": return "The secret store is unavailable. Try again later.";
      case "forbidden": return "You do not have permission to manage the image relay.";
    }
    if (error.code.startsWith("cloudflare_") || error.code.startsWith("managed_dns_")) return error.message;
  }
  return "Unable to update the image relay. Try again.";
}

const validationMessages: Record<string, string> = {
  cloudflare_token_invalid: "Cloudflare rejected the stored API token.",
  cloudflare_token_inactive: "The stored Cloudflare API token is not active.",
  cloudflare_zone_unreadable: "The token cannot read the managed DNS zone, so the account could not be determined.",
  cloudflare_account_mismatch: "The account does not own the managed DNS zone.",
  cloudflare_account_invalid: "The Cloudflare account ID is invalid.",
  cloudflare_account_required: "Enter the Cloudflare account ID.",
  cloudflare_r2_permission_missing: "The token lacks the Workers R2 Storage Write permission for this account.",
  cloudflare_r2_bucket_invalid: "The bucket name is invalid.",
  cloudflare_r2_bucket_unavailable: "The R2 bucket could not be created or used.",
  cloudflare_r2_lifecycle_failed: "Cloudflare rejected the bucket lifecycle rule.",
  cloudflare_r2_storage_probe_failed: "R2 rejected the S3 credentials derived from the token.",
};

export function imageRelayValidationMessage(code: string) {
  return `Last validation failed: ${validationMessages[code] ?? "Cloudflare rejected the relay settings."}`;
}

function maxAge(seconds: number) {
  const hours = Math.round(seconds / 3600);
  return hours >= 48 ? `${Math.round(hours / 24)} days` : `${hours} hours`;
}

export function ImageRelaySection({ organizationId, canManage }: { organizationId: string; canManage: boolean }) {
  const [status, setStatus] = useState<ImageRelayStatus | null>(null);
  const [editor, setEditor] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [accountId, setAccountId] = useState("");
  const [bucket, setBucket] = useState("");

  useEffect(() => {
    const controller = new AbortController();
    void getImageRelay(controller.signal).then(result => {
      if (!controller.signal.aborted && result.ownerOrganizationId === organizationId) setStatus(result);
    }).catch(() => {});
    return () => controller.abort();
  }, [organizationId]);

  if (!status || status.ownerOrganizationId !== organizationId || !status.registryEnabled) return null;

  async function reload() {
    const result = await getImageRelay();
    setStatus(result.ownerOrganizationId === organizationId ? result : null);
  }

  async function run(action: () => Promise<ImageRelayStatus>, success: string, reloadOnError = false) {
    setBusy(true);
    setError(null);
    setNotice(null);
    try {
      setStatus(await action());
      setEditor(false);
      setNotice(success);
    } catch (err) {
      setError(imageRelayErrorMessage(err));
      if (reloadOnError) { try { await reload(); } catch { /* Preserve the original action error. */ } }
    } finally {
      setBusy(false);
    }
  }

  function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const input = event.currentTarget.elements.namedItem("apiToken") as HTMLInputElement | null;
    const apiToken = input?.value.trim() || null;
    if (input) input.value = "";
    void run(() => enableImageRelay({
      accountId: accountId.trim() || null, bucket: bucket.trim() || null, apiToken,
      revision: status!.revision, credentialRevision: status!.credentialRevision,
    }), "Image relay enabled.");
  }

  const installer = status.source === "installer";
  const needsAccount = !status.cloudflareZoneConfigured;
  return (
    <section aria-labelledby="image-relay-heading" className="mt-6">
      <Card><CardContent className="grid gap-4 p-6">
        <div>
          <h2 id="image-relay-heading" className="text-lg font-semibold">Cloudflare image relay</h2>
          <p className="text-sm text-muted-foreground">
            Uploads locally built images through Cloudflare R2 when the direct registry upload is slow. It uses the same
            Cloudflare API token as managed DNS. The token needs the account permission Workers R2 Storage Write.
          </p>
        </div>
        {installer && <p className="text-sm">The server installer configures this relay. Change it with the installer.</p>}
        <dl className="grid gap-3 text-sm sm:grid-cols-2">
          <div><dt className="text-muted-foreground">Status</dt><dd>{status.effective ? "Enabled" : status.enabled ? "Enabled, not usable" : "Disabled"}</dd></div>
          <div><dt className="text-muted-foreground">Managed by</dt><dd>{installer ? "Server installer" : "Dashboard"}</dd></div>
          <div className="min-w-0"><dt className="text-muted-foreground">Bucket</dt><dd className="break-all">{status.bucket || (status.defaultBucket ? `${status.defaultBucket} (default)` : "Not set")}</dd></div>
          <div className="min-w-0"><dt className="text-muted-foreground">Prefix</dt><dd className="break-all">{status.prefix || "Not set"}</dd></div>
          {!installer && <>
            <div className="min-w-0"><dt className="text-muted-foreground">Account</dt><dd className="break-all">{status.accountId || "Not set"}</dd></div>
            <div><dt className="text-muted-foreground">Validation</dt><dd>{status.validationStatus || "Not checked"}{status.lastValidatedAt ? ` (${new Date(status.lastValidatedAt).toLocaleString()})` : ""}</dd></div>
          </>}
          <div><dt className="text-muted-foreground">Objects expire after</dt><dd>{maxAge(status.objectMaxAgeSeconds)}</dd></div>
        </dl>
        {status.validationError && !installer && <p className="text-sm text-destructive">{imageRelayValidationMessage(status.validationError)}</p>}
        {error && !editor && <p role="alert" className="text-sm text-destructive">{error} <button type="button" className="underline" onClick={() => { void reload().then(() => setError(null)).catch(() => setError("Unable to reload the image relay.")); }}>Reload status</button></p>}
        {notice && <p role="status" className="text-sm">{notice}</p>}
        {canManage && !installer && <div className="flex flex-wrap gap-2">
          <Button size="sm" onClick={() => { setAccountId(status.accountId ?? ""); setBucket(status.bucket ?? ""); setError(null); setEditor(true); }} disabled={busy}>{status.enabled ? "Change settings" : "Enable relay"}</Button>
          {status.enabled && <>
            <Button size="sm" variant="outline" onClick={() => void run(validateImageRelay, "Image relay validated.", true)} disabled={busy}>Validate</Button>
            <Button size="sm" variant="outline" onClick={() => void run(() => disableImageRelay(status.revision), "Image relay disabled.")} disabled={busy}>Disable</Button>
          </>}
        </div>}
      </CardContent></Card>
      <Dialog open={editor} onOpenChange={open => { if (!busy) { setEditor(open); if (!open) setError(null); } }}>
        <DialogContent className="max-h-[90vh] overflow-y-auto">
          <DialogHeader>
            <DialogTitle>{status.enabled ? "Change image relay" : "Enable image relay"}</DialogTitle>
            <DialogDescription>Selfrun validates R2 access, creates or adopts the bucket and adds a rule that expires relay objects.</DialogDescription>
          </DialogHeader>
          <form className="grid gap-4" onSubmit={save}>
            {needsAccount && <div className="grid gap-1.5"><Label htmlFor="image-relay-account">Cloudflare account ID</Label><Input id="image-relay-account" required={!status.accountId} value={accountId} onChange={event => setAccountId(event.target.value)} disabled={busy} /></div>}
            <div className="grid gap-1.5"><Label htmlFor="image-relay-bucket">Bucket (optional)</Label><Input id="image-relay-bucket" placeholder={status.defaultBucket ?? ""} value={bucket} onChange={event => setBucket(event.target.value)} disabled={busy} /></div>
            <div className="grid gap-1.5"><Label htmlFor="image-relay-token">API token</Label><Input id="image-relay-token" name="apiToken" type="password" autoComplete="new-password" required={!status.cloudflareTokenStored} disabled={busy} />
              {status.cloudflareTokenStored && <p className="text-xs text-muted-foreground">Leave empty to use the stored Cloudflare token. A new token replaces it for managed DNS too.</p>}</div>
            {error && <p role="alert" className="text-sm text-destructive">{error}</p>}
            <DialogFooter className="gap-2"><Button type="button" variant="outline" disabled={busy} onClick={() => { setEditor(false); setError(null); }}>Cancel</Button><Button type="submit" disabled={busy}>{busy ? "Validating…" : "Enable relay"}</Button></DialogFooter>
          </form>
        </DialogContent>
      </Dialog>
    </section>
  );
}
