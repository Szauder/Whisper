# MainService — system transkrypcji i analizy nagrań

Realizacja projektu z `OPIS_PROJEKTU.md` w wariancie **uruchamialnym na jednej maszynie**
(zgodnie z ustaleniami): jeden proces ASP.NET Core / Blazor Server, który zamiast RabbitMQ
używa **in-process kolejki** (System.Threading.Channels) i wykorzystuje lokalne modele:

- **whisper.cpp** (`whisper-cli.exe`) do transkrypcji + wykrycia języka,
- **llama.cpp** (serwer z API zgodnym z OpenAI) do podsumowań i czatu,
- **SQLite FTS5** jako indeks RAG (zamiast Qdrant) — szybkie wyszukiwanie wśród wielu transkrypcji,
- **ffmpeg** do dekodowania mp3/mp4/… do WAV.

> Architektura logiczna (3 węzły, kontrakty wiadomości, etapy pipeline, przełącznik MODE)
> jest zachowana — `JobBus` odwzorowuje topologię RabbitMQ i można go podmienić na realnego
> brokera bez zmian w logice etapów (`PipelineWorker`).

## Co realizuje

- Interfejs: **ciemny motyw** (czerń i szarości z akcentami fioletu), **monochromatyczne ikony outline**,
  bez menu bocznego. Na górze trzy zakładki od lewej: **Pliki**, **Zadania**, **Czat**.
- **Pliki** (strona startowa): pasek narzędzi w jednej linii — po lewej **Widok** (przełącznik Drzewo/Lista,
  same ikony), **Wgraj**, **Nowy folder**, **Odśwież**; po prawej filtry **Wszystko / Audio / Transkrypcje /
  Pozostałe**. Dwa **przełączane** tryby widoku struktury (naraz widoczny tylko jeden):
  - **Drzewo** — cała struktura (foldery i pliki) w jednym rozwijanym drzewie; każda pozycja w kompaktowej
    liście z ikoną, nazwą i menu akcji **⋮** (dodaj folder, dodaj plik, usuń).
  - **Lista** — widok w stylu OneDrive pokazujący zawartość **tylko jednego** folderu, z nawigacją po
    ścieżce (okruszki, korzeń jako `~`) i menu **⋮** przy każdej pozycji.
  Kliknięcie pliku otwiera **panel boczny dokowany do prawej krawędzi** (bez nagłówka) z informacjami
  (typ, rozmiar, data, folder), sekcją **Zdefiniowane zadania** z przyciskiem uruchamiającym
  **transkrypcję** (tylko dla plików audio, możliwą do dodania **jednorazowo**) oraz sekcją
  **Zakolejkowane zadania** — listą zadań tego pliku ze stanami **w kolejce → w trakcie → zakończone**
  i usuwaniem pojedynczych pozycji. Wgrywanie nagrań — użytkownik sam dodaje pliki.
- **Zadania**: tabela odświeżana na żywo z kolumnami **Nazwa / Folder / Status / Uwagi** (status bez
  wyróżnienia kolorem; w kolumnie *Uwagi* dodatkowe informacje o zadaniu, np. powód błędu); kliknięcie
  wiersza otwiera **ten sam panel boczny** ze szczegółami (status, podsumowanie, transkrypcja) oraz sekcją
  **Dodatkowe informacje** (język, plik transkrypcji — „-" gdy brak). Zadania można **usuwać z kolejki**
  (z wiersza lub z panelu). Zakolejkowanie transkrypcji istniejącego pliku najpierw dodaje zadanie i
  odświeża UI, a transkrypcją zajmuje się proces w tle (plik już w `storage` nie jest kopiowany).
- **Czat**: tymczasowo wyłączony (zakładka pusta; backend RAG/narzędzia pozostają w kodzie na później).
- Pliki trafiają najpierw do **folderu usługi pomocniczej** (`.audio-node`, walidacja, zapis roboczy).
- Pipeline **bez kolejkowania**: każdy etap bierze jedno zadanie naraz.
- Po transkrypcji **usługa główna zapisuje na stałe** nagranie i transkrypcję w swoim `storage`
  (`./storage/<folder>/`), a **usługa pomocnicza czyści swój folder roboczy**.
- Podsumowanie rozmowy (osobny LLM) zapisywane obok transkrypcji.
- Przełącznik `MODE = vulnerable | hardened` (sekcja 13 opisu) zmieniający walidacje i sandboxing.

## Wymagania

- .NET 8 SDK (jest), ffmpeg (zainstalowany przez winget), whisper.cpp i llama.cpp w `../../modele` (są).
- Uruchomiony serwer LLM (llama.cpp) pod adresem z `appsettings.json` → `Llm:BaseUrl`.

## Uruchomienie

1. Wystartuj serwer LLM (lekki model 3B, port 8081):

```powershell
..\..\modele\qwen2.5-3b-instruct-q4_k_m_llama.cpp-b12950\uruchom-serwer.ps1 -Port 8081
```

2. Wystartuj aplikację:

```powershell
dotnet run --project projekty/main-service/MainService --launch-profile http
```

3. Otwórz http://localhost:5034 — zakładki: **Pliki**, **Zadania**, **Czat**.

Albo użyj skrótu z katalogu głównego repo:

```powershell
.\start-all.ps1
```

## Konfiguracja (`appsettings.json`)

- `App:Mode` — `vulnerable` / `hardened`.
- `App:StoragePath` — storage **usługi głównej** (trwałe: nagrania + transkrypcje). Dla środowiska
  Develop ustawione w `appsettings.Development.json` na `../storage` (względem pliku `.slnx`).
- `App:AudioIncomingPath` — folder roboczy **usługi pomocniczej** (`../.audio-node/incoming`).
- `App:Database` — baza SQLite (`../app-data/app.db`).
  > Foldery `storage/`, `app-data/`, `.audio-node/` leżą obok `.slnx` i są w `.gitignore` (dane runtime,
  > bez plików przykładowych — na develop użytkownik sam dodaje nagrania).
- `Nodes:AudioUrl` — adres usługi `proxy-audio` (NODE-AUDIO). Gdy ustawiony (domyślnie
  `http://localhost:8001`), transkrypcja idzie po HTTP do tej usługi; gdy pusty — używany jest
  lokalny whisper.cpp (`WhisperService`). `Nodes:LlmUrl` — adres `proxy-text` (informacyjnie).
- `Whisper:CliPath` / `ModelPath` / `FfmpegPath` — ścieżki do whisper.cpp i ffmpeg (tryb lokalny,
  gdy `Nodes:AudioUrl` jest pusty).
- `Llm:BaseUrl` / `Model` — adres i nazwa modelu LLM. Domyślnie wskazuje na `proxy-text`
  (`http://localhost:8002/v1`), które przekazuje zapytania do llama.cpp / LM Studio.
- `Pipeline:Prefetch` — pojemność hand-offu (1 = bez kolejkowania); `*Concurrency` — konsumenci na etap (1).
- `Rag:TopK` / `ChunkChars` — parametry wyszukiwania.
- `Security:PowerShellAllowlist` — dozwolone polecenia w trybie hardened.

## API HTTP

| Endpoint | Opis |
|---|---|
| `POST /api/audio/files` | upload ciężkiego pliku (multipart) — węzeł audio |
| `POST /api/recordings` | rejestracja nagrania + publikacja TranscribeJob |
| `GET /api/recordings` / `/{id}` | lista / szczegóły |
| `GET /api/jobs/{id}` | status zadania w pipeline |
| `POST /api/chat` | pytanie RAG (`{question, folder?}`) |
| `GET /api/folders` | struktura folderów |
| `GET /healthz` | żywotność + LLM + DB + MODE |

## Warstwa bezpieczeństwa (MODE)

| Obszar | vulnerable | hardened |
|---|---|---|
| Upload | typ po rozszerzeniu, brak limitu, nazwa z wejścia (traversal) | magic bytes, limit MB, bezpieczna nazwa |
| ffmpeg | dowolne protokoły | `-protocol_whitelist file` |
| run_powershell | dowolny skrypt (RCE demo) | allowlista + ConstrainedLanguage + timeout |
| Prompt | dane zmieszane z instrukcją | system oddzielony, dane oznaczone jako niezaufane |
| RAG | brak filtra folderu | filtr folderu w wyszukiwaniu |

Łańcuch demo: złośliwe nagranie → transkrypcja → zatruty indeks RAG → pytanie w czacie →
model wywołuje `run_powershell`. W `hardened` każde ogniwo jest zablokowane.
