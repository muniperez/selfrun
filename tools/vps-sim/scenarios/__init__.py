# SPDX-License-Identifier: MPL-2.0
"""Local end-to-end scenarios run by `vps-sim run <scenario>` (#474)."""

from .framework import Blocked, Scenario, ScenarioResult, Step, StepFailed, run_scenario  # noqa: F401


def registry():
    """Scenario name -> module with `build() -> Scenario` and a `State` class. Imported lazily."""
    from . import (backup_restore, cli_upgrade_rollback, image_relay, redeploy_rollback, seed_deploy, sleep_wake,
                   sleep_wake_lifecycle, upgrade_rollback)
    return {module.NAME: module for module in (seed_deploy, image_relay, sleep_wake, redeploy_rollback,
                                               sleep_wake_lifecycle, backup_restore, upgrade_rollback,
                                               cli_upgrade_rollback)}
