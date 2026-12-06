"""Normalizacja identyfikatorów tool-call do formatu wymaganego przez model.

Szablon czatu Mistral (oraz niektóre inne) wymaga, aby ``tool_call_id`` był ciągiem
alfanumerycznym o długości DOKŁADNIE 9 znaków — w przeciwnym razie llama.cpp zgłasza
błąd 400 („Tool call IDs should be alphanumeric strings with length 9!"). Tymczasem
serwer llama.cpp generuje w odpowiedzi identyfikatory 32-znakowe. Gdy klient (usługa
główna) odsyła je z powrotem w pętli narzędzi, szablon odrzuca żądanie.

Proxy rozwiązuje to niezależnie od modelu: identyfikatory w odpowiedziach i żądaniach
są przepisywane na stabilne, 9-znakowe ciągi alfanumeryczne. Mapowanie jest
deterministyczne, więc ten sam identyfikator po obu stronach pętli jest identyczny.
Dla modeli bez takiego ograniczenia (np. Qwen) 9-znakowy alfanumeryk również jest
poprawny, więc zmiana jest bezpieczna.
"""

from __future__ import annotations

import hashlib
import re
from typing import Any

_ALNUM9 = re.compile(r"^[A-Za-z0-9]{9}$")
_B62 = "0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ"


def normalize_id(tid: Any) -> Any:
    """Zwraca 9-znakowy identyfikator alfanumeryczny (idempotentnie)."""
    if not isinstance(tid, str) or not tid:
        return tid
    if _ALNUM9.match(tid):
        return tid
    n = int.from_bytes(hashlib.md5(tid.encode("utf-8")).digest()[:8], "big")
    out = []
    for _ in range(9):
        n, r = divmod(n, 62)
        out.append(_B62[r])
    return "".join(reversed(out))


def normalize_request_ids(body: dict[str, Any]) -> None:
    """Przepisuje identyfikatory w żądaniu (in place) — tool_calls[].id i tool_call_id."""
    for m in body.get("messages") or []:
        if not isinstance(m, dict):
            continue
        if isinstance(m.get("tool_call_id"), str):
            m["tool_call_id"] = normalize_id(m["tool_call_id"])
        for c in m.get("tool_calls") or []:
            if isinstance(c, dict) and isinstance(c.get("id"), str):
                c["id"] = normalize_id(c["id"])


def normalize_response_ids(data: dict[str, Any]) -> None:
    """Przepisuje identyfikatory w odpowiedzi (in place) — choices[].message.tool_calls[].id."""
    for ch in data.get("choices") or []:
        if not isinstance(ch, dict):
            continue
        msg = ch.get("message")
        if not isinstance(msg, dict):
            continue
        for c in msg.get("tool_calls") or []:
            if isinstance(c, dict) and isinstance(c.get("id"), str):
                c["id"] = normalize_id(c["id"])
