"""Klient HTTP usługi Storage (NODE-STORAGE) — zgodny z KONTRAKTEM.

Usługa Storage to jedyny komponent zapisujący pliki na współdzielonym folderze.
Ten moduł udostępnia mały, SYNCHRONICZNY klient (httpx.Client) używany przez
konsumenta kolejki (queue_worker), ponieważ pika pracuje w wątku blokującym.

Wykorzystywane endpointy (patrz tabela w QUEUE_STORAGE_CONTRACT.md §1):
- GET  /nodes/{id}             — metadane węzła
- GET  /nodes/{id}/content     — pobranie strumienia pliku (bajty)
- POST /folders/{parentId}/text?name={n} — zapis tekstu (body=UTF-8), 201 { id, size }
"""

from __future__ import annotations

from typing import Optional

import httpx


class StorageError(Exception):
    """Błąd komunikacji z usługą Storage (sieć / kod != 2xx)."""


class StorageClient:
    """Cienki synchroniczny klient usługi Storage."""

    def __init__(self, base_url: str, timeout: float = 120.0) -> None:
        # Ucinamy końcowy ukośnik, aby łączenie ścieżek było jednoznaczne.
        self._base_url = base_url.rstrip("/")
        self._timeout = timeout

    def _client(self) -> httpx.Client:
        return httpx.Client(base_url=self._base_url, timeout=self._timeout)

    def get_node(self, node_id: str) -> dict:
        """Pobiera metadane węzła: { id, name, kind, folder, relPath, size, checksum, ... }."""
        try:
            with self._client() as c:
                resp = c.get(f"/nodes/{node_id}")
                resp.raise_for_status()
                return resp.json()
        except httpx.HTTPError as exc:
            raise StorageError(f"get_node({node_id}) nie powiodło się: {exc}") from exc

    def download(self, node_id: str) -> bytes:
        """Pobiera surowe bajty zawartości pliku (GET /nodes/{id}/content)."""
        try:
            with self._client() as c:
                resp = c.get(f"/nodes/{node_id}/content")
                resp.raise_for_status()
                return resp.content
        except httpx.HTTPError as exc:
            raise StorageError(f"download({node_id}) nie powiodło się: {exc}") from exc

    def write_text(self, parent_id: str, name: str, text: str) -> str:
        """Zapisuje plik tekstowy w folderze `parent_id` i zwraca jego id.

        POST /folders/{parentId}/text?name={n}, body = UTF-8 (text/plain),
        odpowiedź 201 { id, size } (wg KONTRAKTU). Zwracamy pole `id`.
        """
        try:
            with self._client() as c:
                resp = c.post(
                    f"/folders/{parent_id}/text",
                    params={"name": name},
                    content=text.encode("utf-8"),
                    headers={"Content-Type": "text/plain; charset=utf-8"},
                )
                resp.raise_for_status()
                data = resp.json()
        except httpx.HTTPError as exc:
            raise StorageError(
                f"write_text(parent={parent_id}, name={name}) nie powiodło się: {exc}"
            ) from exc

        new_id: Optional[str] = data.get("id") if isinstance(data, dict) else None
        if not new_id:
            raise StorageError(
                f"write_text: usługa Storage nie zwróciła pola 'id' (odpowiedź: {data!r})"
            )
        return new_id
