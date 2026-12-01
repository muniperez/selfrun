# SPDX-License-Identifier: MPL-2.0
"""Local end-to-end scenarios run by `vps-sim run <scenario>` (#474)."""

from .framework import Blocked, Scenario, ScenarioResult, Step, StepFailed, run_scenario  # noqa: F401


def registry():
    """Scenario name -> module with `build() -> Scenario` and a `State` class. Imported lazily."""
    from . import seed_deploy, sleep_wake
    return {seed_deploy.NAME: seed_deploy, sleep_wake.NAME: sleep_wake}
