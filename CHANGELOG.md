# Changelog

All completed and QA-verified changes are recorded here by `scribe`.

Format: `YYYY-MM-DD HH:MM - Change Name: Short description`

- 2026-12-14 19:33 - Initial Project Bootstrap: Created lightweight Visual Studio 2026 WPF/.NET 10 project skeleton, input validation layer, root documentation, FFmpeg/pyaaf2 setup tooling, .aiignore, .gitignore, and AI agent team configuration.
- 2026-12-14 20:28 - Module 1 Video Scanner & LM Studio Bearer Token Auth: Added non-destructive FFmpeg/FFprobe frame-by-frame video scanner (supporting H.264 and H.265/HEVC in subfolders, English uniform sidecar JSON v1.0, existing-sidecar Skip/Overwrite/Cancel prompt, 1-shot JSON repair retry, and cancellation cleanup) plus DPAPI-protected LM Studio Bearer token settings and model discovery.
- 2026-12-14 22:50 - Module 2A Reel Builder Core, LM Studio Model Guard & Editable Master Prompts: Added Module 2 Reel Builder workspace (individual files, recursive folders, Windows Drag & Drop, grayed-out unanalyzed clips with on-demand Module 1 scan, Must-include checkboxes, still-image duration/placement), full VEGAS Pro 19 FPS/orientation/scaling settings, local FFmpeg/C# BPM detection with manual override and 1-128 beat/AI cadences, minimum clip repeat gap, Must-include overflow confirmation and manual slot removal, Lock/Unlock selective regeneration, 540p temporary FFmpeg preview with embedded WPF player, standalone .rkmproj Save/Load, dual LM Studio preferred models with automatic pre-flight Model Guard (/api/v1/models load/unload), and editable Master Skill prompts with Reset to Default.
