"""Paste-service uploads (Rubiš and Pastefy)."""

from __future__ import annotations

import logging
from typing import Any

import aiohttp

from .parsing import format_hint, truncate

__all__ = ["UploadError", "upload_pastefy", "upload_rubis"]

log = logging.getLogger(__name__)

RUBIS_ENDPOINT = "https://api.rubis.app/v2/scrap"
PASTEFY_ENDPOINT = "https://pastefy.app/api/v2/paste"


class UploadError(RuntimeError):
    """Raised when a paste service rejects an upload."""


async def _json(response: aiohttp.ClientResponse) -> dict[str, Any]:
    try:
        payload = await response.json(content_type=None)
    except (aiohttp.ContentTypeError, ValueError) as error:
        raise UploadError("the paste service returned invalid JSON") from error
    if not isinstance(payload, dict):
        raise UploadError("the paste service returned an unexpected response")
    return payload


async def upload_rubis(
    session: aiohttp.ClientSession, token: str, filename: str, content: str
) -> str:
    """Upload text to Rubiš and return the paste URL."""

    if not token:
        raise UploadError("RUBIS_API_KEY is not set")
    params = {"public": "true", "title": filename, "format": format_hint(filename)}
    headers = {
        "Authorization": f"Bearer {token}",
        "Content-Type": "text/plain; charset=utf-8",
    }
    try:
        async with session.post(
            RUBIS_ENDPOINT, params=params, headers=headers, data=content.encode("utf-8")
        ) as response:
            if response.status >= 400:
                raise UploadError(f"Rubiš rejected the upload (HTTP {response.status})")
            payload = await _json(response)
    except aiohttp.ClientError as error:
        raise UploadError(f"Rubiš request failed: {error}") from error

    if payload.get("success") is False:
        raise UploadError("Rubiš did not accept the paste")
    url = payload.get("view") or payload.get("view_with_key")
    if not isinstance(url, str) or not url:
        raise UploadError("Rubiš response did not contain a paste link")
    return url


async def upload_pastefy(
    session: aiohttp.ClientSession, token: str, filename: str, content: str
) -> str:
    """Upload text to Pastefy and return the paste URL."""

    if not token:
        raise UploadError("PASTEFY_API_KEY is not set")
    headers = {"Authorization": f"Bearer {token}"}
    body = {
        "content": content,
        "title": filename,
        "visibility": "PUBLIC",
        "encrypted": False,
    }
    try:
        async with session.post(PASTEFY_ENDPOINT, json=body, headers=headers) as response:
            if response.status >= 400:
                raise UploadError(f"Pastefy rejected the upload (HTTP {response.status})")
            payload = await _json(response)
    except aiohttp.ClientError as error:
        raise UploadError(f"Pastefy request failed: {error}") from error

    if payload.get("success") is False:
        raise UploadError("Pastefy did not accept the paste")
    url = payload.get("url")
    if isinstance(url, str) and url:
        return url
    paste = payload.get("paste")
    paste_id = (paste.get("id") if isinstance(paste, dict) else None) or payload.get("id")
    if not isinstance(paste_id, str) or not paste_id:
        raise UploadError("Pastefy response did not contain a paste ID or URL")
    return f"https://pastefy.app/{paste_id}"


def describe(error: BaseException) -> str:
    """Short, embed-friendly error text."""

    return truncate(str(error), 400)
