"""Asynchroniczny klient przekazujący żądania do upstreamowego serwera LLM.

Upstream to serwer zgodny z OpenAI (llama.cpp / LM Studio). Klient dokleja
nagłówek Bearer z kluczem API i stosuje skonfigurowany timeout. Nazewnictwo
ścieżek (`/chat/completions`, `/models`) odpowiada temu, czego używa
`main-service/MainService/Services/LlmClient.cs`.
"""

from __future__ import annotations

from typing import Any

import httpx

from .config import settings
from .llm_server import llm_server


def _base_url() -> str:
    # Gdy proxy zarządza modelem — kierujemy do procesu potomnego; inaczej do upstreamu.
    return llm_server.effective_base()


def _headers() -> dict[str, str]:
    headers = {"Content-Type": "application/json"}
    if settings.LLM_API_KEY:
        headers["Authorization"] = f"Bearer {settings.LLM_API_KEY}"
    return headers


class LlmClient:
    """Cienki forwarder do upstreamu OpenAI-compatible."""

    def __init__(self, timeout_seconds: int | None = None) -> None:
        self._timeout = timeout_seconds if timeout_seconds is not None else settings.TIMEOUT_SECONDS

    async def chat_completions(self, body: dict[str, Any]) -> dict[str, Any]:
        """POST {upstream}/chat/completions — zwraca sparsowany JSON (stream:false)."""
        url = f"{_base_url()}/chat/completions"
        async with httpx.AsyncClient(timeout=self._timeout) as client:
            resp = await client.post(url, headers=_headers(), json=body)
            resp.raise_for_status()
            return resp.json()

    async def chat_completions_stream(self, body: dict[str, Any]):
        """Zwraca kontekst streamujący odpowiedź SSE z upstreamu (stream:true)."""
        url = f"{_base_url()}/chat/completions"
        client = httpx.AsyncClient(timeout=self._timeout)
        request = client.build_request("POST", url, headers=_headers(), json=body)
        # Wywołujący odpowiada za zamknięcie strumienia i klienta.
        return client, request

    async def models(self) -> dict[str, Any]:
        """GET {upstream}/models — lista modeli z upstreamu."""
        url = f"{_base_url()}/models"
        async with httpx.AsyncClient(timeout=self._timeout) as client:
            resp = await client.get(url, headers=_headers())
            resp.raise_for_status()
            return resp.json()

    async def ping(self, timeout_seconds: float = 3.0) -> bool:
        """Krótka próba dostępności upstreamu (GET /models). Nigdy nie rzuca."""
        url = f"{_base_url()}/models"
        try:
            async with httpx.AsyncClient(timeout=timeout_seconds) as client:
                resp = await client.get(url, headers=_headers())
                return resp.is_success
        except Exception:
            return False


llm_client = LlmClient()
