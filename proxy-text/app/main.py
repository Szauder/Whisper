"""FastAPI — NODE-LLM proxy (proxy-text).

Proxy stoi pomiędzy serwerem modelu LLM (zgodnym z OpenAI) a usługą główną C#
(NODE-MAIN). Wystawia ten sam interfejs OpenAI, dzięki czemu NODE-MAIN wystarczy
przestawić `Llm:BaseUrl` na ten proxy. Dodatkowo dokłada warstwę MODE (§13)
oraz pomocniczy endpoint /summarize (§6.4).
"""

from __future__ import annotations

import contextlib
from typing import Any

from fastapi import FastAPI, HTTPException
from fastapi.responses import JSONResponse, StreamingResponse

from . import __version__
from .config import settings
from .llm_client import llm_client
from .llm_server import llm_server
from .parsing import extract_content, extract_usage, parse_structured
from .preprompt import apply_preprompt
from .prompts import build_summary_messages
from .toolids import normalize_request_ids, normalize_response_ids
from .queue_worker import start_worker, stop_worker
from .schemas import (
    ChatCompletionsRequest,
    HealthResponse,
    SummarizeRequest,
    SummarizeResponse,
)


@contextlib.asynccontextmanager
async def lifespan(_app: FastAPI):
    """Start/stop procesu modelu LLM oraz wątku konsumenta kolejki.

    Start modelu nie blokuje uruchomienia usługi — gdy model nie wstanie, /healthz
    i tak odpowiada, a błąd wyjdzie dopiero przy próbie użycia LLM. Po starcie modelu
    uruchamiamy wątek konsumenta `text.summarize` (daemon) — /alive działa nawet gdy
    RabbitMQ jest niedostępny (wątek sam ponawia połączenie).
    """
    with contextlib.suppress(Exception):
        await llm_server.ensure_started()
    with contextlib.suppress(Exception):
        start_worker()
    try:
        yield
    finally:
        with contextlib.suppress(Exception):
            stop_worker()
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


# --- /alive -----------------------------------------------------------------

@app.get("/alive")
async def alive() -> JSONResponse:
    """Lekka sonda żywotności (bez sondowania upstreamu) — dla panelu Status NODE-MAIN."""
    return JSONResponse(status_code=200, content={"status": "alive", "node": "NODE-LLM"})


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

    # Doklej konfigurowalny preprompt (instrukcja systemowa z pliku .txt) na początek
    # rozmowy. Pusty/brakujący plik = bez zmian.
    body["messages"] = apply_preprompt(body.get("messages"))

    # Ujednolić identyfikatory tool-call do 9 znaków (wymóg szablonu Mistral).
    normalize_request_ids(body)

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

    # Przepisz identyfikatory tool-call w odpowiedzi, aby klient odesłał je w formacie
    # akceptowanym przez model w kolejnej turze pętli narzędzi.
    normalize_response_ids(data)
    return JSONResponse(content=data)


# --- /summarize -------------------------------------------------------------
# Pomocniki parsowania (extract_content / extract_usage / parse_structured) są
# współdzielone z konsumentem kolejki — patrz `app/parsing.py`.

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

    content = extract_content(data)
    tokens_in, tokens_out = extract_usage(data)
    summary, decisions, tasks = parse_structured(content)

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
