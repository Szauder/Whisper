"""Konfiguracja usługi NODE-AUDIO ładowana ze zmiennych środowiskowych / pliku .env."""

from __future__ import annotations

from functools import lru_cache
from typing import List

from pydantic import field_validator
from pydantic_settings import BaseSettings, SettingsConfigDict


class Settings(BaseSettings):
    """Ustawienia usługi. Wszystkie pola można nadpisać zmienną środowiskową o tej samej nazwie."""

    model_config = SettingsConfigDict(
        env_file=".env",
        env_file_encoding="utf-8",
        case_sensitive=False,
        extra="ignore",
    )

    # Sieć
    host: str = "0.0.0.0"
    port: int = 8001

    # Przełącznik bezpieczeństwa (OWASP demo): vulnerable | hardened
    mode: str = "vulnerable"

    # Ścieżki do zainstalowanych binariów (realne domyślne wartości na tej maszynie)
    whisper_cli: str = (
        "C:/Users/Dawid/Desktop/llm/modele/"
        "whisper-small_whisper.cpp-v1.9.6/Release/whisper-cli.exe"
    )
    whisper_model: str = (
        "C:/Users/Dawid/Desktop/llm/modele/"
        "whisper-small_whisper.cpp-v1.9.6/models/ggml-small.bin"
    )
    ffmpeg_path: str = (
        "C:/Users/Dawid/AppData/Local/Microsoft/WinGet/Packages/"
        "Gyan.FFmpeg_Microsoft.Winget.Source_8wekyb3d8bbwe/"
        "ffmpeg-9.1-full_build/bin/ffmpeg.exe"
    )

    # Parametry transkrypcji
    language: str = "auto"
    threads: int = 6

    # Limity i wejście
    max_file_mb: int = 512
    incoming_dir: str = "./incoming"
    allowed_extensions: str = ".mp3,.mp4,.wav,.flac,.ogg,.m4a"

    @field_validator("mode")
    @classmethod
    def _normalize_mode(cls, v: str) -> str:
        v = (v or "").strip().lower()
        if v not in ("vulnerable", "hardened"):
            # Nieznana wartość → bezpieczna domyślna interpretacja jako vulnerable (demo).
            return "vulnerable"
        return v

    @property
    def is_hardened(self) -> bool:
        return self.mode == "hardened"

    @property
    def allowed_extensions_list(self) -> List[str]:
        return [
            e.strip().lower() if e.strip().startswith(".") else "." + e.strip().lower()
            for e in self.allowed_extensions.split(",")
            if e.strip()
        ]

    @property
    def max_file_bytes(self) -> int:
        return self.max_file_mb * 1024 * 1024


@lru_cache
def get_settings() -> Settings:
    """Zwraca pojedynczą (cache'owaną) instancję ustawień."""
    return Settings()
