import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { RefreshButton } from "./RefreshButton";

afterEach(cleanup);

describe("RefreshButton", () => {
  it("is an icon-only button whose accessible name is the descriptive label", () => {
    render(<RefreshButton label="Refresh storage" onRefresh={() => {}} />);
    const button = screen.getByRole("button", { name: "Refresh storage" });
    expect(button).toHaveTextContent("");
    expect(button.querySelector("svg")).toHaveAttribute("aria-hidden", "true");
    expect(button).toBeEnabled();
  });

  it("spins and disables until the refresh settles, ignoring repeat clicks", async () => {
    let finish!: () => void;
    const onRefresh = vi.fn(() => new Promise<void>((resolve) => { finish = resolve; }));
    render(<RefreshButton label="Refresh storage" onRefresh={onRefresh} />);
    const button = screen.getByRole("button", { name: "Refresh storage" });

    fireEvent.click(button);
    fireEvent.click(button);
    expect(onRefresh).toHaveBeenCalledOnce();
    expect(button).toBeDisabled();
    expect(button).toHaveAttribute("aria-busy", "true");
    expect(button.querySelector("svg")).toHaveClass("animate-spin");

    finish();
    await vi.waitFor(() => expect(button).toBeEnabled());
    expect(button.querySelector("svg")).not.toHaveClass("animate-spin");
  });

  it("reflects external loading", () => {
    render(<RefreshButton label="Refresh storage" loading onRefresh={() => {}} />);
    const button = screen.getByRole("button", { name: "Refresh storage" });
    expect(button).toBeDisabled();
    expect(button.querySelector("svg")).toHaveClass("animate-spin");
  });
});
