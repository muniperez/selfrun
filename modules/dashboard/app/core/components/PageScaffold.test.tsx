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

  it("shows no back control on a top-level sidebar page and preserves actions and content", () => {
    render(<MemoryRouter initialEntries={["/apps"]}>
      <PageScaffold title="Apps" actions={<button>Create app</button>}><p>App collection</p></PageScaffold>
    </MemoryRouter>);
    expect(screen.queryByText("Back")).not.toBeInTheDocument();
    expect(within(screen.getByRole("navigation", { name: "Breadcrumb" })).getByText("Apps")).toHaveAttribute("aria-current", "page");
    expect(screen.getByRole("heading", { name: "Apps" })).toBeVisible();
    expect(screen.getByRole("button", { name: "Create app" })).toBeVisible();
    expect(screen.getByText("App collection")).toBeVisible();
  });

  it("does not invent a destination for settings grouping labels", () => {
    render(<MemoryRouter initialEntries={["/settings/team"]}>
      <PageScaffold title="Team" breadcrumbs={[{ label: "Settings" }, { label: "Team" }]}><p>Memberships</p></PageScaffold>
    </MemoryRouter>);
    expect(screen.queryByText("Back")).not.toBeInTheDocument();
    const breadcrumb = screen.getByRole("navigation", { name: "Breadcrumb" });
    expect(within(breadcrumb).queryByRole("link", { name: "Settings" })).not.toBeInTheDocument();
    expect(within(breadcrumb).getByText("Team")).toHaveAttribute("aria-current", "page");
    expect(breadcrumb.querySelector("a")).toBeNull();
  });

  it.each([
    ["/settings/account", [{ label: "Settings" }]],
    ["/settings/github", [{ label: "Settings", to: "/settings/account" }, { label: "GitHub" }]],
    ["/settings/api-keys", [{ label: "Settings", to: "/settings/account" }, { label: "API Keys" }]],
    ["/deployments", [{ label: "Deployments" }]],
    ["/getting-started", [{ label: "Apps", to: "/apps" }, { label: "Provider and plan guide" }]],
  ])("shows no back control on top-level page %s even with a linked ancestor", (path, breadcrumbs) => {
    render(<MemoryRouter initialEntries={[path]}>
      <PageScaffold title="Page" breadcrumbs={breadcrumbs}><p>Content</p></PageScaffold>
    </MemoryRouter>);
    expect(screen.queryByText("Back")).not.toBeInTheDocument();
    expect(screen.queryByRole("link", { name: /^Back to / })).not.toBeInTheDocument();
  });

  it("goes back to the parent collection from a nested detail page", async () => {
    const router = createMemoryRouter([
      { path: "/deployments", element: <h1>Deployment list</h1> },
      {
        path: "/deployments/:deploymentNumber",
        element: (
          <PageScaffold title="Deployment 7" breadcrumbs={[{ label: "Deployments", to: "/deployments" }, { label: "Deployment 7" }]}>
            <p>Logs</p>
          </PageScaffold>
        ),
      },
    ], { initialEntries: ["/deployments/7"] });
    render(<RouterProvider router={router} />);

    const back = screen.getByRole("link", { name: "Back to Deployments" });
    expect(back).toHaveAttribute("href", "/deployments");
    fireEvent.click(back);
    expect(await screen.findByRole("heading", { name: "Deployment list" })).toBeVisible();
    expect(router.state.location.pathname).toBe("/deployments");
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

  it("can explicitly hide back for a linked parent", () => {
    render(<MemoryRouter initialEntries={["/plans/accounts"]}>
      <PageScaffold title="Plans" backTo={null} breadcrumbs={[{ label: "Apps", to: "/apps" }, { label: "Plans" }]}>
        <p>Plan collection</p>
      </PageScaffold>
    </MemoryRouter>);
    expect(screen.queryByText("Back")).not.toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Apps" })).toHaveAttribute("href", "/apps");
  });
});
