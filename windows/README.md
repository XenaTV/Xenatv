# XenaTV Windows 0.1

Windows client MVP, visual prototype and isolated player PoC. The Android and Web files remain at the repository root and were not edited.

## Run the portable build

Extract releases/XenaTV-Windows-0.1-portable.zip, then double-click Start-XenaTV.cmd or XenaTV.Windows.exe. Requirements: Windows x64, .NET Framework 4.8 or later, and VLC 64-bit installed at its standard Program Files location. This is a portable folder, not an MSI installer; VLC binaries are not bundled.

## Contents

- app/src and app/build.ps1: Windows app source and local build script.
- app/dist: compiled x64 executable, launcher, configuration and synthetic fixtures.
- releases: portable ZIP for local testing.
- player-poc: isolated synthetic player/HTTP/HLS experiments. Copied logs redact the original machine profile/workspace paths; original logs remain in the local workspace.
- prototype: earlier isolated visual prototype.

The app supports local M3U import, URL-based M3U and Xtream forms, catalog classification, search, category filtering, DPAPI CurrentUser storage and native LibVLC playback. Real network imports were not validated in the sandbox; no private source or credential is included.
