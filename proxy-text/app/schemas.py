"""Modele Pydantic dla endpointów proxy-text."""

from __future__ import annotations

from typing import Any

from pydantic import BaseModel, Field


# --- /healthz ---------------------------------------------------------------

class HealthResponse(BaseModel):
    status: str = "ok"
    mode: str
    upstream: str
    upstreamReachable: bool
    # Czy proxy samo zarządza procesem modelu i czy ten proces aktualnie działa.
    managed: bool = False
    modelProcessRunning: bool = False


# --- /summarize -------------------------------------------------------------

class SummarizeRequest(BaseModel):
    transcript: str = Field(..., description="Pełny tekst transkrypcji do podsumowania.")
    language: str = Field("pl", description="Język podsumowania (np. 'pl', 'en').")
    maxTokens: int | None = Field(
        None, description="Opcjonalny limit tokenów odpowiedzi; domyślnie SUMMARY_MAX_TOKENS."
    )


class SummarizeResponse(BaseModel):
    """Zgodne z OPIS §6.4 SummarizeResult (bez pól transportowych kolejki)."""

    summary: str = ""
    decisions: list[str] = Field(default_factory=list)
    tasks: list[str] = Field(default_factory=list)
    tokensIn: int = 0
    tokensOut: int = 0


# --- /v1/chat/completions ---------------------------------------------------
# Treść przekazywana jest 1:1 do upstreamu, więc nie narzucamy sztywnego
# schematu — akceptujemy dowolny obiekt zgodny z OpenAI Chat Completions.

class ChatCompletionsRequest(BaseModel):
    model_config = {"extra": "allow"}

    model: str | None = None
    messages: list[dict[str, Any]] | None = None
    max_tokens: int | None = None
    temperature: float | None = None
    stream: bool | None = False
    tools: Any | None = None
    tool_choice: Any | None = None
