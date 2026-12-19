<div align="center">

# KHost.Plugins.AppleMusic

[![KHost contracts 1.4](https://img.shields.io/badge/KHost-contracts%201.4-c8372d)](https://github.com/riddlemd/KHost)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![Platform](https://img.shields.io/badge/platform-macOS-lightgrey)](#platforms)
[![No API key](https://img.shields.io/badge/API%20key-not%20needed-2f6f78)](#how-it-works)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue)](LICENSE)

[Features](#features) ·
[Platforms](#platforms) ·
[Install](#install) ·
[Settings](#settings) ·
[How it works](#how-it-works) ·
[Build from source](#build-from-source) ·
[License](#license)

</div>

---

A break-music provider for [KHost](https://github.com/riddlemd/KHost). It puts the Mac's Music app (Apple Music) on
between singers, and takes it off again when one starts.

> [!NOTE]
> This plugin **drives Music; it does not carry its audio**. The sound comes out of Music's own output, where the host
> cannot route it, mix it, or send it to a Cast device. There is no API key and no sign-in: everything goes through the
> Music app on the Mac.

## Features

- **Start, pause, resume, stop and skip**, with skip playing even from a pause.
- **Plays a playlist from your library by name**, shuffled if you like, or resumes whatever Music has loaded.
- **Comes back on the track a song interrupted**, as long as it is from the chosen playlist. Something played in Music
  by hand gives way to the chosen playlist.
- **Reads Music's state back** (playing or paused, the track and its artist), so the console names what is on, and a
  host who put Music on themselves before the first singer is left alone.
- **Notices when Music moves by itself** (a track ends, or someone presses pause in Music's window) by checking every
  few seconds.
- **Fades** pause, resume and stop over KHost's break-music fade length, using Music's own volume slider. The Mac's
  system volume is never touched.
- **Can keep playing, silent, through a song** when the venue's break music is set to: Music's level goes to nothing and
  comes back up from wherever the track has got to.
- **Checks that Music is actually playing** a moment after start and resume, so the console never shows Playing over
  silence (a track that is not downloaded, or no internet).
- **Tells the host what to fix** when it can't play: no permission to control Music, no playlist by that name, or
  Music not open with opening turned off.

## Platforms

macOS only. Music's AppleScript dictionary is what makes playlists, shuffle and fades possible. The Windows Apple
Music app has no scripting interface. The plugin still loads on Windows and Linux; picking it there says it is Mac only.

## Install

**By hand:** put `manifest.json`, `KHost.Plugins.AppleMusic.dll` and `KHost.Plugins.AppleMusic.deps.json` in their own
folder under KHost's `plugins/` directory, enable the plugin on KHost's Plugins page, and restart KHost. Then pick
**Apple Music** as the break-music source.

> [!IMPORTANT]
> macOS asks once for permission to control Music (**System Settings → Privacy & Security → Automation**). Until
> that is granted, break music says "KHost isn't allowed to control Music" and the log names Apple event error `-1743`.

## Settings

| Section | Setting | Default | |
|---|---|---|---|
| Break music | Playlist | blank | The name of a playlist in your Music library, as it shows in Music's sidebar (any capitalisation). Blank resumes whatever Music has loaded. |
| Break music | Shuffle the playlist | on | Only ever switches Music's shuffle on; off leaves Music's own setting alone. |
| Break music | Open Music if it is not already running | on | Opened behind the console, so it never takes the window mid-show. |

A save applies while KHost runs, with no restart.

## How it works

Every command is one `osascript` run against Music's AppleScript dictionary (`play playlist`, `pause`, `next track`,
`sound volume`, `player state`). Each script is wrapped in an `if application "Music" is running` guard, because naming
an app inside a `tell` block opens it: an unguarded pause would open Music in order to pause it.

**Pause, not stop.** Music's `stop` rewinds the track, and KHost brings the bed back on the track it left, so stopping
for a song pauses Music.

**Fading** moves Music's own `sound volume` (0 to 100), with the whole ramp in one `osascript` run, capped at 8 seconds.
A fade never picks a level of its own: it takes Music down from wherever it was found and back to that same level. If
the host moves Music's slider while the bed is muted for a song, their level is kept. The level a fade still owes is
saved to `~/Library/Application Support/KHost.Plugins.AppleMusic/pending-level.txt` while the fade runs, so a KHost that
closes part way through gives it back the next time it starts the music, instead of reading the faded 0 as the host's
choice.

## Build from source

```bash
dotnet build KHost.Plugins.AppleMusic.slnx
dotnet test KHost.Plugins.AppleMusic.slnx
```

The plugin builds against the published contracts, `KHost.Abstractions` and `KHost.Common` 1.4.0. The tests include
one that compiles every script with `osacompile` against Music's real dictionary, so a typo fails the build machine
rather than a host's Mac (skipped off macOS).

## License

[MIT](LICENSE) © 2026 Michael Riddle

Apple Music is a trademark of Apple Inc. This plugin is not affiliated with or endorsed by Apple.
