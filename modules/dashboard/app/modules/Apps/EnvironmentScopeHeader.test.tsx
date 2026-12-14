import { act, cleanup, fireEvent, render, screen } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { appsFixtureApplications } from "@/api/applicationsFixtures";
import type { Application, EnvironmentSleep } from "@/models/application";
import { EnvironmentScopeHeader } from "./EnvironmentScopeHeader";

const [fixture] = appsFixtureApplications();

function application(id: string, count: number): Application {
  return {
    ...fixture,
    id,
    name: id,
    environments: Array.from({ length: count }, (_, i) => ({
      ...fixture.environments[0],
      id: `env-${i}`,
      name: `Environment ${i}`,
      applicationId: id,
      kind: i === 1 ? "preview" : "persistent",
    })),
  };
}

function header(app: Application, selectedPower?: EnvironmentSleep["state"]) {
  const environment = { ...app.environments[0], sleep: selectedPower ? { state: selectedPower } as EnvironmentSleep : undefined };
  return <MemoryRouter>
    <EnvironmentScopeHeader application={app} environment={environment} currentTab="overview"
      loading={false} refreshing={false} onSwitch={vi.fn()} onRefresh={vi.fn()} />
  </MemoryRouter>;
}

function openPicker(app: Application) {
  fireEvent.click(screen.getByRole("combobox", { name: `Environment for ${app.name}` }));
}

function jsonResponse(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe("environment picker power hints", () => {
  it.each([0, 1, 20])("uses no detail requests for %i missing hints", async (missing) => {
    const app = application("demo", missing || 1);
    const fetch = vi.fn<(url: string, init: RequestInit) => Promise<Response>>().mockImplementation(async () =>
      jsonResponse(app.environments.map((env, i) => ({ environmentId: env.id, state: i === 0 ? "asleep" : i === 1 ? "waking" : "awake" }))));
    vi.stubGlobal("fetch", fetch);
    render(header(app, missing === 0 ? "asleep" : undefined));

    expect(fetch).not.toHaveBeenCalled();
    openPicker(app);
    expect(await screen.findByRole("option", { name: /Environment 0.*Asleep/ })).toBeInTheDocument();
    if (missing === 20) {
      expect(screen.getByText("Previews")).toBeInTheDocument();
      expect(screen.getByRole("option", { name: /Environment 1.*Waking/ })).toBeInTheDocument();
      expect(screen.getByRole("option", { name: /Environment 2.*Running/ })).toBeInTheDocument();
    }

    fireEvent.keyDown(screen.getByRole("listbox"), { key: "Escape" });
    openPicker(app);
    expect(screen.getByRole("listbox")).toBeInTheDocument();
    const requests = fetch.mock.calls.map(([url, init]) => [init.method, new URL(url).pathname]);
    expect(requests).toEqual(missing === 0 ? [] : [["GET", "/api/apps/demo/environment-power-summary"]]);
  });

  it("replaces power hints on app switch and ignores a late previous response", async () => {
    const first = application("first", 1);
    const second = application("second", 1);
    let finishFirst!: (response: Response) => void;
    const fetch = vi.fn<(url: string, init: RequestInit) => Promise<Response>>()
      .mockImplementationOnce(() => new Promise(resolve => { finishFirst = resolve; }))
      .mockResolvedValueOnce(jsonResponse([{ environmentId: "env-0", state: "waking" }]));
    vi.stubGlobal("fetch", fetch);
    const { rerender } = render(header(first));
    openPicker(first);
    expect(screen.getByText("Checking environment sleep status…")).toBeInTheDocument();

    rerender(header(second));
    expect(fetch.mock.calls[0][1].signal?.aborted).toBe(true);
    openPicker(second);
    expect(await screen.findByRole("option", { name: /Environment 0.*Waking/ })).toBeInTheDocument();
    await act(async () => { finishFirst(jsonResponse([{ environmentId: "env-0", state: "asleep" }])); });
    expect(screen.getByRole("option", { name: /Environment 0.*Waking/ })).toBeInTheDocument();
    expect(screen.queryByText("Asleep")).not.toBeInTheDocument();
    expect(fetch.mock.calls.map(([url]) => new URL(url).pathname)).toEqual([
      "/api/apps/first/environment-power-summary",
      "/api/apps/second/environment-power-summary",
    ]);
  });

  it.each([200, 500])("keeps unknown power distinct from awake on summary status %i", async (status) => {
    const app = application("demo", 2);
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(jsonResponse(status === 200 ? [] : { error: "unavailable" }, status)));
    render(header(app, "asleep"));
    openPicker(app);

    expect(await screen.findByText("Sleep status could not be loaded for Environment 1.")).toBeInTheDocument();
    expect(screen.getByRole("option", { name: /Environment 1.*Running.*Sleep status unavailable/ })).toBeInTheDocument();
    expect(screen.getByRole("option", { name: /Environment 0.*Asleep/ })).toBeInTheDocument();
  });
});

describe("environment header refresh", () => {
  function renderHeader(refreshing: boolean, onRefresh = vi.fn()) {
    const app = { ...application("demo", 1), name: "Munipages control" };
    render(<MemoryRouter>
      <EnvironmentScopeHeader application={app} environment={app.environments[0]} currentTab="overview"
        loading={false} refreshing={refreshing} onSwitch={vi.fn()} onRefresh={onRefresh} />
    </MemoryRouter>);
    return screen.getByRole("button", { name: "Refresh Munipages control" });
  }

  it("renders an icon button with an accessible name and calls the handler", () => {
    const onRefresh = vi.fn();
    const button = renderHeader(false, onRefresh);
    expect(button).toHaveTextContent("");
    expect(button.querySelector("svg")).not.toHaveClass("animate-spin");
    expect(screen.queryByText(/Refresh/)).not.toBeInTheDocument();
    fireEvent.click(button);
    expect(onRefresh).toHaveBeenCalledOnce();
  });

  it("spins and disables while refreshing", () => {
    const button = renderHeader(true);
    expect(button).toBeDisabled();
    expect(button.querySelector("svg")).toHaveClass("animate-spin");
    expect(screen.queryByText("Refreshing…")).not.toBeInTheDocument();
  });
});
