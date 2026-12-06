"""Konsument RabbitMQ dla kolejki `text.summarize` (etap podsumowania pipeline'u).

Worker działa w osobnym WĄTKU demona uruchamianym z lifespan FastAPI — dzięki temu
endpointy HTTP (/alive, /healthz, …) działają niezależnie, a usługa wstaje nawet gdy
RabbitMQ jest chwilowo niedostępny (wątek po prostu ponawia połączenie z backoffem).

Przepływ per wiadomość (kontrakt §3 krok 5):
  1. pobierz transkrypcję z Storage (GET /nodes/{transcriptId}/content),
  2. zbuduj prompt (build_summary_messages) i zawołaj LLM (chat_completions),
  3. sparsuj wynik (extract_content / extract_usage / parse_structured),
  4. zapisz podsumowanie przez Storage (POST /folders/{folderId}/text),
  5. opublikuj wynik na `jobs.results` (summarize/ok albo summarize/error),
  6. ręczny ack (prefetch=1, kolejki durable, publikacja persistent).
"""

from __future__ import annotations

import asyncio
import json
import logging
import threading
import time
from typing import Any

import pika

from .config import settings
from .llm_client import llm_client
from .parsing import (
    compose_summary_text,
    extract_content,
    extract_usage,
    parse_structured,
)
from .prompts import build_summary_messages
from .storage_client import storage_client

_log = logging.getLogger("proxy-text.queue_worker")

# Backoff przy niedostępnym RabbitMQ (sekundy) — rośnie do pułapu.
_RECONNECT_START = 2.0
_RECONNECT_MAX = 30.0


def _connection_params() -> pika.ConnectionParameters:
    """Parametry połączenia z RabbitMQ wg kontraktu (vhost '/')."""
    credentials = pika.PlainCredentials(settings.RABBIT_USER, settings.RABBIT_PASSWORD)
    return pika.ConnectionParameters(
        host=settings.RABBIT_HOST,
        port=settings.RABBIT_PORT,
        virtual_host="/",
        credentials=credentials,
        heartbeat=60,
        blocked_connection_timeout=30,
    )


def _run_llm(messages: list[dict[str, str]]) -> dict[str, Any]:
    """Synchroniczne wywołanie asynchronicznego klienta LLM (worker jest blokujący).

    Ciało żądania odpowiada temu budowanemu w endpoincie HTTP /summarize.
    """
    body = {
        "model": settings.LLM_MODEL,
        "messages": messages,
        "max_tokens": settings.SUMMARY_MAX_TOKENS,
        "temperature": settings.TEMPERATURE,
        "stream": False,
    }
    return asyncio.run(llm_client.chat_completions(body))


def _publish_result(channel: "pika.adapters.blocking_connection.BlockingChannel", payload: dict[str, Any]) -> None:
    """Publikuje wynik na kolejkę `jobs.results` (durable, persistent delivery_mode=2)."""
    channel.basic_publish(
        exchange="",
        routing_key=settings.RESULTS_QUEUE,
        body=json.dumps(payload, ensure_ascii=False).encode("utf-8"),
        properties=pika.BasicProperties(
            content_type="application/json",
            delivery_mode=2,  # persistent
        ),
    )


def _handle_message(channel, method, _properties, body: bytes) -> None:
    """Obsługa pojedynczej wiadomości z `text.summarize` (zawsze kończy się ack)."""
    recording_id: Any = None
    try:
        msg = json.loads(body.decode("utf-8"))
        recording_id = msg.get("recordingId")
        transcript_id = msg["transcriptId"]
        folder_id = msg["folderId"]
        base_name = msg["baseName"]
        language = msg.get("language", "pl")

        _log.info("Podsumowanie: recordingId=%s transcriptId=%s", recording_id, transcript_id)

        # 1. Pobierz transkrypcję z Storage.
        transcript = storage_client.download_text(transcript_id)

        # 2. + 3. Zawołaj LLM i sparsuj odpowiedź.
        messages = build_summary_messages(transcript, language)
        data = _run_llm(messages)
        content = extract_content(data)
        tokens_in, tokens_out = extract_usage(data)
        summary, decisions, tasks = parse_structured(content)

        # 4. Złóż pełny tekst i zapisz plik podsumowania przez Storage.
        full_text = compose_summary_text(summary, decisions, tasks)
        summary_name = f"{base_name}.transkrypcja.podsumowanie.txt"
        summary_id = storage_client.write_text(folder_id, summary_name, full_text)

        # 5. Opublikuj wynik OK na jobs.results (kontrakt §2).
        _publish_result(
            channel,
            {
                "recordingId": recording_id,
                "stage": "summarize",
                "status": "ok",
                "summaryId": summary_id,
                "summaryText": summary,
                "decisions": decisions,
                "tasks": tasks,
                "model": settings.LLM_MODEL,
                "tokensIn": tokens_in,
                "tokensOut": tokens_out,
            },
        )
        _log.info("Podsumowanie OK: recordingId=%s summaryId=%s", recording_id, summary_id)

    except Exception as exc:  # noqa: BLE001 — każdy błąd raportujemy i ackujemy
        _log.exception("Błąd podsumowania (recordingId=%s): %s", recording_id, exc)
        try:
            _publish_result(
                channel,
                {
                    "recordingId": recording_id,
                    "stage": "summarize",
                    "status": "error",
                    "error": str(exc),
                },
            )
        except Exception:  # noqa: BLE001 — nie blokuj ack, gdy publikacja błędu padnie
            _log.exception("Nie udało się opublikować wyniku błędu na %s", settings.RESULTS_QUEUE)

    finally:
        # 6. Ręczny ack — także po błędzie (ponawianiem steruje main-service, kontrakt §3).
        channel.basic_ack(delivery_tag=method.delivery_tag)


def _consume_once() -> None:
    """Jedno pełne połączenie + konsumpcja. Rzuca wyjątek, gdy połączenie padnie."""
    params = _connection_params()
    connection = pika.BlockingConnection(params)
    try:
        channel = connection.channel()
        # Kolejki durable (kontrakt §2). Deklarujemy obie, bo na obie publikujemy/czytamy.
        channel.queue_declare(queue=settings.SUMMARIZE_QUEUE, durable=True)
        channel.queue_declare(queue=settings.RESULTS_QUEUE, durable=True)
        channel.basic_qos(prefetch_count=1)
        channel.basic_consume(
            queue=settings.SUMMARIZE_QUEUE,
            on_message_callback=_handle_message,
            auto_ack=False,
        )
        _log.info("Nasłuch kolejki '%s' (prefetch=1, ręczny ack).", settings.SUMMARIZE_QUEUE)
        channel.start_consuming()
    finally:
        try:
            connection.close()
        except Exception:  # noqa: BLE001
            pass


def _worker_loop(stop_event: threading.Event) -> None:
    """Pętla wątku: łączy się z RabbitMQ i ponawia z backoffem, gdy broker jest niedostępny."""
    backoff = _RECONNECT_START
    while not stop_event.is_set():
        try:
            _consume_once()
            # Czysty powrót (np. zamknięcie kanału) — reset backoffu.
            backoff = _RECONNECT_START
        except Exception as exc:  # noqa: BLE001 — broker down / zerwane połączenie
            if stop_event.is_set():
                break
            _log.warning(
                "RabbitMQ niedostępny (%s). Ponawiam za %.0fs.", exc, backoff
            )
            # Przerywalne czekanie, by szybko reagować na zatrzymanie.
            stop_event.wait(backoff)
            backoff = min(backoff * 2, _RECONNECT_MAX)
    _log.info("Wątek workera zatrzymany.")


# Uchwyty do zarządzania wątkiem z lifespan.
_thread: threading.Thread | None = None
_stop_event: threading.Event | None = None


def start_worker() -> None:
    """Startuje konsumenta w wątku demona (wołane z lifespan FastAPI)."""
    global _thread, _stop_event
    if _thread is not None and _thread.is_alive():
        return
    _stop_event = threading.Event()
    _thread = threading.Thread(
        target=_worker_loop,
        args=(_stop_event,),
        name="summarize-consumer",
        daemon=True,
    )
    _thread.start()
    _log.info("Wystartował wątek konsumenta '%s'.", settings.SUMMARIZE_QUEUE)


def stop_worker(timeout: float = 5.0) -> None:
    """Sygnalizuje zatrzymanie wątku workera (best-effort, nie blokuje zamknięcia)."""
    global _thread, _stop_event
    if _stop_event is not None:
        _stop_event.set()
    if _thread is not None:
        _thread.join(timeout=timeout)
    _thread = None
    _stop_event = None
