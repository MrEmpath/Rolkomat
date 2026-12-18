# Rollkomat

**Rollkomat** is a lightweight, offline-first, standalone-portable **Windows desktop application** built for **Visual Studio 2026** (C# / .NET 10 LTS / WPF) optimized for horizontal 16:9 (1920×1080) screens across three non-destructive video editing workflows:

1. **Module 1 — Local AI Video Scanner:** Analyzes folders of HD or 4K video clips via a local AI model (LM Studio by default, or optional OpenAI-compatible network models) using read-only frame sampling and saves uniform, structured sidecar descriptions next to each video file without touching the original clips.
2. **Module 2 — Beat-Aware Reel Builder & VEGAS Pro 19 Exporter:** Combines clip descriptions, optional manual still images (`.jpg`, `.png`, `.bmp`), an `.mp3` music track (with automatic local waveform & BPM beat-grid alignment), and an editing prompt to generate a reel preview, supports locking preferred shots across regeneration passes, hands off timelines one-way to Module 3 (`Send to Video Editor →`), and exports timelines compatible with **VEGAS Pro 19** in **VEGAS Text EDL**, **XML**, **CMX 3600 EDL**, or **AAF** format.
3. **Module 3 — Standalone Multi-Track Video Editor & Video Editor Settings (Phased Delivery — Stages 3A, 3B & 3C live):** Built-in multi-track NLE workspace (`V1..Vn`, `A1..An`, `T1..Tn`) powered by Rollkomat's **Option B real-time engine** (`FFmpeg.AutoGen 8.1` + `SkiaSharp` + `NAudio` WASAPI/WaveOut) with VEGAS Pro Z-Order multi-layer compositing, all **11 live Video & Text transitions** (beat-preserving centered handles with edge-clamp freeze + VEGAS-style overlap auto-crossfade), per-sample audio **`Fade In/Out`** curves (`Smooth S-Curve`, `Equal-Power`, `Linear`), automatic Equal-Power **`Audio Crossfade`**, pure-C# real-time stereo **WSOLA** pitch-preserving time-stretch (`0.25x–4.0x`), draggable VEGAS-style top-corner Fade/Transition handles, single-Undo bulk track actions, live color/geometry/outline/speed Inspector scrubbing, full transport + `J/K/L` shuttle, non-destructive background **Auto-Proxy (4K/HEVC)** + manual `Generate Proxy`, unified `.rkmproj` v2.0 persistence, and a dedicated **Video Editor Settings** tab for standalone portability (`<AppDir>\ffmpeg\`, `portable.mode`), 1-click `Download FFmpeg 8.1 Shared DLLs`, and hardware profiles (**NVIDIA RTX 3060** vs. **Legacy / Low-End GPU Safe Mode**, e.g. GeForce GT 540M).

---

## Prerequisites

- **OS:** Windows 10 / Windows 11
- **IDE:** Visual Studio 2026 with the **.NET desktop development** workload
- **SDK:** .NET 10 LTS SDK (or newer .NET SDK with the `net10.0-windows` targeting pack)
- **Version Control:** Git (for GitHub branch-per-change workflow)
- **Local AI Runtime:** LM Studio (or any OpenAI-compatible local inference server exposing `/v1/chat/completions`)
- **Local Media & AAF Tools:**
  - **FFmpeg / FFprobe CLI + FFmpeg 8.1 Shared DLLs** (read-only frame extraction, metadata probing, proxy generation, and Stage 3B real-time decoding via `FFmpeg.AutoGen 8.1.0`)
  - **Python 3.10+** with **`pyaaf2`** inside the local `.venv` (for binary AAF export)

---

## Installing Companion Tools (FFmpeg, FFmpeg 8.1 Shared DLLs & `pyaaf2`)

Run the included setup helper from the repository root in PowerShell to install or verify **FFmpeg** (via `winget`), stage ABI-matched **FFmpeg 8.1 Shared DLLs** (`BtbN/FFmpeg-Builds` `.zip` extracted with built-in `Expand-Archive`, no 7-Zip required), and create the local `.venv` with **`pyaaf2`**:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\setup-tools.ps1
```

To also stage `ffmpeg.exe`, `ffprobe.exe`, and all FFmpeg 8.1 Shared DLLs directly into a portable published folder (`<PortableDir>\ffmpeg\`) for zero-setup deployment on another PC:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\setup-tools.ps1 -PortableOutputDir "C:\Path\To\Published\Rollkomat"
```

> You can also download the ABI-matched FFmpeg 8.1 Shared DLLs directly inside the app via **`Video Editor Settings` -> `Download FFmpeg 8.1 Shared DLLs`** (with explicit URL/destination confirmation).

To verify `pyaaf2` manually at any time:

```powershell
.\.venv\Scripts\python.exe .\tools\aaf_bridge.py --check
```

> Both `.venv/` and local media files are excluded from Git via `.gitignore` and from AI indexing via `.aiignore`.

---

## Opening, Building, Running & Debugging in Visual Studio 2026

1. Open **`Rollkomat.slnx`** in **Visual Studio 2026**.
2. Confirm **`Rollkomat.App`** is set as the Startup Project in Solution Explorer.
3. Press **F5** to build and run with the Visual Studio debugger (or **Ctrl+F5** without debugging).
4. In the **LM Studio Settings** tab:
   - Enter your local server Base URL (default: `http://localhost:1234/v1` or `http://127.0.0.1:1234`).
   - Optionally enter your **API Bearer Token** (stored encrypted via **Windows DPAPI** in `%LocalAppData%\Rollkomat\local-settings.json`, strictly outside Git; leave blank when LM Studio authentication is disabled).
   - Click **Test Connection & Load Models** (queries LM Studio `/api/v1/models` with `/v1/models` fallback) to pick your preferred **Module 1 (Video Analysis / Vision)** model and optional **Module 2 (Reel Assembly / Text)** model. Before either module runs, Rollkomat's **Model Guard** automatically checks loaded instances, unloads conflicting models to protect GPU VRAM, and loads the module's preferred model.
   - Optionally customize the built-in **Master Skill Prompts** (Module 1 Frame Analysis, Module 1 Clip Summary, Module 2 Reel Assembly) or restore defaults at any time, click **Check Python / pyaaf2** to verify local binary AAF support, and click **Save Settings & Master Prompts**.
5. In the **Module 1: Video Scanner** tab:
   - Choose a folder of HD/4K clips (supports `.mp4`, `.mov`, `.mkv`, `.avi`, `.mts`, `.m2ts`, `.mxf`, `.wmv`, including **H.264** and **H.265/HEVC**, with subfolder scanning enabled by default).
   - Enter your scanning prompt, pick a sampling preset (**Fast**, **Balanced**, **Detailed**, or custom interval/max frames), and click **Start Scan**.
   - If existing `.rollkomat.json` files are detected, choose **Skip Existing**, **Overwrite All**, or **Cancel**. Uniform English v1.0 sidecar files (`<clip>.rollkomat.json`) are saved atomically beside each video clip without touching source media.
6. In the **Module 2: Reel Builder** tab:
   - Configure Resolution (`1080p` / `4K`), Orientation (`9:16` / `16:9`), FPS (`23.976`–`60`), Frame Scaling (`Fill` / `Fit`), Target Duration, Minimum Clip Repeat Gap, VEGAS Pro 19 export format (**VEGAS Pro Text EDL `.txt`** default, **FCP7/Premiere XML `.xml`**, **CMX 3600 EDL `.edl`**, or **AAF `.aaf`**), and original clip audio muting (muted in preview while preserving muted original tracks in export for VEGAS Pro 19).
   - Add scanned clips, unanalyzed clips, folders, or still images (`.jpg`, `.jpeg`, `.png`, `.bmp`) via buttons or Windows Explorer **Drag & Drop**. Unanalyzed video clips appear grayed-out and prompt for on-demand Module 1 analysis. Mark required items with **Required** (`Must-include`) and optionally set still-image durations and `Start`/`End` placement.
   - Optionally load an `.mp3` track, set `Audio Start`, click **Detect BPM** (100% local via FFmpeg + C# DSP) or override BPM / `Beat Offset` manually, and choose a cut cadence (`AI Mode` or `1`–`128` beats).
   - Enter your assembly prompt and click **Generate Reel** (with overflow warning + `[Overflow]` slots for manual deletion when `Must-include` count exceeds target slots). Lock approved slots, remove unwanted slots, click **Regenerate Unlocked**, watch the 540p temporary preview in the embedded player (click any timeline row to seek), save/load unified `.rkmproj` v2.0 files, click **Send to Video Editor →** to continue editing in Module 3, or click **Export to VEGAS Pro 19** to generate your timeline (with `[Overflow]` Include/Skip/Cancel prompt, post-export summary report, and **Open Export Folder**).
7. In the **Module 3: Video Editor** tab (and **Video Editor Settings** tab):
   - Press **F11** (or click **`⛶ Fullscreen (F11)`** in the header) anytime for 16:9 horizontal fullscreen editing.
   - Receive a one-way copy from Module 2 (`Send to Video Editor →`) or build a standalone timeline from scratch by dragging video, image, or audio (`.mp3`/`.wav`) files into the **Editor Media Bin** or straight onto tracks, plus **`+ Text`** for SkiaSharp-rendered title overlays with custom outlines.
   - Play your multi-track timeline in real time using **`Space`** (`Play/Pause`), **`Stop`**, **`Loop`**, **`J / K / L`** (shuttle reverse / pause / forward 1×–4×), **`Home / End`**, and **`Left / Right`** frame stepping — backed by the `FFmpeg.AutoGen 8.1` + `SkiaSharp` + `NAudio` Audio Master Clock engine (automatically falling back gracefully to Stage 3A frame preview if Shared DLLs are not staged yet).
   - Adjust live **Color & Geometry** (`Brightness`, `Contrast`, `Saturation`, `Exposure`, `Temperature`, `Tint`, `Scale`, `Position X/Y`, `Rotation`, `Opacity`), **Text / Title Outline**, **Live Transitions In/Out** (all 11 types across Video, Stills, and Text, plus **`Apply to All Cuts`** / **`Clear Track`**), **Beat-Friendly Speed (`0.25x–4.0x`)** with optional real-time stereo **WSOLA** pitch-preserving audio, and **Audio Volume / Mute / Fade In-Out / Fade Curve / Beat-Preserving Audio Crossfade** directly in the Inspector or by dragging top-left / top-right clip corners on the timeline — all with instant preview and single-step coalesced Undo (`Ctrl+Z` / `Ctrl+Y`).
   - Use **`Generate Proxy`** in the Media Bin or enable **`Auto-generate lightweight playback proxies for 4K / HEVC clips`** in **Video Editor Settings** (all proxies live strictly inside `<CacheDir>\proxies\`; originals are never modified).
   - In **Video Editor Settings**, switch between **RTX 3060 / High Perf** and **Legacy GPU / GT 540M Safe Mode**, click **`Download FFmpeg 8.1 Shared DLLs`** (confirmation-gated), monitor/clear the proxy cache (**`Clear Proxy Cache`**), configure standalone portable `<AppDir>\ffmpeg\` / `<AppDir>\cache\` folders (or `portable.mode`), and run **Check Video Engine & Portable Tools** diagnostics.

- Click **`? User Guide`** in the top-right header at any time to open the built-in 100% offline **Polish / English** manual (`docs/USER_GUIDE_PL.md` and `docs/USER_GUIDE_EN.md`) with rendered Markdown formatting, Table of Contents navigation, and in-document search.

### Command-Line Build & Unit Test Check

```powershell
dotnet build .\Rollkomat.slnx
dotnet test .\tests\Rollkomat.Core.Tests\Rollkomat.Core.Tests.csproj
```

---

## Project Structure

```text
Rollkomat/
├── Rollkomat.slnx                  # Visual Studio 2026 solution
├── nuget.config                    # Explicit nuget.org source for clean VS 2026 / CLI restores
├── AGENTS.md                       # AI agent contract, architecture, standards & workflow
├── README.md                       # Setup, Visual Studio 2026 & workflow guide
├── CHANGELOG.md                    # Chronological release log (maintained by scribe)
├── DOMAIN_CONTEXT.md               # Living product & domain knowledge base (project-owner)
├── bugs.md                         # QA defect log (qa-engineer)
├── .aiignore                       # AI exclusion patterns
├── .gitignore                      # Git exclusion patterns
├── .agents/                        # 6 specialized AI agent definitions
├── docs/                           # Bilingual offline end-user guides (USER_GUIDE_PL.md, USER_GUIDE_EN.md)
├── src/
│   ├── Rollkomat.Core/             # Pure .NET 10 domain (Scanning, Assembly, Export, Editor), settings (VideoEditorSettings), validation, FFmpeg media/BPM/preview/probe, AI Model Guard, Module 1 scanner, Module 2 assembly, Module 3 multi-track timeline engine, Option B real-time engine (FFmpeg.AutoGen 8.1 decoders, SkiaSharp multi-layer compositor + 11 live transitions, EditorTransitionResolver, EditorAudioEnvelopeCalculator, pure-C# StereoWsolaTimeStretcher, float32 PCM audio mixer, LRU frame cache), Auto-Proxy service, ABI loader/downloader, portable resolver & VEGAS 19 exporters
│   └── Rollkomat.App/              # WPF desktop UI (MVVM) optimized for 16:9 (1920x1080): Module 1, Module 2 Reel Builder, Module 3 Video Editor (MultiTrackTimelineControl with fade curves/transition wedges/overlap X/draggable corner handles + NAudio real-time playback engine + live Inspector), Video Editor Settings, AI & Model Settings, offline Markdown User Guide reader, preview players, export dialogs, DPAPI token protector & appsettings.json
├── tests/
│   └── Rollkomat.Core.Tests/       # NUnit 4 automated unit tests for Rollkomat.Core (Stage 3C transitions, audio envelopes, WSOLA pitch preservation, bulk commands, .rkmproj v2.0 validation)
├── tools/                          # Python AAF export bridge (requirements.txt, aaf_bridge.py)
└── scripts/                        # Local companion tool setup (setup-tools.ps1 for FFmpeg CLI, FFmpeg 8.1 Shared DLLs & .venv/pyaaf2)
```

---

## AI Agent Workflow & GitHub Policy

This repository uses a strict 6-agent delivery workflow defined in [AGENTS.md](AGENTS.md) and `.agents/`:

- Every feature or change starts with **`project-owner`** (2-3 phase discovery interview + explicit user sign-off).
- **`git-manager`** creates a dedicated branch from `master` (`feature/*`, `fix/*`, `refactor/*`) before any code is written.
- **`programmer`** and **`code-verificator`** iterate (max 3 rounds), followed by **`qa-engineer`** (max 3 repair cycles) and **`scribe`** documentation updates.
- **`git-manager`** pushes the verified branch to GitHub and **stops** — merging into `master` happens **only after manual user verification and an explicit merge request**.
