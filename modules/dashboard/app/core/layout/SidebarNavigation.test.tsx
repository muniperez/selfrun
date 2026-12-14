import { cleanup, fireEvent, render, screen, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { MemoryRouter } from "react-router-dom";
import { AuthContext } from "../auth/AuthProvider";
import { SidebarNavigation } from "./SidebarNavigation";

const logout = vi.fn();

afterEach(() => {
  cleanup();
  vi.clearAllMocks();
});

describe("SidebarNavigation", () => {
  it("opens the footer user menu and signs out", async () => {
    render(
      <AuthContext.Provider
        value={{
          status: "authenticated",
          capabilities: { password: true, google: false, emailRecovery: false, bootstrapState: "ready" },
          session: null,
          logout,
          refreshSession: async () => {},
          selectOrganization: () => false,
          profile: {
            id: "user-1",
            email: "muni@example.test",
            displayName: "Example Developer",
            organizations: [],
          },
          selectedOrganization: { id: "org-1", name: "MuniVentures" } as never,
          profileError: null,
          refreshProfile: async () => {},
        }}
      >
        <MemoryRouter initialEntries={["/apps"]}>
          <SidebarNavigation onNavigate={() => {}} />
        </MemoryRouter>
      </AuthContext.Provider>,
    );

    expect(screen.getByRole("button", { name: /Selfrun.*MuniVentures/i })).toBeInTheDocument();
    expect(screen.getByText("Platform")).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Apps" })).toHaveAttribute("aria-current", "page");
    const settings = screen.getByRole("link", { name: "Settings" });
    expect(settings).toHaveAttribute("href", "/settings/account");
    expect(screen.queryByRole("link", { name: "GitHub" })).not.toBeInTheDocument();
    expect(screen.queryByRole("link", { name: "API Keys" })).not.toBeInTheDocument();
    expect(within(screen.getByRole("navigation", { name: "Workspace administration" }))
      .getByRole("link", { name: "Team" })).toBeInTheDocument();
    const footer = screen.getByRole("navigation", { name: "Settings" }).parentElement!;
    expect(within(footer).getByRole("button", { name: /example developer.*muni@example.test/i })).toBeInTheDocument();
    expect(settings.compareDocumentPosition(within(footer).getByRole("button")) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    fireEvent.pointerDown(screen.getByRole("button", { name: /example developer.*muni@example.test/i }), {
      button: 0,
      ctrlKey: false,
    });
    expect(await screen.findByRole("menuitem", { name: "Source code" })).toBeInTheDocument();
    expect(screen.queryByRole("menuitem", { name: "Settings" })).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole("menuitem", { name: "Log out" }));

    expect(logout).toHaveBeenCalledOnce();
  });
});
