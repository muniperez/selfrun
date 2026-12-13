import { useEffect, useState, type FormEvent } from "react";
import { Button } from "@/components/ui/button";
import { Card, CardContent } from "@/components/ui/card";
import {
  Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle,
} from "@/components/ui/dialog";
import {
  AlertDialog, AlertDialogAction, AlertDialogCancel, AlertDialogContent, AlertDialogDescription,
  AlertDialogFooter, AlertDialogHeader, AlertDialogTitle,
} from "@/components/ui/alert-dialog";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import {
  getManagedDns, removeManagedDns, setManagedDns, validateManagedDns, type ManagedDnsStatus,
} from "../../api/managedDnsApi";
import { ApiError } from "../../models/controlPlane";

function message(error: unknown) {
  if (error instanceof ApiError) {
    switch (error.code) {
      case "managed_dns_invalid": return error.message;
      case "revision_conflict": return "The credential changed. Reload the status before saving.";
      case "cloudflare_token_in_use": return "The image relay uses the stored Cloudflare token. Disable the image relay before removing it.";
      case "managed_dns_in_use": return "Managed DNS is in use by environments with dynamic addresses. Disable sleep on them before removing it.";
      case "managed_dns_not_configured": return "No managed DNS credential is stored. Reload the status.";
      case "managed_dns_validation_unavailable": return "Cloudflare could not be reached. Try again later.";
      case "managed_dns_credentials_unavailable": return "The secret store is unavailable. Try again later.";
      case "forbidden": return "You do not have permission to manage this credential.";
    }
  }
  return "Unable to update managed DNS. Try again.";
}

export function ManagedDnsSection({ organizationId, canManage }: { organizationId: string; canManage: boolean }) {
  const [status, setStatus] = useState<ManagedDnsStatus | null>(null);
  const [editor, setEditor] = useState(false);
  const [removing, setRemoving] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [zoneId, setZoneId] = useState("");

  useEffect(() => {
    const controller = new AbortController();
    void getManagedDns(controller.signal).then(result => {
      if (!controller.signal.aborted && result.ownerOrganizationId === organizationId) setStatus(result);
    }).catch(() => {});
    return () => controller.abort();
  }, [organizationId]);

  if (!status || status.ownerOrganizationId !== organizationId) return null;
  // A token stored for the image relay can be reused, so managed DNS only needs a zone.
  const sharedToken = status.source !== "stored" && status.cloudflareTokenStored === true;

  async function reload() {
    const result = await getManagedDns();
    if (result.ownerOrganizationId === organizationId) setStatus(result);
    else setStatus(null);
  }

  async function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const input = event.currentTarget.elements.namedItem("apiToken") as HTMLInputElement;
    const token = input.value;
    input.value = "";
    setBusy(true);
    setError(null);
    setNotice(null);
    try {
      const result = await setManagedDns(zoneId, token, status!.revision);
      setStatus(result);
      setEditor(false);
      setNotice("Managed DNS credential saved.");
    } catch (err) {
      setError(message(err));
    } finally {
      setBusy(false);
    }
  }

  async function validate() {
    setBusy(true);
    setError(null);
    setNotice(null);
    try {
      setStatus(await validateManagedDns());
      setNotice("Managed DNS credential validated.");
    } catch (err) {
      setError(message(err));
      // Validation failures can still update the recorded status and revision.
      try { await reload(); } catch { /* Preserve the original action error. */ }
    } finally {
      setBusy(false);
    }
  }

  async function remove() {
    setBusy(true);
    setError(null);
    setNotice(null);
    try {
      await removeManagedDns();
      await reload();
      setNotice("Managed DNS credential removed.");
    } catch (err) {
      setError(message(err));
    } finally {
      setBusy(false);
    }
  }

  return (
    <section aria-labelledby="managed-dns-heading" className="mt-6">
      <Card><CardContent className="grid gap-4 p-6">
        <div>
          <h2 id="managed-dns-heading" className="text-lg font-semibold">Managed DNS</h2>
          <p className="text-sm text-muted-foreground">Instance-wide DNS for managed application domains.</p>
        </div>
        {status.source === "legacy_configuration" && (
          <p className="text-sm">A legacy configuration is in use. Import the credential into the secret store by setting the token here.</p>
        )}
        <dl className="grid gap-3 text-sm sm:grid-cols-2">
          <div><dt className="text-muted-foreground">Provider</dt><dd>{status.provider === "cloudflare" ? "Cloudflare" : status.provider}</dd></div>
          <div className="min-w-0"><dt className="text-muted-foreground">Zone</dt><dd className="break-all">{status.zoneName || status.zoneId || "Not configured"}{status.zoneName && status.zoneId ? ` (${status.zoneId})` : ""}</dd></div>
          <div><dt className="text-muted-foreground">Validation</dt><dd>{status.validationStatus || "Not checked"}</dd></div>
          <div><dt className="text-muted-foreground">Last checked</dt><dd>{status.lastValidatedAt ? new Date(status.lastValidatedAt).toLocaleString() : "Never"}</dd></div>
        </dl>
        {error && !editor && <p role="alert" className="text-sm text-destructive">{error} <button type="button" className="underline" onClick={() => { void reload().then(() => setError(null)).catch(() => setError("Unable to reload managed DNS.")); }}>Reload status</button></p>}
        {notice && <p role="status" className="text-sm">{notice}</p>}
        {canManage && <div className="flex flex-wrap gap-2">
          <Button size="sm" onClick={() => { setZoneId(status.zoneId ?? ""); setError(null); setEditor(true); }} disabled={busy}>{status.source === "stored" ? "Rotate token" : "Set token"}</Button>
          {status.source === "stored" && <Button size="sm" variant="outline" onClick={() => void validate()} disabled={busy}>Validate</Button>}
          {(status.source === "stored" || sharedToken) && <Button size="sm" variant="outline" onClick={() => setRemoving(true)} disabled={busy}>Remove</Button>}
        </div>}
      </CardContent></Card>
      <Dialog open={editor} onOpenChange={open => { if (!busy) { setEditor(open); if (!open) setError(null); } }}>
        <DialogContent className="max-h-[90vh] overflow-y-auto">
          <DialogHeader>
            <DialogTitle>{status.source === "stored" ? "Rotate token" : "Set token"}</DialogTitle>
            <DialogDescription>Enter the Cloudflare zone ID and API token. The token is write-only and validated before saving.</DialogDescription>
          </DialogHeader>
          <form className="grid gap-4" onSubmit={event => void save(event)}>
            <div className="grid gap-1.5"><Label htmlFor="managed-dns-zone">Zone ID</Label><Input id="managed-dns-zone" required value={zoneId} onChange={event => setZoneId(event.target.value)} disabled={busy} /></div>
            <div className="grid gap-1.5"><Label htmlFor="managed-dns-token">API token</Label><Input id="managed-dns-token" name="apiToken" type="password" autoComplete="new-password" required={!sharedToken} disabled={busy} />
              {sharedToken && <p className="text-xs text-muted-foreground">Leave empty to use the Cloudflare token already stored for the image relay.</p>}</div>
            {error && <p role="alert" className="text-sm text-destructive">{error} {error.includes("Reload") && <button type="button" className="underline" onClick={() => { void reload().then(() => setError(null)).catch(() => setError("Unable to reload managed DNS.")); }}>Reload status</button>}</p>}
            <DialogFooter className="gap-2"><Button type="button" variant="outline" disabled={busy} onClick={() => { setEditor(false); setError(null); }}>Cancel</Button><Button type="submit" disabled={busy}>{busy ? "Saving…" : "Save token"}</Button></DialogFooter>
          </form>
        </DialogContent>
      </Dialog>
      <AlertDialog open={removing} onOpenChange={setRemoving}>
        <AlertDialogContent>
          <AlertDialogHeader><AlertDialogTitle>Remove managed DNS credential?</AlertDialogTitle><AlertDialogDescription>Managed DNS will stop using this stored credential. If the image relay is enabled, it keeps the token. Otherwise the token is deleted. This cannot be undone.</AlertDialogDescription></AlertDialogHeader>
          <AlertDialogFooter><AlertDialogCancel>Cancel</AlertDialogCancel><AlertDialogAction onClick={() => void remove()}>Remove credential</AlertDialogAction></AlertDialogFooter>
        </AlertDialogContent>
      </AlertDialog>
    </section>
  );
}
