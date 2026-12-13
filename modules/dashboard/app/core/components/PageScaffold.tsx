import type { ReactNode } from "react";
import { PageNavigation, type BackDestination, type BreadcrumbItem } from "./PageNavigation";

export type { BreadcrumbItem } from "./PageNavigation";

export function PageScaffold({
  title,
  actions,
  header,
  breadcrumbs,
  backTo,
  children
}: {
  title: string;
  actions?: ReactNode;
  header?: ReactNode;
  breadcrumbs?: BreadcrumbItem[];
  backTo?: BackDestination | null;
  children: ReactNode;
}) {
  return (
    <div className="space-y-4">
      <PageNavigation breadcrumbs={breadcrumbs?.length ? breadcrumbs : [{ label: title }]} backTo={backTo} />
      {header ?? (
        <div className="flex flex-wrap items-center justify-between gap-3">
          <h1 className="text-2xl font-medium tracking-tight">{title}</h1>
          {actions ? <div className="flex items-center gap-2">{actions}</div> : null}
        </div>
      )}
      {children}
    </div>
  );
}
