"""Walidacje zależne od trybu MODE (vulnerable | hardened).

Projekt edukacyjny (cyberbezpieczeństwo / OWASP) — OBA tryby są celowe:
- ``vulnerable`` demonstruje typowe podatności (path traversal, brak limitów,
  zaufanie do rozszerzenia pliku),
- ``hardened`` pokazuje zabezpieczenia (kanonizacja nazw, limity, magic bytes,
  ograniczenie protokołów ffmpeg).

Odpowiada warstwie bezpieczeństwa z OPIS_PROJEKTU.md §13 oraz logice z
main-service/MainService/Services/WhisperService.cs.
"""

from __future__ import annotations

import os
import unicodedata
from typing import List, Optional

try:
    import filetype  # type: ignore
except Exception:  # pragma: no cover - zależność opcjonalna przy imporcie
    filetype = None  # type: ignore


class ValidationError(Exception):
    """Błąd walidacji wejścia (mapowany na HTTP 4xx w warstwie API)."""


# Sygnatury (magic bytes) dla obsługiwanych kontenerów audio/wideo — używane w trybie
# hardened, gdy pakiet `filetype` nie rozpozna pliku (lub nie jest dostępny).
_MAGIC_SIGNATURES: List[tuple[int, bytes]] = [
    (0, b"ID3"),              # MP3 z tagiem ID3
    (0, b"\xff\xfb"),         # MP3 (MPEG-1 Layer 3)
    (0, b"\xff\xf3"),         # MP3
    (0, b"\xff\xf2"),         # MP3
    (0, b"RIFF"),             # WAV (RIFF....WAVE)
    (0, b"fLaC"),             # FLAC
    (0, b"OggS"),             # OGG
    (4, b"ftyp"),             # MP4 / M4A (box 'ftyp' na offsecie 4)
]


def safe_filename(original: str) -> str:
    """Kanonizuje nazwę pliku, usuwając próby path traversal (tryb hardened).

    Bierze wyłącznie ostatni składnik ścieżki i odrzuca znaki niebezpieczne.
    """
    name = original or "upload"
    # Normalizacja Unicode i odcięcie katalogów (zarówno / jak i \).
    name = unicodedata.normalize("NFKD", name)
    name = name.replace("\\", "/")
    name = os.path.basename(name)
    name = name.replace("\x00", "")
    # Dopuszczalny zestaw znaków.
    allowed = []
    for ch in name:
        if ch.isalnum() or ch in (".", "-", "_", " "):
            allowed.append(ch)
        else:
            allowed.append("_")
    cleaned = "".join(allowed).strip(". ")
    # Zabezpieczenie przed nazwami typu "..", pustą nazwą itp.
    if not cleaned or set(cleaned) <= {"."}:
        cleaned = "upload"
    return cleaned


def check_extension(filename: str, allowed: List[str]) -> None:
    """Sprawdza rozszerzenie pliku względem listy dozwolonych (oba tryby)."""
    ext = os.path.splitext(filename or "")[1].lower()
    if ext not in allowed:
        raise ValidationError(
            f"Niedozwolone rozszerzenie pliku: '{ext or '(brak)'}'. "
            f"Dozwolone: {', '.join(allowed)}"
        )


def check_size(size_bytes: int, max_bytes: int) -> None:
    """Sprawdza limit rozmiaru pliku (tylko tryb hardened wywołuje tę funkcję)."""
    if size_bytes > max_bytes:
        raise ValidationError(
            f"Plik za duży: {size_bytes} B (limit {max_bytes} B)."
        )


def check_magic_bytes(head: bytes) -> None:
    """Weryfikuje zawartość pliku po sygnaturze (magic bytes) — tryb hardened.

    Najpierw próbuje pakietu `filetype`, a w razie jego braku stosuje prostą
    tablicę sygnatur. Rzuca ValidationError, gdy plik nie wygląda na audio/wideo.
    """
    if not head:
        raise ValidationError("Pusty plik — brak danych do weryfikacji.")

    if filetype is not None:
        kind = filetype.guess(head)
        if kind is not None and (
            kind.mime.startswith("audio/") or kind.mime.startswith("video/")
        ):
            return
        # filetype rozpoznał coś, co nie jest audio/wideo → odrzucamy.
        if kind is not None:
            raise ValidationError(
                f"Zawartość pliku nie jest audio/wideo (wykryto: {kind.mime})."
            )

    # Fallback: ręczne porównanie sygnatur.
    for offset, sig in _MAGIC_SIGNATURES:
        if head[offset : offset + len(sig)] == sig:
            return

    raise ValidationError(
        "Zawartość pliku nie pasuje do żadnego obsługiwanego formatu audio/wideo "
        "(weryfikacja magic bytes)."
    )


def validate_upload_hardened(
    filename: str,
    head: bytes,
    size_bytes: int,
    allowed_ext: List[str],
    max_bytes: int,
) -> str:
    """Pełna walidacja w trybie hardened. Zwraca bezpieczną nazwę pliku."""
    safe = safe_filename(filename)
    check_extension(safe, allowed_ext)
    check_size(size_bytes, max_bytes)
    check_magic_bytes(head)
    return safe


def resolve_incoming_name_vulnerable(filename: str) -> str:
    """Tryb vulnerable: zwraca oryginalną nazwę BEZ kanonizacji.

    INTENCJONALNA PODATNOŚĆ (demo path traversal): nazwa pochodzi wprost z wejścia,
    więc wartość w stylu ``../../evil.exe`` zostanie użyta bez zmian. Nie stosujemy
    tu żadnego limitu rozmiaru ani weryfikacji magic bytes.
    """
    return filename or "upload"
