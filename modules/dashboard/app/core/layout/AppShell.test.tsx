import { cleanup, fireEvent, render, screen, within } from "@testing-library/react";
import { MemoryRouter, Route, Routes, Link } from "react-router-dom";
import { afterEach, expect, it, vi } from "vitest";
import { AppShell } from "./AppShell";

vi.mock("../auth/AuthProvider", () => ({
  useAuth: () => ({ status: "authenticated", selectedOrganization: { id: "org" } }),
}));
vi.mock("./SidebarNavigation", () => ({
  SidebarNavigation: ({ onNavigate }: { onNavigate: () => void }) => <button onClick={onNavigate}>Navigate</button>,
}));
afterEach(cleanup);

it("keeps search across authenticated routes and preserves the mobile navigation sheet", () => {
  render(
    <MemoryRouter initialEntries={["/apps"]}>
      <Routes>
        <Route element={<AppShell />}>
          <Route path="/apps" element={<Link to="/plans">Open plans</Link>} />
          <Route path="/plans" element={<h1>Plans page</h1>} />
        </Route>
      </Routes>
    </MemoryRouter>,
  );
  const search = screen.getByRole("button", { name: "Search resources" });
  fireEvent.click(screen.getByRole("link", { name: "Open plans" }));
  expect(screen.getByRole("heading", { name: "Plans page" })).toBeInTheDocument();
  expect(screen.getByRole("button", { name: "Search resources" })).toBe(search);
  fireEvent.click(screen.getByRole("button", { name: "Open navigation" }));
  const sheet = screen.getByRole("dialog", { name: "Navigation" });
  fireEvent.click(within(sheet).getByRole("button", { name: "Navigate" }));
  expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
  expect(search).toBeInTheDocument();
});
