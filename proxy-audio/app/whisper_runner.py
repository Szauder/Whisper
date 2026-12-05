"""Logika uruchamiania ffmpeg + whisper.cpp (whisper-cli.exe) i parsowania wyniku.

Odwzorowuje zachowanie main-service/MainService/Services/WhisperService.cs:
1. dekodowanie wejścia przez ffmpeg do WAV 16 kHz mono (`-ac 1 -ar 16000 -vn -f wav`),
2. uruchomienie whisper-cli: `-m <model> -f <wav> -l <lang|auto> -t <threads> -oj -of <outBase>`,
3. parsowanie `<outBase>.json` (result.language, transcription[].text, offsets.from/to [ms]),
4. odczyt pewności języka ze stderr: `auto-detected language: pl (p = 0.98)`.
"""

from __future__ import annotations

import asyncio
import json
import os
import re
import tempfile
import uuid
from dataclasses import dataclass, field
from typing import List, Optional

from .config import Settings
from .process_guard import guard

# Dopasowuje fragment "p = 0.98" (pewność wykrycia języka) w stderr whisper-cli.
_LANG_CONF_RE = re.compile(r"p\s*=\s*([0-9]*\.?[0-9]+)", re.IGNORECASE)

# Maksymalnie JEDEN proces modelu (whisper-cli) naraz. Równoległe żądania /transcribe
# czekają w kolejce na tę blokadę — spełnia wymóg „max jeden proces modelu AI".
_model_lock = asyncio.Lock()


class WhisperError(Exception):
    """Błąd podczas dekodowania lub transkrypcji (mapowany na HTTP 5xx)."""


@dataclass
class ProcessResult:
    exit_code: int
    stdout: str
    stderr: str


@dataclass
class ParsedTranscription:
    language: str
    confidence: Optional[float]
    duration_sec: float
    text: str
    segments: List[dict] = field(default_factory=list)


async def _run_process(
    exe: str, args: List[str], timeout_seconds: int
) -> ProcessResult:
    """Uruchamia proces asynchronicznie i zwraca kod wyjścia + strumienie."""
    extra = {}
    # Linux: dziecko dostaje SIGKILL po śmierci rodzica (na Windows preexec_fn jest niedozwolone).
    preexec = guard.posix_preexec()
    if preexec is not None:
        extra["preexec_fn"] = preexec

    try:
        proc = await asyncio.create_subprocess_exec(
            exe,
            *args,
            stdout=asyncio.subprocess.PIPE,
            stderr=asyncio.subprocess.PIPE,
            **extra,
        )
    except FileNotFoundError as exc:
        raise WhisperError(f"Nie znaleziono pliku wykonywalnego: {exe}") from exc

    # Windows: przypnij proces potomny do joba kill-on-close — zginie razem z proxy
    # nawet przy twardym zabiciu usługi (brak osieroconych whisper-cli/ffmpeg).
    guard.assign_pid(proc.pid)

    try:
        stdout_b, stderr_b = await asyncio.wait_for(
            proc.communicate(), timeout=timeout_seconds
        )
    except asyncio.TimeoutError as exc:
        try:
            proc.kill()
        except ProcessLookupError:
            pass
        raise WhisperError(
            f"Przekroczono limit czasu ({timeout_seconds}s) dla: {os.path.basename(exe)}"
        ) from exc

    return ProcessResult(
        exit_code=proc.returncode if proc.returncode is not None else -1,
        stdout=stdout_b.decode("utf-8", errors="replace"),
        stderr=stderr_b.decode("utf-8", errors="replace"),
    )


def _trim(s: str, limit: int = 500) -> str:
    return s if len(s) <= limit else s[:limit]


def _parse_lang_confidence(stderr: str) -> Optional[float]:
    """Odczytuje pewność wykrycia języka ze stderr ("... p = 0.98)")."""
    m = _LANG_CONF_RE.search(stderr)
    if not m:
        return None
    try:
        return float(m.group(1))
    except ValueError:
        return None


def _parse_whisper_json(raw: str) -> ParsedTranscription:
    """Parsuje JSON wygenerowany przez whisper-cli (-oj)."""
    data = json.loads(raw)

    language = ""
    result = data.get("result")
    if isinstance(result, dict):
        language = result.get("language") or ""

    parts: List[str] = []
    segments: List[dict] = []
    duration_ms = 0.0

    transcription = data.get("transcription")
    if isinstance(transcription, list):
        for item in transcription:
            if not isinstance(item, dict):
                continue
            text = item.get("text") or ""
            frm = 0.0
            to = 0.0
            offsets = item.get("offsets")
            if isinstance(offsets, dict):
                frm = float(offsets.get("from", 0) or 0)
                to = float(offsets.get("to", 0) or 0)
                duration_ms = max(duration_ms, to)
            segments.append(
                {"start": frm / 1000.0, "end": to / 1000.0, "text": text.strip()}
            )
            parts.append(text)

    return ParsedTranscription(
        language=language,
        confidence=None,
        duration_sec=duration_ms / 1000.0,
        text="".join(parts).strip(),
        segments=segments,
    )


async def _to_wav(
    settings: Settings, input_path: str, wav_path: str, timeout_seconds: int = 1800
) -> None:
    """Dekoduje dowolne wejście do WAV 16 kHz mono przez ffmpeg."""
    args: List[str] = []
    # HARDENED: ogranicz ffmpeg wyłącznie do protokołu file (blokada SSRF/LFI – §13).
    if settings.is_hardened:
        args += ["-protocol_whitelist", "file"]
    args += [
        "-y",
        "-hide_banner",
        "-loglevel",
        "error",
        "-i",
        input_path,
        "-ac",
        "1",
        "-ar",
        "16000",
        "-vn",
        "-f",
        "wav",
        wav_path,
    ]

    res = await _run_process(settings.ffmpeg_path, args, timeout_seconds)
    if res.exit_code != 0 or not os.path.exists(wav_path):
        raise WhisperError(f"ffmpeg nie zdekodował pliku: {_trim(res.stderr)}")


async def transcribe(settings: Settings, input_path: str) -> ParsedTranscription:
    """Pełen pipeline: ffmpeg → whisper-cli → parsowanie JSON + pewność języka."""
    if not os.path.exists(settings.whisper_cli):
        raise WhisperError(f"Brak whisper-cli.exe: {settings.whisper_cli}")
    if not os.path.exists(settings.whisper_model):
        raise WhisperError(f"Brak modelu whisper: {settings.whisper_model}")

    tmp_dir = os.path.join(tempfile.gettempdir(), "proxyaudio_whisper")
    os.makedirs(tmp_dir, exist_ok=True)

    wav_path = os.path.join(tmp_dir, uuid.uuid4().hex + ".wav")
    out_base = os.path.join(tmp_dir, uuid.uuid4().hex)
    json_path = out_base + ".json"

    try:
        await _to_wav(settings, input_path, wav_path)

        lang = settings.language if settings.language.strip() else "auto"
        args = [
            "-m",
            settings.whisper_model,
            "-f",
            wav_path,
            "-l",
            lang,
            "-t",
            str(settings.threads),
            "-oj",  # JSON z segmentami i językiem
            "-of",
            out_base,
        ]

        # Tylko jeden proces whisper-cli naraz (max jeden proces modelu AI).
        async with _model_lock:
            res = await _run_process(settings.whisper_cli, args, timeout_seconds=3600)
        if res.exit_code != 0:
            raise WhisperError(
                f"whisper-cli zakończył się kodem {res.exit_code}: {_trim(res.stderr)}"
            )
        if not os.path.exists(json_path):
            raise WhisperError("whisper-cli nie wygenerował pliku JSON.")

        with open(json_path, "r", encoding="utf-8") as fh:
            parsed = _parse_whisper_json(fh.read())

        conf = _parse_lang_confidence(res.stderr)
        parsed.confidence = conf if conf is not None else parsed.confidence
        return parsed
    finally:
        # Sprzątanie plików tymczasowych.
        for path in (wav_path, json_path):
            try:
                if os.path.exists(path):
                    os.remove(path)
            except OSError:
                pass
