"""The public-address guard and URL validation."""

from __future__ import annotations

import ipaddress
import socket

import aiohttp
import pytest

from bot.net import (
    FetchError,
    GuardedResolver,
    is_public_ip,
    parse_ipv4_prefix,
    validate_public_ip,
    validate_url,
)


@pytest.mark.parametrize(
    ("address", "expected"),
    [
        ("127.0.0.1", False),
        ("10.0.0.1", False),
        ("172.16.0.1", False),
        ("192.168.1.1", False),
        ("169.254.1.1", False),
        ("100.64.0.1", False),
        ("192.0.2.10", False),
        ("198.18.0.1", False),
        ("198.51.100.7", False),
        ("203.0.113.9", False),
        ("0.0.0.0", False),
        ("224.0.0.1", False),
        ("8.8.8.8", True),
        ("1.1.1.1", True),
        ("2606:4700:4700::1111", True),
        ("::1", False),
        ("fd00::1", False),
        ("fe80::1", False),
        ("2002::1", False),
        ("::ffff:127.0.0.1", False),
        ("::ffff:8.8.8.8", True),
    ],
)
def test_rejects_non_public_and_accepts_public_addresses(address, expected):
    assert is_public_ip(ipaddress.ip_address(address)) is expected


def test_public_ip_guard_accepts_any_fourth_octet_with_the_configured_prefix():
    prefix = parse_ipv4_prefix("45.248.79")
    validate_public_ip(ipaddress.ip_address("45.248.79.0"), prefix)
    validate_public_ip(ipaddress.ip_address("45.248.79.255"), prefix)
    with pytest.raises(FetchError):
        validate_public_ip(ipaddress.ip_address("45.248.78.1"), prefix)
    with pytest.raises(FetchError):
        validate_public_ip(ipaddress.ip_address("2606:4700:4700::1111"), prefix)


def test_public_ip_prefix_requires_exactly_three_valid_octets():
    assert parse_ipv4_prefix("45.248.79") == (45, 248, 79)
    for value in ("45.248", "45.248.79.189", "45.248.256", "45.248.x"):
        with pytest.raises(FetchError):
            parse_ipv4_prefix(value)


@pytest.mark.parametrize(
    "url",
    [
        "http://example.com/file.lua",
        "https://user:pass@example.com/file.lua",
        "ftp://example.com/file.lua",
        "https://",
    ],
)
def test_validate_url_rejects_unsafe_urls(url):
    with pytest.raises(FetchError):
        validate_url(url)


def test_validate_url_accepts_plain_https():
    assert str(validate_url("https://example.com/a.lua")) == "https://example.com/a.lua"


class _FakeResolver(aiohttp.abc.AbstractResolver):
    def __init__(self, hosts: list[str]) -> None:
        self.hosts = hosts
        self.calls = 0
        self.closed = False

    async def resolve(
        self, host: str, port: int = 0, family: int = socket.AF_INET
    ) -> list[aiohttp.abc.ResolveResult]:
        self.calls += 1
        return [
            {
                "hostname": host,
                "host": address,
                "port": port,
                "family": socket.AF_INET,
                "proto": 0,
                "flags": 0,
            }
            for address in self.hosts
        ]

    async def close(self) -> None:
        self.closed = True


@pytest.mark.asyncio
async def test_resolver_refuses_hosts_that_resolve_to_private_addresses():
    resolver = GuardedResolver()
    resolver._inner = _FakeResolver(["10.0.0.5"])
    with pytest.raises(FetchError):
        await resolver.resolve("evil.example", 443)
    await resolver.close()


@pytest.mark.asyncio
async def test_resolver_refuses_mixed_public_and_private_answers():
    resolver = GuardedResolver()
    resolver._inner = _FakeResolver(["8.8.8.8", "127.0.0.1"])
    with pytest.raises(FetchError):
        await resolver.resolve("mixed.example", 443)
    await resolver.close()


@pytest.mark.asyncio
async def test_resolver_caches_public_answers():
    resolver = GuardedResolver()
    inner = _FakeResolver(["93.184.216.34"])
    resolver._inner = inner
    first = await resolver.resolve("example.com", 443)
    second = await resolver.resolve("example.com", 443)
    assert first == second
    assert inner.calls == 1
    await resolver.close()
