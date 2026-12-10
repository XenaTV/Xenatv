# XenaTV Windows 0.1

Windows client MVP, visual prototype and isolated player PoC. The Android and Web files remain at the repository root and were not edited.

## Build the local packages

Run `app/build.ps1` on Windows, then extract the locally generated `releases/XenaTV-Windows-0.1-portable.zip` and double-click `Start-XenaTV.cmd` or `XenaTV.Windows.exe`. Requirements: Windows x64, .NET Framework 4.8 or later, and VLC 64-bit installed at its standard Program Files location. This is a portable folder, not an MSI installer; VLC binaries are not bundled.

## Install for the current Windows user

After running `app/build.ps1`, double-click the locally generated `releases/XenaTV-Windows-0.1-Setup.exe` and accept the install prompt. It installs to `%LOCALAPPDATA%\Programs\XenaTV`, creates a Start Menu shortcut and launches the app without administrator privileges. This first setup is an unsigned, user-scope installer executable, not an MSI; Windows SmartScreen may show a warning. It requires the same .NET Framework and VLC 64-bit prerequisites as the portable package. The newly generated executable packages remain local and are not uploaded to this public repository.

To remove this version, close XenaTV, delete `%LOCALAPPDATA%\Programs\XenaTV` and remove the “XenaTV Windows” Start Menu shortcut. The encrypted local catalog at `%LOCALAPPDATA%\XenaTV\Windows` is kept separately and is not removed by the installer.

## Contents

- app/src and app/build.ps1: Windows app source and local build script.
- app/build.ps1: builds the x64 executable, local portable ZIP and user-scope Setup executable.
- releases: locally generated packages; the new executable packages are not published to GitHub.
- player-poc: isolated synthetic player/HTTP/HLS experiments. Copied logs redact the original machine profile/workspace paths; original logs remain in the local workspace.
- prototype: earlier isolated visual prototype.

The app implements local M3U import, URL-based M3U and Xtream forms, catalog classification, search, category filtering, DPAPI CurrentUser storage and LibVLC playback integration. The player includes seek/time controls, ten-second keyboard seeking and volume. The Smart Guide supports favorites, recents, cancellable filtering and optional XMLTV EPG (now/next) using source URLs or M3U header metadata. Catalog artwork loading is bounded and failed image requests use a cooldown. The owner reported failures opening categories/directories and playing channels/movies; those real-source cases remain unverified here. XMLTV parsing is covered with synthetic fixtures, but a real provider feed has not yet been verified. Diagnostics are stored locally with credentials and stream URLs redacted. No private source or credential is included.
