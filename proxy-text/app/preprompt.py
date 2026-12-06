"""Wczytywanie konfigurowalnego prepromptu (instrukcji systemowej) z pliku .txt.

Operator może umieścić w katalogu usługi plik tekstowy (domyślnie ``preprompt.txt``)
z instrukcją systemową, która jest doklejana na początek rozmowy wysyłanej do modelu
przez ``/v1/chat/completions``. Plik jest czytany na bieżąco (z pamięcią podręczną wg
czasu modyfikacji), więc zmiany działają bez restartu usługi. Pusty lub brakujący
plik oznacza po prostu brak prepromptu.
"""

from __future__ import annotations

import logging
import os
from typing import Any

from .config import settings

_log = logging.getLogger("proxy-text.preprompt")

_cache_text: str = ""
_cache_mtime: float | None = None
_cache_path: str | None = None


def load_preprompt() -> str:
    """Zwraca treść prepromptu z pliku (lub ``""`` gdy brak/pusty).

    Wynik jest cache'owany wg (ścieżka, mtime) — plik czytamy ponownie dopiero
    gdy zmieni się jego czas modyfikacji.
    """
    global _cache_text, _cache_mtime, _cache_path

    path = settings.PREPROMPT_FILE.strip()
    if not path:
        return ""

    try:
        mtime = os.path.getmtime(path)
    except OSError:
        # Brak pliku to poprawny stan — po prostu nie doklejamy prepromptu.
        if _cache_path is not None:
            _log.info("Plik prepromptu %s zniknął — brak prepromptu.", path)
        _cache_text, _cache_mtime, _cache_path = "", None, None
        return ""

    if path == _cache_path and mtime == _cache_mtime:
        return _cache_text

    try:
        with open(path, "r", encoding="utf-8") as fh:
            text = fh.read().strip()
    except OSError as exc:
        _log.warning("Nie udało się odczytać pliku prepromptu %s: %s", path, exc)
        return _cache_text

    _cache_text, _cache_mtime, _cache_path = text, mtime, path
    if text:
        _log.info("Wczytano preprompt z %s (%d znaków).", path, len(text))
    else:
        _log.info("Plik prepromptu %s jest pusty — brak prepromptu.", path)
    return text


def apply_preprompt(messages: list[dict[str, Any]] | None) -> list[dict[str, Any]]:
    """Dokleja preprompt na początek instrukcji systemowej (jeśli skonfigurowany).

    Gdy rozmowa już zaczyna się od wiadomości ``system``, preprompt jest DOKLEJANY
    do jej treści, a nie dodawany jako druga wiadomość ``system``. Niektóre szablony
    czatu (np. Mistral) dopuszczają tylko jedną wiadomość system na początku i dwie
    pod rząd kończą się błędem 400 („roles must alternate user/assistant"). Dopiero
    gdy pierwszej wiadomości system nie ma, wstawiamy nową.
    """
    msgs = list(messages or [])
    text = load_preprompt()
    if not text:
        return msgs

    if msgs and msgs[0].get("role") == "system" and isinstance(msgs[0].get("content"), str):
        first = dict(msgs[0])
        existing = (first.get("content") or "").strip()
        first["content"] = f"{text}\n\n{existing}" if existing else text
        return [first, *msgs[1:]]

    return [{"role": "system", "content": text}, *msgs]
