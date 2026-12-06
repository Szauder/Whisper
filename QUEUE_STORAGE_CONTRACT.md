# Kontrakt: kolejki RabbitMQ + usługa Storage

Wspólny, wiążący kontrakt dla czterech równoległych ścieżek pracy. Każda usługa MUSI
trzymać się dokładnie tych nazw pól, tras i kolejek. JSON zawsze **camelCase**.

## 1. Usługa Storage (nowa, .NET 8 minimal API)

- Nasłuch: `http://localhost:5080` (jedyny zapisujący pliki na współdzielonym folderze).
- Root = folder współdzielony (konfigurowalny `Storage:Root`, domyślnie `../storage` względem projektu).
- Identyfikatory: **stabilne GUID-y (format N, 32 hex) niezależne od ścieżki**. Root folder ma id `"root"`.
- Metadane per folder w pliku **`.meta`** (JSON, sama nazwa `.meta`, bez nazwy pliku) + **`.meta.backup`**.
  - `.meta.backup` zapisywany ZARAZ po udanym zapisie `.meta`.
  - Przy odczycie: gdy `.meta` uszkodzony (błąd parsowania) → czytaj z `.meta.backup` i nadpisz `.meta` treścią backupu.
- Nowy plik/folder nieopisany w `.meta` → nadaj nowy GUID i dopisz do `.meta` **bez rzucania błędu**.
- Przeniesienie pliku/folderu → aktualizacja `.meta` źródłowego i docelowego; **id zachowane**.
- **Cache w RAM budowany EAGER na starcie**: przy starcie usługa przechodzi całe drzewo folderów,
  czyta wszystkie `.meta`, nadaje brakujące id, i zapisuje wszystko do cache (mapy id→węzeł oraz ścieżka→id).
  (To jest zmienione założenie — NIE leniwie, tylko na starcie.)

### Format `.meta` (JSON)
```json
{
  "id": "root",
  "entries": [
    { "id": "ab12...", "name": "polski.mp3", "kind": "file",   "size": 12345, "checksum": "sha256:...", "createdAt": "2026-...", "modifiedAt": "2026-..." },
    { "id": "cd34...", "name": "podfolder",  "kind": "folder", "size": 0,     "checksum": null,         "createdAt": "2026-...", "modifiedAt": "2026-..." }
  ]
}
```
- Dla podfolderu: id jest autorytatywne w jego WŁASNYM `.meta` (`id`); wpis w rodzicu to zsynchronizowana kopia.
  Przy odkryciu nowego podfolderu: jeśli ma własny `.meta` z id — użyj tego id (zachowanie id po ręcznym move); inaczej nadaj nowy GUID.
- Dla pliku: id żyje tylko we wpisie rodzica.

### Endpointy (sterowanie; wszystkie strumienie plików zapisuje sama usługa)
| Metoda | Trasa | Opis | Odpowiedź |
|---|---|---|---|
| GET | `/alive` | sonda żywotności | `{ "status":"alive","node":"NODE-STORAGE" }` |
| GET | `/healthz` | status | `{ status, root, cachedNodes }` |
| GET | `/resolve?path=/a/b.txt` | ścieżka→id (storage-relative, z `/`) | `{ id, kind }` \| 404 |
| GET | `/nodes/{id}` | metadane | `{ id, name, kind, folder, relPath, size, checksum, createdAt, modifiedAt }` \| 404 |
| GET | `/nodes/{id}/content` | pobierz strumień pliku | bajty (application/octet-stream) \| 404 |
| POST | `/folders?parentId={pid}&name={n}` | utwórz podfolder | 201 `{ id }` |
| POST | `/folders/{parentId}/files?name={n}` | zapis pliku (body=surowe bajty) | 201 `{ id, size, checksum }` |
| POST | `/folders/{parentId}/text?name={n}` | zapis tekstu (body=UTF-8 text/plain) | 201 `{ id, size }` |
| POST | `/nodes/{id}/move?targetFolderId={tid}&newName={opt}` | przenieś (akt. źródło+cel, id zachowane) | 200 `{ id, relPath }` |
| DELETE | `/nodes/{id}` | usuń (folder rekurencyjnie) | 200 `{ deleted:true }` \| 404 |
| GET | `/folders` | lista wszystkich folderów | `[ { id, path } ]` |
| GET | `/files` | płaska lista plików (dla widoku „Pliki") | `[ { id, name, folder, relPath, category, size, modifiedAt, ext } ]` |

- `folder` = ścieżka rodzica z wiodącym `/` (np. `/`, `/podfolder`). `relPath` = ścieżka względna bez wiodącego `/`.
- `category`: `audio` (.mp3/.mp4/.wav/.flac/.ogg/.m4a), `transkrypcje` (.txt), inaczej `pozostałe`.
- Zapis pliku/tekstu: gdy nazwa istnieje → nadpisz, **zachowaj id**.
- Overwrite istniejącego pliku zachowuje jego id.
- Konfiguracja: `Storage:Root` (ścieżka). Port przez `--urls http://localhost:5080` / launchSettings.

## 2. RabbitMQ

- Połączenie: host `localhost`, port `5672`, user `guest`, hasło `guest`, vhost `/`.
- Kolejki **durable**, publikacja **persistent** (delivery_mode=2), **prefetch=1**, **ręczny ack**.
  (prefetch=1 + wielu konsumentów jednej kolejki = competing consumers: A robi #1, B #2, A #3…)
- Wymiana: domyślna `""`, routing key = nazwa kolejki.

### Kolejki i schematy wiadomości (JSON, camelCase)
- **`audio.transcribe`** — konsumują instancje proxy-audio:
```json
{ "recordingId": 12, "audioId": "ab12...", "folderId": "root", "baseName": "polski", "retryCount": 0 }
```
- **`text.summarize`** — konsumują instancje proxy-text:
```json
{ "recordingId": 12, "transcriptId": "ef56...", "folderId": "root", "baseName": "polski", "language": "pl", "retryCount": 0 }
```
- **`jobs.results`** — konsumuje main-service:
```json
// wynik transkrypcji
{ "recordingId": 12, "stage": "transcribe", "status": "ok", "transcriptId": "ef56...", "language": "pl", "confidence": 0.98, "durationSec": 42.0, "audioChecksum": "sha256:..." }
// wynik podsumowania
{ "recordingId": 12, "stage": "summarize", "status": "ok", "summaryId": "77aa...", "summaryText": "...", "decisions": ["..."], "tasks": ["..."], "model": "qwen2.5-3b-instruct", "tokensIn": 123, "tokensOut": 45 }
// błąd (dowolny etap)
{ "recordingId": 12, "stage": "transcribe", "status": "error", "error": "opis" }
```

### Nazwy artefaktów tekstowych (zachowane z obecnej konwencji)
- transkrypcja: `{baseName}.transkrypcja.txt`
- podsumowanie: `{baseName}.transkrypcja.podsumowanie.txt`

## 3. Przepływ end-to-end
1. main-service przyjmuje upload → **wysyła bajty do Storage** (`POST /folders/{folderId}/files`) → dostaje `audioId`.
2. main-service publikuje `audio.transcribe` `{recordingId, audioId, folderId, baseName}`.
3. proxy-audio (konsument): `GET /nodes/{audioId}/content` → whisper → `POST /folders/{folderId}/text` (`{baseName}.transkrypcja.txt`) → `transcriptId`; publikuje `jobs.results` (transcribe, ok).
4. main-service (konsument `jobs.results`): zapis Transcript w DB, publikuje `text.summarize` `{recordingId, transcriptId, folderId, baseName, language}`.
5. proxy-text (konsument): `GET /nodes/{transcriptId}/content` → LLM → `POST /folders/{folderId}/text` (`{baseName}.transkrypcja.podsumowanie.txt`) → `summaryId`; publikuje `jobs.results` (summarize, ok).
6. main-service (konsument): zapis Summary w DB, indeks lokalny (SearchIndex), stan `Ready`.
- Błąd: proxy publikuje `status:"error"`; main-service ponawia (retryCount+1) do `Pipeline:MaxRetries`, potem `Failed`.
- **Do kolejek trafiają WYŁĄCZNIE id elementów struktury, nigdy zawartość pliku.**
- Żadna usługa poza Storage nie zapisuje plików w strukturze.

## 4. Klucze konfiguracji
- main-service `appsettings.json`:
  - `Storage:BaseUrl` = `http://localhost:5080`
  - `Rabbit:Host`=`localhost`, `Rabbit:Port`=`5672`, `Rabbit:User`=`guest`, `Rabbit:Password`=`guest`, `Rabbit:Prefetch`=`1`
- proxy-audio / proxy-text (env lub .env):
  - `STORAGE_BASE_URL=http://localhost:5080`
  - `RABBIT_HOST=localhost`, `RABBIT_PORT=5672`, `RABBIT_USER=guest`, `RABBIT_PASSWORD=guest`
  - proxy-audio: `TRANSCRIBE_QUEUE=audio.transcribe`, `RESULTS_QUEUE=jobs.results`
  - proxy-text: `SUMMARIZE_QUEUE=text.summarize`, `RESULTS_QUEUE=jobs.results`
