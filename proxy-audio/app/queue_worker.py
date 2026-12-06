"""Konsument RabbitMQ dla kolejki `audio.transcribe` (NODE-AUDIO).

Zgodny z QUEUE_STORAGE_CONTRACT.md §2/§3:
- połączenie blokujące (pika.BlockingConnection), kolejki durable,
- basic_qos(prefetch_count=1), ręczny ack (competing consumers),
- publikacja wyników do `jobs.results` jako persistent (delivery_mode=2),
- do kolejek trafiają WYŁĄCZNIE id struktury — bajty plików idą przez Storage.

Przepływ pojedynczej wiadomości `{recordingId, audioId, folderId, baseName, retryCount}`:
1. pobierz bajty audio z Storage (download(audioId)) → plik tymczasowy,
2. uruchom istniejący pipeline whisper (asyncio.run(whisper_runner.transcribe(...))),
3. zapisz transkrypcję przez Storage (write_text) → transcriptId,
4. opublikuj do `jobs.results` wynik transcribe/ok,
5. basic_ack. Przy dowolnym wyjątku: publikacja wyniku transcribe/error + basic_ack
   (bez nieskończonego requeue). Zawsze sprzątaj plik tymczasowy.
"""

from __future__ import annotations

import asyncio
import hashlib
import json
import logging
import os
import tempfile
import threading
import time
import uuid

import pika

from .config import Settings, get_settings
from .storage_client import StorageClient
from . import whisper_runner

log = logging.getLogger("proxy-audio.worker")

# Odstęp ponawiania połączenia z RabbitMQ (sekundy), z prostym backoffem do limitu.
_RECONNECT_MIN_SECONDS = 2.0
_RECONNECT_MAX_SECONDS = 30.0

# Mapowanie kategorii audio → rozszerzenie pliku tymczasowego (gdy znamy nazwę węzła).
_AUDIO_EXTS = (".mp3", ".mp4", ".wav", ".flac", ".ogg", ".m4a")


def _guess_extension(storage: StorageClient, audio_id: str) -> str:
    """Próbuje ustalić rozszerzenie pliku na podstawie nazwy węzła w Storage.

    whisper_runner akceptuje dowolną ścieżkę (ffmpeg rozpoznaje format po zawartości),
    więc w razie problemu bezpiecznie zwracamy `.bin`.
    """
    try:
        node = storage.get_node(audio_id)
        name = (node.get("name") or "") if isinstance(node, dict) else ""
        _, ext = os.path.splitext(name)
        ext = ext.lower()
        if ext in _AUDIO_EXTS:
            return ext
    except Exception:  # pragma: no cover - metadane są tylko pomocnicze
        pass
    return ".bin"


def _publish_result(channel: "pika.adapters.blocking_connection.BlockingChannel",
                    settings: Settings, payload: dict) -> None:
    """Publikuje wynik do kolejki `jobs.results` (durable, persistent)."""
    channel.basic_publish(
        exchange="",
        routing_key=settings.results_queue,
        body=json.dumps(payload).encode("utf-8"),
        properties=pika.BasicProperties(
            content_type="application/json",
            delivery_mode=2,  # persistent
        ),
    )


def _process_message(channel, settings: Settings, storage: StorageClient,
                     body: bytes) -> None:
    """Przetwarza pojedynczą wiadomość z `audio.transcribe` i publikuje wynik."""
    msg = json.loads(body.decode("utf-8"))
    recording_id = msg.get("recordingId")
    audio_id = msg.get("audioId")
    folder_id = msg.get("folderId")
    base_name = msg.get("baseName")

    log.info(
        "Odebrano zadanie transkrypcji recordingId=%s audioId=%s folderId=%s baseName=%s",
        recording_id, audio_id, folder_id, base_name,
    )

    tmp_path = None
    try:
        # 1. Pobranie bajtów audio z usługi Storage.
        audio_bytes = storage.download(audio_id)
        if not audio_bytes:
            raise RuntimeError("Usługa Storage zwróciła pusty plik audio.")

        # Suma kontrolna materiału audio (format jak w reszcie usługi: "sha256:<hex>").
        audio_checksum = "sha256:" + hashlib.sha256(audio_bytes).hexdigest()

        # Zapis do pliku tymczasowego z sensownym rozszerzeniem.
        ext = _guess_extension(storage, audio_id)
        tmp_dir = os.path.join(tempfile.gettempdir(), "proxyaudio_queue")
        os.makedirs(tmp_dir, exist_ok=True)
        tmp_path = os.path.join(tmp_dir, uuid.uuid4().hex + ext)
        with open(tmp_path, "wb") as fh:
            fh.write(audio_bytes)

        # 2. Istniejący pipeline whisper (async → uruchamiamy w wątku blokującym).
        parsed = asyncio.run(whisper_runner.transcribe(settings, tmp_path))

        # 3. Zapis transkrypcji przez Storage → transcriptId.
        transcript_name = f"{base_name}.transkrypcja.txt"
        transcript_id = storage.write_text(folder_id, transcript_name, parsed.text)

        # 4. Publikacja wyniku transcribe/ok do `jobs.results`.
        result = {
            "recordingId": recording_id,
            "stage": "transcribe",
            "status": "ok",
            "transcriptId": transcript_id,
            "language": parsed.language,
            "confidence": parsed.confidence,
            "durationSec": parsed.duration_sec,
            "audioChecksum": audio_checksum,
        }
        _publish_result(channel, settings, result)
        log.info(
            "Transkrypcja OK recordingId=%s transcriptId=%s język=%s",
            recording_id, transcript_id, parsed.language,
        )
    except Exception as exc:  # noqa: BLE001 - raportujemy każdy błąd jako wynik/error
        log.exception("Błąd transkrypcji recordingId=%s: %s", recording_id, exc)
        try:
            _publish_result(
                channel,
                settings,
                {
                    "recordingId": recording_id,
                    "stage": "transcribe",
                    "status": "error",
                    "error": str(exc),
                },
            )
        except Exception:  # pragma: no cover - błąd publikacji nie może zablokować ack
            log.exception("Nie udało się opublikować wyniku błędu do %s", settings.results_queue)
    finally:
        # 5. Sprzątanie pliku tymczasowego.
        if tmp_path:
            try:
                if os.path.exists(tmp_path):
                    os.remove(tmp_path)
            except OSError:  # pragma: no cover
                pass


def _on_message(channel, method, _properties, body, *, settings: Settings,
               storage: StorageClient) -> None:
    """Callback pika: przetwarza wiadomość i ZAWSZE wykonuje basic_ack.

    Nie ponawiamy w nieskończoność (brak requeue) — błąd zgłaszamy jako wynik/error,
    a ponawianiem zarządza main-service (retryCount wg KONTRAKTU §3).
    """
    try:
        _process_message(channel, settings, storage, body)
    except Exception:  # pragma: no cover - defensywnie, _process_message łapie sam
        log.exception("Nieoczekiwany błąd w obsłudze wiadomości")
    finally:
        channel.basic_ack(delivery_tag=method.delivery_tag)


def _run_consumer_once(settings: Settings, storage: StorageClient) -> None:
    """Jedno pełne połączenie i pętla konsumpcji (do czasu zerwania/zamknięcia)."""
    credentials = pika.PlainCredentials(settings.rabbit_user, settings.rabbit_password)
    params = pika.ConnectionParameters(
        host=settings.rabbit_host,
        port=settings.rabbit_port,
        credentials=credentials,
        heartbeat=60,
        blocked_connection_timeout=300,
    )
    connection = pika.BlockingConnection(params)
    try:
        channel = connection.channel()
        # Kolejki durable (konsumowana + wynikowa) — zgodnie z KONTRAKTEM.
        channel.queue_declare(queue=settings.transcribe_queue, durable=True)
        channel.queue_declare(queue=settings.results_queue, durable=True)
        channel.basic_qos(prefetch_count=1)

        def _cb(ch, method, properties, body):
            _on_message(ch, method, properties, body, settings=settings, storage=storage)

        channel.basic_consume(
            queue=settings.transcribe_queue,
            on_message_callback=_cb,
            auto_ack=False,
        )
        log.info(
            "Nasłuch kolejki '%s' (RabbitMQ %s:%s), wyniki → '%s'.",
            settings.transcribe_queue, settings.rabbit_host, settings.rabbit_port,
            settings.results_queue,
        )
        channel.start_consuming()
    finally:
        try:
            connection.close()
        except Exception:  # pragma: no cover
            pass


def run_worker(stop_event: threading.Event | None = None) -> None:
    """Pętla nadrzędna: łączy się z RabbitMQ i ponawia z backoffem przy awariach.

    Dzięki temu usługa (FastAPI) startuje i odpowiada na /alive nawet gdy RabbitMQ
    jest chwilowo niedostępny — wątek konsumenta po prostu ponawia połączenie.
    """
    settings = get_settings()
    storage = StorageClient(settings.storage_base_url)
    backoff = _RECONNECT_MIN_SECONDS

    while stop_event is None or not stop_event.is_set():
        try:
            _run_consumer_once(settings, storage)
            # Czyste zamknięcie (np. start_consuming przerwane) → reset backoffu.
            backoff = _RECONNECT_MIN_SECONDS
        except Exception as exc:  # noqa: BLE001 - łapiemy też AMQPConnectionError
            log.warning(
                "Brak połączenia z RabbitMQ (%s). Ponawiam za %.0fs.", exc, backoff
            )
            if stop_event is not None and stop_event.wait(backoff):
                break
            if stop_event is None:
                time.sleep(backoff)
            backoff = min(backoff * 2, _RECONNECT_MAX_SECONDS)


def start_worker_thread(stop_event: threading.Event | None = None) -> threading.Thread:
    """Uruchamia konsumenta w wątku-demonie, aby nie blokować serwera HTTP."""
    thread = threading.Thread(
        target=run_worker,
        kwargs={"stop_event": stop_event},
        name="audio-transcribe-worker",
        daemon=True,
    )
    thread.start()
    return thread
