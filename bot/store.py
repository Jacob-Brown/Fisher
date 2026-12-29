"""Short-lived in-memory job store for deobfuscation results.

The Rust bot kept this in unbounded ``HashMap``s, which grows for as long as the
process lives.  Entries here expire, so memory stays flat on a busy bot and stale
buttons answer with the same "expired" message they always did.
"""

from __future__ import annotations

import secrets
import string
import time
from collections.abc import Callable
from dataclasses import dataclass

__all__ = ["FinishedJob", "JobStore", "PendingJob", "random_key"]

_ALPHABET = string.ascii_letters + string.digits


def random_key(length: int = 16) -> str:
    """Return a URL-safe random key used in component custom IDs."""

    return "".join(secrets.choice(_ALPHABET) for _ in range(length))


@dataclass(slots=True)
class PendingJob:
    user_id: int
    source: bytes
    source_name: str
    created_at: float


@dataclass(slots=True)
class FinishedJob:
    user_id: int
    output: bytes
    filename: str
    created_at: float


class JobStore:
    """Tracks queued inputs, finished outputs and one-shot interaction flags."""

    def __init__(
        self,
        *,
        pending_ttl: float = 15 * 60,
        finished_ttl: float = 60 * 60,
        flag_ttl: float = 60 * 60,
        clock: Callable[[], float] = time.monotonic,
    ) -> None:
        self._pending: dict[str, PendingJob] = {}
        self._finished: dict[str, FinishedJob] = {}
        self._flags: dict[str, float] = {}
        self._pending_ttl = pending_ttl
        self._finished_ttl = finished_ttl
        self._flag_ttl = flag_ttl
        self._clock = clock

    # -- inputs ---------------------------------------------------------
    def add_pending(self, key: str, user_id: int, source: bytes, source_name: str) -> PendingJob:
        self._purge()
        job = PendingJob(user_id=user_id, source=source, source_name=source_name, created_at=self._clock())
        self._pending[key] = job
        return job

    def take_pending(self, key: str, user_id: int) -> PendingJob | None:
        """Remove and return a queued job, but only for its owner."""

        self._purge()
        job = self._pending.get(key)
        if job is None or job.user_id != user_id:
            return None
        return self._pending.pop(key)

    def drop_pending(self, key: str) -> None:
        self._pending.pop(key, None)

    # -- outputs --------------------------------------------------------
    def add_finished(self, key: str, user_id: int, output: bytes, filename: str) -> FinishedJob:
        self._purge()
        job = FinishedJob(
            user_id=user_id, output=output, filename=filename, created_at=self._clock()
        )
        self._finished[key] = job
        return job

    def get_finished(self, key: str, user_id: int) -> FinishedJob | None:
        self._purge()
        job = self._finished.get(key)
        if job is None or job.user_id != user_id:
            return None
        return job

    def drop_finished(self, key: str) -> None:
        self._finished.pop(key, None)

    # -- one-shot flags -------------------------------------------------
    def claim(self, flag: str, ttl: float | None = None) -> bool:
        """Return ``True`` the first time ``flag`` is claimed, then ``False``."""

        self._purge()
        now = self._clock()
        deadline = self._flags.get(flag)
        if deadline is not None and deadline > now:
            return False
        self._flags[flag] = now + (self._flag_ttl if ttl is None else ttl)
        return True

    def release(self, flag: str) -> None:
        self._flags.pop(flag, None)

    # -- maintenance ----------------------------------------------------
    def _purge(self) -> None:
        now = self._clock()
        expired_pending = [
            key for key, job in self._pending.items() if now - job.created_at > self._pending_ttl
        ]
        for key in expired_pending:
            del self._pending[key]
        expired_finished = [
            key for key, job in self._finished.items() if now - job.created_at > self._finished_ttl
        ]
        for key in expired_finished:
            del self._finished[key]
        for key in [key for key, deadline in self._flags.items() if deadline <= now]:
            del self._flags[key]

    def __len__(self) -> int:  # pragma: no cover - diagnostics only
        return len(self._pending) + len(self._finished)
