# README-formodels — setup projektu i modeli lokalnych

Przewodnik, jak od zera uruchomić cały system transkrypcji i analizy nagrań oraz co
pobrać (modele lokalne, binarki, wymagania). Napisany tak, aby na jego podstawie dało
się zasetupować środowisko bez zgadywania.

System składa się z **4 usług** + brokera **RabbitMQ**. Modele AI (whisper.cpp do
transkrypcji, llama.cpp do podsumowań/czatu) działają **lokalnie** i są trzymane poza
repozytorium, w katalogu `modele/`.

---

## 1. Układ katalogów

Repozytorium (`projekty/`) i modele (`modele/`) leżą **obok siebie** w jednym katalogu
nadrzędnym (tu: `llm/`):

```
llm/
├─ projekty/              <- to repozytorium
│  ├─ main-service/       NODE-MAIN   (C# / .NET 8, Blazor Server)  :5034
│  ├─ proxy-audio/        NODE-AUDIO  (Python / FastAPI, whisper)   :8001
│  ├─ proxy-text/         NODE-LLM    (Python / FastAPI, llama.cpp) :8002 (+ :8081)
│  └─ storage-service/    STORAGE     (C# / .NET 8)                 :5080
└─ modele/                <- modele lokalne (NIE w repozytorium)
   ├─ whisper-small_whisper.cpp-v1.9.6/
   ├─ qwen2.5-3b-instruct-q4_k_m_llama.cpp-b12950/
   └─ mistral-small-3.2-24b-instruct-2506-q4_k_m_llama.cpp-b12950/
```

Ścieżki do modeli w konfiguracji są **względne** (`../../modele/...` dla usług Python,
`../../../modele/...` dla main-service), więc zachowanie tego układu jest ważne.

---

## 2. Wymagania oprogramowania

| Narzędzie | Wersja | Do czego |
|---|---|---|
| **.NET SDK** | 8.0+ | `main-service` i `storage-service` |
| **Python** | 3.11+ (testowane 3.13) | `proxy-audio` i `proxy-text` |
| **ffmpeg** | dowolna aktualna | dekodowanie audio/wideo → WAV (musi być w `PATH`) |
| **RabbitMQ** | 3.x (+ Erlang) | kolejki między usługami (`localhost:5672`, guest/guest) |

Windows:
```powershell
winget install ffmpeg
winget install RabbitMQ.Server    # pociąga Erlang; usługa startuje automatycznie
# .NET 8 SDK i Python 3.11+ — zainstaluj ręcznie, jeśli brak
```

---

## 3. Wymagania sprzętowe (modele)

Modele liczone są na **CPU** (binarki llama.cpp/whisper.cpp w wariancie CPU).

| Model | Plik (Q4_K_M) | Minimalny wolny RAM |
|---|---|---|
| whisper small | ~0,5 GB | ~1 GB |
| LLM Qwen2.5 3B (lekki) | ~2 GB | ~4 GB |
| LLM Mistral Small 3.2 24B (domyślny) | ~14,3 GB | **~18–20 GB** |
| LLM Qwen3 30B A3B (MoE) | ~18,5 GB | ~24 GB |

Pierwsze załadowanie dużego modelu (Mistral 24B) trwa kilkadziesiąt sekund — do tego
czasu `/v1/models` może zwracać 502. `proxy-text` czeka na gotowość do
`LLM_SERVER_STARTUP_TIMEOUT` sekund (domyślnie 120).

---

## 4. Modele lokalne do pobrania

Każdy katalog modelu trzyma się tej samej konwencji:

```
<nazwa-modelu>_<silnik>-<wersja>/
├─ bin/        <- binarki silnika (llama.cpp / whisper.cpp)
└─ models/     <- plik modelu (.gguf lub ggml-*.bin)
```

### 4a. Whisper (transkrypcja) — WYMAGANY

Katalog docelowy: `modele/whisper-small_whisper.cpp-v1.9.6/`

- **Binarka:** `whisper-cli.exe` z [whisper.cpp](https://github.com/ggml-org/whisper.cpp/releases)
  (release Windows, tu v1.9.6) → do podkatalogu `Release/`.
- **Model:** `ggml-small.bin` → do podkatalogu `models/`:
  ```powershell
  curl -L -o "modele/whisper-small_whisper.cpp-v1.9.6/models/ggml-small.bin" `
    https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-small.bin
  ```

Struktura końcowa:
```
whisper-small_whisper.cpp-v1.9.6/
├─ Release/whisper-cli.exe   (+ dll obok)
└─ models/ggml-small.bin
```

### 4b. LLM (podsumowania + czat) — WYMAGANY

Domyślny model: **Mistral Small 3.2 24B Instruct (2506)** — dobre odpowiedzi na proste
pytania i solidne **wywoływanie narzędzi** (function calling), którego używa czat.

Katalog docelowy:
`modele/mistral-small-3.2-24b-instruct-2506-q4_k_m_llama.cpp-b12950/`

1. **Binarki llama.cpp** (build b12950, wariant CPU) → do `bin/`. Pobierz z
   [llama.cpp releases](https://github.com/ggml-org/llama.cpp/releases) **albo**
   skopiuj `bin/` z innego już posiadanego katalogu modelu (ten sam build):
   ```powershell
   Copy-Item -Recurse `
     "modele\qwen2.5-3b-instruct-q4_k_m_llama.cpp-b12950\bin" `
     "modele\mistral-small-3.2-24b-instruct-2506-q4_k_m_llama.cpp-b12950\bin"
   ```
2. **Model GGUF** (Q4_K_M, ~14,3 GB) → do `models/`. Źródło: niebramkowany quant
   `bartowski` (oficjalny `mistralai/...` wymaga tokenu HuggingFace):
   ```powershell
   curl -L -C - -o `
     "modele\mistral-small-3.2-24b-instruct-2506-q4_k_m_llama.cpp-b12950\models\Mistral-Small-3.2-24B-Instruct-2506-Q4_K_M.gguf" `
     https://huggingface.co/bartowski/mistralai_Mistral-Small-3.2-24B-Instruct-2506-GGUF/resolve/main/mistralai_Mistral-Small-3.2-24B-Instruct-2506-Q4_K_M.gguf
   ```
   (`-C -` pozwala wznowić przerwane pobieranie.)

Struktura końcowa:
```
mistral-small-3.2-24b-instruct-2506-q4_k_m_llama.cpp-b12950/
├─ bin/llama-server.exe   (+ ggml-*.dll obok)
└─ models/Mistral-Small-3.2-24B-Instruct-2506-Q4_K_M.gguf
```

> **Lżejsza alternatywa:** jeśli brakuje RAM, pobierz tą samą metodą Qwen2.5 3B
> (`Qwen/Qwen2.5-3B-Instruct-GGUF`, plik `qwen2.5-3b-instruct-q4_k_m.gguf`) do katalogu
> `qwen2.5-3b-instruct-q4_k_m_llama.cpp-b12950/models/` i wskaż go w konfiguracji
> (sekcja 7). 3B odpowiada na proste pytania, ale słabiej używa narzędzi.

---

## 5. Wskazanie modelu LLM w konfiguracji

`proxy-text` **samo uruchamia** `llama-server` jako proces potomny (`LLM_MANAGED=true`)
i kieruje do niego ruch na `:8081`. Który model ładuje — zależy od
`projekty/proxy-text/app/config.py` (albo pliku `.env`, który nadpisuje domyślne):

```python
LLM_SERVER_EXE   = "../../modele/mistral-small-3.2-24b-instruct-2506-q4_k_m_llama.cpp-b12950/bin/llama-server.exe"
LLM_SERVER_MODEL = "../../modele/mistral-small-3.2-24b-instruct-2506-q4_k_m_llama.cpp-b12950/models/Mistral-Small-3.2-24B-Instruct-2506-Q4_K_M.gguf"
```

Aby przełączyć model, zmień te dwie ścieżki (i `LLM_MODEL` — to tylko etykieta).
Najlepiej skopiować `proxy-text/.env.example` do `proxy-text/.env` i nadpisać tam.

**Preprompt (instrukcja systemowa):** treść pliku `proxy-text/preprompt.txt` jest
doklejana do rozmowy. Edytuj go dowolnie — zmiany działają bez restartu. Pusty plik =
brak prepromptu.

> Uwaga: `main-service/appsettings.json → Llm:Model` to tylko nazwa wysyłana w polu
> `model`; llama.cpp i tak serwuje załadowany model, więc nie trzeba jej zmieniać.

---

## 6. Konfiguracja usług (porty i adresy)

| Usługa | Port | Klucz konfiguracji |
|---|---|---|
| main-service | 5034 | `main-service/MainService/appsettings.json` |
| storage-service | 5080 | `storage-service/StorageService/appsettings.json` |
| proxy-audio | 8001 | `proxy-audio/app/config.py` / `.env` |
| proxy-text | 8002 (llama-server 8081) | `proxy-text/app/config.py` / `.env` |
| RabbitMQ | 5672 | `localhost`, guest/guest, vhost `/` |

Wszystkie usługi domyślnie rozmawiają przez `localhost` na powyższych portach.
Usługi Python mają przełącznik `MODE = vulnerable | hardened` (demo bezpieczeństwa —
oba tryby są celowe; domyślnie `vulnerable`).

---

## 7. Uruchomienie krok po kroku

Kolejność ma znaczenie (zależności). Każdą usługę uruchom w osobnym terminalu.

**0) RabbitMQ** — upewnij się, że usługa działa (`localhost:5672`). Po instalacji przez
winget startuje jako usługa Windows automatycznie.

**1) storage-service (:5080)** — jedyny zapisujący pliki:
```powershell
dotnet run --project projekty/storage-service/StorageService --launch-profile http
```

**2) proxy-audio (:8001)** — transkrypcja whisper:
```powershell
cd projekty/proxy-audio
.\run.ps1                 # tworzy venv, instaluje zależności, startuje uvicorn
# lub ręcznie:
python -m venv .venv; .\.venv\Scripts\Activate.ps1
pip install -r requirements.txt
uvicorn app.main:app --host 0.0.0.0 --port 8001
```

**3) proxy-text (:8002)** — LLM; samo uruchomi `llama-server` z modelem:
```powershell
cd projekty/proxy-text
python -m venv .venv; .\.venv\Scripts\Activate.ps1
pip install -r requirements.txt
uvicorn app.main:app --host 0.0.0.0 --port 8002
```
Pierwszy start ładuje model (Mistral 24B ~kilkadziesiąt sekund).

**4) main-service (:5034)** — aplikacja webowa:
```powershell
dotnet run --project projekty/main-service/MainService --launch-profile http
```

Otwórz **http://localhost:5034** — zakładki **Pliki**, **Zadania**, **Czat**.

---

## 8. Weryfikacja

```powershell
curl http://localhost:5080/alive                  # storage
curl http://localhost:8001/healthz                 # proxy-audio (whisperReady, ffmpegReady)
curl http://localhost:8002/healthz                 # proxy-text (upstreamReachable, modelProcessRunning)
curl http://localhost:8002/v1/models               # jaki model LLM jest załadowany
curl http://localhost:5034/healthz                 # main-service (+ LLM + DB + MODE)
```

- `proxy-text/healthz` → `upstreamReachable:true` i `modelProcessRunning:true` oznacza,
  że model LLM jest gotowy.
- Jeśli `/v1/models` zwraca 502 zaraz po starcie — model jeszcze się ładuje, poczekaj.
- Zakładki **Czat** i **Pliki** pokazują spokojny ekran „usługa niedostępna", gdy
  odpowiednio LLM lub Storage nie odpowiada — to oczekiwane, nie błąd.

---

## 9. Czego NIE trzeba pobierać

- **Dane runtime** (`storage/`, `app-data/`, `.audio-node/`) tworzą się same i są w
  `.gitignore`.
- **venv** usług Python tworzą się przy pierwszym uruchomieniu (`run.ps1` lub `python -m venv`).
- Pliki `.env` są opcjonalne — bez nich usługi używają wartości domyślnych z
  `config.py` / `appsettings.json`.
