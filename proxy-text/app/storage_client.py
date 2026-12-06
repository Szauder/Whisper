"""Synchroniczny klient usługi Storage (NODE-STORAGE).

Storage jest JEDYNĄ usługą zapisującą pliki we współdzielonej strukturze — proxy-text
pobiera przez nią transkrypcję i przez nią zapisuje podsumowanie. Klient jest celowo
synchroniczny (httpx.Client), bo używa go blokujący konsument pika w osobnym wątku.

Trasy zgodne z kontraktem (QUEUE_STORAGE_CONTRACT.md §1):
  * GET  /nodes/{id}/content          — pobierz bajty pliku,
  * POST /folders/{parentId}/text?name= — zapis tekstu (body=UTF-8), 201 { id, size }.
"""

from __future__ import annotations

import httpx

from .config import settings


class StorageClient:
    """Cienki, synchroniczny klient HTTP do usługi Storage."""

    def __init__(self, base_url: str | None = None, timeout_seconds: float = 60.0) -> None:
        self._base = (base_url or settings.STORAGE_BASE_URL).rstrip("/")
        self._timeout = timeout_seconds

    def download_text(self, node_id: str) -> str:
        """GET /nodes/{id}/content — zwraca zawartość pliku jako tekst UTF-8."""
        url = f"{self._base}/nodes/{node_id}/content"
        with httpx.Client(timeout=self._timeout) as client:
            resp = client.get(url)
            resp.raise_for_status()
            # Storage serwuje bajty; dekodujemy jako UTF-8 (transkrypcje to tekst).
            return resp.content.decode("utf-8", errors="replace")

    def write_text(self, parent_id: str, name: str, text: str) -> str:
        """POST /folders/{parentId}/text?name= — zapis tekstu; zwraca `id` nowego pliku.

        Body to surowy tekst UTF-8 (text/plain) zgodnie z kontraktem. Gdy nazwa
        istnieje — Storage nadpisuje, zachowując dotychczasowe id.
        """
        url = f"{self._base}/folders/{parent_id}/text"
        with httpx.Client(timeout=self._timeout) as client:
            resp = client.post(
                url,
                params={"name": name},
                content=text.encode("utf-8"),
                headers={"Content-Type": "text/plain; charset=utf-8"},
            )
            resp.raise_for_status()
            data = resp.json()
            return str(data["id"])


# Domyślna instancja współdzielona przez worker.
storage_client = StorageClient()
