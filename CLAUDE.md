# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

EZListener is a compact, WinAMP-sized Windows media player for ericade.radio: C# / WPF on .NET 10 (`net10.0-windows`), NAudio 3.x for audio. It plays the two live stations and the podcast episodes, speaks all three ERICADE WebSockets, shows per-track loudness figures, and keeps running in the notification area when its window is hidden.

## Commands

```powershell
dotnet build -c Debug          # or -c Release
dotnet run                     # start the player
dotnet run -- --minimized      # start hidden in the notification area
dotnet run -- --play           # start playing the saved station at once
```

There is no test project and no lint configuration. The build is expected to stay at 0 warnings.

### Verifying changes

- **Core logic** was verified with a throwaway console project (outside the repo) that compiles `Core\*.cs` directly (`net10.0-windows`, `UseWPF` true, NAudio 3.3.0) and calls `EricadeApi`, `StationDataSocket` and `AudioPlayer` against the live service. That is the quickest way to check API or socket changes without the GUI.
- **Window layout** was checked by temporarily adding a `--snapshot <dir>` switch to `App.OnStartup` that renders each window's content with `RenderTargetBitmap` to PNG and exits. It was removed afterwards; re-add it temporarily if a layout needs checking, and never capture the user's screen instead.
- On the owner's work machine a Microsoft Defender ASR rule intermittently refuses to start freshly built `EZListener.exe` ("Åtkomst nekad", Defender event 1121). It is an IT-managed control: do not work around it, report it.

## Architecture

### Core is window-free; `PlayerCore` is the hub

Everything under `Core\` is independent of the windows. `PlayerCore` owns the REST client, the three sockets, the audio engine, the settings and the signed-in user, and holds all state (per-station now-playing / next-up, current track, chat messages, alerts, activity feed).

- Sockets and audio raise events on arbitrary threads. `PlayerCore` marshals every one of them to the UI dispatcher, so **all `PlayerCore` state, events and `ObservableCollection` changes happen on the UI thread**. Windows never touch a socket's events directly except to call send methods.
- Windows redraw from a single coarse event, `PlayerCore.Changed`, rather than from property bindings; lists bind to the core's `ObservableCollection`s. Models are immutable-ish (`init` properties), so an update replaces the item (see `ChatMessage.WithReactions`).
- `App` owns the windows and the tray icon. `ShutdownMode` is `OnExplicitShutdown`: the process ends only through `App.ExitApp()`. Minimising hides the main window to the tray. A named mutex plus a named event make it single-instance (a second start signals the first to show itself).

### The three WebSockets (`Core\Sockets.cs`)

`ReconnectingSocket` (connect loop, 2-5 s randomised backoff doubling to 60 s, app-level `{"Action":"ping"}` every 40 s, 100 s silence watchdog) is the base for all three:

| Class | URL | Auth |
|---|---|---|
| `StationDataSocket` | `wss://api.ericade.net/ws/stationdata` | none, public |
| `ChatSocket` | `wss://api.ericade.net/ws/chat` | one-time ticket |
| `AdminDataSocket` | `wss://api.ericade.net/ws/admindata` | one-time ticket, administrators only |

`TicketSocket` sits between the base and the last two: it fetches a ticket over REST (`chat/ticket`, `admindata/ticket`, both need the user token) just before connecting, sends `{"Action":"auth","Ticket":…}` as the very first message, must not ping before `ready`, and maps the documented `bye` codes to "retry once", "reconnect later" or "give up and ask for sign-in".

Station data rules that are easy to break:
- Messages with `"Replay": 1` are cached **state**, not news: apply at once, never announce (no popup).
- A live `now-playing` fires when playout starts the song; listeners hear it one stream buffer later. The display is held back by the payload's `WebStreamingOffset` (fallback `Track.WebStreamingOffset`, then `Track.StreamingOffset`, which is a different, shorter buffer), and `Track.AudibleFrom` is what the clock counts from.
- Server epochs (`StartedAt`, `TimeStamp`) must go through `PlayerCore.ToLocal`: the server clock can be far off the PC's (40 s was seen). The skew is learnt from the `Timestamp` of every non-replay message.
- Station data envelope: `Event`, `StationID`, `StationName`, `Timestamp`, optional `Replay`, `Payload`. Chat and admindata are flat (no `Payload`), except `admin-alert`.
- `station-event` / `system-event` text is HTML-escaped on the wire (decode once); chat and alert text is raw.
- Unknown `Event` values must be ignored (the protocol adds events without a version bump).

### REST API conventions (`Core\EricadeApi.cs`)

- Every call is a POST with a JSON body carrying the API ticket as `Token`. The ticket is a JWT from `GET https://radio.ericade.net/get-token/`. The `news` listing (used for podcasts) reads it from `Password` instead.
- Failures come as `{message:"Failure", subcode, submessage}` - on the data endpoints sometimes with HTTP 200. `PostAsync` turns them into `ApiException`. It retries once with a fresh ticket on data endpoints only; **user endpoints must not be retried** (a repeated login counts against the lockout).
- Older endpoints return numbers as strings (`"TrackID": "10147"`). Parse through the `J` helpers in `Core\Json.cs` on `JsonNode`; do not introduce typed `JsonSerializer` models for API responses.
- A podcast episode's `PlayList` is one string of entries run together with no separator (`00:00 Intro00:06 DJ Daemon…01:03:40 Station ID.`; text can end in a digit right before a stamp). `PlaylistEntry.Parse` accepts a stamp only if it does not go backwards and lies within the episode. `PlayerCore.PodcastSegment` picks the entry at `Audio.Position`, shows entries naming "DJ Daemon" or "Coreus" as "Narration" (except station jingles, which start with "ericade.radio"), and cuts at 60 characters.
- The `Podcast` field on a station track is a URL, not a series name. `Track.OnDemand` (set only by `PodcastEpisode.ToTrack()`) distinguishes an episode picked from the list from a podcast that is on air on station 2.

### Loudness figures

The main window measures everything live from the decoded stream, before the volume is applied: `Core\LoudnessMeter.cs` (fed by `AudioPlayer.MeterProvider`) computes LUFS (BS.1770-4 gating), LRA (EBU Tech 3342), DR (TT DR method, 3 s blocks) and true peak (4x polyphase), over what has been heard of the current track. `PlayerCore.ApplyNowPlaying` resets it when the displayed track changes, the CLS button resets it (and the PEAK hold) on demand, and every new `Play` starts a fresh meter. PEAK and the L/R bars are the momentary sample peak. The track info window still shows the static per-file figures from the track's `FileData` block (`null` = not measured). The UI label "TPP" is the owner's term for true peak.

### Audio (`Core\AudioPlayer.cs`)

`MediaFoundationReader(url)` → `MeterProvider` (peak + volume) → `WaveOut`. Opening a network source blocks, so it runs on a pool thread; a generation counter discards results of a superseded `Play` and tells our own stop apart from a dropped stream. Stopping must drop every buffered sample: live has no pause, Stop silences the output at once and disposes the reader, and each live connection gets a unique `nocache=` query so Media Foundation's network cache cannot replay old audio under current titles. On connect the server sends ~11.5 s of backlog at once (192 kbps), which is what `WebStreamingOffset` (12 s) compensates for. NAudio 3.x differs from 2.x: `ISampleProvider.Read(Span<float>)`, and `WaveOutEvent` is obsolete in favour of `WaveOut`. Check the package's XML docs rather than assuming the 2.x API.

### HTML in podcast descriptions

`About` and `ShowNotes` may hold HTML (in practice mostly `<br>`). It is never given to a browser control: `Core\SafeHtml.cs` tokenises it against a whitelist (p, div, br, hr, h1-h6, b/strong, i/em, u, s, mark, small, big, sub, sup, code, pre, blockquote, ul/ol/li, span, and `a` with an http/https `href` only; all other attributes dropped), and `HtmlFlow.cs` builds WPF `FlowDocument` elements from the tokens, so text only ever lands in `Run`s. Dangerous elements (script, style, iframe, svg…) are removed with their content. Other real HTML elements lose the tag but keep their text. Anything else that looks like a tag stays visible as text: the data uses `<artist, song>` and `<A pirate I was meant to be>` as plain words.

### Project quirks

- Windows Forms is referenced only for `NotifyIcon` (`TrayIcon.cs`). The implicit `System.Windows.Forms` and `System.Drawing` usings are removed in the csproj; alias them (`Forms`, `Drawing`) where needed.
- `EZListener.Core.Track` clashes with `System.Windows.Controls.Primitives.Track`: do not import `Primitives` in code-behind, qualify it.
- The tray icon is drawn in code; the repo has no binary assets.
- Settings live in `%AppData%\EZListener\settings.json`. The user token is stored DPAPI-encrypted; the password is never stored.

## API documentation

- Index: https://api.ericade.net/
- REST v2: https://api.ericade.net/docs/ericade-api-v2.html , OpenAPI: https://api.ericade.net/docs/openapi.yaml
- Station data socket: https://api.ericade.net/docs/ericade-api-v2-stationdata.html
- Chat socket: https://api.ericade.net/docs/ericade-api-v2-chat.html
- Admin alerts socket: https://api.ericade.net/docs/ericade-api-v2-admindata.html

## Known gaps (as of 2026-12-03)

- `ChatSocket` and `AdminDataSocket` were written from the documentation and have never run against the live service (they need a signed-in account; signing in is the user's step, never Claude's).
- The chat docs do not say whether a client that sends no `Origin` header is accepted. The player sends none; `WebSocketOrigin` in the settings file sets one.
- Tray behaviour (minimise to tray, menu, track-change toast, single-instance signal) has not been exercised.
