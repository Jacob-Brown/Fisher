"""The in-memory job store used by the result buttons."""

from __future__ import annotations

from bot.store import JobStore, random_key


class _Clock:
    def __init__(self) -> None:
        self.now = 1000.0

    def __call__(self) -> float:
        return self.now


def test_keys_are_random_and_url_safe():
    keys = {random_key() for _ in range(100)}
    assert len(keys) == 100
    assert all(len(key) == 16 and key.isalnum() for key in keys)


def test_pending_jobs_belong_to_their_owner():
    store = JobStore()
    store.add_pending("k", 1, b"code", "message.txt")
    assert store.take_pending("k", 2) is None
    job = store.take_pending("k", 1)
    assert job is not None and job.source == b"code"
    assert store.take_pending("k", 1) is None


def test_finished_jobs_expire():
    clock = _Clock()
    store = JobStore(finished_ttl=10, clock=clock)
    store.add_finished("k", 1, b"out", "deobfuscated.lua")
    assert store.get_finished("k", 1) is not None
    clock.now += 11
    assert store.get_finished("k", 1) is None


def test_pending_jobs_expire():
    clock = _Clock()
    store = JobStore(pending_ttl=5, clock=clock)
    store.add_pending("k", 1, b"code", "message.txt")
    clock.now += 6
    assert store.take_pending("k", 1) is None


def test_claim_only_succeeds_once_until_released():
    store = JobStore()
    assert store.claim("upload:k") is True
    assert store.claim("upload:k") is False
    store.release("upload:k")
    assert store.claim("upload:k") is True


def test_flags_expire():
    clock = _Clock()
    store = JobStore(flag_ttl=5, clock=clock)
    assert store.claim("menu") is True
    clock.now += 6
    assert store.claim("menu") is True


def test_dropping_jobs_is_safe():
    store = JobStore()
    store.drop_pending("missing")
    store.drop_finished("missing")
    store.add_finished("k", 1, b"out", "f.lua")
    store.drop_finished("k")
    assert store.get_finished("k", 1) is None
