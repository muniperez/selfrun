import { useEffect, useState, type FormEvent } from "react";
import { Link } from "react-router-dom";
import { dashboardRoutes } from "@/core/routing/dashboardRoutes";
import { Button } from "@/components/ui/button";
import { Card, CardContent } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { getManagedDns, setManagedDns, type ManagedDnsStatus } from "../../api/managedDnsApi";
import { enableImageRelay, getImageRelay, type ImageRelayStatus } from "../../api/imageRelayApi";
import { imageRelayErrorMessage } from "../Providers/ImageRelaySection";

/**
 * Optional onboarding step after first-operator setup. Connects one Cloudflare API token and opts in to managed DNS
 * and/or the R2 image relay. Skipping leaves both features off.
 */
export function CloudflareConnectStep({ organizationId, onDone }: { organizationId: string; onDone: () => void }) {
  const [dns, setDns] = useState<ManagedDnsStatus | null>(null);
  const [relay, setRelay] = useState<ImageRelayStatus | null>(null);
  const [zoneId, setZoneId] = useState("");
  const [accountId, setAccountId] = useState("");
  const [useDns, setUseDns] = useState(true);
  const [useRelay, setUseRelay] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [done, setDone] = useState<string | null>(null);

  useEffect(() => {
    const controller = new AbortController();
    void getManagedDns(controller.signal).then(result => {
      if (!controller.signal.aborted && result.ownerOrganizationId === organizationId) setDns(result);
    }).catch(() => {});
    void getImageRelay(controller.signal).then(result => {
      if (!controller.signal.aborted && result.ownerOrganizationId === organizationId) setRelay(result);
    }).catch(() => {});
    return () => controller.abort();
  }, [organizationId]);

  if (!dns) return null;
  const relayAvailable = relay !== null && relay.registryEnabled && relay.source !== "installer";
  const dnsSelected = useDns && zoneId.trim().length > 0;
  const relaySelected = relayAvailable && useRelay;

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const input = event.currentTarget.elements.namedItem("apiToken") as HTMLInputElement;
    const token = input.value.trim();
    input.value = "";
    if (!dnsSelected && !relaySelected) { onDone(); return; }
    setBusy(true);
    setError(null);
    try {
      let credentialRevision = dns!.revision;
      const enabled: string[] = [];
      if (dnsSelected) {
        const saved = await setManagedDns(zoneId.trim(), token, dns!.revision);
        setDns(saved);
        credentialRevision = saved.revision;
        enabled.push("managed DNS");
      }
      if (relaySelected) {
        setRelay(await enableImageRelay({
          accountId: accountId.trim() || null, bucket: null,
          apiToken: dnsSelected ? null : token,
          revision: relay!.revision, credentialRevision,
        }));
        enabled.push("the image relay");
      }
      setDone(`Cloudflare connected for ${enabled.join(" and ")}.`);
    } catch (err) {
      setError(imageRelayErrorMessage(err));
    } finally {
      setBusy(false);
    }
  }

  if (done) {
    return <Card className="mb-6"><CardContent className="grid gap-3 p-6">
      <p role="status">{done} Change it later in <Link className="underline" to={dashboardRoutes.cloudflareSettings.path}>Settings → Cloudflare</Link>.</p>
      <div><Button onClick={onDone}>Continue</Button></div>
    </CardContent></Card>;
  }

  return (
    <Card className="mb-6"><CardContent className="grid gap-4 p-6">
      <div>
        <h2 className="text-lg font-semibold">Connect Cloudflare (optional)</h2>
        <p className="text-sm text-muted-foreground">
          One Cloudflare API token can power managed DNS for app domains and the image upload relay through R2.
          Managed DNS needs Zone Read and DNS Edit on the zone. The relay needs the account permission Workers R2 Storage Write.
          The token is stored in the secret store and is never shown again. You can skip this and connect later.
        </p>
      </div>
      <form className="grid gap-4" onSubmit={event => void submit(event)} autoComplete="off">
        <div className="grid gap-1.5"><Label htmlFor="cloudflare-token">Cloudflare API token</Label>
          <Input id="cloudflare-token" name="apiToken" type="password" autoComplete="new-password" required={dnsSelected || relaySelected} disabled={busy} /></div>
        <label className="flex items-center gap-2 text-sm"><input type="checkbox" checked={useDns} disabled={busy} onChange={event => setUseDns(event.target.checked)} /> Use for managed DNS</label>
        {useDns && <div className="grid gap-1.5"><Label htmlFor="cloudflare-zone">Zone ID</Label>
          <Input id="cloudflare-zone" value={zoneId} onChange={event => setZoneId(event.target.value)} disabled={busy} required /></div>}
        {relayAvailable && <label className="flex items-center gap-2 text-sm"><input type="checkbox" checked={useRelay} disabled={busy} onChange={event => setUseRelay(event.target.checked)} /> Use for the image upload relay</label>}
        {relaySelected && !dnsSelected && <div className="grid gap-1.5"><Label htmlFor="cloudflare-account">Cloudflare account ID</Label>
          <Input id="cloudflare-account" value={accountId} onChange={event => setAccountId(event.target.value)} disabled={busy} required /></div>}
        {error && <p role="alert" className="text-sm text-destructive">{error}</p>}
        <div className="flex flex-wrap gap-2">
          <Button type="submit" disabled={busy || (!dnsSelected && !relaySelected)}>{busy ? "Connecting…" : "Connect Cloudflare"}</Button>
          <Button type="button" variant="outline" disabled={busy} onClick={onDone}>Skip</Button>
        </div>
      </form>
    </CardContent></Card>
  );
}
