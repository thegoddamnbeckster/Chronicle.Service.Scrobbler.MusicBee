# Chronicle scrobbler for MusicBee

A MusicBee plugin that reports what you play to your [Chronicle](https://github.com/thegoddamnbeckster/Chronicle) server.
Chronicle's Now Playing card follows the music (a track appears about 3 seconds after it starts and goes when it ends), and each
play is recorded once, when it counts by Last.fm's rule: half the track or 4 minutes, whichever comes first, for a track over 30 seconds.

A track is identified by **artist, album and title together**, so the same song on two albums, or the same album name by two
artists, are different items. A track missing any of the three tags is not reported. A play is stamped with the moment it started,
so the same play arriving from Last.fm or ListenBrainz is not counted twice.

Needs Chronicle **v0.20.123** or later.

## Install

1. Close MusicBee. Copy `mb_ChronicleScrobbler.dll` into `%APPDATA%\MusicBee\Plugins`.
2. Start MusicBee, open **Edit → Preferences → Plugins**, tick **Chronicle scrobbler**, then **Configure**.
3. Enter your Chronicle address (for example `chronicle.local:8888`) and choose **Connect to Chronicle…**. Approve the device in
   the page that opens. No password is typed into MusicBee; the key is stored encrypted for your Windows account.

Plays made while Chronicle is unreachable are kept (up to 2000) and sent when it is back.

## Build

```powershell
dotnet test tests\Chronicle.MusicBee.Tests
dotnet build src\mb_ChronicleScrobbler -c Release
```

The core library is compiled into the plugin, so the one DLL is the whole plugin. Files it writes beside MusicBee's settings:
`ChronicleScrobbler.json`, `.queue.jsonl` and `.log` (states and counts only, never titles or keys).

Design and decisions: `docs/plans/2026-12-18-musicbee-scrobbler.md` in the Chronicle repository.
