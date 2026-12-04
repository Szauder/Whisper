# proxy-text — NODE-LLM (proxy LLM zgodny z OpenAI)

Samodzielny mikroserwis HTTP (Python / FastAPI) realizujący węzeł **NODE-LLM**
z `OPIS_PROJEKTU.md` (sekcje 9 i 13). Stoi **pomiędzy** serwerem modelu językowego
(llama.cpp / LM Studio z API zgodnym z OpenAI) a usługą główną C# (**NODE-MAIN**).

```
NODE-MAIN (C#)  ──►  proxy-text (NODE-LLM)  ──►  serwer LLM (llama.cpp / LM Studio)
   Llm:BaseUrl         :8002  /v1/...               /v1/chat/completions, /v1/models
```

Proxy wystawia **ten sam interfejs zgodny z OpenAI**, dlatego usługa główna
integruje się bez zmian w kodzie — wystarczy przestawić `Llm:BaseUrl` na ten proxy.
Dodatkowo proxy dokłada:

- **warstwę bezpieczeństwa MODE** (`vulnerable` / `hardened`) — demo *indirect
  prompt injection* na potrzeby zajęć z cyberbezpieczeństwa (OPIS §13),
- **pomocniczy endpoint `/summarize`** — podsumowanie transkrypcji zgodne z
  `SummarizeResult` (OPIS §6.4).

Usługa jest **niezależna** i docelowo działa na **osobnym serwerze** niż usługa
główna (OPIS §2.2 — NODE-LLM z największą ilością RAM pod model).

## Wymagania

- Python 3.11+ (testowane na 3.13).
- Uruchomiony serwer LLM zgodny z OpenAI (llama.cpp / LM Studio) pod adresem
  z `LLM_UPSTREAM_URL`. **Proxy startuje nawet gdy serwer LLM jest wyłączony** —
  `/healthz` zwróci wtedy `upstreamReachable: false`.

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
| `LLM_UPSTREAM_URL` | `http://localhost:8081/v1` | Adres upstreamowego serwera LLM (OpenAI-compatible). |
| `LLM_MODEL` | `qwen2.5-3b-instruct` | Nazwa modelu używana w `/summarize`. |
| `LLM_API_KEY` | `lm-studio` | Klucz Bearer przekazywany do upstreamu. |
| `TIMEOUT_SECONDS` | `600` | Timeout wywołań do upstreamu. |
| `TEMPERATURE` | `0.3` | Temperatura dla `/summarize`. |
| `SUMMARY_MAX_TOKENS` | `700` | Domyślny limit tokenów odpowiedzi w `/summarize`. |
| `MAX_INPUT_CHARS` | `200000` | Limit długości wejścia (wymuszany TYLKO w `hardened`). |

## Endpointy HTTP

| Metoda i endpoint | Działanie |
|---|---|
| `GET /healthz` | Żywotność + sonda upstreamu: `{status, mode, upstream, upstreamReachable}`. Zawsze 200, nawet gdy LLM wyłączony. |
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
│  ├─ llm_client.py   # async httpx forwarder do upstreamu
│  ├─ prompts.py      # prompt /summarize + składanie zależne od MODE
│  └─ main.py         # aplikacja FastAPI + endpointy
├─ requirements.txt
├─ .env.example
├─ .gitignore
├─ run.ps1
└─ README.md
```
