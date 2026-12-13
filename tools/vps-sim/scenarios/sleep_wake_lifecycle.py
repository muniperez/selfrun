# SPDX-License-Identifier: MPL-2.0
"""Sleep and wake the app, then redeploy and redispatch its initial version."""

from . import redeploy_rollback, sleep_wake
from .framework import Scenario

NAME = "sleep-wake-lifecycle"
State = redeploy_rollback.State
STEPS = list(sleep_wake.STEPS) + redeploy_rollback.lifecycle_steps(after="app-after-wake")


def build(**_options):
    return Scenario(NAME, list(STEPS), description=__doc__)
