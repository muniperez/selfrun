import { act, cleanup, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { searchResources, type ResourceSearchResult } from "@/api/searchApi";
import { ResourceSearch } from "./ResourceSearch";

const state = vi.hoisted(() => ({ organization: { id: "org", name: "Workspace" }, navigate: vi.fn() }));
vi.mock("../auth/AuthProvider", () => ({ useAuth: () => ({ selectedOrganization: state.organization }) }));
vi.mock("react-router-dom", () => ({ useNavigate: () => state.navigate }));
vi.mock("@/api/searchApi", async (original) => ({ ...await original<object>(), searchResources: vi.fn() }));

const app: ResourceSearchResult = {
  type: "app", id: "app", name: "Shop", applicationId: "app", applicationName: "Shop",
  environmentId: null, environmentName: null, serviceName: null,
};
const environment: ResourceSearchResult = {
  ...app, type: "environment", id: "env", name: "production", environmentId: "env", environmentName: "production",
};
const service: ResourceSearchResult = {
  ...environment, type: "service", id: "env/web api", name: "web api", serviceName: "web api",
};

beforeEach(() => {
  state.organization = { id: "org", name: "Workspace" };
  vi.useFakeTimers();
  vi.stubGlobal("ResizeObserver", class { observe() {} unobserve() {} disconnect() {} });
  vi.mocked(searchResources).mockResolvedValue([]);
});
afterEach(() => {
  cleanup();
  vi.useRealTimers();
  vi.unstubAllGlobals();
  vi.clearAllMocks();
});

function open() {
  fireEvent.click(screen.getByRole("button", { name: "Search resources" }));
  return screen.getByRole("combobox");
}
async function type(input: HTMLElement, text: string) {
  fireEvent.change(input, { target: { value: text } });
  await act(async () => { await vi.advanceTimersByTimeAsync(250); });
}

describe("ResourceSearch", () => {
  it.each([
    [app, "/apps/app"],
    [environment, "/apps/app/environments/env/overview"],
    [service, "/apps/app/environments/env/services?service=web+api"],
  ])("opens the selected resource's exact destination", async (result, path) => {
    vi.mocked(searchResources).mockResolvedValue([result]);
    render(<ResourceSearch />);
    const input = open();
    await type(input, "shop");
    expect(screen.getByRole("option")).toHaveTextContent(result.name);
    fireEvent.keyDown(input, { key: "Enter" });
    expect(state.navigate).toHaveBeenCalledWith(path);
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
  });

  it("groups duplicate names with parent context and supports Arrow/Enter/Escape", async () => {
    vi.mocked(searchResources).mockResolvedValue([app, environment, service]);
    render(<ResourceSearch />);
    const input = open();
    await type(input, "web");
    expect(screen.getByText("Apps")).toBeInTheDocument();
    expect(screen.getByText("Environments")).toBeInTheDocument();
    expect(screen.getByText("Services")).toBeInTheDocument();
    expect(screen.getByText("Shop · app / production")).toBeInTheDocument();
    fireEvent.keyDown(input, { key: "ArrowDown" });
    expect(screen.getByRole("option", { name: /production Shop/ })).toHaveAttribute("aria-selected", "true");
    fireEvent.keyDown(input, { key: "ArrowDown" });
    fireEvent.keyDown(input, { key: "ArrowUp" });
    fireEvent.keyDown(input, { key: "Enter" });
    expect(state.navigate).toHaveBeenCalledWith("/apps/app/environments/env/overview");
    open();
    fireEvent.keyDown(screen.getByRole("dialog"), { key: "Escape" });
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
  });

  it("debounces, aborts and ignores stale responses even when the transport ignores abort", async () => {
    let finishOld!: (results: ResourceSearchResult[]) => void;
    vi.mocked(searchResources).mockImplementationOnce(() => new Promise((resolve) => { finishOld = resolve; }))
      .mockResolvedValueOnce([service]);
    render(<ResourceSearch />);
    const input = open();
    fireEvent.change(input, { target: { value: "sh" } });
    fireEvent.change(input, { target: { value: "shop" } });
    expect(searchResources).not.toHaveBeenCalled();
    expect(screen.getByRole("status")).toHaveTextContent("Searching");
    await act(async () => { await vi.advanceTimersByTimeAsync(250); });
    const oldSignal = vi.mocked(searchResources).mock.calls[0][2]!;
    await type(input, "web");
    expect(oldSignal.aborted).toBe(true);
    await act(async () => finishOld([app]));
    expect(screen.queryByRole("option", { name: /Shop App/ })).not.toBeInTheDocument();
    expect(screen.getByRole("option")).toHaveTextContent("web api");
    fireEvent.change(input, { target: { value: "new" } });
    fireEvent.keyDown(input, { key: "Enter" });
    expect(state.navigate).not.toHaveBeenCalled();
  });

  it("clears scoped results and aborts pending requests when organization changes", async () => {
    let finish!: (results: ResourceSearchResult[]) => void;
    vi.mocked(searchResources).mockImplementationOnce(() => new Promise((resolve) => { finish = resolve; }));
    const view = render(<ResourceSearch />);
    await type(open(), "shop");
    const signal = vi.mocked(searchResources).mock.calls[0][2]!;
    state.organization = { id: "other", name: "Other" };
    view.rerender(<ResourceSearch />);
    expect(signal.aborted).toBe(true);
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    await act(async () => finish([app]));
    expect(open()).toHaveValue("");
    expect(screen.queryByRole("option")).not.toBeInTheDocument();
    await type(screen.getByRole("combobox"), "shop");
    expect(searchResources).toHaveBeenLastCalledWith("other", "shop", expect.any(AbortSignal));
  });

  it("shows empty and retryable error states without exposing transport details", async () => {
    vi.mocked(searchResources).mockRejectedValueOnce(new Error("private detail")).mockResolvedValueOnce([]);
    render(<ResourceSearch />);
    await type(open(), "shop");
    expect(screen.getByRole("alert")).toHaveTextContent("Search is unavailable");
    expect(screen.queryByText("private detail")).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Retry search" }));
    await act(async () => { await vi.advanceTimersByTimeAsync(250); });
    expect(screen.getByRole("status")).toHaveTextContent("No matching resources");
  });

  it("uses a platform shortcut without hijacking editable fields", () => {
    render(<ResourceSearch />);
    fireEvent.keyDown(document.body, { key: "k", ctrlKey: true });
    expect(screen.getByRole("dialog")).toBeInTheDocument();
    fireEvent.keyDown(screen.getByRole("combobox"), { key: "Escape" });
    const input = document.createElement("input");
    document.body.append(input);
    fireEvent.keyDown(input, { key: "k", ctrlKey: true });
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    input.remove();
    const editor = document.createElement("div");
    editor.setAttribute("contenteditable", "true");
    document.body.append(editor);
    fireEvent.keyDown(editor, { key: "k", ctrlKey: true });
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    editor.remove();
  });
});
