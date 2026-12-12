import { afterEach, expect, it, vi } from "vitest";
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import { createMemoryRouter, RouterProvider } from "react-router-dom";
import { AuthContext } from "./core/auth/AuthProvider";
import { routes } from "./routes";
import { authFixture } from "./test/accountFixtures";

const chunks = vi.hoisted(() => {
  let resolveDeployment!: () => void;
  const deployment = new Promise<void>(resolve => { resolveDeployment = resolve; });
  return { deployment, resolveDeployment, requestDeployment: vi.fn() };
});

vi.mock("./modules/Deployments/DeploymentDetailModule", async () => {
  chunks.requestDeployment();
  await chunks.deployment;
  return { DeploymentDetailModule: () => <h1>Deployment detail</h1> };
});
vi.mock("./modules/Auth/SignInModule", () => ({
  SignInModule: () => <h1>Sign in</h1>
}));
vi.mock("./modules/Auth/AccountFlowForm", () => ({
  AccountFlowForm: () => <p>Account form</p>
}));
vi.mock("./modules/Auth/SessionSettingsCard", () => ({
  SessionSettingsCard: () => <p>Active sessions</p>
}));
vi.mock("./modules/Databases/DatabaseDetailModule", () => {
  throw new Error("Failed to fetch dynamically imported module");
});

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

it("preserves an authenticated deep link through sign-in and only then requests its page", async () => {
  const path = "/deployments/20261110.1?organizationId=org-1";
  const router = createMemoryRouter(routes, { initialEntries: [path] });
  function dashboard(status: "authenticated" | "unauthenticated") {
    return (
      <AuthContext.Provider value={authFixture({ status })}>
        <RouterProvider router={router} />
      </AuthContext.Provider>
    );
  }
  const { rerender } = render(dashboard("unauthenticated"));
  expect(await screen.findByRole("heading", { name: "Sign in" })).toBeVisible();
  expect(router.state.location).toMatchObject({ pathname: "/sign-in", state: { from: path } });
  expect(chunks.requestDeployment).not.toHaveBeenCalled();

  rerender(dashboard("authenticated"));
  await waitFor(() => expect(chunks.requestDeployment).toHaveBeenCalledOnce());
  expect(screen.getByRole("status")).toHaveTextContent("Loading page");
  chunks.resolveDeployment();
  expect(await screen.findByRole("heading", { name: "Deployment detail" })).toBeVisible();
  expect(router.state.location).toMatchObject({ pathname: "/deployments/20261110.1", search: "?organizationId=org-1" });
});

it("offers to reload the dashboard when a page chunk fails to load", async () => {
  vi.spyOn(console, "error").mockImplementation(() => {});
  const router = createMemoryRouter(routes, { initialEntries: ["/databases/db-1"] });
  render(
    <AuthContext.Provider value={authFixture()}>
      <RouterProvider router={router} />
    </AuthContext.Provider>
  );
  expect(await screen.findByRole("button", { name: "Reload page" })).toBeVisible();
});

it("keeps account settings in the shared navigation row without inventing a settings landing", async () => {
  const router = createMemoryRouter(routes, { initialEntries: ["/settings/account"] });
  render(
    <AuthContext.Provider value={authFixture()}>
      <RouterProvider router={router} />
    </AuthContext.Provider>
  );
  expect(await screen.findByText("Active sessions")).toBeVisible();
  expect(screen.getByRole("heading", { name: "Account settings" })).toBeVisible();
  const breadcrumb = screen.getByRole("navigation", { name: "Breadcrumb" });
  expect(breadcrumb).toHaveTextContent("Settings/Account");
  expect(breadcrumb.querySelector('[aria-current="page"]')).toHaveTextContent("Account");
  expect(breadcrumb.querySelector("a")).toBeNull();
  expect(screen.getByRole("button", { name: "Back (no parent page)" })).toBeDisabled();
  expect(screen.getByText("Account form")).toBeVisible();
});
