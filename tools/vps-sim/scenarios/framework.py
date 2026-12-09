# SPDX-License-Identifier: MPL-2.0
"""Scenario step model: dependencies, timings, sanitized evidence and closers.

A scenario is an ordered list of steps. Each step names the steps it requires.
A step runs only when all of its requirements passed:

- `passed`: the step returned normally.
- `failed`: the step raised. The message is redacted before it is recorded.
- `blocked`: the step raised `Blocked`, or a required step is blocked. The
  message is always `blocked: depends on #NNN` so unfinished work is explicit.
- `skipped`: a required step failed or was skipped.
- `not-run`: after the `until` step; the overall status is then `partial`.

Independent steps continue after a failure or block, so a run shows every
working portion and the first blocker. In-process handles (the emulator,
forward processes) are closed in reverse order by `close_all`. Owned VMs and
other recorded resources are removed afterwards through the run manifest.
"""

import json
import os
import re
import secrets
import threading
import time
import traceback
from dataclasses import dataclass, field
from typing import Any, Callable, Dict, List, Optional, Sequence

from harness.sanitize import redact

PASSED, FAILED, BLOCKED, SKIPPED, NOT_RUN = "passed", "failed", "blocked", "skipped", "not-run"
EVIDENCE_SCHEMA = 1
_HEARTBEAT_INTERVAL = 60.0


class StepFailed(Exception):
    """A definite, expected failure with an operator-facing message."""


class Blocked(Exception):
    """The step needs a component another issue has not delivered yet."""

    def __init__(self, issues: Sequence[str], what: str = ""):
        self.issues = tuple(sorted(set(issues), key=lambda i: int(str(i).lstrip("#"))))
        self.what = what
        detail = " ({})".format(what) if what else ""
        super().__init__("blocked: depends on {}{}".format(", ".join(self.issues), detail))


@dataclass(frozen=True)
class Step:
    name: str
    run: Callable[[Any], Optional[Dict[str, Any]]]
    requires: tuple = ()
    description: str = ""


@dataclass
class StepRecord:
    name: str
    status: str
    seconds: float = 0.0
    detail: str = ""
    issues: tuple = ()
    evidence: Dict[str, Any] = field(default_factory=dict)

    def to_json(self) -> Dict[str, Any]:
        out = {"name": self.name, "status": self.status, "seconds": round(self.seconds, 3)}
        if self.detail:
            out["detail"] = self.detail
        if self.issues:
            out["issues"] = list(self.issues)
        if self.evidence:
            out["evidence"] = self.evidence
        return out


@dataclass
class Scenario:
    name: str
    steps: List[Step]
    description: str = ""

    def __post_init__(self):
        seen = set()
        for step in self.steps:
            if step.name in seen:
                raise ValueError("duplicate step {}".format(step.name))
            unknown = [r for r in step.requires if r not in seen]
            if unknown:
                raise ValueError("step {} requires unknown or later step(s) {}".format(step.name, unknown))
            seen.add(step.name)


@dataclass
class ScenarioResult:
    scenario: str
    records: List[StepRecord]
    seconds: float
    teardown: Optional[Dict[str, Any]] = None

    @property
    def status(self) -> str:
        statuses = {r.status for r in self.records}
        if FAILED in statuses or (self.teardown is not None and not self.teardown.get("ok", False)):
            return FAILED
        if BLOCKED in statuses or SKIPPED in statuses:
            return BLOCKED
        return "partial" if NOT_RUN in statuses else PASSED

    @property
    def first_blocker(self) -> Optional[StepRecord]:
        for record in self.records:
            if record.status in (FAILED, BLOCKED):
                return record
        return None

    @property
    def issues(self) -> List[str]:
        found = {i for r in self.records if r.status == BLOCKED for i in r.issues}
        return sorted(found, key=lambda i: int(i.lstrip("#")))


_SECRET_KEY = re.compile(r"(?i)(pass(word)?|secret|token|credential|private|cookie|authorization|api[_-]?key)")


def sanitize(value: Any, depth: int = 0) -> Any:
    """Only JSON primitives survive, every string is redacted, and secret-named keys are dropped."""
    if depth > 6:
        return "[TRUNCATED]"
    if value is None or isinstance(value, (bool, int, float)):
        return value
    if isinstance(value, str):
        return redact(value)[:2000]
    if isinstance(value, dict):
        return {redact(str(k))[:200]: "[REDACTED]" if _SECRET_KEY.search(str(k)) else sanitize(v, depth + 1)
                for k, v in value.items()}
    if isinstance(value, (list, tuple)):
        return [sanitize(v, depth + 1) for v in list(value)[:200]]
    return redact(type(value).__name__)


def _message(error: BaseException) -> str:
    text = str(error).strip() or type(error).__name__
    cause = error.__cause__ or error.__context__
    if cause is not None and not isinstance(error, (StepFailed, Blocked)):
        text = "{} ({})".format(text, (str(cause).strip() or type(cause).__name__)[:300])
    return redact(text)[:1000]


class Closers:
    """In-process cleanup callbacks, run in reverse order of registration."""

    def __init__(self):
        self._items: List = []

    def add(self, label: str, func: Callable[[], None], *, guest: bool = False) -> None:
        """`guest` marks cleanup of state that lives only inside run VMs; `--keep` leaves it
        running for diagnosis and manifest teardown removes it with the VM."""
        self._items.append((label, func, guest))

    def close_all(self, log: Callable[[str], None], *, keep: bool = False) -> List[str]:
        failures = []
        while self._items:
            label, func, guest = self._items.pop()
            if keep and guest:
                log("keeping {} for inspection".format(label))
                continue
            try:
                func()
            except Exception as error:  # noqa: BLE001 - every closer must get its turn
                failures.append("{}: {}".format(label, _message(error)))
                log("cleanup {} failed: {}".format(label, _message(error)))
        return failures


def write_evidence(path: str, payload: Dict[str, Any]) -> None:
    tmp = "{}.tmp-{}".format(path, secrets.token_hex(4))
    fd = os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW, 0o600)
    try:
        os.write(fd, (json.dumps(sanitize(payload), indent=2, sort_keys=True) + "\n").encode("utf-8"))
        os.fsync(fd)
    finally:
        os.close(fd)
    os.replace(tmp, path)


class _StepHeartbeat:
    def __init__(self, name: str, log: Callable[[str], None]):
        self._name = re.sub(r"[\x00-\x1f\x7f]", " ", redact(name))[:200]
        self._log = log
        self._stop = threading.Event()
        self._started = time.monotonic()
        self._thread = threading.Thread(target=self._run, name="scenario-step-heartbeat", daemon=True)

    def _run(self) -> None:
        while not self._stop.wait(_HEARTBEAT_INTERVAL):
            elapsed = int(time.monotonic() - self._started)
            try:
                self._log("step {}: still running after {}s".format(self._name, elapsed))
            except Exception:
                # Progress reporting must not change the result of the step.
                pass

    def __enter__(self):
        try:
            self._thread.start()
        except BaseException:
            self._stop.set()
            try:
                self._thread.join()
            except RuntimeError:
                # start() may have failed before the thread became joinable.
                pass
            raise
        return self

    def __exit__(self, *_args):
        self._stop.set()
        self._thread.join()


def _vm_timings(state: Any) -> Optional[List[Dict[str, Any]]]:
    """Per-VM phase timings the state's driver recorded so far (#549), or None if it keeps none."""
    method = getattr(type(state), "driver_timings", None)
    timings = method(state) if callable(method) else None
    return timings if isinstance(timings, list) else None


def run_scenario(scenario: Scenario, state: Any, *, log: Callable[[str], None],
                 evidence_path: Optional[str] = None, meta: Optional[Dict[str, Any]] = None,
                 clock: Callable[[], float] = time.monotonic, stop_on_failure: bool = False,
                 until: Optional[str] = None) -> ScenarioResult:
    """Run steps in order, honouring requirements, and persist evidence after each step."""
    records: Dict[str, StepRecord] = {}
    ordered: List[StepRecord] = []
    started = clock()
    halted = False
    if until is not None and until not in [s.name for s in scenario.steps]:
        raise ValueError("unknown step {}".format(until))
    stopped = False

    def persist():
        if evidence_path:
            payload = {"schema": EVIDENCE_SCHEMA, "scenario": scenario.name, "meta": meta or {},
                       "seconds": round(clock() - started, 3), "steps": [r.to_json() for r in ordered]}
            write_evidence(evidence_path, payload)

    for step in scenario.steps:
        upstream = [records[name] for name in step.requires]
        blocked_by = [r for r in upstream if r.status == BLOCKED]
        not_ok = [r for r in upstream if r.status in (FAILED, SKIPPED)]
        if stopped:
            record = StepRecord(step.name, NOT_RUN, detail="not requested (--until {})".format(until))
        elif halted:
            record = StepRecord(step.name, SKIPPED, detail="earlier step failed (stop on failure)")
        elif not_ok:
            record = StepRecord(step.name, SKIPPED, detail="requires {} which did not pass".format(
                ", ".join(r.name for r in not_ok)))
        elif blocked_by:
            issues = tuple(sorted({i for r in blocked_by for i in r.issues}, key=lambda i: int(i.lstrip("#"))))
            record = StepRecord(step.name, BLOCKED, issues=issues,
                                detail="blocked: depends on {} (via {})".format(
                                    ", ".join(issues), ", ".join(r.name for r in blocked_by)))
        else:
            log("step {}: start".format(step.name))
            t0 = clock()
            before = _vm_timings(state)
            mark = len(before) if before is not None else None
            try:
                with _StepHeartbeat(step.name, log):
                    evidence = step.run(state) or {}
                after = _vm_timings(state) if mark is not None else None
                if after and len(after) > mark and isinstance(evidence, dict):
                    evidence = dict(evidence, lima_vms=list(after[mark:]))
                record = StepRecord(step.name, PASSED, evidence=sanitize(evidence))
            except Blocked as error:
                record = StepRecord(step.name, BLOCKED, detail=_message(error), issues=error.issues)
            except KeyboardInterrupt:
                record = StepRecord(step.name, FAILED, seconds=clock() - t0, detail="interrupted")
                records[step.name] = record
                ordered.append(record)
                persist()
                raise
            except Exception as error:  # noqa: BLE001 - recorded, then dependents are skipped
                record = StepRecord(step.name, FAILED, detail=_message(error))
                log("step {} traceback: {}".format(step.name, redact(traceback.format_exc(limit=4))[-1500:]))
                if stop_on_failure:
                    halted = True
            record.seconds = clock() - t0
            log("step {}: {} in {:.1f}s{}".format(step.name, record.status, record.seconds,
                                                   ": " + record.detail if record.detail else ""))
        records[step.name] = record
        ordered.append(record)
        persist()
        if step.name == until:
            stopped = True
    return ScenarioResult(scenario.name, ordered, clock() - started)


def final_evidence(path: str, result: ScenarioResult, meta: Dict[str, Any]) -> None:
    write_evidence(path, {"schema": EVIDENCE_SCHEMA, "scenario": result.scenario, "meta": meta,
                          "status": result.status, "seconds": round(result.seconds, 3),
                          "first_blocker": result.first_blocker.to_json() if result.first_blocker else None,
                          "blocked_on": result.issues, "teardown": result.teardown,
                          "steps": [r.to_json() for r in result.records]})


def render(result: ScenarioResult) -> str:
    lines = ["scenario {}: {} in {:.1f}s".format(result.scenario, result.status, result.seconds)]
    for record in result.records:
        lines.append("  {:<8} {:<22} {:>7.1f}s  {}".format(record.status, record.name, record.seconds, record.detail))
    if result.teardown is not None:
        lines.append("  teardown: {}".format("ok" if result.teardown.get("ok") else "INCOMPLETE " + "; ".join(
            result.teardown.get("failures", []))))
    blocker = result.first_blocker
    if blocker is not None:
        lines.append("first blocker: {} ({})".format(blocker.name, blocker.detail))
    return "\n".join(lines)
