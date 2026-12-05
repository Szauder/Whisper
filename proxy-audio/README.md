# proxy-audio — NODE-AUDIO (proxy transkrypcji whisper.cpp)

Samodzielna usługa sieciowa (mikrousługa) realizująca węzeł **NODE-AUDIO** z architektury
projektu (`OPIS_PROJEKTU.md`, sekcje 8 i 13). Jest to **proxy HTTP wystawione w sieci**,
które stoi **pomiędzy modelem transkrypcji (whisper.cpp) a usługą główną NODE-MAIN**.

W odróżnieniu od lokalnej logiki whisper w usłudze głównej
(`main-service/MainService/Services/WhisperService.cs`), `proxy-audio` działa jako
**niezależny proces** i docelowo uruchamiany jest **na osobnym serwerze** niż usługa główna.
Komunikacja odbywa się po sieci przez HTTP (`POST /transcribe`).

## Jak to działa

1. Klient (usługa główna NODE-MAIN) wysyła plik audio/wideo jako `multipart/form-data`
   na `POST /transcribe` (pole `file`).
2. `proxy-audio` zapisuje plik w katalogu roboczym `INCOMING_DIR`, a następnie:
   - dekoduje go przez **ffmpeg** do WAV 16 kHz mono (`-ac 1 -ar 16000 -vn -f wav`),
   - uruchamia **whisper.cpp** (`whisper-cli.exe`) z detekcją języka i segmentami
     (`-m <model> -f <wav> -l <lang|auto> -t <threads> -oj -of <outBase>`),
   - parsuje wynikowy JSON (`result.language`, `transcription[].text`,
     `offsets.from/to` w ms) oraz pewność języka ze stderr
     (`auto-detected language: pl (p = 0.98)`).
3. Zwraca wynik JSON zgodny z kontraktem `TranscribeResult` (OPIS §6.2).

To zachowanie **odwzorowuje** logikę `WhisperService.cs` z usługi głównej — ta sama
kolejność ffmpeg → whisper-cli, te same argumenty i to samo parsowanie.

## Procesy modelu (jeden naraz, ginące z usługą)

- **Maksymalnie jeden proces modelu** — uruchomienia `whisper-cli` chroni blokada
  (`asyncio.Lock`), więc równoległe żądania `/transcribe` czekają w kolejce i nigdy
  nie startują dwóch transkrypcji jednocześnie.
- **Procesy potomne giną razem z proxy** — `whisper-cli` (i `ffmpeg`) są dziećmi
  procesu usługi i są przypisywane do **Job Object** z `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`
  (Windows) / `PR_SET_PDEATHSIG` (Linux). Nawet twarde zabicie usługi (`taskkill /F`,
  crash) nie zostawia osieroconego `whisper-cli`. Realizuje to `app/process_guard.py`.

## Wymagania

- **Python 3.11+**.
- Zainstalowany **whisper.cpp** (`whisper-cli.exe`) wraz z modelem `ggml-*.bin`.
- Zainstalowany **ffmpeg**.

Realne, domyślne ścieżki na tej maszynie są wpisane w `app/config.py` i w `.env.example`
(można je nadpisać zmiennymi środowiskowymi / plikiem `.env`).

## Instalacja i uruchomienie

### Wariant ręczny

```powershell
cd projekty\proxy-audio
python -m venv .venv
.\.venv\Scripts\Activate.ps1
pip install -r requirements.txt
copy .env.example .env   # opcjonalnie — dostosuj ustawienia

uvicorn app.main:app --host 0.0.0.0 --port 8001
```

### Wariant ze skryptem pomocniczym

```powershell
cd projekty\proxy-audio
.\run.ps1                 # tworzy venv, instaluje zaleznosci i startuje uvicorn
.\run.ps1 -SkipInstall    # pomija instalacje, jesli juz zainstalowano
```

## Konfiguracja (`.env`)

| Zmienna | Domyślnie | Opis |
|---|---|---|
| `HOST` | `0.0.0.0` | Adres nasłuchu (dostępny w sieci). |
| `PORT` | `8001` | Port HTTP. |
| `MODE` | `vulnerable` | Przełącznik bezpieczeństwa: `vulnerable` \| `hardened`. |
| `WHISPER_CLI` | ścieżka | `whisper-cli.exe` (whisper.cpp). |
| `WHISPER_MODEL` | ścieżka | Model `ggml-small.bin`. |
| `FFMPEG_PATH` | ścieżka | `ffmpeg.exe`. |
| `LANGUAGE` | `auto` | Kod języka lub `auto`. |
| `THREADS` | `6` | Liczba wątków CPU dla whisper.cpp. |
| `MAX_FILE_MB` | `512` | Limit rozmiaru (egzekwowany w trybie `hardened`). |
| `INCOMING_DIR` | `./incoming` | Katalog roboczy na pliki. |
| `ALLOWED_EXTENSIONS` | `.mp3,.mp4,.wav,.flac,.ogg,.m4a` | Dozwolone rozszerzenia. |

## Endpointy HTTP

| Metoda i endpoint | Działanie |
|---|---|
| `GET /healthz` | Żywotność: `{ status, mode, model, whisperReady, ffmpegReady }`. Nie przerywa działania nawet gdy brakuje binariów. |
| `GET /capabilities` | `{ formats, model, maxFileMb, mode }`. |
| `POST /transcribe` | Upload pliku (`multipart`, pole `file`) → transkrypcja → `TranscribeResult`. |

### Przykładowa odpowiedź `POST /transcribe`

```json
{
  "language": "pl",
  "languageConfidence": 0.98,
  "durationSec": 123.4,
  "text": "pełny tekst transkrypcji",
  "segments": [ { "start": 0.0, "end": 3.2, "text": "..." } ],
  "audioChecksum": "sha256:...",
  "node": "NODE-AUDIO"
}
```

W razie błędu zwracany jest kod HTTP 4xx/5xx z treścią `{ "error": "..." }`.

## Przełącznik MODE (demo OWASP / cyberbezpieczeństwo)

Projekt jest **ćwiczeniem z cyberbezpieczeństwa** — **oba** tryby są celowe i wymagane.

| Obszar | `vulnerable` | `hardened` |
|---|---|---|
| Rozszerzenie | zaufanie do rozszerzenia | sprawdzane + magic bytes |
| Rozmiar | brak limitu | limit `MAX_FILE_MB` |
| Nazwa pliku | oryginalna (podatna na path traversal) | kanonizacja (bez traversal) |
| ffmpeg | dowolne protokoły | `-protocol_whitelist file` (blokada SSRF/LFI) |

Tryb `vulnerable` celowo demonstruje typowe podatności (zaufanie do rozszerzenia,
brak limitów, path traversal w nazwie). Tryb `hardened` dokłada walidację magic bytes
(pakiet `filetype`), limit rozmiaru, kanonizację nazwy oraz ograniczenie ffmpeg do
protokołu `file`.

## Jak wywołuje tę usługę NODE-MAIN (po sieci)

Usługa główna wysyła plik bezpośrednio do NODE-AUDIO (zwykle na innym serwerze):

```bash
curl -X POST http://<host-node-audio>:8001/transcribe \
  -F "file=@nagranie.mp3"
```

Odpowiedź (`TranscribeResult`) usługa główna zapisuje jako transkrypcję w swoim `storage`
i dalej przekazuje do kolejnych etapów pipeline (podsumowanie, indeks RAG). Dzięki
wydzieleniu do osobnej usługi ciężkie pliki audio trafiają prosto na dysk NODE-AUDIO i nie
obciążają usługi głównej.
