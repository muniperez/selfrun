import { act, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { cleanup } from "@testing-library/react";
import { getEnvironment, sleepEnvironment, wakeEnvironment } from "@/api/applicationsApi";
import type { ApplicationEnvironment } from "@/models/application";
import { EnvironmentSleepStatus } from "./EnvironmentSleepStatus";

vi.mock("@/api/applicationsApi", () => ({
  getEnvironment: vi.fn(),
  sleepEnvironment: vi.fn(),
  wakeEnvironment: vi.fn(),
}));

const operation = {
  id: "op_1",
  kind: "wake" as const,
  status: "queued",
  step: null,
  trigger: "manual_dashboard",
};

function environment(state: string): ApplicationEnvironment {
  return {
    id: "env_1",
    applicationId: "app_1",
    organizationId: "org_1",
    name: "staging",
    kind: "persistent",
    runtimeSlug: "sample-staging",
    plan: "small",
    planId: null,
    database: "sqlite",
    sourceBranch: null,
    sourceEnvironmentId: null,
    deletionStatus: null,
    deletionError: null,
    placementLocked: false,
    domains: [],
    latestDeployment: null,
    runtimeObservation: {
      state: "running",
      connected: true,
      stale: false,
      observedAt: null,
      lastSeenAt: null,
      totalServices: 0,
      healthyServices: 0,
    },
    createdAt: "2026-11-28T12:00:00Z",
    updatedAt: "2026-11-28T12:00:00Z",
    sleep: {
      policy: { sleepAfterMinutes: 120, httpTrafficIsActivity: true, revision: 1 },
      state,
      stateChangedAt: "2026-11-28T18:04:00Z",
      lastActivityAt: "2026-11-28T16:00:00Z",
      lastHttpRequestAt: null,
      keepAwakeUntil: null,
      sleepsAt: "2099-01-01T18:40:00Z",
      policyEligible: true,
      policyIneligibleReason: null,
      manualSleepReady: true,
      manualSleepIneligibleReason: null,
      addressMode: "dynamic",
      retainedAddress: null,
      snapshot: { createdAt: "2026-11-28T18:04:00Z", sizeGb: 9.4, pendingPurge: false },
      operation: null,
      lastError: null,
    },
  };
}

describe("EnvironmentSleepStatus", () => {
  afterEach(() => {
    cleanup();
    vi.useRealTimers();
  });

  beforeEach(() => {
    vi.resetAllMocks();
    vi.mocked(getEnvironment).mockImplementation(async (applicationId, id) => ({ ...environment("sleeping"), applicationId, id }));
    vi.mocked(sleepEnvironment).mockResolvedValue({ operation: { ...operation, kind: "sleep" } });
    vi.mocked(wakeEnvironment).mockResolvedValue({ operation });
  });

  it("keeps polling unchanged running progress until asleep exposes Wake", async () => {
    vi.useFakeTimers();
    const sleeping = environment("sleeping");
    sleeping.sleep!.operation = { ...operation, kind: "sleep", status: "running" };
    vi.mocked(getEnvironment).mockResolvedValue(sleeping);
    const onRefresh = vi.fn().mockResolvedValue(undefined);
    const props = { applicationId: "app_1", applicationName: "Sample", onRefresh };
    const { rerender } = render(<EnvironmentSleepStatus {...props} environment={sleeping} />);

    for (let count = 1; count <= 3; count++) {
      await act(() => vi.advanceTimersByTimeAsync(3_000));
      expect(getEnvironment).toHaveBeenCalledTimes(count);
      expect(onRefresh).not.toHaveBeenCalled();
      rerender(<EnvironmentSleepStatus {...props} environment={{ ...sleeping }} />);
    }

    vi.mocked(getEnvironment).mockResolvedValueOnce(environment("asleep"));
    await act(() => vi.advanceTimersByTimeAsync(3_000));
    expect(screen.getByRole("button", { name: "Wake" })).toBeInTheDocument();
    await act(() => vi.advanceTimersByTimeAsync(12_000));
    expect(getEnvironment).toHaveBeenCalledTimes(4);
    expect(onRefresh).toHaveBeenCalledTimes(1);
  });

  it("waits for a slow status read and uses the latest full refresh callback on settle", async () => {
    vi.useFakeTimers();
    let finish!: (value: ApplicationEnvironment) => void;
    vi.mocked(getEnvironment).mockImplementationOnce(() => new Promise((resolve) => { finish = resolve; }));
    const onRefresh = vi.fn();
    const latestRefresh = vi.fn().mockResolvedValue(undefined);
    const props = { applicationId: "app_1", applicationName: "Sample", environment: environment("waking") };
    const { rerender } = render(<EnvironmentSleepStatus {...props} onRefresh={onRefresh} />);

    await act(() => vi.advanceTimersByTimeAsync(3_000));
    rerender(<EnvironmentSleepStatus {...props} onRefresh={latestRefresh} />);
    await act(() => vi.advanceTimersByTimeAsync(9_000));
    expect(getEnvironment).toHaveBeenCalledTimes(1);
    expect(onRefresh).not.toHaveBeenCalled();
    expect(latestRefresh).not.toHaveBeenCalled();

    await act(async () => finish(environment("waking")));
    vi.mocked(getEnvironment).mockResolvedValueOnce(environment("awake"));
    await act(() => vi.advanceTimersByTimeAsync(2_999));
    expect(latestRefresh).not.toHaveBeenCalled();
    await act(() => vi.advanceTimersByTimeAsync(1));
    expect(latestRefresh).toHaveBeenCalledTimes(1);
  });

  it("recovers from a rejected refresh without abandoning queued polling", async () => {
    vi.useFakeTimers();
    const queued = environment("awake");
    queued.sleep!.operation = { ...operation, kind: "sleep" };
    const onRefresh = vi.fn();
    vi.mocked(getEnvironment).mockRejectedValueOnce(new Error("Temporarily offline")).mockResolvedValue(queued);
    render(
      <EnvironmentSleepStatus
        applicationId="app_1"
        applicationName="Sample"
        environment={queued}
        onRefresh={onRefresh}
      />,
    );

    await act(() => vi.advanceTimersByTimeAsync(9_000));
    expect(getEnvironment).toHaveBeenCalledTimes(3);
    expect(onRefresh).not.toHaveBeenCalled();
    expect(screen.getByText("Sleeping request queued…")).toBeInTheDocument();
  });

  it.each(["awake", "asleep", "sleep_failed", "wake_failed"])("stops polling when a status read reaches %s", async (state) => {
    vi.useFakeTimers();
    const onRefresh = vi.fn().mockResolvedValue(undefined);
    const props = { applicationId: "app_1", applicationName: "Sample", onRefresh };
    const terminal = environment(state);
    terminal.sleep!.operation = { ...operation, status: state.endsWith("_failed") ? "failed" : "succeeded" };
    vi.mocked(getEnvironment).mockResolvedValueOnce(terminal);
    render(<EnvironmentSleepStatus {...props} environment={environment("sleeping")} />);
    await act(() => vi.advanceTimersByTimeAsync(3_000));
    await act(() => vi.advanceTimersByTimeAsync(9_000));
    expect(getEnvironment).toHaveBeenCalledTimes(1);
    expect(onRefresh).toHaveBeenCalledTimes(1);
  });

  it.each([false, true])("cancels polling on unmount (refresh in flight: %s)", async (inFlight) => {
    vi.useFakeTimers();
    let finish!: (value: ApplicationEnvironment) => void;
    const onRefresh = vi.fn();
    vi.mocked(getEnvironment).mockImplementationOnce(() => new Promise((resolve) => { finish = resolve; }));
    const { unmount } = render(
      <EnvironmentSleepStatus
        applicationId="app_1"
        applicationName="Sample"
        environment={environment("sleeping")}
        onRefresh={onRefresh}
      />,
    );
    if (inFlight) await act(() => vi.advanceTimersByTimeAsync(3_000));
    unmount();
    if (inFlight) await act(async () => finish(environment("awake")));
    await act(() => vi.advanceTimersByTimeAsync(12_000));
    expect(getEnvironment).toHaveBeenCalledTimes(inFlight ? 1 : 0);
    expect(onRefresh).not.toHaveBeenCalled();
    expect(vi.getTimerCount()).toBe(0);
  });

  it.each(["application", "environment"])("retires the old poll loop on %s change even while active", async (scope) => {
    vi.useFakeTimers();
    let finish!: (value: ApplicationEnvironment) => void;
    const oldRefresh = vi.fn();
    vi.mocked(getEnvironment).mockImplementationOnce(() => new Promise((resolve) => { finish = resolve; }));
    const newRefresh = vi.fn().mockResolvedValue(undefined);
    const props = { applicationId: "app_1", applicationName: "Sample", environment: environment("waking") };
    const { rerender } = render(<EnvironmentSleepStatus {...props} onRefresh={oldRefresh} />);
    await act(() => vi.advanceTimersByTimeAsync(3_000));

    rerender(
      <EnvironmentSleepStatus
        {...props}
        applicationId={scope === "application" ? "app_2" : "app_1"}
        environment={{ ...props.environment, id: scope === "environment" ? "env_2" : "env_1" }}
        onRefresh={newRefresh}
      />,
    );
    await act(() => vi.advanceTimersByTimeAsync(6_000));
    expect(getEnvironment).toHaveBeenCalledTimes(1);
    expect(newRefresh).not.toHaveBeenCalled();
    await act(async () => finish(environment("awake")));
    await act(() => vi.advanceTimersByTimeAsync(3_000));
    expect(getEnvironment).toHaveBeenCalledTimes(3);
    expect(getEnvironment).toHaveBeenLastCalledWith(
      scope === "application" ? "app_2" : "app_1",
      scope === "environment" ? "env_2" : "env_1",
      expect.any(AbortSignal),
    );
    expect(oldRefresh).not.toHaveBeenCalled();
    expect(newRefresh).not.toHaveBeenCalled();
  });

  it("polls an accepted pending request repeatedly only after the action refresh settles", async () => {
    vi.useFakeTimers();
    let finish!: () => void;
    const onRefresh = vi.fn()
      .mockImplementationOnce(() => new Promise<void>((resolve) => { finish = resolve; }))
      .mockResolvedValue(undefined);
    render(
      <EnvironmentSleepStatus
        applicationId="app_1"
        applicationName="Sample"
        environment={environment("awake")}
        onRefresh={onRefresh}
      />,
    );
    fireEvent.click(screen.getByRole("button", { name: "Sleep now" }));
    await act(async () => {
      fireEvent.click(within(screen.getByRole("dialog")).getByRole("button", { name: "Sleep now" }));
    });
    await act(() => vi.advanceTimersByTimeAsync(9_000));
    expect(onRefresh).toHaveBeenCalledTimes(1);
    expect(getEnvironment).not.toHaveBeenCalled();
    await act(async () => finish());
    await act(() => vi.advanceTimersByTimeAsync(6_000));
    expect(getEnvironment).toHaveBeenCalledTimes(2);
    expect(onRefresh).toHaveBeenCalledTimes(1);
    expect(sleepEnvironment).toHaveBeenCalledTimes(1);
    expect(screen.getByText("Sleeping request queued…")).toBeInTheDocument();
  });

  it.each(["resolve", "reject"])("ignores an old action after environment switch (%s)", async (outcome) => {
    let finish!: () => void;
    vi.mocked(sleepEnvironment).mockImplementationOnce(() => new Promise((resolve, reject) => {
      finish = () => outcome === "resolve"
        ? resolve({ operation: { ...operation, kind: "sleep" } })
        : reject(new Error("Old environment failed"));
    }));
    const onRefresh = vi.fn().mockResolvedValue(undefined);
    const props = { applicationId: "app_1", applicationName: "Sample", onRefresh };
    const { rerender } = render(<EnvironmentSleepStatus {...props} environment={environment("awake")} />);
    fireEvent.click(screen.getByRole("button", { name: "Sleep now" }));
    fireEvent.click(within(screen.getByRole("dialog")).getByRole("button", { name: "Sleep now" }));

    rerender(<EnvironmentSleepStatus {...props} environment={{ ...environment("asleep"), id: "env_2" }} />);
    await act(async () => finish());
    expect(screen.getByRole("button", { name: "Wake" })).toBeEnabled();
    expect(screen.queryByText("Sleeping request queued…")).not.toBeInTheDocument();
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
    expect(onRefresh).not.toHaveBeenCalled();
  });

  it("shows asleep status and runtime unavailability, then queues a named wake action", async () => {
    const onRefresh = vi.fn().mockResolvedValue(undefined);
    render(
      <EnvironmentSleepStatus
        applicationId="app_1"
        applicationName="Sample"
        environment={environment("asleep")}
        onRefresh={onRefresh}
      />,
    );

    expect(screen.getByRole("status")).toHaveTextContent("Asleep since");
    expect(screen.getByRole("status")).toHaveTextContent("snapshot 9.4 GB");
    expect(screen.getByRole("status")).toHaveTextContent("Asleep since");
    fireEvent.click(screen.getByRole("button", { name: "Wake" }));

    const dialog = screen.getByRole("dialog");
    expect(within(dialog).getByRole("heading", { name: "Wake this environment?" })).toBeInTheDocument();
    expect(within(dialog).getByText(/Wake Sample \/ staging/)).toBeInTheDocument();
    fireEvent.click(within(dialog).getByRole("button", { name: "Wake environment" }));

    await waitFor(() => expect(wakeEnvironment).toHaveBeenCalledWith("app_1", "env_1", 240));
    expect(await screen.findByText("Waking request queued…")).toBeInTheDocument();
    expect(onRefresh).toHaveBeenCalled();
  });

  it("confirms a manual sleep with app and environment names and keeps failures visible", async () => {
    vi.mocked(sleepEnvironment).mockRejectedValueOnce(new Error("Custom domains must resolve to the retained address."));
    render(
      <EnvironmentSleepStatus
        applicationId="app_1"
        applicationName="Sample"
        environment={environment("awake")}
        onRefresh={vi.fn().mockResolvedValue(undefined)}
      />,
    );
    expect(screen.getByText(/Sleeps in about/)).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Sleep now" }));

    const dialog = screen.getByRole("dialog");
    expect(within(dialog).getByText(/Sleep Sample \/ staging/)).toBeInTheDocument();
    fireEvent.click(within(dialog).getByRole("button", { name: "Sleep now" }));
    expect(await within(dialog).findByRole("alert")).toHaveTextContent("Custom domains must resolve to the retained address.");
  });

  it("uses manual-sleep readiness instead of policy eligibility for Sleep now", () => {
    const env = environment("awake");
    env.sleep = {
      ...env.sleep!,
      policyEligible: true,
      policyIneligibleReason: null,
      manualSleepReady: false,
      manualSleepIneligibleReason: "Reserve and assign the retained address before sleeping this environment.",
    };

    render(
      <EnvironmentSleepStatus
        applicationId="app_1"
        applicationName="Sample"
        environment={env}
        onRefresh={vi.fn().mockResolvedValue(undefined)}
      />,
    );

    expect(screen.getAllByText(/Reserve and assign the retained address/).length).toBeGreaterThan(0);
    expect(screen.getByRole("button", { name: "Sleep now" })).toBeDisabled();
  });

  it("clears a queued sleep when an explicit wake keeps the environment awake", async () => {
    const onRefresh = vi.fn().mockResolvedValue(undefined);
    const awake = environment("awake");
    const { rerender } = render(
      <EnvironmentSleepStatus
        applicationId="app_1"
        applicationName="Sample"
        environment={awake}
        onRefresh={onRefresh}
      />,
    );

    fireEvent.click(screen.getByRole("button", { name: "Sleep now" }));
    fireEvent.click(within(screen.getByRole("dialog")).getByRole("button", { name: "Sleep now" }));
    expect(await screen.findByText("Sleeping request queued…")).toBeInTheDocument();

    rerender(
      <EnvironmentSleepStatus
        applicationId="app_1"
        applicationName="Sample"
        environment={{
          ...awake,
          sleep: {
            ...awake.sleep!,
            keepAwakeUntil: new Date(Date.now() + 30 * 60_000).toISOString(),
          },
        }}
        onRefresh={onRefresh}
      />,
    );

    await waitFor(() => {
      expect(screen.queryByText("Sleeping request queued…")).not.toBeInTheDocument();
      expect(screen.getByRole("button", { name: "Sleep now" })).toBeEnabled();
    });
  });

  it("does not carry a pending operation across environment changes", async () => {
    const awake = environment("awake");
    const { rerender } = render(
      <EnvironmentSleepStatus
        applicationId="app_1"
        applicationName="Sample"
        environment={awake}
        onRefresh={vi.fn().mockResolvedValue(undefined)}
      />,
    );

    fireEvent.click(screen.getByRole("button", { name: "Sleep now" }));
    fireEvent.click(within(screen.getByRole("dialog")).getByRole("button", { name: "Sleep now" }));
    expect(await screen.findByText("Sleeping request queued…")).toBeInTheDocument();

    const asleep = { ...environment("asleep"), id: "env_2", name: "production" };
    rerender(
      <EnvironmentSleepStatus
        applicationId="app_1"
        applicationName="Sample"
        environment={asleep}
        onRefresh={vi.fn().mockResolvedValue(undefined)}
      />,
    );

    expect(await screen.findByText(/Asleep since/)).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Wake" })).toBeInTheDocument();
    expect(screen.queryByText("Sleeping request queued…")).not.toBeInTheDocument();
  });

  it("sends Keep awake and reports API errors accessibly", async () => {
    vi.mocked(wakeEnvironment).mockRejectedValueOnce(new Error("A power operation is already in progress."));
    render(
      <EnvironmentSleepStatus
        applicationId="app_1"
        applicationName="Sample"
        environment={environment("awake")}
        onRefresh={vi.fn().mockResolvedValue(undefined)}
      />,
    );

    fireEvent.click(screen.getByRole("button", { name: "Keep awake" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("A power operation is already in progress.");
    expect(wakeEnvironment).toHaveBeenCalledWith("app_1", "env_1", 240);
  });
});
