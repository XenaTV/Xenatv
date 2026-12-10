# XenaTV Windows Native — experimental foundation

This is an isolated native Windows prototype based on the SaimoWin architecture (Rust + egui/eframe), not a replacement for the existing Windows app yet.

## Implemented in this milestone
- Native fullscreen XenaTV shell with the requested navigation: Buscar, Início, Ao Vivo, Eventos, Filmes e Séries, Favoritos, Jogos and Configurações.
- Home dashboard with live counts for channels, active folders, favorites and recent items; actual Movies available, identified Episodes, Continue Watching and Favorites rows; plus shortcuts for Live TV, Films and Series, and list import. Rows use provider logos only when available and never invent playback-progress percentages.
- Settings view detects mpv, lets the user select a local mpv.exe, remembers that non-secret path for this computer and exposes a volume slider that updates active playback or the next stream. The selected volume is saved locally and restored on the next launch. Events and Games explicitly show that live data sources are not connected yet, rather than displaying invented schedules or scores.
- Transparent, always-on-top glass overlay designed to sit above the mpv video window.
- M3U/M3U8 file picker (supports selecting multiple files) and command-line import for local lists; imported lists are appended to the current catalog instead of replacing previously loaded entries. Local batches are capped at 128 MB total before reading, and can be imported in smaller batches. Local batches are capped at 128 MB total before reading, and can be imported in smaller batches.
- Remote M3U/M3U8 import over HTTP/HTTPS runs off the UI thread, with connect/read timeouts and a 128 MB cap; source addresses are not persisted.
- Xtream Codes connection requests an M3U Plus playlist using server, username and password. Credentials are session-only, transferred into a zeroizing temporary buffer, never persisted, and errors do not echo credentials; redirects are disabled on credential-bearing requests. Prefer HTTPS.
- Parser preserves entries with EXTINF and standalone stream URLs, original source groups, duplicate names, channels without a group, quoted metadata with spaces, commas in display names, case-insensitive EXTINF/EXTGRP tags and EXTGRP fallback. No artificial channel cap is applied. Content classification detects Xtream `/movie/` and `/series/` paths, declared `tvg-type`/`type` metadata, and common episode markers such as S01E02 or 1x02; original provider folders are retained.
- Original source folders remain available alongside XenaTV category shortcuts; Films and Series are separate filters under the combined Films and Series navigation area, with a second selector for original provider subfolders in the media area.
- Real folder counts, shared catalog snapshots, precomputed normalized search text, cached result indices and virtualized channel rows for large playlists.
- Channel logos load only for visible rows through three background workers. Downloads are capped at 3 MB; image dimensions and pixel counts are validated before decoding, thumbnails are reduced to 128×128, pending requests and remembered failures are capped, and the in-memory texture cache is limited to 256 entries. The UI schedules repaint while logos are pending.
- Channel selection starts or reuses mpv and sends loadfile through mpv JSON IPC over a Windows named pipe.
- Pause/resume, stop, seek, mute, volume, audio-track cycling, subtitle-track cycling and subtitle visibility commands are serialized through a background IPC worker; changing streams keeps the chosen volume.
- Video framing controls: Ajustar (preserve full frame), Preencher (crop to fill) and Original (avoid upscaling), reapplied whenever a stream changes; the selected mode is saved locally and restored on next launch.
- mpv watch-later resume is enabled in an XenaTV-specific local folder. On app shutdown, XenaTV requests a graceful mpv quit and waits before force-terminating, so mpv can save the playback position; resume depends on the stream/provider URL remaining stable.
- The Home screen includes real Movies, identified Episodes, Continue Watching and Favorites rows from the imported catalog/history; no synthetic artwork or playback-progress percentages are fabricated.
- IPC failures are returned to the UI status. A queued load command is not treated as proof that a stream is already playing.
- Favorites, up to 40 recent stream URLs and the imported catalog snapshot persist under `%LOCALAPPDATA%/XenaTV/WindowsNative`. Bulk state uses AES-256-GCM; the 256-bit data key is protected with Windows DPAPI for the current user. Legacy DPAPI-only state is migrated. Writes use a temporary file and recoverable backup; Windows tests cover plaintext absence, tamper detection, backup restore and legacy migration. Catalog restore runs in the background. The cache is a snapshot, not a provider account: remote sources must be reconnected/reimported to refresh.
- Keyboard navigation for TV use: Arrow Up/Down move one item, Page Up/Down move ten, Home/End jump to list boundaries and Enter opens the selected item; Arrow Left/Right seek 10 seconds, Space pauses/resumes, M toggles mute, L/G show or hide the guide, S favorites the selected item and F11 toggles fullscreen. Shortcuts do not steal keystrokes while a text input is focused.

## mpv requirement
The native prototype does not bundle mpv. The selected executable path and volume preference are stored as non-secret local settings; favorites and recent stream URLs remain DPAPI-protected. It searches for mpv.exe beside the app, in an mpv subfolder, in common install folders and on PATH. You can explicitly configure the executable with the XENATV_MPV_PATH environment variable. Install a Windows build of mpv before testing playback.

The mpv process opens a borderless fullscreen video window; XenaTV's transparent always-on-top window renders the controls above it. The process/IPC wiring is implemented, but visual stacking, stream compatibility, audio and playback behavior still require manual testing on a real Windows machine. No runtime playback test has been claimed.

## Build and test
Install Rust stable and run:
```powershell
cargo test
cargo check
cargo run -- path\to\channels.m3u
```

The upstream SaimoWin source is MIT-licensed, but its Cargo manifest references a missing sibling path dependency ../SaimoTorrent and a vendor patch in that repository. We are not importing the upstream application wholesale or claiming it builds as-is. This prototype uses an auditable subset; packaging and license review are separate milestones.
