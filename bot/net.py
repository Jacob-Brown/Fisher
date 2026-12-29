"""Hardened HTTP fetching.

Two things matter here:

* **Safety** – only ``https`` URLs without embedded credentials are accepted,
  every address a host resolves to must be public, redirects are not followed
  and bodies are capped.  The check is enforced inside a custom resolver, so it
  applies to the address actually connected to (no DNS-rebinding window).
* **Speed** – one pooled :class:`aiohttp.ClientSession` is reused for the whole
  process lifetime and DNS answers are cached, instead of building a fresh
  client for every request like the Rust implementation did.
"""

from __future__ import annotations

import asyncio
import ipaddress
import logging
import socket
import time
from collections.abc import Sequence
from dataclasses import dataclass

import aiohttp
from yarl import URL

__all__ = [
    "FetchError",
    "FetchResponse",
    "SafeFetcher",
    "check_public_ip",
    "is_public_ip",
    "parse_ipv4_prefix",
    "validate_public_ip",
]

log = logging.getLogger(__name__)

USER_AGENT = "FischerDeobfuscatorBot/2.0 (+https://discord.gg/RHnxt66aUh)"


class FetchError(RuntimeError):
    """Raised when a URL cannot be fetched safely."""


def is_public_ipv4(ip: ipaddress.IPv4Address) -> bool:
    """Mirror of the Rust ``is_public_ipv4`` guard."""

    first, second, third, _ = ip.packed
    if (
        ip.is_private
        or ip.is_loopback
        or ip.is_link_local
        or ip.is_multicast
        or ip.is_reserved
        or ip.is_unspecified
    ):
        return False
    return not (
        first == 0
        or first >= 224
        or (first == 100 and 64 <= second <= 127)  # carrier-grade NAT
        or (first == 192 and second == 0 and third in (0, 2))  # IETF / TEST-NET-1
        or (first == 198 and second in (18, 19, 51))  # benchmarking / TEST-NET-2
        or (first == 203 and second == 0 and third == 113)  # TEST-NET-3
    )


def is_public_ip(ip: ipaddress.IPv4Address | ipaddress.IPv6Address) -> bool:
    """Return ``True`` only for globally routable addresses."""

    if isinstance(ip, ipaddress.IPv4Address):
        return is_public_ipv4(ip)
    mapped = ip.ipv4_mapped or ip.sixtofour
    if mapped is not None:
        return is_public_ipv4(mapped)
    if ip.teredo is not None:
        return False
    if not ip.is_global or ip.is_loopback or ip.is_unspecified:
        return False
    if ip.is_private or ip.is_link_local or ip.is_multicast or ip.is_reserved:
        return False
    # Docs/benchmark ranges and 6to4 were already excluded above; 2000::/3 is
    # the only block that may host globally reachable unicast addresses.
    return ip.sixtofour is None and ip.teredo is None


def parse_ipv4_prefix(value: str) -> tuple[int, int, int]:
    """Parse ``45.248.79`` into ``(45, 248, 79)``."""

    parts = value.strip().split(".")
    if len(parts) != 3:
        raise FetchError("NORDVPN_PUBLIC_IP_PREFIX must contain exactly three IPv4 octets")
    try:
        octets = tuple(int(part) for part in parts)
    except ValueError as error:
        raise FetchError("NORDVPN_PUBLIC_IP_PREFIX must contain three IPv4 octets") from error
    if any(not 0 <= octet <= 255 for octet in octets):
        raise FetchError("NORDVPN_PUBLIC_IP_PREFIX octets must be 0-255")
    return octets  # type: ignore[return-value]


def validate_public_ip(
    response_ip: ipaddress.IPv4Address | ipaddress.IPv6Address,
    expected_prefix: Sequence[int] | None,
) -> None:
    """Check the VPN exit address against the configured prefix."""

    if expected_prefix is None:
        return
    if isinstance(response_ip, ipaddress.IPv4Address) and response_ip.packed[:3] == bytes(expected_prefix):
        return
    raise FetchError("public IP does not match the configured NordVPN prefix")


def validate_url(url: str | URL) -> URL:
    """Reject anything that is not a credential-free HTTPS URL."""

    try:
        parsed = URL(url)
    except (TypeError, ValueError) as error:
        raise FetchError("invalid URL") from error
    if parsed.scheme != "https":
        raise FetchError("only HTTPS URLs without embedded credentials are accepted")
    if parsed.user or parsed.password:
        raise FetchError("only HTTPS URLs without embedded credentials are accepted")
    if not parsed.host:
        raise FetchError("URL has no host")
    return parsed


class GuardedResolver(aiohttp.abc.AbstractResolver):
    """Resolver that refuses non-public addresses and caches lookups."""

    def __init__(self, *, ttl: float = 300.0, loop: asyncio.AbstractEventLoop | None = None) -> None:
        self._inner = aiohttp.resolver.DefaultResolver()
        self._ttl = ttl
        self._cache: dict[tuple[str, int, int], tuple[float, list[aiohttp.abc.ResolveResult]]] = {}
        self._lock = asyncio.Lock()
        self._closed = False

    async def resolve(
        self, host: str, port: int = 0, family: int = socket.AF_INET
    ) -> list[aiohttp.abc.ResolveResult]:
        if self._closed:
            raise FetchError("resolver is closed")
        key = (host, port, family)
        now = time.monotonic()
        cached = self._cache.get(key)
        if cached is not None and cached[0] > now:
            return cached[1]

        async with self._lock:
            cached = self._cache.get(key)
            now = time.monotonic()
            if cached is not None and cached[0] > now:
                return cached[1]
            try:
                results = await self._inner.resolve(host, port, family)
            except OSError as error:
                raise FetchError(f"could not resolve URL host: {error}") from error
            if not results:
                raise FetchError("could not resolve URL host")
            for result in results:
                try:
                    address = ipaddress.ip_address(result["host"])
                except ValueError as error:
                    raise FetchError("URL host did not resolve to an IP address") from error
                if not is_public_ip(address):
                    raise FetchError("URL host must resolve only to public IP addresses")
            self._cache[key] = (now + self._ttl, results)
            return results

    async def close(self) -> None:
        self._closed = True
        self._cache.clear()
        await self._inner.close()


@dataclass(slots=True)
class FetchResponse:
    status: int
    content_type: str | None
    body: bytes

    @property
    def ok(self) -> bool:
        return 200 <= self.status < 300


class SafeFetcher:
    """Pooled HTTP client with the public-address guard baked in."""

    def __init__(
        self,
        *,
        timeout: float = 30.0,
        max_bytes: int = 10 * 1024 * 1024,
        ttl: float = 300.0,
        user_agent: str = USER_AGENT,
    ) -> None:
        self.max_bytes = max_bytes
        self._resolver = GuardedResolver(ttl=ttl)
        self._session = aiohttp.ClientSession(
            connector=aiohttp.TCPConnector(resolver=self._resolver, ttl_dns_cache=300),
            timeout=aiohttp.ClientTimeout(total=timeout),
            headers={"User-Agent": user_agent, "Accept": "*/*"},
            trust_env=False,
            auto_decompress=True,
        )
        self._closed = False

    async def request(self, url: str | URL) -> FetchResponse:
        parsed = validate_url(url)
        try:
            async with self._session.get(parsed, allow_redirects=False) as response:
                body = await self._read(response)
                return FetchResponse(
                    status=response.status,
                    content_type=response.headers.get("Content-Type"),
                    body=body,
                )
        except FetchError:
            raise
        except asyncio.TimeoutError as error:
            raise FetchError("URL request timed out") from error
        except aiohttp.ClientError as error:
            raise FetchError(f"URL request failed: {error}") from error

    async def fetch(self, url: str | URL) -> bytes:
        """Fetch a URL, requiring a 2xx response."""

        response = await self.request(url)
        if not response.ok:
            raise FetchError(f"URL returned HTTP {response.status}")
        return response.body

    async def _read(self, response: aiohttp.ClientResponse) -> bytes:
        length = response.content_length
        if length is not None and length > self.max_bytes:
            raise FetchError("downloaded files are limited to 10 MiB")
        chunks: list[bytes] = []
        total = 0
        async for chunk in response.content.iter_chunked(64 * 1024):
            total += len(chunk)
            if total > self.max_bytes:
                raise FetchError("downloaded files are limited to 10 MiB")
            chunks.append(chunk)
        return b"".join(chunks)

    async def close(self) -> None:
        if self._closed:
            return
        self._closed = True
        await self._session.close()
        await self._resolver.close()


async def check_public_ip(
    url: str, expected_prefix: Sequence[int] | None, *, timeout: float = 2.5
) -> None:
    """Ask an IP echo service for our address and validate it."""

    if expected_prefix is None:
        return
    try:
        async with aiohttp.ClientSession(
            timeout=aiohttp.ClientTimeout(total=timeout), trust_env=False
        ) as session, session.get(url, headers={"User-Agent": USER_AGENT}) as response:
            if response.status != 200:
                raise FetchError("public IP check service returned an error")
            text = (await response.text()).strip()
    except FetchError:
        raise
    except (aiohttp.ClientError, asyncio.TimeoutError) as error:
        raise FetchError(f"failed to query the public IP check service: {error}") from error

    try:
        address = ipaddress.ip_address(text)
    except ValueError as error:
        raise FetchError("public IP check service returned an invalid IP address") from error
    validate_public_ip(address, expected_prefix)
