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

    # Upstream — prawdziwy serwer LLM zgodny z OpenAI (llama.cpp / LM Studio).
    # Używany, gdy proxy NIE zarządza modelem (LLM_MANAGED=false) lub nie znajdzie binarki.
    LLM_UPSTREAM_URL: str = "http://localhost:8081/v1"
    LLM_MODEL: str = "mistral-small-3.2-24b-instruct-2506"
    LLM_API_KEY: str = "lm-studio"

    # --- Zarządzanie procesem modelu (llama-server) ---
    # Gdy włączone, proxy samo uruchamia DOKŁADNIE JEDEN serwer llama.cpp jako proces
    # potomny i przekazuje do niego ruch. Proces modelu ginie razem z proxy (patrz
    # process_guard). Gdy wyłączone lub brak binarki/modelu — proxy jest zwykłym
    # forwarderem do LLM_UPSTREAM_URL.
    # Ścieżki domyślnie względem katalogu usługi (CWD przy starcie): modele leżą
    # w ../../modele (obok folderu projekty). Konkretną maszynę nadpisz w .env.
    LLM_MANAGED: bool = True
    LLM_SERVER_EXE: str = (
        "../../modele/"
        "mistral-small-3.2-24b-instruct-2506-q4_k_m_llama.cpp-b12950/bin/llama-server.exe"
    )
    LLM_SERVER_MODEL: str = (
        "../../modele/"
        "mistral-small-3.2-24b-instruct-2506-q4_k_m_llama.cpp-b12950/models/Mistral-Small-3.2-24B-Instruct-2506-Q4_K_M.gguf"
    )
    LLM_SERVER_HOST: str = "127.0.0.1"
    LLM_SERVER_PORT: int = 8081
    LLM_SERVER_CTX: int = 8192
    LLM_SERVER_THREADS: int = 6
    LLM_SERVER_EXTRA_ARGS: str = ""
    LLM_SERVER_STARTUP_TIMEOUT: int = 120

    # --- Preprompt (konfigurowalna instrukcja systemowa) ---
    # Ścieżka do pliku .txt z promptem systemowym doklejanym na początek rozmowy
    # wysyłanej do modelu przez /v1/chat/completions. Domyślnie plik leży w katalogu
    # usługi (CWD przy starcie). Pusty lub brakujący plik = brak prepromptu. Plik jest
    # czytany na bieżąco (wg czasu modyfikacji), więc zmiany działają bez restartu.
    PREPROMPT_FILE: str = "preprompt.txt"

    # Parametry wywołań
    TIMEOUT_SECONDS: int = 600
    TEMPERATURE: float = 0.3
    SUMMARY_MAX_TOKENS: int = 700

    # Limit długości wejścia (wymuszany TYLKO w trybie hardened)
    MAX_INPUT_CHARS: int = 200_000

    # --- Usługa Storage (jedyny zapisujący pliki na współdzielonym folderze) ---
    STORAGE_BASE_URL: str = "http://localhost:5080"

    # --- RabbitMQ (kontrakt: localhost/5672/guest/guest, vhost "/") ---
    RABBIT_HOST: str = "localhost"
    RABBIT_PORT: int = 5672
    RABBIT_USER: str = "guest"
    RABBIT_PASSWORD: str = "guest"

    # Kolejki (durable). proxy-text konsumuje SUMMARIZE_QUEUE, publikuje RESULTS_QUEUE.
    SUMMARIZE_QUEUE: str = "text.summarize"
    RESULTS_QUEUE: str = "jobs.results"

    model_config = SettingsConfigDict(
        env_file=".env",
        env_file_encoding="utf-8",
        extra="ignore",
    )

    @property
    def is_hardened(self) -> bool:
        return self.MODE.strip().lower() == "hardened"


settings = Settings()
