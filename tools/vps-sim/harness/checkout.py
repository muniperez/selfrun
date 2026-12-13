# SPDX-License-Identifier: MPL-2.0
"""Owning checkout and its git-ignored artifact root."""

import os
from dataclasses import dataclass

from .system import Host

ARTIFACTS_RELATIVE = ".local/artifacts"


class CheckoutError(Exception):
    pass


@dataclass(frozen=True)
class Checkout:
    root: str

    @property
    def artifacts(self) -> str:
        return os.path.join(self.root, ARTIFACTS_RELATIVE)


def resolve_checkout(host: Host, path: str) -> Checkout:
    result = host.run(["git", "-C", path, "rev-parse", "--show-toplevel"], timeout=15)
    root = result.stdout.strip()
    if not result.ok or not root:
        raise CheckoutError("{} is not inside a git checkout".format(path))
    # LIMA_HOME and the socket budget both use the fully resolved path.
    return Checkout(host.realpath(root))


def is_ignored(host: Host, checkout: Checkout, relative: str) -> bool:
    result = host.run(["git", "-C", checkout.root, "check-ignore", "-q", "--", relative], timeout=15)
    return result.returncode == 0


def require_ignored(host: Host, checkout: Checkout, relative: str) -> None:
    if not is_ignored(host, checkout, relative):
        raise CheckoutError("{} is not git-ignored in {}; refusing to write there".format(relative, checkout.root))
