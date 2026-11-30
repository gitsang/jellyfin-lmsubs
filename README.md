<!-- MarkdownTitleNumber auto -->

# jellyfin-lmsubs

English | [简体中文](README.zh_cn.md)

Jellyfin plugin for **ASR speech-to-text + LLM subtitle translation** (OpenAI-compatible APIs).

Works exactly like OpenSubtitles: **content first → track appears → user selects last**.
Search in the item's **Edit Subtitles** dialog and download one of three entries —
Source / Translated / Bilingual; the server transcribes (once, shared) and translates
only what you asked for, then the finished subtitle is saved and
shows up in every client's subtitle list. Completed results are cached forever — downloading
again never re-calls the API.

## 1. How it works

```mermaid
flowchart TD
    subgraph WEB["Jellyfin Web / client"]
        S1["Edit Subtitles<br/>pick language, then Search"]
        S2["Download an entry"]
        S3["Settings: Tasks list"]
    end

    S1 -->|"GET RemoteSearch/Subtitles/chi"| P1
    S2 -->|"POST RemoteSearch/Subtitles/subtitleId"| G1
    S3 -->|"GET /LmSubs/Tasks"| T1

    subgraph PLUGIN["LMSubs plugin"]
        P1["Search<br/>LmSubtitleProvider"]
        P1 --> R1{"MediaPath resolved<br/>to an item id?"}
        R1 -->|no| R1X["return empty list"]
        R1 -->|yes| R2["read shared AsrSession<br/>and per-job state"]
        R2 --> C1["3 entries: Source /<br/>Translate / Bilingual"]
        C1 --> C2["Comment lines:<br/>ASR state, Translate state,<br/>Target language"]

        G1["GetSubtitles"]
        G1 --> G2{"disk cache hit?"}
        G2 -->|yes| G9["render and return<br/>no waiting"]
        G2 -->|no| G3["EnsureRunning"]
        G3 --> G4["create or reuse job<br/>source or bilingual"]
        G4 --> G5{"AsrSession exists<br/>for this item?"}
        G5 -->|"queued, running, done"| G6["reuse session"]
        G5 -->|"missing or failed"| G7["start new AsrSession"]
        G6 --> G8["job attaches<br/>awaits Completion"]
        G7 --> G8

        T1["merge in-memory jobs<br/>with on-disk cache<br/>kind = asr or translate"]
    end

    subgraph ASR["AsrSession: once per item, serialized by a global gate"]
        A1["ffprobe duration<br/>split into chunks, 600s default"]
        A1 --> A2["next chunk"]
        A2 --> A3["ffmpeg extract<br/>16 kHz mono mp3"]
        A3 --> A4["POST /audio/transcriptions"]
        A4 --> A5{"segments carry<br/>timestamps?"}
        A5 -->|yes| A6["use the real timeline"]
        A5 -->|"plain text only"| A7["ffmpeg silencedetect<br/>find speech ranges"]
        A7 --> A8["char-proportional map onto<br/>speech timeline, snap to pauses"]
        A6 --> A9["Normalize: split at<br/>sentence enders first"]
        A8 --> A9
        A9 --> A10["AppendChunk<br/>Progress = n / N"]
        A10 --> A11["save cues.source.json"]
        A11 --> A2
        A2 -->|all chunks done| A12["render source.srt<br/>status = done"]
        A2 -->|"timeout: retried 3x"| A2
        A2 -->|"error / user cancel"| A13["status = error / cancelled<br/>only cues.source.json remains"]
    end

    subgraph TRANSLATE["Translate job: once per item and language"]
        B1["await next chunk"]
        B1 --> B2["take newly produced cues"]
        B2 --> B3["batch under the<br/>ContextSize token budget"]
        B3 --> B4["POST /chat/completions"]
        B4 --> B5{"retryable failure?<br/>timeout, 429/5xx,<br/>context or moderation"}
        B5 -->|"transient: 3 attempts<br/>with backoff"| B4
        B5 -->|"context or moderation:<br/>halve the batch"| B6["halve the batch<br/>and retry"]
        B6 --> B4
        B5 -->|ok| B7["paired cues:<br/>source plus translation"]
        B7 --> B8["save cues.bi-lang.json<br/>after every batch"]
        B8 --> B1
        B1 -->|session finished| B9["render translated.bi-lang.srt<br/>status = done"]
    end

    subgraph OUT["Delivery"]
        O1["Jellyfin TrySaveSubtitle<br/>track appears in the list"]
        O2["Source: raw transcript"]
        O3["Translate: first line stripped"]
        O4["Bilingual: source plus translation"]
    end

    G7 --> A1
    G6 --> B1
    G8 --> B1
    A12 --> B9
    G9 --> O1
    B9 --> O1
    O1 --> O2
    O1 --> O3
    O1 --> O4
```

| Data | Written when | Read by | Shown as |
| --- | --- | --- | --- |
| `AsrSession.Progress` | after every chunk | Search, Tasks | `ASR (40%)` |
| `cues.source.json` | after every chunk | Download, REST | downloadable, partial is fine |
| `source.srt` | session end, or rendered on demand from the cues | Search, Download | `ASR (Completed)` |
| `cues.bi-<lang>.json` | after every translation batch (a retry resumes from here) | translate job | not exposed |
| `translated.bi-<lang>.srt` | translate job end | Search, Download | `Translate (Completed)` |

Because `source.srt` is rendered on demand from the cue cache, a session interrupted
mid-way still reports `ASR (Partial N%)` and its transcript stays downloadable.

## 2. Design notes & limitations

- **Full generation, no realtime**: the subtitle only appears after the whole video is
  processed (same experience as downloading an OpenSubtitles entry). A movie typically
  takes a few minutes, depending on ASR/LLM speed and chunk settings.
- **The download request waits for generation**: if a reverse proxy times out (e.g. nginx's
  default 60 s) and drops the connection, the background job is unaffected and keeps running;
  the subtitle is still saved and registered when done — refresh the subtitle list later.
- **Duplicate clicks are debounced**: while a download is already waiting on a running job,
  clicking download again fails fast instead of queueing a second save (no duplicate tracks).
- **Failures are retried, not restarted**: a timeout or a 5xx is retried 3 times with
  backoff; provider content moderation halving the batch; and since translation is
  checkpointed after every batch, retrying a job continues from the last saved line.
  A finished transcript (`source.srt`) is reused, so a failed translation never
  triggers a second ASR pass.
- **Logging**: everything goes to the Jellyfin server log. The Advanced settings have a
  plugin-only Log level; set it to Debug to log every ASR chunk and translation batch.
- **ASR is shared across target languages**: transcription runs once per item; requesting a
  second language reuses the same transcript (and its live progress) and only pays for
  translation. Translations for different languages run in parallel.
- Completed results are cached forever: searching/downloading again returns the cache without
  any API calls. To force a redo use REST `POST /LmSubs/Generate {restart:true}`.
- ASR services without timestamps (plain text only) still work: the text is spread
  proportionally across the chunk's time range — less precise, but usable.
- Translation uses a numbered JSON map (`{"1":"..."}`), falling back to numbered lines and
  then line-by-line requests; lines are never dropped.
- One pipeline per video at a time; repeated triggers return the running job.
- API keys are stored in plain text in the plugin configuration XML (same as other Jellyfin
  plugins) — mind the file permissions.
- Where the subtitle file lands is decided by Jellyfin's library option "Save subtitles with
  media" (media dir or internal metadata dir) — identical to OpenSubtitles downloads.

## 3. Requirements

- Jellyfin **10.11.x** (.NET 9)
- `ffmpeg` / `ffprobe` available on the server (Jellyfin's bundled jellyfin-ffmpeg is reused by default)

## 4. Installation

### 4.1 Install & configure

Dashboard → Plugins → Repositories → add:

```
https://raw.githubusercontent.com/gitsang/jellyfin-lmsubs/main/manifest.json
```

Plugins → Catalog → **LMSubs** → Install → restart Jellyfin.

Dashboard → Plugins → **LMSubs**: configure API Key, Model, etc. The settings page also
has a **Tasks** list (running + completed): stop a running task, or delete a completed one
(removes the plugin cache only; subtitles already downloaded to your media stay).

### 4.2 Use

Item details → ⋮ menu → **Edit Subtitles** → pick a language → Search →
three entries appear; download the one you want:

- **LM Subtitles - Source**: transcription only, no translation cost
- **LM Subtitles - Translate**: translation only
- **LM Subtitles - Bilingual**: source + translation, two lines

All three share one ASR pass, and translated/bilingual share **one translation job** per
language — the translation runs once and the two entries are just different renders of it.
The language you pick in the search dialog **is the translation target**.
Descriptions show models/target with **live progress on re-search** — `(40%)` while
running, `(Completed)` when done.

When generation finishes (a few minutes), the subtitle appears in the item's subtitle list,
selectable from any client.

## 5. REST API (optional; scripts / debugging / external players)

All endpoints live under `/LmSubs` (auth via `X-Emby-Token`, except subtitle download):

| Method | Path                                                                 | Description                                                        |
| ------ | -------------------------------------------------------------------- | ------------------------------------------------------------------ |
| POST   | `/LmSubs/Generate`                                                   | `{itemId, mode? (source\|translated\|bilingual), targetLanguage?, restart?}` |
| GET    | `/LmSubs/Status/{itemId}`                                            | status/progress (`queued/running/done/error/cancelled`)            |
| POST   | `/LmSubs/Cancel/{itemId}`                                            | cancel                                                             |
| GET    | `/LmSubs/Tasks`                                                      | all tasks: running + completed (incl. cache-only after restart)    |
| DELETE | `/LmSubs/Tasks/{itemId}?lang=`                                       | stop task + delete cache (all langs if omitted); downloaded files kept |
| POST   | `/LmSubs/Translate`                                                  | `{itemId, targetLanguage?}` translate the cached source only       |
| GET    | `/LmSubs/Subtitles/{itemId}?mode=translated\|source&format=vtt\|srt` | download subtitles (anonymous)                                     |
| POST   | `/LmSubs/Test`                                                       | connectivity test for both endpoints                               |

Cache location: `<data dir>/plugins/lmsubs/cache/<itemId>/`
(`cues.*.json` is the source of truth; `translated.<lang>.srt` is the finished subtitle;
`source.srt` is the raw transcript).

## 6. Development

```bash
dotnet build          # net9.0 + Jellyfin.Controller 10.11.5
dotnet test           # parsing / timing / translation-map unit tests
./scripts/package.sh  # build the installable zip
```

```
Jellyfin.Plugin.LmSubs/
├── Plugin.cs                    # entry point + config page registration
├── PluginServiceRegistrator.cs  # DI registration
├── Configuration/               # config model, provider presets, config page (html + ES-module controller)
├── Api/LmSubsController.cs      # optional REST API
├── Providers/
│   └── LmSubtitleProvider.cs    # ISubtitleProvider: Search candidate + GetSubtitles full generation
└── Services/
    ├── SubtitleService.cs       # full sequential pipeline / job control / completion signal
    ├── SubtitleStore.cs         # cues.json + rendered .srt cache
    ├── OpenAiClient.cs          # /audio/transcriptions + /chat/completions
    ├── AudioExtractor.cs        # ffmpeg chunking / ffprobe duration
    └── SubtitleText.cs          # SRT/VTT parsing & rendering, long-segment splitting
```

## 7. License

MIT
