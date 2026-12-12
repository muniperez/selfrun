import { useEffect, useState } from "react";
import { useNavigate } from "react-router-dom";
import { Search } from "lucide-react";
import { Button } from "@/components/ui/button";
import { Command, CommandDialog, CommandGroup, CommandInput, CommandItem, CommandList } from "@/components/ui/command";
import { resourceSearchPath, searchResources, type ResourceSearchResult } from "@/api/searchApi";
import { useAuth } from "../auth/AuthProvider";

export function ResourceSearch() {
  const { selectedOrganization } = useAuth();
  // Remount the dialog's state and abort its effect before exposing a new scope.
  return <ScopedResourceSearch key={selectedOrganization?.id ?? "none"} organizationId={selectedOrganization?.id} />;
}

function ScopedResourceSearch({ organizationId }: { organizationId?: string }) {
  const navigate = useNavigate();
  const [open, setOpen] = useState(false);
  const [query, setQuery] = useState("");
  const [results, setResults] = useState<ResourceSearchResult[]>([]);
  const [status, setStatus] = useState<"idle" | "loading" | "ready" | "error">("idle");
  const [retry, setRetry] = useState(0);
  const mac = typeof navigator !== "undefined" && /Mac|iPhone|iPad/.test(navigator.platform);

  useEffect(() => {
    function shortcut(event: KeyboardEvent) {
      const target = event.target;
      if (target instanceof HTMLElement && target.closest("input, textarea, select, [contenteditable]:not([contenteditable='false']), [role='textbox']")) return;
      if (event.key.toLowerCase() === "k" && (mac ? event.metaKey : event.ctrlKey) && !event.altKey && !event.shiftKey) {
        event.preventDefault();
        setOpen((value) => !value);
      }
    }
    document.addEventListener("keydown", shortcut);
    return () => document.removeEventListener("keydown", shortcut);
  }, [mac]);

  useEffect(() => {
    setResults([]);
    setStatus("idle");
    const term = query.trim();
    if (!open || !organizationId || !term) return;
    const controller = new AbortController();
    setStatus("loading");
    const timer = window.setTimeout(() => {
      searchResources(organizationId, term, controller.signal).then((next) => {
        if (controller.signal.aborted) return;
        setResults(next);
        setStatus("ready");
      }).catch(() => {
        if (!controller.signal.aborted) setStatus("error");
      });
    }, 250);
    return () => {
      window.clearTimeout(timer);
      controller.abort();
    };
  }, [open, organizationId, query, retry]);

  function changeQuery(value: string) {
    // Clear synchronously so Enter cannot select the previous query's results.
    setResults([]);
    setStatus(value.trim() ? "loading" : "idle");
    setQuery(value);
  }

  return (
    <>
      <Button variant="outline" className="ml-auto h-9 min-w-0 w-full max-w-sm justify-start gap-2 text-muted-foreground" disabled={!organizationId} onClick={() => setOpen(true)} aria-label="Search resources" aria-keyshortcuts={mac ? "Meta+K" : "Control+K"}>
        <Search className="h-4 w-4 shrink-0" />
        <span className="truncate">Search resources…</span>
        <kbd className="ml-auto hidden shrink-0 text-xs sm:inline">{mac ? "⌘" : "Ctrl+"}K</kbd>
      </Button>
      <CommandDialog open={open} onOpenChange={setOpen}>
        <Command shouldFilter={false}>
          <CommandInput value={query} onValueChange={changeQuery} maxLength={100} placeholder="Search apps, environments, services…" aria-label="Search apps, environments and services" />
          <CommandList aria-busy={status === "loading"}>
            {status === "idle" && <p role="status" className="p-6 text-center text-sm text-muted-foreground">Type a resource name to search this workspace.</p>}
            {status === "loading" && <p role="status" className="p-6 text-center text-sm">Searching…</p>}
            {status === "error" && (
              <div className="p-4 text-center">
                <p role="alert" className="mb-2 text-sm">Search is unavailable. Try again.</p>
                <Button variant="outline" size="sm" onClick={() => setRetry((value) => value + 1)}>Retry search</Button>
              </div>
            )}
            {status === "ready" && results.length === 0 && <p role="status" className="p-6 text-center text-sm">No matching resources.</p>}
            {(["app", "environment", "service"] as const).map((type) => {
              const items = results.filter((item) => item.type === type);
              return items.length ? (
                <CommandGroup key={type} heading={{ app: "Apps", environment: "Environments", service: "Services" }[type]}>
                  {items.map((item) => (
                    <CommandItem key={`${type}:${item.id}`} value={`${type}:${item.id}`} onSelect={() => {
                      setOpen(false);
                      setQuery("");
                      setResults([]);
                      navigate(resourceSearchPath(item));
                    }}>
                      <div className="min-w-0">
                        <div className="truncate font-medium">{item.name}</div>
                        <div className="truncate text-xs text-muted-foreground">
                          {type === "app" ? `App · ${item.applicationId}` : `${item.applicationName} · ${item.applicationId}`}
                          {type === "service" ? ` / ${item.environmentName}` : ""}
                        </div>
                      </div>
                    </CommandItem>
                  ))}
                </CommandGroup>
              ) : null;
            })}
          </CommandList>
        </Command>
      </CommandDialog>
    </>
  );
}
