"""FastAPI — NODE-AUDIO: sieciowy proxy transkrypcji między whisper.cpp a NODE-MAIN."""

from __future__ import annotations

import hashlib
import logging
import os
import threading
from contextlib import asynccontextmanager

from fastapi import FastAPI, File, UploadFile
from fastapi.responses import JSONResponse

from .config import Settings, get_settings
from .schemas import (
    CapabilitiesResult,
    HealthResult,
    Segment,
    TranscribeResult,
)
from . import security
from . import whisper_runner

logging.basicConfig(level=logging.INFO)
log = logging.getLogger("proxy-audio")


@asynccontextmanager
async def lifespan(_app: FastAPI):
    """Cykl życia usługi: na starcie uruchamiamy konsumenta kolejki `audio.transcribe`.

    Konsument działa w osobnym wątku-demonie z własnym (blokującym) połączeniem pika,
    więc serwer HTTP (m.in. /alive) odpowiada od razu — nawet gdy RabbitMQ jest chwilowo
    niedostępny (wątek sam ponawia połączenie z backoffem). Import workera jest leniwy,
    aby ewentualny problem z zależnościami nie blokował startu HTTP.
    """
    stop_event = threading.Event()
    worker_thread = None
    try:
        from . import queue_worker  # import leniwy — bezpieczny start HTTP
        worker_thread = queue_worker.start_worker_thread(stop_event)
        log.info("Wątek konsumenta kolejki audio.transcribe uruchomiony.")
    except Exception:  # pragma: no cover - HTTP ma działać mimo problemu z workerem
        log.exception("Nie udało się uruchomić wątku konsumenta kolejki.")

    try:
        yield
    finally:
        # Sygnał zatrzymania (wątek-demon i tak nie blokuje zamknięcia procesu).
        stop_event.set()
        if worker_thread is not None:
            worker_thread.join(timeout=2.0)


app = FastAPI(
    title="NODE-AUDIO — proxy transkrypcji (whisper.cpp)",
    version="1.0.0",
    description=(
        "Sieciowy proxy HTTP między modelem transkrypcji (whisper.cpp) a usługą "
        "główną NODE-MAIN. Uruchamiany jako niezależna usługa."
    ),
    lifespan=lifespan,
)


def _error(status_code: int, message: str) -> JSONResponse:
    return JSONResponse(status_code=status_code, content={"error": message})


@app.get("/healthz", response_model=HealthResult)
async def healthz() -> HealthResult:
    """Żywotność usługi. Nie może rzucić wyjątku nawet gdy brakuje binariów."""
    s = get_settings()
    whisper_ready = False
    ffmpeg_ready = False
    try:
        whisper_ready = os.path.exists(s.whisper_cli) and os.path.exists(s.whisper_model)
    except Exception:  # pragma: no cover - defensywnie
        whisper_ready = False
    try:
        ffmpeg_ready = os.path.exists(s.ffmpeg_path)
    except Exception:  # pragma: no cover
        ffmpeg_ready = False

    return HealthResult(
        status="ok",
        mode=s.mode,
        model=s.whisper_model,
        whisperReady=whisper_ready,
        ffmpegReady=ffmpeg_ready,
    )


@app.get("/alive")
async def alive() -> JSONResponse:
    """Lekka sonda żywotności (bez sprawdzania zależności) — dla panelu Status NODE-MAIN."""
    return JSONResponse(status_code=200, content={"status": "alive", "node": "NODE-AUDIO"})


@app.get("/capabilities", response_model=CapabilitiesResult)
async def capabilities() -> CapabilitiesResult:
    s = get_settings()
    return CapabilitiesResult(
        formats=s.allowed_extensions_list,
        model=s.whisper_model,
        maxFileMb=s.max_file_mb,
        mode=s.mode,
    )


@app.post("/transcribe")
async def transcribe(file: UploadFile = File(...)):
    """Przyjmuje plik (multipart, pole `file`), transkrybuje i zwraca TranscribeResult."""
    s: Settings = get_settings()

    original_name = file.filename or "upload"

    try:
        data = await file.read()
    except Exception as exc:  # pragma: no cover
        return _error(400, f"Nie udało się odczytać przesłanego pliku: {exc}")

    if not data:
        return _error(400, "Pusty plik.")

    # Ustalenie bezpiecznej nazwy i walidacja zależnie od trybu MODE.
    try:
        if s.is_hardened:
            # HARDENED: kanonizacja nazwy, limit rozmiaru, weryfikacja magic bytes.
            saved_name = security.validate_upload_hardened(
                filename=original_name,
                head=data[:4096],
                size_bytes=len(data),
                allowed_ext=s.allowed_extensions_list,
                max_bytes=s.max_file_bytes,
            )
        else:
            # VULNERABLE (intencjonalna podatność — demo): zaufanie do rozszerzenia,
            # brak limitu rozmiaru, oryginalna (potencjalnie traversal) nazwa.
            security.check_extension(original_name, s.allowed_extensions_list)
            saved_name = security.resolve_incoming_name_vulnerable(original_name)
    except security.ValidationError as exc:
        return _error(400, str(exc))

    incoming_dir = s.incoming_dir
    os.makedirs(incoming_dir, exist_ok=True)

    if s.is_hardened:
        # Nazwa już skanonizowana → łączymy bezpiecznie w obrębie INCOMING_DIR.
        dest_path = os.path.join(incoming_dir, saved_name)
    else:
        # INTENCJONALNA PODATNOŚĆ: nazwa z wejścia używana wprost (path traversal).
        dest_path = os.path.join(incoming_dir, saved_name)

    try:
        with open(dest_path, "wb") as fh:
            fh.write(data)
    except OSError as exc:
        return _error(500, f"Nie udało się zapisać pliku: {exc}")

    # Suma kontrolna SHA-256 zapisanego materiału audio.
    checksum = "sha256:" + hashlib.sha256(data).hexdigest()

    # Uruchomienie pipeline ffmpeg + whisper.cpp.
    try:
        parsed = await whisper_runner.transcribe(s, dest_path)
    except whisper_runner.WhisperError as exc:
        log.error("Transkrypcja nie powiodła się: %s", exc)
        return _error(500, str(exc))
    except Exception as exc:  # pragma: no cover - nieoczekiwane błędy
        log.exception("Nieoczekiwany błąd transkrypcji")
        return _error(500, f"Nieoczekiwany błąd: {exc}")

    result = TranscribeResult(
        language=parsed.language,
        languageConfidence=parsed.confidence,
        durationSec=parsed.duration_sec,
        text=parsed.text,
        segments=[Segment(**seg) for seg in parsed.segments],
        audioChecksum=checksum,
        node="NODE-AUDIO",
    )
    return JSONResponse(status_code=200, content=result.model_dump())


if __name__ == "__main__":  # pragma: no cover
    import uvicorn

    s = get_settings()
    uvicorn.run("app.main:app", host=s.host, port=s.port)
