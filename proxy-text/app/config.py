"""Konfiguracja usługi — wczytywana ze zmiennych środowiskowych / pliku .env."""

from __future__ import annotations

from pydantic_settings import BaseSettings, SettingsConfigDict


class Settings(BaseSettings):
    """Ustawienia proxy-text (NODE-LLM).

    Wszystkie wartości mają domyślne, więc serwis startuje bez .env.
    Zmienne odpowiadają nazwom pól (wielkość liter bez znaczenia).
    """

    # Nasłuch HTTP
    HOST: str = "0.0.0.0"
    PORT: int = 8002

    # Przełącznik bezpieczeństwa: "vulnerable" | "hardened" (OPIS §13)
    MODE: str = "vulnerable"

    # Upstream — prawdziwy serwer LLM zgodny z OpenAI (llama.cpp / LM Studio)
    LLM_UPSTREAM_URL: str = "http://localhost:8081/v1"
    LLM_MODEL: str = "qwen2.5-3b-instruct"
    LLM_API_KEY: str = "lm-studio"

    # Parametry wywołań
    TIMEOUT_SECONDS: int = 600
    TEMPERATURE: float = 0.3
    SUMMARY_MAX_TOKENS: int = 700

    # Limit długości wejścia (wymuszany TYLKO w trybie hardened)
    MAX_INPUT_CHARS: int = 200_000

    model_config = SettingsConfigDict(
        env_file=".env",
        env_file_encoding="utf-8",
        extra="ignore",
    )

    @property
    def is_hardened(self) -> bool:
        return self.MODE.strip().lower() == "hardened"


settings = Settings()
