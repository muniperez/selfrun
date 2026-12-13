import { Fragment } from "react";
import { ArrowLeft } from "lucide-react";
import { Link } from "react-router-dom";
import { Button } from "@/components/ui/button";
import {
  Breadcrumb,
  BreadcrumbItem as BreadcrumbListItem,
  BreadcrumbLink,
  BreadcrumbList,
  BreadcrumbPage,
  BreadcrumbSeparator,
} from "@/components/ui/breadcrumb";

export type BreadcrumbItem = {
  label: string;
  to?: string;
};

export type BackDestination = {
  to: string;
  label: string;
};

export function PageBackButton({ destination }: { destination?: BackDestination | null }) {
  return destination ? (
    <Button asChild variant="ghost" size="sm" className="shrink-0">
      <Link to={destination.to} aria-label={`Back to ${destination.label}`}>
        <ArrowLeft aria-hidden="true" />
        Back
      </Link>
    </Button>
  ) : (
    <Button variant="ghost" size="sm" className="shrink-0" disabled aria-label="Back (no parent page)">
      <ArrowLeft aria-hidden="true" />
      Back
    </Button>
  );
}

export function PageNavigation({ breadcrumbs, backTo }: {
  breadcrumbs: BreadcrumbItem[];
  /** Omit to use the closest linked ancestor; null disables back on a root page. */
  backTo?: BackDestination | null;
}) {
  const parent = breadcrumbs.slice(0, -1).reverse().find((item) => item.to);
  const destination = backTo === undefined && parent?.to ? { to: parent.to, label: parent.label } : backTo;

  return (
    <div className="flex min-w-0 flex-wrap items-center gap-x-3 gap-y-2">
      <PageBackButton destination={destination} />
      <Breadcrumb className="min-w-0 max-w-full">
        <BreadcrumbList>
          {breadcrumbs.map((item, index) => (
            <Fragment key={`${item.label}-${index}`}>
              {index > 0 ? <BreadcrumbSeparator>/</BreadcrumbSeparator> : null}
              <BreadcrumbListItem className="max-w-full">
                {index === breadcrumbs.length - 1 ? (
                  <BreadcrumbPage className="min-w-0 [overflow-wrap:anywhere]">{item.label}</BreadcrumbPage>
                ) : item.to ? (
                  <BreadcrumbLink asChild className="min-w-0 [overflow-wrap:anywhere]">
                    <Link to={item.to}>{item.label}</Link>
                  </BreadcrumbLink>
                ) : (
                  <span className="min-w-0 [overflow-wrap:anywhere]">{item.label}</span>
                )}
              </BreadcrumbListItem>
            </Fragment>
          ))}
        </BreadcrumbList>
      </Breadcrumb>
    </div>
  );
}
