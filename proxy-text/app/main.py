"""FastAPI — NODE-LLM proxy (proxy-text).

Proxy stoi pomiędzy serwerem modelu LLM (zgodnym z OpenAI) a usługą główną C#
(NODE-MAIN). Wystawia ten sam interfejs OpenAI, dzięki czemu NODE-MAIN wystarczy
przestawić `Llm:BaseUrl` na ten proxy. Dodatkowo dokłada warstwę MODE (§13)
oraz pomocniczy endpoint /summarize (§6.4).
"""

from __future__ import annotations

import contextlib
import json
import re
from typing import Any

from fastapi import FastAPI, HTTPException
from fastapi.responses import JSONResponse, StreamingResponse

from . import __version__
from .config import settings
from .llm_client import llm_client
from .llm_server import llm_server
from .prompts import build_summary_messages
from .schemas import (
    ChatCompletionsRequest,
    HealthResponse,
    SummarizeRequest,
    SummarizeResponse,
)


@contextlib.asynccontextmanager
async def lifespan(_app: FastAPI):
    """Start/stop pojedynczego procesu modelu LLM zarządzanego przez proxy.

    Start modelu nie blokuje uruchomienia usługi — gdy model nie wstanie, /healthz
    i tak odpowiada, a błąd wyjdzie dopiero przy próbie użycia LLM.
    """
    with contextlib.suppress(Exception):
        await llm_server.ensure_started()
    try:
        yield
    finally:
        llm_server.stop()


app = FastAPI(
    title="proxy-text (NODE-LLM)",
    version=__version__,
    description=(
        "Proxy HTTP zgodny z OpenAI, stojący pomiędzy serwerem LLM a usługą "
        "główną C#. Dokłada przełącznik bezpieczeństwa MODE i endpoint /summarize."
    ),
    lifespan=lifespan,
)


# --- /healthz ---------------------------------------------------------------

@app.get("/healthz", response_model=HealthResponse)
async def healthz() -> HealthResponse:
    """Żywotność usługi + sonda dostępności upstreamu.

    Zwraca 200 nawet gdy serwer LLM jest wyłączony (upstreamReachable=false).
    """
    reachable = await llm_client.ping()
    return HealthResponse(
        status="ok",
        mode=settings.MODE,
        upstream=llm_server.effective_base(),
        upstreamReachable=reachable,
        managed=settings.LLM_MANAGED,
        modelProcessRunning=llm_server.is_running(),
    )


# --- /v1/models -------------------------------------------------------------

@app.get("/v1/models")
async def list_models() -> JSONResponse:
    """Przekazuje listę modeli z upstreamu (GET {upstream}/models)."""
    with contextlib.suppress(Exception):
        await llm_server.ensure_started()
    try:
        data = await llm_client.models()
    except Exception as exc:  # noqa: BLE001 — chcemy czytelny 502 dla klienta
        raise HTTPException(status_code=502, detail=f"Upstream LLM error: {exc}") from exc
    return JSONResponse(content=data)


# --- /v1/chat/completions ---------------------------------------------------

@app.post("/v1/chat/completions")
async def chat_completions(req: ChatCompletionsRequest):
    """Drop-in dla LlmClient.cs — przekazuje ciało 1:1 do upstreamu.

    Obsługuje stream:false (zwraca JSON bez zmian). Dla stream:true robi
    passthrough strumienia text/event-stream.
    """
    body: dict[str, Any] = req.model_dump(exclude_none=True)

    with contextlib.suppress(Exception):
        await llm_server.ensure_started()

    if body.get("stream"):
        # Passthrough strumienia SSE z upstreamu.
        client, request = await llm_client.chat_completions_stream(body)

        async def event_stream():
            try:
                resp = await client.send(request, stream=True)
                async for chunk in resp.aiter_raw():
                    yield chunk
            finally:
                await client.aclose()

        return StreamingResponse(event_stream(), media_type="text/event-stream")

    try:
        data = await llm_client.chat_completions(body)
    except Exception as exc:  # noqa: BLE001
        raise HTTPException(status_code=502, detail=f"Upstream LLM error: {exc}") from exc
    return JSONResponse(content=data)


# --- /summarize -------------------------------------------------------------

def _extract_usage(data: dict[str, Any]) -> tuple[int, int]:
    """Wyciąga liczbę tokenów wejścia/wyjścia z odpowiedzi OpenAI (jeśli jest)."""
    usage = data.get("usage") or {}
    tokens_in = int(usage.get("prompt_tokens", 0) or 0)
    tokens_out = int(usage.get("completion_tokens", 0) or 0)
    return tokens_in, tokens_out


def _extract_content(data: dict[str, Any]) -> str:
    """Wyciąga treść wiadomości asystenta z choices[0].message.content."""
    try:
        choices = data.get("choices") or []
        if not choices:
            return ""
        message = choices[0].get("message") or {}
        content = message.get("content")
        return content if isinstance(content, str) else ""
    except (AttributeError, IndexError, TypeError):
        return ""


def _parse_structured(content: str) -> tuple[str, list[str], list[str]]:
    """Best-effort parsowanie JSON {summary, decisions, tasks} z odpowiedzi.

    Gdy model nie zwróci struktury — całość trafia do `summary`, listy puste.
    """
    text = content.strip()
    if not text:
        return "", [], []

    # Zdejmij ewentualne ogrodzenie ```json ... ```
    fenced = re.search(r"```(?:json)?\s*(\{.*\})\s*```", text, re.DOTALL)
    candidate = fenced.group(1) if fenced else text

    # Spróbuj znaleźć pierwszy obiekt JSON w tekście.
    if not fenced:
        brace = re.search(r"\{.*\}", candidate, re.DOTALL)
        if brace:
            candidate = brace.group(0)

    try:
        obj = json.loads(candidate)
        if isinstance(obj, dict) and "summary" in obj:
            summary = str(obj.get("summary", "") or "")
            decisions = [str(x) for x in (obj.get("decisions") or []) if str(x).strip()]
            tasks = [str(x) for x in (obj.get("tasks") or []) if str(x).strip()]
            return summary, decisions, tasks
    except (json.JSONDecodeError, TypeError, ValueError):
        pass

    # Fallback: brak struktury — zwróć całość jako summary.
    return text, [], []


@app.post("/summarize", response_model=SummarizeResponse)
async def summarize(req: SummarizeRequest) -> SummarizeResponse:
    """Buduje prompt podsumowania (zależny od MODE), woła upstream, parsuje wynik."""
    with contextlib.suppress(Exception):
        await llm_server.ensure_started()

    max_tokens = req.maxTokens or settings.SUMMARY_MAX_TOKENS
    messages = build_summary_messages(req.transcript, req.language)

    body = {
        "model": settings.LLM_MODEL,
        "messages": messages,
        "max_tokens": max_tokens,
        "temperature": settings.TEMPERATURE,
        "stream": False,
    }

    try:
        data = await llm_client.chat_completions(body)
    except Exception as exc:  # noqa: BLE001
        raise HTTPException(status_code=502, detail=f"Upstream LLM error: {exc}") from exc

    content = _extract_content(data)
    tokens_in, tokens_out = _extract_usage(data)
    summary, decisions, tasks = _parse_structured(content)

    return SummarizeResponse(
        summary=summary,
        decisions=decisions,
        tasks=tasks,
        tokensIn=tokens_in,
        tokensOut=tokens_out,
    )


def run() -> None:
    """Pomocniczy start przez `python -m app.main` (alternatywa dla uvicorn CLI)."""
    import uvicorn

    uvicorn.run(app, host=settings.HOST, port=settings.PORT)


if __name__ == "__main__":
    run()
