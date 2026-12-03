# EZListener

A compact Windows media player for [ericade.radio](https://radio.ericade.net), in the spirit of WinAMP: a small window that takes up a corner of the screen, or no window at all while it keeps playing from the notification area.

Written in C# (WPF, .NET 10) with [NAudio](https://github.com/naudio/NAudio) for playback. It talks to the ERICADE API at [api.ericade.net](https://api.ericade.net/).

## Features

- **Both live stations** - switch with the `STN 1` / `STN 2` buttons; the stream addresses are read from the API.
- **Podcast episodes** - searchable episode list, playback with seeking and pause.
- **Loudness figures for every track** - LUFS, LRA, DR and true peak (TPP) from the station's measurements, plus a **live peak meter** (L/R bars and a held PEAK value in dBFS) measured from the audio being played.
- **Track popup** - a toast above the notification area when a new track starts, and a details window on demand: cover art, artist, album, length, plays, rating, loudness, waveform, what is next.
- **All three ERICADE WebSockets**
  - *Station data* (public): now playing, next up, requests, ratings, live overrides, playlist position, station and system events.
  - *Chat* (bridged to Discord): read, write, reply and react. Needs a radio.ericade.net account.
  - *Administrators' alerts*: live alerts plus the stored history. Administrator accounts only.
- **Runs in the background** - minimising hides the player to the notification area; playback and the sockets carry on. Tray menu for play/stop, station, popups and exit.
- Automatic reconnect for the sockets and for a dropped stream, single instance, remembers volume, station and window position.

## Requirements

- Windows 10 or 11
- [.NET 10 SDK](https://dotnet.microsoft.com/download) to build
- WebP images (cover art, waveforms) need the Windows *WebP Image Extensions*; without them the pictures are simply left out.

## Build and run

```powershell
dotnet build -c Release
```

```powershell
dotnet run -c Release
```

The executable is `bin\Release\net10.0-windows\EZListener.exe`.

### Command-line options

| Option | Effect |
|---|---|
| `--minimized` | Start hidden in the notification area |
| `--play` | Start playing the last station immediately |

## Using it

| Control | What it does |
|---|---|
| ▶ / ■ | Play the selected station / stop. In podcast mode ▶ pauses and resumes. |
| `VOL` | Volume (also ↑ / ↓) |
| `STN 1`, `STN 2` | Tune to a station |
| Position bar | Shows where the track is; drag to seek in a podcast episode |
| `INFO` | Track details window |
| `PODCAST` | Episode list - double-click an episode to play it |
| `CHAT` | Chat window (sign in first) |
| `FEED` | Station feed and administrators' alerts |
| `SD` `CH` `AD` lamps | State of the station data, chat and admin sockets: green = live, amber = connecting, red = stopped with an error, grey = off. Hover for details. |
| `≡` | Always on top, popup on track change, alert notifications, sign in / out |
| `—` | Minimise to the notification area |
| `✕` | Exit |
| Space | Play / stop |

### The figures

| Label | Meaning | Source |
|---|---|---|
| LUFS | Integrated loudness (EBU R128) | API, per track |
| LRA | Loudness range, LU | API, per track |
| DR | Dynamic range (DR meter method), dB | API, per track |
| TPP | True peak, 4x oversampled, dBTP | API, per track |
| PEAK | Sample peak of what is playing now, dBFS, 2 s hold | Measured live in the player |

`--` means the track has not been measured, or - for PEAK - that nothing is playing.

### Signing in

Listening needs no account. The chat and the alerts feed need a radio.ericade.net login (`≡` → *Sign in…*). The password is sent to the API's login call and nowhere else, and is not stored; the user token the API returns is kept encrypted (Windows DPAPI) so the player stays signed in.

## Settings

Stored in `%AppData%\EZListener\settings.json`. Most are set from the player itself; one is file-only:

| Setting | Meaning |
|---|---|
| `WebSocketOrigin` | `Origin` header sent to the chat and alerts sockets. Empty (default) sends none. |

## Status

Tested against the live service: the REST calls, the station data socket, live stream playback with the peak meter, and podcast playback (seek, pause, end of episode).

Not yet tested: the chat and administrators' alerts sockets (written from the API documentation, they need a signed-in account), and the notification-area behaviour.

## Project layout

```
Core/              API client, the three WebSocket clients, audio engine, models, settings, PlayerCore
MainWindow         the compact player
TrackInfoWindow    track popup / details
PodcastWindow      episode list
ChatWindow         chat
FeedWindow         station feed and admin alerts
LoginWindow        sign in
TrayIcon.cs        notification-area icon and menu
```

## API documentation

- [API index](https://api.ericade.net/)
- [REST API v2](https://api.ericade.net/docs/ericade-api-v2.html)
- [Station data WebSocket](https://api.ericade.net/docs/ericade-api-v2-stationdata.html)
- [Chat WebSocket](https://api.ericade.net/docs/ericade-api-v2-chat.html)
- [Administrators' alerts WebSocket](https://api.ericade.net/docs/ericade-api-v2-admindata.html)
