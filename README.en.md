<div align="center">

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/hero-dark.webp">
  <source media="(prefers-color-scheme: light)" srcset="docs/images/hero-light.webp">
  <img alt="OFPlayer Community: a local-first music and video player for Windows" src="docs/images/hero-light.webp" width="100%">
</picture>

<h3>Clean design, thoughtful features, and a pure local listening and viewing experience</h3>

<p><sub>Music can reach across the prejudices between us, across time and space, to carry what its creators want to say.</sub></p>

[![CI](https://img.shields.io/github/actions/workflow/status/Oakflat/OFPlayerCommunity/ci.yml?branch=main&style=flat-square&label=CI)](https://github.com/Oakflat/OFPlayerCommunity/actions/workflows/ci.yml)
![Windows 10 | 11](https://img.shields.io/badge/Windows-10%20%7C%2011-0076FD?style=flat-square)
![WinUI 3](https://img.shields.io/badge/WinUI-3-0076FD?style=flat-square)
![Rust](https://img.shields.io/badge/Rust-audio%20core-E8572A?style=flat-square&logo=rust&logoColor=white)
[![License](https://img.shields.io/badge/License-MIT%20%2F%20Apache--2.0-555?style=flat-square)](LICENSE)
[![Stars](https://img.shields.io/github/stars/Oakflat/OFPlayerCommunity?style=flat-square&color=555)](https://github.com/Oakflat/OFPlayerCommunity/stargazers)

[简体中文](README.md) · **English**

[New interface](#new-interface) · [Features](#features) · [Architecture](#architecture) · [Getting started](#getting-started) · [Data & privacy](#data--privacy) · [License](#license)

</div>

<br>

**OFPlayer Community** is the Windows desktop community edition of OFPlayer, with support for local music, local video and third-party media libraries. It succeeds the earlier Tauri-based Community edition. It pairs a **native WinUI interface** with a **Rust music core** and the **Windows Media video engine**, and builds on its own, with no private Hub services, accounts or licenses required.

## New interface

The interface has been rebuilt for this generation of Community. The library, playback bar, lyrics, queue and tray now share the interface and interactions of the main OFPlayer WinUI client, replacing the separate minimal song list.

<table>
  <tr>
    <td width="50%" valign="top">
      <b>Native sidebar</b><br>
      <sub>Expanded and compact layouts (224/48 DIP) with frame-by-frame width transitions, animated music icons and smart playlist groups. Scroll position, focus and selection survive refreshes.</sub>
    </td>
    <td width="50%" valign="top">
      <b>Main playback bar</b><br>
      <sub>Previous/next, in order/repeat/shuffle, progress, volume, output device and track details, just like the main client.</sub>
    </td>
  </tr>
  <tr>
    <td width="50%" valign="top">
      <b>Pure-native immersive playback</b><br>
      <sub>D3D11/HLSL fluid backdrop shaders and synced lyrics built natively in WinUI 3, with edge-to-edge full screen and zero WebView2 runtime.</sub>
    </td>
    <td width="50%" valign="top">
      <b>Native desktop Lyric Capsule</b><br>
      <sub>A pure-native floating lyric overlay with position lock, live spectrum bars, and appearance customization in Settings.</sub>
    </td>
  </tr>
  <tr>
    <td width="50%" valign="top">
      <b>Dynamic backdrops &amp; Winter theme</b><br>
      <sub>Light and dark themes, D3D11 album-art blur and deep acrylic backdrops, plus seasonal Winter festive accents.</sub>
    </td>
    <td width="50%" valign="top">
      <b>Scraper, Music Tools &amp; system tray</b><br>
      <sub>Local multi-source metadata scraper, standalone Music Tools, opened-file player, taskbar cover preview, and main-client tray controls.</sub>
    </td>
  </tr>
</table>

<div align="center">
<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/video-dark.webp">
  <source media="(prefers-color-scheme: light)" srcset="docs/images/video-light.webp">
  <img alt="OFPlayer Community local video playback" src="docs/images/video-light.webp" width="100%">
</picture>
<sub>Local video: external and embedded subtitles, playback speed, full screen, and resume where you left off</sub>
</div>

## Features

<table>
  <tr><th width="180" align="left">Area</th><th align="left">What's supported</th></tr>
  <tr><td><b>Local music</b></td><td>Parallel fast indexing, album year &amp; artist browsing, audio metadata overview, search and filters, unlimited local libraries &amp; playlists, favorites, M3U import, listening stats calendar, queue editing &amp; reordering, TTML/LRC synced lyrics with offset writeback, multi-engine audio output (Default/WASAPI/XAudio2/DSD) &amp; signal path inspection</td></tr>
  <tr><td><b>Playback &amp; tools</b></td><td>Main playback bar, pure-native D3D11 immersive playback &amp; Lyric Capsule, D3D11 dynamic backdrops, local metadata scraper, standalone Music Tools, standalone opened-file player, taskbar cover preview, tray and close-behavior settings</td></tr>
  <tr><td><b>Third-party libraries</b></td><td>User-configured WebDAV and Navidrome/Subsonic: connection management, browsing, and download-and-cache playback</td></tr>
  <tr><td><b>Local video</b></td><td>Local video playback, external and embedded subtitles (with UTF-8/BOM normalization, timing offset, styling &amp; cue search), playback speed, A–B loop, frame stepping, frame capture, edge-to-edge full screen, automatic resume</td></tr>
</table>

> [!NOTE]
> Community focuses on local playback. It does not include:
> - Device pairing, OFPlayer streaming, handoff, Together or the official cloud library
> - Accounts, sign-in sync or license purchases
> - The official auto-update service or Store packaging and distribution

## Architecture

```mermaid
flowchart LR
    UI["Pure-native WinUI 3 + D3D11<br/>Library · Playback bar · Immersive · Capsule · Tools"]
    Video["Windows Media<br/>Local video"]
    Tools["Rust worker<br/>music-tools"]
    Host["Rust host<br/>Playback sessions · Audio engine · Scraper"]
    Core["Rust core<br/>Audio · Fast index · Lyrics · Media libraries"]

    UI -- Local IPC --> Host
    Host --> Core
    UI --> Tools
    UI --> Video
```

The native host owns music playback state. Video plays inside the WinUI process: switching to video releases the music output, and returning to music stops the video. When the app exits, it cleans up its own native child processes.

<details>
<summary><b>Repository layout</b></summary>
<br>

| Path | Responsibility |
| :--- | :--- |
| `crates/community-core` | Local audio engine, fast indexing, library, lyrics, import, metadata scraper service, third-party media libraries and legacy data migration |
| `crates/community-host` | Music playback sessions, live audio metering and local inter-process communication |
| `crates/music-scraper` | Local multi-source music metadata, cover art and lyrics scraper |
| `crates/music-tools` | Standalone local music tools worker (`ofplayer-music-tools.exe`) |
| `src-winui/OFPlayer.Community` | Pure-native WinUI 3 interface, D3D11/HLSL immersive &amp; backdrops, system media controls and taskbar preview |
| `src-winui/OFPlayer.Community.Presentation` | Presentation, protocol and interaction logic shared with the main player |
| `src-winui/OFPlayer.WindowsMedia` | Windows local video backend |
| `src-winui/*.Tests`, `tests` | Managed tests, protocol tests, native process contracts and dependency boundary tests |

</details>

## Getting started

> [!TIP]
> To install without building from source, download the **26.0.5** Windows installer (`OFPlayer-Community-Setup-26.0.5-win-x64.exe`) or portable ZIP (`OFPlayer-Community-26.0.5-win-x64.zip`) from [Releases](https://github.com/Oakflat/OFPlayerCommunity/releases/latest). Follow the steps below if you want to build from source.

### Requirements

Building requires **Windows**. Toolchain versions are pinned by `rust-toolchain.toml`, `global.json` and the project files in this repository.

| Tool | Used for |
| :--- | :--- |
| PowerShell 7 | Running the build script |
| Rustup | The Rust toolchain for the music core, host and tools worker |
| .NET SDK | Building the pure-native WinUI client |
| Visual Studio Build Tools | C++ x64 build tools and the Windows SDK |

### Build and run

Open PowerShell 7 at the repository root to build the Rust workspace and the pure-native WinUI client from source (no Node.js or WebView2 required):

```powershell
git clone https://github.com/Oakflat/OFPlayerCommunity.git
cd OFPlayerCommunity
./scripts/build.ps1 -Configuration Release
```

When the build finishes, run:

```text
.artifacts/dotnet/OFPlayer.Community/bin/x64/Release/net10.0-windows10.0.26100.0/win-x64/OFPlayer.Community.exe
```

Test commands are in the [development guide](docs/development.md), and what the interface keeps and leaves out is described in [interface and feature scope](docs/frontend-parity.md). Both documents are in Chinese. This repository does not include internal signing, Store submission or distribution packaging scripts.

## Data & privacy

- **Stored locally**: Your library, playlists, favorites, play history, lyrics, subtitles and media files stay in `%LOCALAPPDATA%/ofplayer-community`.
- **Migrating from the old version**: On first launch, if the new folder doesn't exist yet, Community can bring over your local library, playlists, favorites, history, playback positions and cover art from the old `%LOCALAPPDATA%/ofplayer`. The original database and media files are left in place, existing Community data is never overwritten, and accounts, licenses, pairings and remote connection credentials are not migrated. Quit the old Tauri client before migrating.
- **Third-party libraries**: WebDAV and Navidrome/Subsonic connection details are stored only on your computer, and requests go straight to the server you choose, never through OFPlayer cloud services.
- **Activity statistics**: Community includes a required, minimal daily activity count, with no option to turn it off in the diagnostics page. It contains no track titles, file paths, media content, account or hardware identifiers, and local playback is unaffected when you're offline.

See the [privacy notice](docs/privacy.md) (in Chinese) for details.

## Acknowledgements

First of all, thank you to everyone who has quietly followed this project and shared encouraging feedback. Your support is what keeps me moving it forward.

I've always believed that good music can change a person profoundly, and that the way it reaches us matters just as much. That's why I made OFPlayer. I hope music can reach past prejudice, time and space to carry what its creators want to say. Through OFPlayer, I also want to share my own belief: **a clean, beautiful UI and carefully considered features, bringing a pure experience to the community.** That's why most of our code will stay under open-source licenses for the long term.

## Star History

<div align="center">
<picture>
  <source media="(prefers-color-scheme: dark)" srcset="https://api.star-history.com/svg?repos=oakflat/ofplayercommunity&type=Date&theme=dark">
  <source media="(prefers-color-scheme: light)" srcset="https://api.star-history.com/svg?repos=oakflat/ofplayercommunity&type=Date">
  <img alt="OFPlayer Community star history chart" src="https://api.star-history.com/svg?repos=oakflat/ofplayercommunity&type=Date" width="100%">
</picture>
<sub>Data from <a href="https://www.star-history.com/#Oakflat/OFPlayerCommunity&amp;Date">star-history.com</a></sub>
</div>

## License

| Component | License |
| :--- | :--- |
| WinUI client, tests, docs and build configuration | [MIT](LICENSE-MIT) |
| Rust core and host (`crates/`) | [Apache-2.0](LICENSE-APACHE) |
| Third-party sources | Their own bundled licenses |

See [LICENSE](LICENSE) for details.

<br>

<div align="center">
<sub>Thanks to everyone who listens · <a href="#top">Back to top</a></sub>
</div>
