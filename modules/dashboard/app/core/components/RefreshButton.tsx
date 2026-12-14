import { useRef, useState } from "react";
import { RefreshCw } from "lucide-react";
import { Button } from "@/components/ui/button";
import {
  Tooltip,
  TooltipContent,
  TooltipProvider,
  TooltipTrigger,
} from "@/components/ui/tooltip";
import { cn } from "@/lib/utils";

type Props = {
  /** Descriptive action text used for the accessible name and tooltip. */
  label: string;
  onRefresh: () => void | Promise<unknown>;
  /** External busy state, such as a parent-owned request in flight. */
  loading?: boolean;
  disabled?: boolean;
  variant?: "outline" | "ghost";
  className?: string;
};

export function RefreshButton({
  label,
  onRefresh,
  loading = false,
  disabled = false,
  variant = "outline",
  className,
}: Props) {
  const refreshingRef = useRef(false);
  const [refreshing, setRefreshing] = useState(false);
  const busy = loading || refreshing;

  async function refresh() {
    if (busy || refreshingRef.current) return;
    refreshingRef.current = true;
    setRefreshing(true);
    try {
      await onRefresh();
    } finally {
      refreshingRef.current = false;
      setRefreshing(false);
    }
  }

  return (
    <TooltipProvider delayDuration={300}>
      <Tooltip>
        <TooltipTrigger asChild>
          <Button
            type="button"
            variant={variant}
            size="icon"
            className={className}
            aria-label={label}
            aria-busy={busy || undefined}
            disabled={busy || disabled}
            onClick={() => void refresh()}
          >
            <RefreshCw
              aria-hidden="true"
              className={cn("h-4 w-4", busy && "animate-spin")}
            />
          </Button>
        </TooltipTrigger>
        <TooltipContent>{label}</TooltipContent>
      </Tooltip>
    </TooltipProvider>
  );
}
