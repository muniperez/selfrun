import { cleanup, fireEvent, render, screen, within } from "@testing-library/react";
import { createMemoryRouter, MemoryRouter, RouterProvider } from "react-router-dom";
import { afterEach, describe, expect, it } from "vitest";
import { PageScaffold } from "./PageScaffold";

afterEach(cleanup);

describe("PageScaffold navigation", () => {
  it("links ancestors and goes to the nearest known parent from a direct deep link, not previous history", async () => {
    const appPath = "/apps/app-1";
    const router = createMemoryRouter([
      { path: "/sign-in", element: <p>Outside product navigation</p> },
      { path: appPath, element: <h1>App landing</h1> },
      {
        path: `${appPath}/environments/env-1/services`,
        element: (
          <PageScaffold title="Production" breadcrumbs={[
            { label: "Apps", to: "/apps" },
            { label: "Example app", to: appPath },
            { label: "Production", to: "/must-not-link-current-page" },
          ]}>
            <p>Services</p>
          </PageScaffold>
        ),
      },
    ], { initialEntries: ["/sign-in", `${appPath}/environments/env-1/services`], initialIndex: 1 });
    render(<RouterProvider router={router} />);

    const breadcrumb = screen.getByRole("navigation", { name: "Breadcrumb" });
    expect(within(breadcrumb).getByRole("link", { name: "Apps" })).toHaveAttribute("href", "/apps");
    expect(within(breadcrumb).getByRole("link", { name: "Example app" })).toHaveAttribute("href", appPath);
    const current = within(breadcrumb).getByText("Production");
    expect(current).toHaveAttribute("aria-current", "page");
    expect(current).not.toHaveAttribute("href");
    expect(breadcrumb.querySelectorAll('[aria-current="page"]')).toHaveLength(1);

    fireEvent.click(screen.getByRole("link", { name: "Back to Example app" }));
    expect(await screen.findByRole("heading", { name: "App landing" })).toBeVisible();
    expect(router.state.location.pathname).toBe(appPath);
  });

  it("keeps root navigation with a disabled back button and preserves actions and content", () => {
    render(<MemoryRouter>
      <PageScaffold title="Apps" actions={<button>Create app</button>}><p>App collection</p></PageScaffold>
    </MemoryRouter>);
    expect(screen.getByRole("button", { name: "Back (no parent page)" })).toBeDisabled();
    expect(within(screen.getByRole("navigation", { name: "Breadcrumb" })).getByText("Apps")).toHaveAttribute("aria-current", "page");
    expect(screen.getByRole("heading", { name: "Apps" })).toBeVisible();
    expect(screen.getByRole("button", { name: "Create app" })).toBeVisible();
    expect(screen.getByText("App collection")).toBeVisible();
  });

  it("does not invent a destination for settings grouping labels", () => {
    render(<MemoryRouter>
      <PageScaffold title="Team" breadcrumbs={[{ label: "Settings" }, { label: "Team" }]}><p>Memberships</p></PageScaffold>
    </MemoryRouter>);
    expect(screen.getByRole("button", { name: "Back (no parent page)" })).toBeDisabled();
    const breadcrumb = screen.getByRole("navigation", { name: "Breadcrumb" });
    expect(within(breadcrumb).queryByRole("link", { name: "Settings" })).not.toBeInTheDocument();
    expect(within(breadcrumb).getByText("Team")).toHaveAttribute("aria-current", "page");
    expect(breadcrumb.querySelector("a")).toBeNull();
  });

  it("allows an explicit parent override without replacing a custom header", () => {
    render(<MemoryRouter>
      <PageScaffold title="Deployment" breadcrumbs={[{ label: "Deployment" }]}
        backTo={{ to: "/deployments", label: "Deployments" }}
        header={<div><h1>Custom deployment header</h1><button>Refresh deployment</button></div>}>
        <p>Logs</p>
      </PageScaffold>
    </MemoryRouter>);
    expect(screen.getByRole("link", { name: "Back to Deployments" })).toHaveAttribute("href", "/deployments");
    expect(screen.getByRole("heading", { name: "Custom deployment header" })).toBeVisible();
    expect(screen.getByRole("button", { name: "Refresh deployment" })).toBeVisible();
    expect(screen.queryByRole("heading", { name: "Deployment" })).not.toBeInTheDocument();
  });

  it("can explicitly disable a linked parent on a root-like page", () => {
    render(<MemoryRouter>
      <PageScaffold title="Plans" backTo={null} breadcrumbs={[{ label: "Apps", to: "/apps" }, { label: "Plans" }]}>
        <p>Plan collection</p>
      </PageScaffold>
    </MemoryRouter>);
    expect(screen.getByRole("button", { name: "Back (no parent page)" })).toBeDisabled();
    expect(screen.queryByRole("link", { name: /^Back to / })).not.toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Apps" })).toHaveAttribute("href", "/apps");
  });
});
