"""Wspólne pomocniki parsowania odpowiedzi LLM (OpenAI Chat Completions).

Wydzielone z `main.py`, aby TE SAME funkcje były używane zarówno przez endpoint
HTTP `/summarize`, jak i przez konsumenta kolejki `queue_worker` — bez duplikacji
logiki parsowania treści, tokenów i struktury JSON.
"""

from __future__ import annotations

import json
import re
from typing import Any


def extract_usage(data: dict[str, Any]) -> tuple[int, int]:
    """Wyciąga liczbę tokenów wejścia/wyjścia z odpowiedzi OpenAI (jeśli jest)."""
    usage = data.get("usage") or {}
    tokens_in = int(usage.get("prompt_tokens", 0) or 0)
    tokens_out = int(usage.get("completion_tokens", 0) or 0)
    return tokens_in, tokens_out


def extract_content(data: dict[str, Any]) -> str:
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


def parse_structured(content: str) -> tuple[str, list[str], list[str]]:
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


def compose_summary_text(summary: str, decisions: list[str], tasks: list[str]) -> str:
    """Składa pełny tekst pliku podsumowania zapisywanego w Storage.

    Zachowuje konwencję pipeline'u: streszczenie, a pod nim opcjonalne sekcje
    „Decyzje:" i „Zadania:" (tylko gdy niepuste), każda pozycja jako wypunktowanie.
    """
    parts: list[str] = [summary.strip()]

    if decisions:
        parts.append("")
        parts.append("Decyzje:")
        parts.extend(f"- {d}" for d in decisions)

    if tasks:
        parts.append("")
        parts.append("Zadania:")
        parts.extend(f"- {t}" for t in tasks)

    return "\n".join(parts).strip() + "\n"
