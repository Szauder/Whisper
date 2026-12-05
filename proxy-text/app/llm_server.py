"""Nadzorca JEDNEGO procesu modelu LLM (llama-server) jako dziecka proxy.

Spełnia wymóg: usługa proxy utrzymuje maksymalnie jeden proces modelu AI, a ten
proces jest dzieckiem proxy i ginie razem z nim — także przy twardym zamknięciu
(patrz ``process_guard``: Job kill-on-close na Windows / PR_SET_PDEATHSIG na Linuksie).

Gdy zarządzanie jest wyłączone (``LLM_MANAGED=false``) albo brakuje binarki/modelu,
manager nic nie uruchamia, a proxy działa jako zwykły forwarder do ``LLM_UPSTREAM_URL``.
"""

from __future__ import annotations

import asyncio
import logging
import os
import subprocess
import time

import httpx

from .config import settings
from .process_guard import guard

_log = logging.getLogger("proxy-text.llm_server")


class LlmServerManager:
    """Singleton pilnujący pojedynczego procesu llama-server."""

    def __init__(self) -> None:
        self._proc: subprocess.Popen | None = None
        self._lock = asyncio.Lock()

    # ---- adresy ----
    def effective_base(self) -> str:
        """Bazowy URL, do którego przekazujemy ruch (model zarządzany albo upstream)."""
        if settings.LLM_MANAGED:
            return f"http://{settings.LLM_SERVER_HOST}:{settings.LLM_SERVER_PORT}/v1"
        return settings.LLM_UPSTREAM_URL.rstrip("/")

    # ---- stan ----
    def is_running(self) -> bool:
        return self._proc is not None and self._proc.poll() is None

    @property
    def model_pid(self) -> int | None:
        return self._proc.pid if self.is_running() else None

    # ---- cykl życia ----
    async def ensure_started(self) -> None:
        """Uruchamia proces modelu, jeśli trzeba. Bezpieczne do wołania wielokrotnie.

        Dzięki blokadzie utrzymujemy DOKŁADNIE JEDEN proces modelu (brak wyścigu
        o podwójny start przy równoległych żądaniach).
        """
        if not settings.LLM_MANAGED:
            return
        if self.is_running():
            return
        async with self._lock:
            if self.is_running():
                return

            exe = settings.LLM_SERVER_EXE
            model = settings.LLM_SERVER_MODEL
            if not os.path.exists(exe) or not os.path.exists(model):
                _log.warning(
                    "Nie znaleziono binarki/modelu LLM (exe=%s, model=%s) — proxy działa jako "
                    "forwarder do %s.", exe, model, settings.LLM_UPSTREAM_URL,
                )
                return

            args = [
                exe,
                "-m", model,
                "--host", settings.LLM_SERVER_HOST,
                "--port", str(settings.LLM_SERVER_PORT),
                "-c", str(settings.LLM_SERVER_CTX),
                "-t", str(settings.LLM_SERVER_THREADS),
                "--jinja",
            ]
            if settings.LLM_SERVER_EXTRA_ARGS.strip():
                args += settings.LLM_SERVER_EXTRA_ARGS.split()

            extra = {}
            preexec = guard.posix_preexec()
            if preexec is not None:
                extra["preexec_fn"] = preexec  # Linux: SIGKILL po śmierci rodzica

            _log.info("Uruchamiam proces modelu LLM: %s", " ".join(args))
            self._proc = subprocess.Popen(
                args,
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
                **extra,
            )
            # Windows: przypnij do joba kill-on-close — model zginie razem z proxy.
            guard.assign_pid(self._proc.pid)
            _log.info("Proces modelu LLM wystartował (pid=%s). Czekam na gotowość…", self._proc.pid)

            await self._wait_ready()

    async def _wait_ready(self) -> None:
        """Czeka aż llama-server zacznie odpowiadać na /models (albo minie timeout)."""
        base = self.effective_base()
        headers = {}
        if settings.LLM_API_KEY:
            headers["Authorization"] = f"Bearer {settings.LLM_API_KEY}"
        start = time.monotonic()
        async with httpx.AsyncClient(timeout=3.0) as client:
            while time.monotonic() - start < settings.LLM_SERVER_STARTUP_TIMEOUT:
                if not self.is_running():
                    raise RuntimeError("Proces llama-server zakończył się tuż po starcie.")
                try:
                    r = await client.get(f"{base}/models", headers=headers)
                    if r.is_success:
                        _log.info("Model LLM gotowy (%.1fs).", time.monotonic() - start)
                        return
                except Exception:
                    pass
                await asyncio.sleep(1.0)
        _log.warning("Nie potwierdzono gotowości modelu w %ss — zostawiam proces.", settings.LLM_SERVER_STARTUP_TIMEOUT)

    def stop(self) -> None:
        """Zatrzymuje proces modelu przy czystym zamknięciu proxy (lifespan shutdown)."""
        if self._proc and self._proc.poll() is None:
            _log.info("Zatrzymuję proces modelu LLM (pid=%s).", self._proc.pid)
            try:
                self._proc.terminate()
                self._proc.wait(timeout=10)
            except Exception:
                try:
                    self._proc.kill()
                except Exception:
                    pass
        self._proc = None


llm_server = LlmServerManager()
