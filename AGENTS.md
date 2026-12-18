# AGENTS.md — Rollkomat AI Agent Guide

This file is the primary entry point and operational contract for every AI agent working in the **Rollkomat** repository.

## Project Overview & Stack

- **Application:** Rollkomat — local, offline Windows desktop application for:
  1. **Module 1 (Local AI Video Scanner):** Non-destructive video clip analysis using a local Vision/LLM server (LM Studio by default via OpenAI-compatible HTTP API), saving uniform structured sidecar JSON files alongside each video clip.
  2. **Module 2 (Beat-Aware Reel Builder):** Automated short-form reel assembly from existing clip descriptions, optional manual still images (`.jpg`, `.png`, `.bmp`), and an `.mp3` audio track (with automatic local waveform & BPM detection), including clip preview, iterative shot locking/regeneration, one-way handoff (`Send to Video Editor`) to Module 3, and timeline export compatible with **VEGAS Pro 19** (`VEGAS Text EDL`, `XML`, `CMX 3600 EDL`, `AAF`).
  3. **Module 3 (Standalone Multi-Track Video Editor & Video Editor Settings):** Standalone multi-track NLE workspace (`V1..Vn`, `A1..An`, `T1..Tn`) optimized for horizontal 16:9 fullscreen (`1920x1080`) with portable binary/cache resolution (`<AppDir>\ffmpeg\`, `portable.mode`), hardware capability profiles (NVIDIA RTX 3060 vs. legacy/low-end GPU CPU safe mode e.g. GT 540M), multi-track editing engine (`Move`, `Trim`, `Split`, `Ripple`, `Snap to Beats`, `Undo/Redo`), unified `.rkmproj` v2.0 storage, and phased delivery (`3A` foundation -> `3B` real-time Option B engine + adjustments -> `3C` transitions -> `3D` standalone MP4 + VEGAS PNG-overlay export).
- **Target Platform:** Windows Desktop only (`net10.0-windows`).
- **Stack:**
  - **Language & Runtime:** C# on **.NET 10 LTS** (`net10.0` for Core, `net10.0-windows` for WPF App)
  - **UI Framework:** WPF (Windows Presentation Foundation) with lightweight MVVM (no heavy external UI/MVVM frameworks)
  - **Serialization & Storage:** `System.Text.Json` for uniform clip sidecars and separate project/app data files
  - **Local Companion Tools & Native Libraries:**
    - **LM Studio** (or any OpenAI-compatible local inference server)
    - **FFmpeg / FFprobe** + **FFmpeg 8.1 Shared DLLs** (`FFmpeg.AutoGen 8.1.0`, `SkiaSharp 4.159.0`, `NAudio 3.4.0`) — strictly read-only on source clips for frame sampling, probing, proxy generation, and Stage 3B real-time playback/compositing
    - **Python `.venv` + `pyaaf2`** (`tools/aaf_bridge.py`) for binary AAF timeline generation
- **IDE Setup:** Visual Studio 2026 with the **.NET desktop development** workload. Open `Rollkomat.slnx` and press **F5** to build and run.

## Architecture & Directory Map

| Path | Responsibility |
|---|---|
| `Rollkomat.slnx` | Visual Studio 2026 solution file linking `Rollkomat.App`, `Rollkomat.Core`, and `Rollkomat.Core.Tests`. |
| `src/Rollkomat.Core/` | Pure `.NET 10` domain models (`Domain/Scanning/`, `Domain/Assembly/`, `Domain/Export/`, `Domain/Editor/`), local settings & prompt override store (`Configuration/`, including `VideoEditorSettings` & optional portable `data\local-settings.json`), defensive input validation (`Validation/`, including `EditorTimelineValidator` & `VideoEditorSettingsValidator`), read-only FFmpeg/FFprobe media probing, frame sampling, local BPM detection, 540p preview & `pipe:1` single-frame fallback (`Media/`), OpenAI-compatible AI client with LM Studio Model Guard & Master Skill prompts (`Ai/`), Module 1 scanner & sidecar reader/writer (`Scanning/`), Module 2 workspace loader, beat-grid calculator, compact LLM catalog, reel assembly orchestrator & `.rkmproj` v2.0 store (`Assembly/`), Module 3 multi-track timeline command engine (including bulk track transitions, beat-preserving audio crossfade, and corner fade handles), one-way Module 2 mapper, non-destructive Auto-Proxy service (`EditorProxyService`), FFmpeg 8.1 ABI loader & Zip-Slip-safe downloader (`FfmpegNativeLibraryLoader`, `FfmpegSharedDownloaderService`), portable tool resolver & hardware diagnostics (`Editor/`), Option B real-time engine (`Editor/Engine/`: `FfmpegNativeVideoDecoder`, `FfmpegNativeAudioTrackReader`, `VideoDecoderPool`, `VideoFrameLruCache`, `EditorColorMatrixBuilder`, `EditorTransitionResolver`, `EditorAudioEnvelopeCalculator`, `StereoWsolaTimeStretcher`, `SkiaTimelineFrameCompositor`, `EditorTimelineAudioMixer`), and VEGAS Pro 19 timeline exporters (`Export/`). Must remain free of WPF UI dependencies. |
| `src/Rollkomat.App/` | WPF desktop shell optimized for 16:9 (1920×1080) fullscreen (`Views/` including `MainWindow`, `VideoEditorView`, `VideoEditorSettingsView`, `WorkspaceClipPreviewWindow`, `UserGuideWindow`, `OverflowExportDialog`, and `ExportSummaryDialog`; `Controls/` including `AudioWaveformControl` and `MultiTrackTimelineControl` with fade curves, transition ribbons, overlap `X` zones, and draggable top-corner handles; `ViewModels/` including `MainWindowViewModel`, `ReelBuilderViewModel`, `VideoEditorViewModel`, and `VideoEditorSettingsViewModel`; `Security/` Windows DPAPI token protection; `Services/` including `EditorRealtimePlaybackEngine` with NAudio WASAPI/WaveOut Audio Master Clock, modal dialogs, and offline Markdown guide loader/renderer; `appsettings.json`). Handles Modules 1, 2, and 3, dedicated Video Editor Settings, offline bilingual User Guide reader, LM Studio/network AI & Master Prompt settings, and async orchestration without blocking the UI thread. |
| `tests/Rollkomat.Core.Tests/` | NUnit 4 automated unit test suite verifying `Rollkomat.Core` (Stage 3C transition geometry & Skia rendering across all 11 kinds + text, audio fade curves & Equal-Power auto-crossfade, stereo WSOLA pitch preservation, bulk commands, and `.rkmproj` v2.0 validation). |
| `docs/` | Bilingual end-user manuals (`USER_GUIDE_PL.md`, `USER_GUIDE_EN.md`) copied to the application output directory for 100% offline in-app Markdown reading and maintained in sync by `scribe`. |
| `tools/` | Lightweight local Python external-link AAF bridge (`aaf_bridge.py`, `requirements.txt`) invoked via `ArgumentList` for `--check` diagnostics and binary `AAF` export (`pyaaf2`). |
| `scripts/` | Local developer setup scripts (`setup-tools.ps1` for FFmpeg CLI, ABI-matched FFmpeg 8.1 Shared DLLs with `-PortableOutputDir`, and `.venv` + `pyaaf2`). |
| `.agents/` | Role definitions and handoff rules for the 6 collaborating AI agents. |
| `DOMAIN_CONTEXT.md` | Living domain rules, glossary, scope boundaries, and dated product decisions (maintained by `project-owner`). |
| `CHANGELOG.md` | Chronological log of QA-verified changes (maintained by `scribe`). |
| `bugs.md` | Structured defect tracker (maintained by `qa-engineer`). |

## Coding, Naming, Commenting & Validation Standards

### Naming Conventions (C# / .NET / WPF)
- **Namespaces, classes, records, enums, methods, properties, events:** `PascalCase`
- **Local variables and parameters:** `camelCase`
- **Private instance fields:** `_camelCase`
- **Interfaces:** `IPascalCase`
- **Async methods:** Always end with `Async` and accept a `CancellationToken` for I/O, FFmpeg, Python, or local AI operations.
- **XAML files:** Views in `Views/` (`*Window.xaml`, `*View.xaml`) paired with matching ViewModels in `ViewModels/` (`*ViewModel.cs`).

### Commenting Rules
- Write all code, comments, identifiers, and technical repository documentation (`README.md`, `CHANGELOG.md`, `AGENTS.md`, `DOMAIN_CONTEXT.md`, `bugs.md`) **exclusively in English**. **Scoped exception:** End-user manuals in `docs/USER_GUIDE_PL.md` (Polish) and `docs/USER_GUIDE_EN.md` (English) are maintained bilingually and synchronized by `scribe`.
- Document public domain types and services with concise XML summary comments (`///`).
- Inline comments must explain **why** a non-obvious decision, invariant, or format quirk exists (e.g., VEGAS Pro 19 timebase rules, read-only FFmpeg guarantees, or path sanitization rationale) — never narrate obvious syntax.

### Mandatory Defensive Input Validation Rules
- **Non-Destructive Media Invariant (HARD RULE):** Neither Rollkomat nor any agent/helper may ever modify, overwrite, rename, re-encode in place, or delete original source video, image, or audio files.
- Validate **all** user, file, configuration, CLI, and local AI outputs before core logic executes:
  - Reject `null`, empty, whitespace, control-character, and overly long strings.
  - Reject parent directory traversal (`..`) and unnormalized/malformed filesystem paths.
  - Strictly enforce allow-listed extensions (`.mp3` for audio; `.jpg`, `.jpeg`, `.png`, `.bmp` for manual still images; explicit video allow-list for Module 1).
  - Validate numeric ranges (`TargetBpm`, FPS, frame numbers, clip durations, resolution presets) and guard enums with `Enum.IsDefined`.
  - Pass external arguments to `FFmpeg`, `FFprobe`, and Python using `ProcessStartInfo.ArgumentList` (never raw interpolated shell strings) to prevent argument injection and handle Windows spaces/diacritics safely.
  - Treat all local AI JSON responses as untrusted input: validate schema compliance and recover gracefully on malformed output.

## `.aiignore` Compliance Rule (Mandatory)

Every AI agent operating in this repository **MUST read and strictly respect `.aiignore`**.
- Never read, index, summarize, modify, stage, or reference any excluded path (including `.vs/`, `bin/`, `obj/`, `.venv/`, `packages/`, secrets/certificates/keystores, logs, dumps, cached previews, or user media/sidecar files).

## Mandatory Rigid Agent Workflow

```text
project-owner (2-3 phase interview + user approval)
  -> git-manager (create feature/modification branch from master)
  -> programmer <-> code-verificator (max 3 iterations)
  -> qa-engineer (max 3 QA repair cycles via programmer -> code-verificator)
  -> scribe (CHANGELOG & docs sync)
  -> git-manager (commit & push branch to GitHub -> STOP & WAIT for user)
  -> [USER MANUAL CHECK + EXPLICIT MERGE REQUEST]
  -> git-manager (merge branch into master)
```

### Mandatory Gates, Loop Caps & Git Protection Rules

1. **`project-owner` 2-3 phase discovery & approval gate:** For every new feature or modification request, `project-owner` MUST perform an initial analysis, share its own domain observations/insights, and interview the requester across **2 to 3 structured phases** to clarify details, edge cases, and trade-offs. Only after the context is refined and the user **explicitly approves** the proposed solution may the workflow proceed to `git-manager` and `programmer`.
2. **Branch-per-change & protected `master` rule:** No feature or modification may ever be developed directly on `master`. Before `programmer` writes any code, `git-manager` MUST create and switch to a dedicated branch (e.g., `feature/<slug>`, `fix/<slug>`, or `refactor/<slug>`).
3. **`programmer` <-> `code-verificator` loop (Max 3 iterations):** `code-verificator` may return code to `programmer` at most **3 times**. If quality, architectural, readability, or input-validation issues remain after the 3rd repair iteration, STOP execution and escalate to the user with a structured non-conformance report.
4. **`qa-engineer` defect loop (Max 3 QA repair cycles):** When `qa-engineer` finds defects, it records them in `bugs.md` and returns the task to `programmer`. Every fix from `programmer` MUST pass through `code-verificator` again before `qa-engineer` retests. After at most **3 failed QA repair cycles**, STOP execution and escalate to the user with the `bugs.md` report and fix history.
5. **`scribe` gating:** `scribe` runs ONLY after `qa-engineer` verifies that all tests pass, updating documentation on the active feature branch.
6. **Explicit-user-only merge gate (HARD RULE):** After `scribe` completes, `git-manager` commits and pushes the feature branch to GitHub and STOPS. Merging any branch into `master` is **STRICTLY FORBIDDEN** unless the user has verified the feature and **explicitly instructs** `git-manager` to merge into `master`.

## Agent Roster Index

| Agent | Definition File | Primary Role | Trigger Point |
|---|---|---|---|
| `project-owner` | [project-owner.md](.agents/project-owner.md) | Video post-production, VEGAS Pro 19 & local AI domain expert; requirements gatekeeper | First step of every new feature or change request |
| `git-manager` | [git-manager.md](.agents/git-manager.md) | Git/GitHub branching, hygiene & protected `master` gatekeeper | After `project-owner` sign-off (Checkpoint 1), after `scribe` (Checkpoint 2), and exclusively on explicit user merge request (Checkpoint 3) |
| `programmer` | [programmer.md](.agents/programmer.md) | C# / .NET 10 / WPF / MVVM & local integration implementer | After `git-manager` creates/switches to the feature branch, or when fixing review/QA findings |
| `code-verificator` | [code-verificator.md](.agents/code-verificator.md) | Architecture, code readability, comments & input-resilience reviewer | After every `programmer` implementation or QA defect fix |
| `qa-engineer` | [qa-engineer.md](.agents/qa-engineer.md) | Adversarial manual & exploratory QA for Windows desktop, media & VEGAS export | After `code-verificator` approves |
| `scribe` | [scribe.md](.agents/scribe.md) | `CHANGELOG.md`, `README.md`, `AGENTS.md` & bilingual `docs/USER_GUIDE_*.md` synchronizer | Exclusively after `qa-engineer` verifies all tests pass |
