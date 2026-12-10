# XenaTV Windows Native — experimental foundation

This is an isolated native Windows UI prototype based on the SaimoWin architecture (Rust + egui/eframe), not a replacement for the existing Windows app yet.

## Implemented in this milestone
- Native GPU-rendered shell with the requested XenaTV navigation: Buscar, Início, Ao Vivo, Eventos, Filmes e Séries, Favoritos, Jogos, Configurações.
- Fullscreen TV composition with a dark glass overlay panel.
- M3U/M3U8 file picker and command-line import for local lists.
- Parser preserves every entry and original group, duplicate names, channels without a group, quoted metadata with spaces, commas in display names, and EXTGRP fallback.
- Original source folders remain available alongside the XenaTV category shortcuts.
- Folder counts are derived from imported entries; search covers channel names and source groups.
- Virtualized channel rows; selecting a row updates the selected channel and recent list.
- Favorites and up to 40 recently selected channel URLs are persisted under %LOCALAPPDATA%\XenaTV\WindowsNative.
- Keyboard shortcuts: F11 fullscreen, L/G show or hide the guide, S favorite selected channel.
- No fabricated channels, counts, EPG or playback.

## Not yet implemented
The actual video playback backend (mpv), network/Xtream source management, EPG, playback history/resume, artwork/logo loading, and migration of existing XenaTV data are still pending. Channel selection currently records the selection; it does not claim to start playback.

## Build and test
Install Rust stable and run:
```powershell
cargo test
cargo run -- path\to\channels.m3u
```

The upstream SaimoWin source is MIT-licensed, but its Cargo manifest references a missing sibling path dependency ../SaimoTorrent and a vendor patch in that repository. We are not importing the upstream application wholesale or claiming it builds as-is. The native shell starts with an auditable subset; mpv integration and dependency/license review are separate milestones.
