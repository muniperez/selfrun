import { useEffect, useRef, useState } from "react";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { getLoadBalancers, getPlacements, removeLoadBalancers, replacePlacements, type PlacementConfiguration, type PlacementInput } from "@/api/regionalPlacementsApi";
import type { ProviderPlan } from "@/api/providersApi";
import { ApiError } from "@/models/controlPlane";

type Draft = { key: string | number; name: string; planId: string; count: string };
type Review = { placements: PlacementInput[]; removals: { name: string; count: number }[] };
const asDraft = (config: PlacementConfiguration): Draft[] =>
  config.placements.map(row => ({ key: row.id, name: row.name, planId: row.planId, count: String(row.desiredCount) }));

function regionError(error: unknown) {
  if (error instanceof ApiError) {
    if (error.status === 404) return "Regional placement configuration isn’t available on this Selfrun server.";
    if (error.code === "revision_conflict") return "The placements or a plan changed. Refresh this page and review the new configuration before saving.";
    if (error.status === 403) return "An instance operator with provider management access must save placements.";
  }
  return error instanceof Error ? error.message : "Unable to load or save placements.";
}

export function EnvironmentRegionsSettings({ environmentId, name, canEdit, catalog }: {
  environmentId: string;
  name: string;
  canEdit: boolean;
  catalog: { plans: ProviderPlan[]; loading: boolean; error: string | null };
}) {
  const [saved, setSaved] = useState<PlacementConfiguration>();
  const [draft, setDraft] = useState<Draft[]>([]);
  const [review, setReview] = useState<Review>();
  const [cost, setCost] = useState(false);
  const [removal, setRemoval] = useState(false);
  const [error, setError] = useState<string>();
  const [notice, setNotice] = useState<string>();
  const [saving, setSaving] = useState(false);
  const [hostnames, setHostnames] = useState<string[]>([]);
  const [confirmUnpublish, setConfirmUnpublish] = useState(false);
  const [trafficError, setTrafficError] = useState<string>();
  const [reload, setReload] = useState(0);
  const pending = useRef<AbortController | null>(null);
  const counter = useRef(0);

  useEffect(() => {
    const controller = new AbortController();
    void getPlacements(environmentId, controller.signal).then(config => {
      if (controller.signal.aborted) return;
      setSaved(config);
      setDraft(asDraft(config));
    }).catch(error => {
      if (!controller.signal.aborted) setError(regionError(error));
    });
    return () => {
      controller.abort();
      pending.current?.abort();
    };
  }, [environmentId, reload]);

  useEffect(() => {
    const controller = new AbortController();
    setHostnames([]);
    setConfirmUnpublish(false);
    setTrafficError(undefined);
    void getLoadBalancers(environmentId, controller.signal).then(result => {
      if (!controller.signal.aborted) setHostnames(result);
    }).catch(error => {
      if (!controller.signal.aborted) setTrafficError(error instanceof Error ? error.message : "Unable to load regional hostnames.");
    });
    return () => controller.abort();
  }, [environmentId, reload]);

  async function unpublish() {
    if (!canEdit || !confirmUnpublish || pending.current) return;
    const controller = new AbortController();
    pending.current = controller;
    setSaving(true);
    setTrafficError(undefined);
    setNotice(undefined);
    try {
      await removeLoadBalancers(environmentId, controller.signal);
      if (controller.signal.aborted) return;
      setHostnames([]);
      setConfirmUnpublish(false);
      setNotice("Load balancing removed. Servers and placements were not changed.");
    } catch (error) {
      if (!controller.signal.aborted) setTrafficError(error instanceof Error ? error.message : "Unable to remove load balancing.");
    } finally {
      pending.current = null;
      if (!controller.signal.aborted) setSaving(false);
    }
  }

  function change(next: Draft[]) {
    setDraft(next);
    setReview(undefined);
    setError(undefined);
    setNotice(undefined);
  }

  function prepare() {
    if (!saved) return;
    setError(undefined);
    setNotice(undefined);
    const placements: PlacementInput[] = [];
    for (const row of draft) {
      const label = row.name.trim();
      const plan = catalog.plans.find(plan => plan.id === row.planId);
      if (!/^[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?$/.test(label) ||
          !/^(?:[1-9]|1[0-6])$/.test(row.count) || !plan) {
        setError("Use a name of 1–63 letters, digits or internal hyphens, an enabled plan and a count of 1–16 for every placement.");
        return;
      }
      placements.push({ name: label, planId: plan.id, planRevision: plan.revision, desiredCount: Number(row.count) });
    }
    if (new Set(placements.map(row => row.name.toLowerCase())).size !== placements.length ||
        new Set(placements.map(row => row.planId)).size !== placements.length ||
        placements.reduce((sum, row) => sum + row.desiredCount, 0) > 32) {
      setError("Use unique names and plans and no more than 32 servers in total.");
      return;
    }
    const removals = saved.placements.flatMap(current => {
      const next = placements.find(row => row.name.toLowerCase() === current.name.toLowerCase());
      const plan = catalog.plans.find(plan => plan.id === next?.planId);
      const retained = next && plan && plan.id === current.planId && plan.providerAccountId === current.providerAccountId &&
        plan.region === current.region && plan.sku === current.sku && (plan.image ?? null) === current.image && plan.buildPlatform === current.buildPlatform
        ? next.desiredCount : 0;
      return retained < current.desiredCount ? [{ name: current.name, count: current.desiredCount - retained }] : [];
    });
    setCost(false);
    setRemoval(false);
    setReview({ placements, removals });
  }

  async function save() {
    if (!canEdit || !saved || !review || !cost || review.removals.length > 0 && !removal || pending.current) return;
    const controller = new AbortController();
    pending.current = controller;
    setSaving(true);
    setError(undefined);
    try {
      const updated = await replacePlacements(environmentId, { revision: saved.revision, placements: review.placements }, controller.signal);
      if (controller.signal.aborted) return;
      setSaved(updated);
      setDraft(asDraft(updated));
      setReview(undefined);
      setNotice("Desired placements saved. No servers or traffic were changed.");
    } catch (error) {
      if (!controller.signal.aborted) setError(regionError(error));
    } finally {
      pending.current = null;
      if (!controller.signal.aborted) setSaving(false);
    }
  }

  return (
    <section aria-label={`Regions and traffic for ${name}`} className="grid gap-3">
      <h3 className="text-sm font-medium">Regions and traffic · {name}</h3>
      <p className="text-sm text-muted-foreground">Configure placements for a regional deployment where regional traffic is enabled. Leave placements empty to deploy to one server.</p>
      {trafficError ? <p role="alert" className="text-sm text-destructive">{trafficError}</p> : null}
      {hostnames.length > 0 ? (
        <div className="grid gap-2 rounded-md border p-3 text-sm">
          <p>Regional hostnames: {hostnames.join(", ")}</p>
          {canEdit && !confirmUnpublish ? <Button size="sm" variant="outline" className="justify-self-start" disabled={saving} onClick={() => setConfirmUnpublish(true)}>Remove load balancing</Button> : null}
          {canEdit && confirmUnpublish ? (
            <>
              <p>This takes these hostnames offline. It does not delete the environment or its servers, or switch traffic to a single server. Deploy again to restore load balancing.</p>
              <div className="flex gap-2">
                <Button size="sm" variant="destructive" disabled={saving} onClick={() => void unpublish()}>Confirm removal</Button>
                <Button size="sm" variant="outline" disabled={saving} onClick={() => setConfirmUnpublish(false)}>Cancel</Button>
              </div>
            </>
          ) : null}
        </div>
      ) : null}
      <p className="text-sm text-muted-foreground">
        VPS and Cloudflare charges are separate. Requires an already-enabled Load Balancing subscription on the instance-managed Cloudflare zone and explicit operator spending approval. Selfrun won’t enable a subscription or add surge VPSs automatically.
      </p>
      <p className="text-sm text-muted-foreground">Steering availability and readiness paths aren’t configured here. Dynamic steering cannot be selected without a confirmed capability; no policy is selected automatically.</p>
      {error ? <p role="alert" className="text-sm text-destructive">{error}</p> : null}
      {notice ? <p role="status" className="text-sm">{notice}</p> : null}
      {!saved && !error ? <p role="status">Loading placements…</p> : null}
      {saved ? (
        <>
          <p className="text-sm">
            {saved.placements.length === 0 ? "Single-server mode; no regional placements are configured." :
              `${saved.placements.reduce((sum, row) => sum + row.desiredCount, 0)} desired regional servers (revision ${saved.revision}).`}
          </p>
          {saved.placements.length ? (
            <ul className="list-disc pl-5 text-sm text-muted-foreground">
              {saved.placements.map(row => (
                <li key={row.id}>{row.name} · {row.desiredCount} desired · {row.providerType} ({row.providerAccountId}) · {row.region} · {row.sku} · {row.image ?? "provider default image"} · {row.buildPlatform}</li>
              ))}
            </ul>
          ) : null}
          {canEdit ? (
            <fieldset disabled={saving} className="grid gap-3">
              <legend className="mb-2 text-sm font-medium">Edit desired placements</legend>
              {catalog.error ? <p role="alert" className="text-sm text-destructive">{catalog.error}</p> : null}
              {draft.map((row, index) => {
                const plan = catalog.plans.find(plan => plan.id === row.planId);
                const patch = (update: Partial<Draft>) => change(draft.map((item, i) => i === index ? { ...item, ...update } : item));
                const move = (distance: number) => {
                  const next = [...draft];
                  [next[index], next[index + distance]] = [next[index + distance], next[index]];
                  change(next);
                };
                return (
                  <div className="grid gap-2 rounded-md border p-3" key={row.key}>
                    <div className="flex flex-wrap items-end gap-2">
                      <label className="grid gap-1 text-sm">Placement {index + 1} name
                        <Input value={row.name} onChange={event => patch({ name: event.target.value })} />
                      </label>
                      <label className="grid min-w-0 gap-1 text-sm">Placement {index + 1} plan
                        <select className="h-9 max-w-full rounded-md border bg-background px-2" value={row.planId} disabled={catalog.loading} onChange={event => patch({ planId: event.target.value })}>
                          <option value="">Select plan</option>
                          {row.planId && !plan ? <option value={row.planId}>Unavailable plan ({row.planId})</option> : null}
                          {catalog.plans.map(plan => <option value={plan.id} key={plan.id}>{plan.name}</option>)}
                        </select>
                      </label>
                      <label className="grid gap-1 text-sm">Placement {index + 1} servers
                        <Input type="number" min={1} max={16} className="w-20" value={row.count} onChange={event => patch({ count: event.target.value })} />
                      </label>
                      <Button size="sm" variant="outline" disabled={index === 0} onClick={() => move(-1)} aria-label={`Move placement ${index + 1} up`}>Up</Button>
                      <Button size="sm" variant="outline" disabled={index === draft.length - 1} onClick={() => move(1)} aria-label={`Move placement ${index + 1} down`}>Down</Button>
                      <Button size="sm" variant="outline" onClick={() => change(draft.filter(item => item.key !== row.key))} aria-label={`Remove placement ${index + 1}`}>Remove</Button>
                    </div>
                    {plan ? <p className="text-xs text-muted-foreground">{plan.providerName} ({plan.providerAccountId}) · {plan.region} · {plan.sku} · {plan.image ?? "provider default image"} · {plan.buildPlatform} · plan revision {plan.revision}</p> : null}
                  </div>
                );
              })}
              <div className="flex flex-wrap gap-2">
                <Button size="sm" variant="outline" disabled={draft.length >= 8} onClick={() => change([...draft, { key: ++counter.current, name: "", planId: "", count: "1" }])}>Add placement</Button>
                <Button size="sm" variant="outline" disabled={catalog.loading || (!draft.length && !saved.placements.length)} onClick={prepare}>Review placements</Button>
              </div>
              {review ? (
                <div className="grid gap-2 rounded-md border p-3 text-sm">
                  <p>Desired regional servers: {saved.placements.reduce((sum, row) => sum + row.desiredCount, 0)} → {review.placements.reduce((sum, row) => sum + row.desiredCount, 0)}.</p>
                  {review.placements.length === 0 ? <p>Clearing placements is only supported before regional targets have been created.</p> : null}
                  {review.removals.map(row => <p key={row.name}>Requested removal: {row.name}, {row.count} server(s) from the previous configuration.</p>)}
                  <label className="flex items-start gap-2">
                    <input type="checkbox" checked={cost} onChange={event => setCost(event.target.checked)} />
                    I acknowledge separate VPS and Cloudflare charges. This saves desired state only and does not authorize spending.
                  </label>
                  {review.removals.length > 0 ? (
                    <label className="flex items-start gap-2">
                      <input type="checkbox" checked={removal} onChange={event => setRemoval(event.target.checked)} />
                      I confirm the requested removals.
                    </label>
                  ) : null}
                  <Button size="sm" className="justify-self-start" disabled={saving || !cost || review.removals.length > 0 && !removal} onClick={() => void save()}>
                    {saving ? "Saving…" : "Save desired placements"}
                  </Button>
                </div>
              ) : null}
            </fieldset>
          ) : null}
        </>
      ) : null}
      {error && !saved ? <Button size="sm" variant="outline" className="justify-self-start" onClick={() => {
        setSaved(undefined);
        setError(undefined);
        setReview(undefined);
        setReload(value => value + 1);
      }}>Reload placements</Button> : null}
    </section>
  );
}
