# XenaTV Windows Native — experimental foundation

This is an isolated native Windows UI prototype based on the SaimoWin architecture (Rust + egui/eframe), not a replacement for the existing Windows app yet.

## Current milestone
- Native GPU-rendered shell with the requested XenaTV navigation: Buscar, Início, Ao Vivo, Eventos, Filmes e Séries, Favoritos, Jogos, Configurações.
- Fullscreen TV composition with dark glass side panel.
- M3U parser that preserves every entry and original group-title, including repeated channel names and channels without a group.
- Folder counts derived from imported data, search across every folder, and virtualized channel rows.
- No fabricated channels, counts, EPG or playback. A local M3U path can be passed as the first command-line argument for parser/UI smoke testing.

## Not yet implemented
The live video backend, network/Xtream source management, EPG, persistent favorites/recents, playback history/resume, keyboard actions beyond F11, and integration/migration of existing XenaTV data are still pending. The current native shell intentionally does not pretend those features are ready.

## Build
Install Rust stable and run:
```powershell
cargo test
cargo run -- path\to\channels.m3u
```

The upstream SaimoWin source is MIT-licensed, but its Cargo manifest references a missing sibling path dependency `../SaimoTorrent` and a vendor patch in that repository. We are not importing the upstream application wholesale or claiming it builds as-is. The native shell starts with a small, auditable subset; mpv integration and dependency/license review are separate milestones.
