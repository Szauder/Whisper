"""Modele Pydantic opisujące kontrakt odpowiedzi NODE-AUDIO (zgodny z OPIS §6.2)."""

from __future__ import annotations

from typing import List, Optional

from pydantic import BaseModel, Field


class Segment(BaseModel):
    """Pojedynczy segment transkrypcji ze znacznikami czasu (sekundy)."""

    start: float
    end: float
    text: str


class TranscribeResult(BaseModel):
    """Wynik transkrypcji zwracany do usługi głównej (NODE-MAIN)."""

    language: str
    languageConfidence: Optional[float] = None
    durationSec: float
    text: str
    segments: List[Segment] = Field(default_factory=list)
    audioChecksum: str
    node: str = "NODE-AUDIO"


class HealthResult(BaseModel):
    status: str
    mode: str
    model: str
    whisperReady: bool
    ffmpegReady: bool


class CapabilitiesResult(BaseModel):
    formats: List[str]
    model: str
    maxFileMb: int
    mode: str


class ErrorResult(BaseModel):
    error: str
