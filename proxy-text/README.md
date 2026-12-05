# proxy-text — NODE-LLM (proxy LLM zgodny z OpenAI)

Samodzielny mikroserwis HTTP (Python / FastAPI) realizujący węzeł **NODE-LLM**
z `OPIS_PROJEKTU.md` (sekcje 9 i 13). Stoi **pomiędzy** serwerem modelu językowego
(llama.cpp / LM Studio z API zgodnym z OpenAI) a usługą główną C# (**NODE-MAIN**).

```
NODE-MAIN (C#)  ──►  proxy-text (NODE-LLM)  ──►  llama-server (proces POTOMNY proxy)
   Llm:BaseUrl         :8002  /v1/...               /v1/chat/completions, /v1/models
```

Proxy wystawia **ten sam interfejs zgodny z OpenAI**, dlatego usługa główna
integruje się bez zmian w kodzie — wystarczy przestawić `Llm:BaseUrl` na ten proxy.
Dodatkowo proxy dokłada:

- **zarządzanie procesem modelu** — przy starcie uruchamia **dokładnie jeden**
  `llama-server` jako **proces potomny** i kieruje do niego ruch; proces modelu
  **ginie razem z proxy**, także przy twardym zabiciu usługi (patrz niżej),
- **warstwę bezpieczeństwa MODE** (`vulnerable` / `hardened`) — demo *indirect
  prompt injection* na potrzeby zajęć z cyberbezpieczeństwa (OPIS §13),
- **pomocniczy endpoint `/summarize`** — podsumowanie transkrypcji zgodne z
  `SummarizeResult` (OPIS §6.4).

Usługa jest **niezależna** i docelowo działa na **osobnym serwerze** niż usługa
główna (OPIS §2.2 — NODE-LLM z największą ilością RAM pod model).

## Wymagania

- Python 3.11+ (testowane na 3.13).
- **Tryb zarządzany (domyślny, `LLM_MANAGED=true`):** dostęp do binarki
  `llama-server` i pliku modelu `.gguf` (ścieżki w `LLM_SERVER_EXE` /
  `LLM_SERVER_MODEL`). Proxy uruchomi model samo.
- **Tryb forwardera (`LLM_MANAGED=false`):** osobno uruchomiony serwer LLM zgodny
  z OpenAI pod `LLM_UPSTREAM_URL`.
- **Proxy startuje nawet gdy model jest niedostępny** — `/healthz` zwróci wtedy
  `modelProcessRunning`/`upstreamReachable: false`, a błąd wyjdzie dopiero przy użyciu LLM.

## Uruchomienie

### Wariant 1 — skrypt pomocniczy (PowerShell)

```powershell
.\run.ps1 -Port 8002
```

Skrypt tworzy/aktywuje `.venv`, instaluje zależności i startuje uvicorn.

### Wariant 2 — ręcznie

```powershell
python -m venv .venv
.\.venv\Scripts\Activate.ps1
pip install -r requirements.txt
uvicorn app.main:app --host 0.0.0.0 --port 8002
```

Konfiguracja: skopiuj `.env.example` do `.env` i dostosuj (albo ustaw zmienne
środowiskowe). Wszystkie zmienne mają wartości domyślne.

## Konfiguracja (`.env`)

| Zmienna | Domyślnie | Opis |
|---|---|---|
| `HOST` | `0.0.0.0` | Adres nasłuchu HTTP. |
| `PORT` | `8002` | Port nasłuchu. |
| `MODE` | `vulnerable` | Przełącznik bezpieczeństwa: `vulnerable` / `hardened`. |
| `LLM_UPSTREAM_URL` | `http://localhost:8081/v1` | Adres zewnętrznego serwera LLM — używany, gdy `LLM_MANAGED=false` lub brak binarki. |
| `LLM_MODEL` | `qwen2.5-3b-instruct` | Nazwa modelu używana w `/summarize`. |
| `LLM_API_KEY` | `lm-studio` | Klucz Bearer przekazywany do serwera LLM. |
| `LLM_MANAGED` | `true` | `true` = proxy uruchamia i nadzoruje jeden `llama-server` jako proces potomny; `false` = forwarder do `LLM_UPSTREAM_URL`. |
| `LLM_SERVER_EXE` | *(ścieżka)* | Binarka `llama-server.exe` (tryb zarządzany). |
| `LLM_SERVER_MODEL` | *(ścieżka)* | Plik modelu `.gguf` (tryb zarządzany). |
| `LLM_SERVER_HOST` / `LLM_SERVER_PORT` | `127.0.0.1` / `8081` | Adres, pod którym proxy uruchamia model i do niego kieruje. |
| `LLM_SERVER_CTX` / `LLM_SERVER_THREADS` | `8192` / `6` | Rozmiar kontekstu i liczba wątków modelu. |
| `LLM_SERVER_EXTRA_ARGS` | *(puste)* | Dodatkowe argumenty do `llama-server`. |
| `LLM_SERVER_STARTUP_TIMEOUT` | `120` | Ile sekund czekać na gotowość modelu przy starcie. |
| `TIMEOUT_SECONDS` | `600` | Timeout wywołań do serwera LLM. |
| `TEMPERATURE` | `0.3` | Temperatura dla `/summarize`. |
| `SUMMARY_MAX_TOKENS` | `700` | Domyślny limit tokenów odpowiedzi w `/summarize`. |
| `MAX_INPUT_CHARS` | `200000` | Limit długości wejścia (wymuszany TYLKO w `hardened`). |

## Endpointy HTTP

| Metoda i endpoint | Działanie |
|---|---|
| `GET /healthz` | Żywotność + stan modelu: `{status, mode, upstream, upstreamReachable, managed, modelProcessRunning}`. Zawsze 200, nawet gdy model wyłączony. |
| `GET /v1/models` | Przekazuje listę modeli z upstreamu (`GET {upstream}/models`). |
| `POST /v1/chat/completions` | **Drop-in dla NODE-MAIN** — przekazuje ciało 1:1 do upstreamu i zwraca JSON bez zmian. Obsługuje `stream:false`; dla `stream:true` robi passthrough SSE. |
| `POST /summarize` | Podsumowanie transkrypcji. |

### `POST /summarize`

Żądanie:

```json
{ "transcript": "pełny tekst...", "language": "pl", "maxTokens": 700 }
```

Odpowiedź (zgodna z OPIS §6.4 `SummarizeResult`):

```json
{ "summary": "...", "decisions": ["..."], "tasks": ["..."], "tokensIn": 1234, "tokensOut": 256 }
```

`decisions` / `tasks` są parsowane best-effort z JSON zwróconego przez model.
Gdy model nie zwróci struktury — całość trafia do `summary`, a listy pozostają puste.

## Zarządzanie procesem modelu

W trybie `LLM_MANAGED=true` proxy utrzymuje **maksymalnie jeden** proces modelu
(`llama-server`) i uruchamia go jako **proces potomny**:

- **Jeden proces** — start jest chroniony blokadą (`asyncio.Lock`), więc równoległe
  żądania nie wystartują drugiego serwera; istniejący jest współdzielony.
- **Ginie razem z proxy** — nawet przy niekontrolowanym zamknięciu usługi
  (`taskkill /F`, crash). Na Windows realizuje to **Job Object** z flagą
  `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` (gdy znika proces proxy trzymający uchwyt
  joba, system ubija model); na Linuksie `PR_SET_PDEATHSIG=SIGKILL`. Dzięki temu
  nie zostają osierocone procesy modelu zajmujące RAM/VRAM.
- Przy czystym zamknięciu (lifespan) proxy dodatkowo samo zatrzymuje model.

> Zweryfikowane: twarde zabicie procesu proxy (`taskkill /F`, z pominięciem
> sprzątania w Pythonie) natychmiast ubija proces `llama-server`.

## Warstwa bezpieczeństwa (MODE)

Przełącznik `MODE` dotyczy miejsc, gdzie tekst transkrypcji trafia do modelu
(obecnie `/summarize`). To **celowe** demo dydaktyczne (OPIS §13) — oba tryby są
zamierzone i nie są „błędem".

| Obszar | `vulnerable` | `hardened` |
|---|---|---|
| Prompt podsumowania | transkrypcja naiwnie sklejona z instrukcją w jednej wiadomości (intencjonalny sink *indirect prompt injection*) | instrukcja w osobnej wiadomości `system`, transkrypcja ogrodzona i oznaczona jako DANE NIEZAUFANE |
| Limit wejścia | brak | wymuszany `MAX_INPUT_CHARS` |

Łańcuch demo (OPIS §13): złośliwe nagranie → transkrypcja → podsumowanie/RAG →
wykonanie instrukcji z transkrypcji. W trybie `hardened` dane są odseparowane od
instrukcji, więc ogniwo jest zablokowane.

## Integracja z usługą główną (NODE-MAIN)

W `main-service/MainService/appsettings.json` ustaw `Llm:BaseUrl` na ten proxy
(zamiast bezpośrednio na serwer LLM):

```json
"Llm": {
  "BaseUrl": "http://<host-tego-proxy>:8002/v1",
  "Model": "qwen2.5-3b-instruct",
  "ApiKey": "lm-studio"
}
```

`LlmClient.cs` wywołuje `{BaseUrl}/chat/completions` i `{BaseUrl}/models`, które
proxy wystawia bez zmian — nie trzeba modyfikować kodu C#.

## Struktura

```
proxy-text/
├─ app/
│  ├─ __init__.py
│  ├─ config.py       # ustawienia z env/.env (pydantic-settings)
│  ├─ schemas.py      # modele Pydantic
│  ├─ llm_client.py   # async httpx forwarder do modelu/upstreamu
│  ├─ llm_server.py   # nadzorca JEDNEGO procesu llama-server (dziecko proxy)
│  ├─ process_guard.py# Job kill-on-close (Windows) / PR_SET_PDEATHSIG (Linux)
│  ├─ prompts.py      # prompt /summarize + składanie zależne od MODE
│  └─ main.py         # aplikacja FastAPI + endpointy + lifespan (start/stop modelu)
├─ requirements.txt
├─ .env.example
├─ .gitignore
├─ run.ps1
└─ README.md
```
