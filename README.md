# Sonos Streamer

A Windows app that plays the music files on your PC on Sonos speakers.
The speaker downloads the **original file** and decodes it itself, so Windows never resamples the sound.

![The playlist, with a FLAC file playing](docs/playlist.png)

*An independent hobby project, not affiliated with or endorsed by Sonos, Inc. "Sonos" is their trademark.*

## Features

* **Formats:** FLAC, ALAC, WAV, AIFF, MP3, AAC/M4A, OGG and WMA
* **Playlist:** add files or whole folders, search, sort, drag to reorder, "play next", open and save `.m3u8` playlists
* **Speaker control:** play, pause, skip, jump within a track, shuffle, repeat, volume, mute, sleep timer
* **Rooms:** finds your speakers by itself and lets you group rooms so they play in sync
* **For you:** learns from what you finish, skip and like, and recommends tracks from your own music
* **Keep the music going:** adds similar tracks when the playlist is nearly finished
* **Stats:** charts of your playlist by format, sound quality and artist, and of the artists you play most
* Keeps the PC awake while it is feeding music to the speaker

![Charts of the playlist](docs/stats.png)

![Recommendations, each with the reason](docs/foryou.png)

## How it works

```
 Your PC                                         Sonos speaker
┌───────────────────────────┐   "play this URL"  ┌──────────────────────┐
│ Sonos Streamer             │ ────────────────▶ │                      │
│  • finds speakers (SSDP)   │                   │  downloads the file, │
│  • tiny web server         │ ◀──────────────── │  decodes it itself,  │
│    serves ORIGINAL files   │   original bytes  │  keeps rooms in sync │
└───────────────────────────┘                    └──────────────────────┘
```

* **No resampling.** The PC sends the original file. It does not decode it or play it through the
  Windows audio mixer, which is the part that resamples. The speaker decodes the FLAC/MP3/M4A itself.
* **No sync problems.** The playlist goes into the speaker's own queue. Sonos moves from track to
  track by itself, and when rooms are grouped Sonos keeps them in sync.
* **A short wait at the start.** The speaker fills its buffer before it starts, as with any Sonos music
  source. This makes the app great for music but unsuitable for film sound, which must match the picture.

## How the recommendations work

Everything happens on your PC, with simple counting rather than a neural network
(`src/SonosStreamer.Core/Taste/TasteModel.cs`):

1. Finishing a track is a vote for it. Skipping it early is a vote against. A like counts as three plays.
2. Each vote also counts for the artist, genre and decade, so tracks you never played get a score too.
3. Votes fade: after 90 days they count half, so the app follows your changing taste.
4. Tracks you often play one after the other become linked. *More like this* uses that.
5. Tracks you heard in the last few days get a rest, and undiscovered ones get a small nudge.

It reads the tags in your files, so good artist, genre and year tags give better picks. It doesn't analyse the sound.
In an automated test with *simulated* listeners, 98% of its picks were tracks they enjoy, against 27% for random picks.
Real taste is messier, so expect less than that.

## Install and run

1. Download `SonosStreamer.exe` from the **Releases** page of this repository, or build it yourself (see below).
2. Put it anywhere, such as your Desktop, and double-click it. Nothing to install.
   The first start takes a little longer: the app unpacks itself (about 150 MB) into your temporary files folder.
   If Windows SmartScreen warns about an unknown app: **More info → Run anyway** (the app isn't code-signed).
3. When **Windows Firewall** asks, tick **Private networks** and click **Allow**.
   Without this, Sonos can't download the music from your PC.
4. Pick a speaker on the left, drag music files or folders into the window, and double-click a track.

The green badge shows the exact format that is playing. Click **Activity** at the bottom right to see
each download the speaker makes.

| Key | Does |
|---|---|
| Space | play or pause |
| Ctrl+Left / Ctrl+Right | previous / next track |
| Ctrl+Up / Ctrl+Down | move the selected track |
| Ctrl+F | search |
| Ctrl+O / Ctrl+S | add files / save the playlist |
| Delete | remove the selected tracks |

## Privacy

The app has no account, tracking or adverts, and it only talks to devices on your own network. While it is open, any device
on that network that knows a track's web address can download that track; the addresses contain a code
instead of the file's name, and files outside the playlist can't be reached. Your playlist, settings, list of music and
listening history stay on your PC, in the folder `%AppData%\SonosStreamer`. To delete the history and likes, choose
**For you → Music folders → Forget everything it learned**.

## Sonos limits (these are the speakers' own limits)

| | Supported by Sonos |
|---|---|
| Sample rate | up to **48 kHz** |
| Bit depth | up to **24-bit** on Sonos S2 (S1 systems: 16-bit) |
| Formats | FLAC, ALAC, WAV, AIFF, MP3, AAC, OGG Vorbis, WMA (no DRM) |

Hi-res files above 48 kHz (88.2/96/192 kHz) **cannot** play on any Sonos speaker without resampling.
To keep the app bit-perfect, those files are greyed out and skipped instead of quietly converted.
Hover over a greyed-out track to see why.

## Troubleshooting

* **No speakers found**: make sure the PC and Sonos are on the same network (not a guest Wi-Fi),
  then click the refresh arrow. You can also choose *Add a speaker by IP address* at the bottom left; the Sonos app
  lists the addresses under *About My System*.
* **Speaker found but music won't start**: almost always the firewall. Open *Windows Security →
  Firewall → Allow an app through firewall* and tick *Sonos Streamer* for **Private**. Also check that
  your network is set to *Private*, not *Public*.
* Keep the PC on and the app open while music is playing. The speaker is downloading from it.

## For developers

```
src/SonosStreamer.Core   the logic, no UI (runs on any OS)
  Library/Track.cs          reads tags and format, checks Sonos limits
  Library/LibraryStats.cs   the numbers behind the charts
  Library/M3uPlaylist.cs    reads and writes playlist files
  Library/AlacInfo.cs       true bit depth / sample rate of Apple Lossless files
  Library/LibraryIndex.cs   list of all your music; only re-reads changed files
  Taste/Listen.cs           works out how much of a track you really heard
  Taste/ListenHistory.cs    the history file
  Taste/TasteModel.cs       learns your taste and picks tracks
  Streaming/MediaServer.cs  HTTP server: original bytes, with range requests (for seeking)
  Sonos/SonosDiscovery.cs   finds speakers (SSDP) and reads rooms/groups
  Sonos/SonosController.cs  play, pause, queue, seek, volume (UPnP SOAP)
  Sonos/Didl.cs             track metadata sent to Sonos
  Playback/QueueLoader.cs   loads the playlist into the Sonos queue
src/SonosStreamer.App    the Windows UI (WPF)
  MainWindow.xaml           the layout; App.xaml has the colours and styles
  MainWindow.*.cs           what the buttons do, one file per topic
tests/SonosStreamer.Tests  tests, including a fake Sonos speaker
```

Build (needs the .NET 8 SDK):

```
dotnet test
dotnet publish src/SonosStreamer.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o dist/win-x64
```

GitHub runs the tests and builds the app on every push. Pushing a tag such as `v1.2.1` also publishes a release.

## Licence

[MIT](LICENSE). Tags are read with [TagLibSharp](https://github.com/mono/taglib-sharp), which has its own licence (LGPL-2.1).
