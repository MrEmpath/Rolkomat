# User Guide — Rollkomat

**Rollkomat** is a **100% offline-first, standalone-portable** Windows desktop application optimized for **16:9 horizontal fullscreen (1920×1080)**, designed to automate short-form video editing ("reels") from raw HD and 4K footage — offering built-in multi-track editing inside Rollkomat plus optional one-way timeline export into **VEGAS Pro 19**.

> **Inviolable Safety Rule (Non-Destructive):** Rollkomat **never** modifies, overwrites, trims, renames, or deletes your original video clips, still images, or `.mp3`/`.wav` audio files. All source media is accessed strictly in **read-only** mode.

---

## 1. How Rollkomat Works (End-to-End Flow)

Instead of manually watching dozens or hundreds of raw clips, logging usable moments, and cutting them to the beat by hand, Rollkomat splits the workflow into **five clear tabs**:

1. **`AI & Model Settings`** — Choose your dark visual theme, connect Rollkomat to your local AI server (**LM Studio** by default) or optional `[Online]` models, and select your **Vision** (Module 1) and **Text LLM** (Module 2) models.
2. **`Module 1: Video Scanner`** — Point Rollkomat at a folder of raw clips. The app extracts a few temporary downscaled frames per clip, sends them to your Vision model, and saves a lightweight structured description file (`<clipname>.rollkomat.json`) next to each video.
3. **`Module 2: Reel Builder`** — Add scanned clips (plus optional `.jpg`/`.png`/`.bmp` still images and an `.mp3` music track). Rollkomat builds the waveform, detects **BPM**, plans a beat-aligned rough cut, lets you **Lock** approved shots and **Regenerate Unlocked** slots, and either hands off the timeline to Module 3 (**`Send to Video Editor →`**) or exports directly to **VEGAS Pro 19**.
4. **`Module 3: Video Editor`** — Standalone multi-track non-linear editor (`T1..Tn` Text, `V1..Vn` Video/Images, `A1..An` Audio) with drag-and-drop Media Bin, playhead frame & title preview, Clip Inspector, edge trimming, `Split (S)`, `Snap to Beats`, `Ripple Edit`, and `Undo/Redo`.
5. **`Video Editor Settings`** — Dedicated standalone/portable runtime and hardware tuning tab (1-click presets for **NVIDIA RTX 3060** vs. **Legacy / Low-End GPU Safe Mode** such as GeForce GT 540M, preview resolution/FPS, audio buffer latency, portable `<AppDir>\ffmpeg\` paths, and hardware diagnostics).

> **Widescreen 16:9 Fullscreen Mode:** Press **`F11`** (or click **`⛶ Fullscreen (F11)`** in the top header; press **`Esc`** or **`F11`** to exit) at any time to work distraction-free across 1920×1080 monitors. Maximized startup can be toggled in **Video Editor Settings**.

---

## 2. Prerequisites & First-Time Setup

Before your first run on Windows 10/11, make sure three local companion tools are installed:

| Tool | What does it do in Rollkomat? | Required? |
|---|---|---|
| **LM Studio** (or any OpenAI-compatible local server) | Runs local Vision and Text AI models on your GPU without sending anything to the cloud. | **Yes** (for Modules 1 & 2) |
| **FFmpeg & FFprobe** | Reads clip metadata (resolution, FPS, duration, audio streams), extracts temporary frames for scanning, decodes `.mp3` for local BPM detection, and renders fast 540p previews. | **Yes** |
| **Python 3.10+ with `pyaaf2`** (inside local `.venv`) | Generates binary **AAF** timeline files for VEGAS Pro 19. | Only if exporting to **AAF** |

### Automatic Setup of FFmpeg & `pyaaf2`

From the repository root, run the included PowerShell setup helper:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\setup-tools.ps1
```

This script verifies or installs **FFmpeg/FFprobe** (via `winget`) and creates the local `.venv` Python environment with `pyaaf2`. You can verify `pyaaf2` health anytime using the **Check Python / pyaaf2** button in **LM Studio Settings**.

### Preparing LM Studio

1. Install and launch **LM Studio**.
2. Download two local models sized for your GPU VRAM (e.g., for a 12 GB VRAM GPU like an RTX 3060):
   - **Vision Model (for Module 1)** — A multimodal model capable of inspecting images (e.g., *Qwen-VL*, *LLaVA*, *Gemma Vision*, etc.).
   - **Text Model (for Module 2)** — A fast instruction model that reliably outputs strict JSON (you may also leave Module 2 blank to reuse the Module 1 model).
3. In LM Studio, open **Developer / Local Server** and start the server (default URL: `http://localhost:1234/v1`).

---

## 3. `AI & Model Settings` Tab — LM Studio, Network Models & VRAM Protection

In **AI & Model Settings**, configure the application's dark visual theme, your local LM Studio backend, and optional remote OpenAI-compatible network models (such as **OpenRouter**):

- **Appearance — Dark Visual Theme (5 Dark Themes):** At the top of the tab, switch live at any time between 5 modern, eye-friendly dark palettes: **1. Studio Slate** *(default neutral NLE graphite)*, **2. Midnight Amber** *(warm charcoal + amber gold for low blue light)*, **3. Nordic Dusk** *(matte blue-grey with soft contrast)*, **4. Fluent Obsidian** *(layered Windows 11 dark style)*, and **5. Forest Moss** *(organic charcoal + soothing sage green)*. Switching applies **immediately without restarting** across all windows (including native Windows dark title bars, the audio waveform, and any open `? User Guide` window) and is automatically saved in `%LocalAppData%\Rollkomat\local-settings.json`.
- **Base URL (LM Studio):** Local server URL, defaulting to `http://localhost:1234/v1` (or `http://127.0.0.1:1234`).
- **LM Studio API Bearer Token (optional):** If you enabled authentication in LM Studio, paste your token here. It is stored **outside Git** in `%LocalAppData%\Rollkomat\local-settings.json`, encrypted with **Windows DPAPI** (scoped to your current Windows user). Leave blank if LM Studio auth is disabled.
- **Startup Auto-Refresh & `↻ Refresh Models`:** When Rollkomat launches, it silently queries LM Studio (`GET /api/v1/models` with `GET /v1/models` fallback) and verifies any configured network models in the background without blocking startup or overwriting your saved default selections. If LM Studio was closed when Rollkomat started, click **`↻ Refresh Models (LM Studio + Network)`** after starting LM Studio.
- **Preferred Model — Module 1 (Vision) & Module 2 (Text):** Both dropdowns list all local `[LM Studio]` models alongside only the `[Online]` network models you manually added below. If Module 2 is set to **(Use Module 1 model as fallback)**, it inherits Module 1's model, endpoint, and token.
- **Network Models (`+ Add Network Model`):** Add independent remote model profiles (e.g., OpenRouter `https://openrouter.ai/api/v1`, Google Gemini `https://generativelanguage.googleapis.com/v1beta/openai/`, or any OpenAI-compatible API). Each row stores its own optional **Label**, **Base URL**, individually DPAPI-encrypted **API Token**, and **Model ID**. Click **`Fetch`** on any row (or use **`↻ Refresh Models`**) to load the provider's `/models` catalog, type into **Filter catalog** (e.g., `gemini`, `claude`, `vision`) to narrow large catalogs like OpenRouter (`[Vision]` marks image-capable models), and pick a model or type any `Model ID` directly. For strict providers that do not accept the optional OpenAI `seed` parameter (such as Google Gemini), Rollkomat automatically omits `seed` (or retries once without it and remembers the endpoint for the session) while continuing to honor `temperature` and your prompt constraints.
- **Check Python / pyaaf2:** Verifies that `tools/aaf_bridge.py` is ready for binary AAF export.
- **Master Skill Prompts:** Three editable system prompt areas (explained in detail in Section 7) with one-click **Reset to Default** buttons.
- **Save Settings & Master Prompts:** Persists your local and network model configuration locally in `%LocalAppData%\Rollkomat\local-settings.json`.

### How Model Guard & Online Safety Work

- **Local `[LM Studio]` Models (VRAM Protection):** Before Module 1 or Module 2 starts, Rollkomat runs an automatic **Model Guard** pre-flight check:
  1. Checks which model instances are currently loaded in LM Studio (`/api/v1/models`).
  2. If a different model is occupying GPU memory, Rollkomat **automatically unloads it** (`/api/v1/models/unload`) to free VRAM.
  3. **Automatically loads** the preferred model for the active module (`/api/v1/models/load`).
  This lets you pair a large Vision model in Module 1 with a separate large Text model in Module 2 even on 12 GB VRAM GPUs without manually swapping models in LM Studio.
- **Online `[Online]` Network Models:** LM Studio Model Guard is **automatically skipped**. Before starting Module 1 scanning, on-demand clip analysis, or Module 2 reel generation/regeneration with an `[Online]` model, Rollkomat displays a **confirmation warning with an Abort option** showing the exact model, remote endpoint, and what data will be sent (downscaled JPEG frames in Module 1; text `.rollkomat.json` metadata in Module 2 — original source video/audio files are never uploaded or modified).

---

## 4. Module 1: Video Scanner (`Module 1: Video Scanner`)

Module 1 inspects your raw video files and creates a reusable "editor's log" (**sidecar JSON**) beside each clip.

### Supported Formats & Codecs
- Extensions: `.mp4`, `.mov`, `.mkv`, `.avi`, `.mts`, `.m2ts`, `.mxf`, `.wmv`.
- Codecs: including **H.264 (AVC)** and **H.265 (HEVC)** in HD (1080p) and 4K (2160p).

### Step-by-Step Usage
1. **Source Video Clips Folder:** Pick the folder containing your footage (`Browse...`). **Include subfolders when scanning** is enabled by default.
2. **Scanning Prompt:** Tell the AI what to focus on while watching your clips (you can write in English or Polish, e.g., *"Look for dynamic concert shots, smiling faces, vibrant stage lighting, and sharp close-ups"*).
3. **Sampling Preset (frame extraction cadence):** Because clips range from 2 seconds to several minutes in 4K, Rollkomat extracts representative still frames instead of streaming raw video:

| Preset | Time Interval | Max Frames / Clip | Best Used For |
|---|---|---|---|
| **Fast** | every 5 s | max 12 | Very long recordings or a rapid first pass over large folders. |
| **Balanced** *(default)* | every 2 s | max 20 | Best speed-to-accuracy trade-off for most footage. |
| **Detailed** | every 1 s | max 40 | Fast-moving action clips where focus or framing changes every second. |
| **Custom** | custom | custom | Manual control over interval and frame cap. |

> For very short clips (1–2 seconds), Rollkomat always extracts at least 1–2 representative frames so no clip is skipped.

4. **Click `Start Scan`:**
   - If any clip already has a `.rollkomat.json` sidecar, Rollkomat prompts you with **Skip Existing**, **Overwrite All**, or **Cancel**.
   - For each clip, `ffprobe` reads technical metadata and `ffmpeg` extracts temporary downscaled JPEG frames (max width **1024 px**) into `%TEMP%\Rollkomat\scan-<guid>`. Temporary frames are always deleted automatically after each clip finishes.
   - Each frame is analyzed by the Vision model, followed by a lightweight clip-level summary call.
   - Directly below the progress bar (in both Module 1 and Module 2), a live **AI Metrics** strip updates after every AI request with running average generation speed (`Avg tok/s`), last-request speed, input/output/total token counts (plus `Thinking` tokens when reported by reasoning models), and logs a final `[METRICS]` summary when the run completes.
   - You can safely stop scanning at any time using **`Cancel Scan`**.

### What Gets Saved? (Sidecar `<clip>.rollkomat.json`)

Next to each video (e.g., `vacation_01.mp4`), Rollkomat atomically writes `vacation_01.mp4.rollkomat.json`, containing:
- technical metadata (`duration_seconds`, `fps`, `width`, `height`, `total_frames`, `codec`),
- clip-level summary (`clip_summary`), assembly notes (`overall_editor_notes`), and tags (`tags`),
- per-frame entries (`frames[]`) with frame number, timecode, visual description, sharpness score (`1–5`), and motion level (`static` / `slow` / `medium` / `dynamic`).

With these sidecar files in place, Module 2 can plan edits rapidly without re-scanning heavy 4K footage.

---

## 5. Module 2: Reel Builder (`Module 2: Reel Builder`)

Module 2 combines your scanned video clips, optional still images, and music track into a beat-aligned rough cut.

### Step 1: Project Settings

| Setting | What It Means for Beginners |
|---|---|
| **Project Name** | Name of your reel project (also used as the default export filename). |
| **Resolution** | Target output size: **HD (1080p)** or **4K (2160p)**. |
| **Orientation** | **Portrait 9:16** (vertical reels for TikTok, Instagram Reels, YouTube Shorts — default) or **Landscape 16:9** (standard horizontal YouTube / TV). |
| **FPS** | VEGAS Pro 19 project frame rate: `23.976`, `24`, `25`, `29.97`, `30` *(default)*, `50`, `59.94`, `60`. Match this to the majority of your source footage. |
| **Frame Scaling** | How mismatched aspect ratios (e.g., horizontal clips in a 9:16 vertical reel) are framed: **Fill / Center Crop** (fills the entire screen, cropping edges — default) or **Fit / Letterbox** (shows the full frame with black bars). |
| **Target Duration (s)** | Desired reel length in seconds (typically 30–45 s). |
| **Min Repeat Gap (s)** | Minimum timeline spacing in seconds before the same video clip can be reused (default **8 s**). Any value `> 0` prevents back-to-back reuse of the same clip. |
| **Mute original clip audio (keep tracks)** | Mutes original clip audio during preview and exports original clip audio tracks as muted in VEGAS Pro 19 — **without deleting them**. You can unmute any clip in VEGAS with a single click if you want ambient sound. |
| **Export Format** | Target VEGAS Pro 19 interchange format: `XML`, `VEGAS Text EDL`, `CMX 3600 EDL`, or `AAF` (see Section 6). |

### Step 2: Workspace (Media Bin) — Adding Assets

Add files using buttons or **Windows Explorer Drag & Drop** (duplicate paths are automatically ignored):
- **Scanned video clips** (with `.rollkomat.json`) — immediately ready for assembly.
- **Unanalyzed video clips** (missing `.rollkomat.json`) — appear as **grayed-out rows (`Not analyzed`)**. Rollkomat immediately prompts you to run Module 1 analysis (also available anytime via **`Analyze Missing Clips`**). Once scanned, those rows activate automatically.
- **Still images (`.jpg`, `.jpeg`, `.png`, `.bmp`)** — ideal for title cards, logos, or end slates. Configure each image's display duration and placement (`Auto`, `Start`, or `End`).
- **`Required` (`Must-include`) checkbox:** Check this for any clip or still image that **must** appear in the generated reel.
- **Visual 25% / 50% / 75% Thumbnails & Sidecar Hover Tooltip:** Instead of a text summary column, Workspace displays **three large thumbnails (at 25%, 50%, and 75% of duration)** for every video clip (both analyzed and unanalyzed) and a single large thumbnail for still images. Thumbnails are extracted read-only in the background via FFmpeg and cached in `<clip>.rollkomat.thumbs` beside each video (falling back to `%LocalAppData%\Rollkomat\ThumbCache\` for read-only folders) so they load instantly on future sessions. Hover over any row or thumbnail to view the sidecar summary/status in a **ToolTip**.
- **Clip Preview Window (`Preview Clip` or Double-Click):** Select any clip or still image and click **`Preview Clip`** (or **double-click** a row) to open the standalone **Clip Preview** window with `Play / Pause`, `Stop`, seek slider, timecode, `Mute`, and volume controls (`Space` toggles playback, `Esc` closes). While open, clicking another row in Workspace automatically switches the preview to that file. If a camera codec or container (such as 10-bit H.265/HEVC, `.mkv`, `.mxf`, or `.mts`) cannot be decoded natively by Windows Media Foundation, Rollkomat automatically prepares a temporary read-only FFmpeg preview and cleans it up when you switch clips or close the window. Playback automatically pauses the Music Track player and rendered reel preview, and vice versa.
- **Multi-Select Removal (`Remove Selected` / `Delete`):** Select multiple rows with `Ctrl` or `Shift` and click **`Remove Selected (N)`** or press **`Delete`** to remove all selected items from Workspace at once (original files on disk are never touched).

### Step 3: `.mp3` Music Track, Amplitude Waveform, Audition Player, BPM & Cut Cadence

1. **Automatic Local Analysis (Browse or Drag & Drop):** Load an optional **`.mp3`** audio track via **`Browse .mp3...`** or **Drag & Drop** directly onto the Music Track panel. Rollkomat automatically runs a single-pass, strictly read-only local FFmpeg + C# analysis to inspect duration, build the full-track **amplitude waveform** (peak + RMS bars), and estimate **BPM** and **Beat Offset (s)**.
2. **Interactive Amplitude Waveform & Standalone Player:**
   - The waveform displays the full track's amplitude envelope, a dynamic **`mm:ss` time axis** with hover timestamp preview, the **highlighted active reel window** (`[Audio Start .. Audio Start + Target Duration]`, showing a truncation warning if the reel extends past the end of the track), a green **`START`** marker, and an amber playback **playhead**.
   - **Click or drag** anywhere on the waveform to scrub audition playback freely without accidentally moving `Audio Start (s)`.
   - Use **`Play / Pause`**, **`Stop`**, **`Jump to Start`**, and **`Set Start Here`** (which commits the current playhead timestamp into `Audio Start (s)`). Starting music playback automatically pauses the bottom video `PreviewPlayer`, and vice versa.
3. **Automatic Beat Alignment on `Audio Start (s)` Changes:** Whenever you set a new `Audio Start (s)` via **`Set Start Here`** or by editing the field, Rollkomat automatically recalculates **BPM and Beat Offset (s)** for the new segment so upcoming video cuts lock cleanly onto the beat. If you manually typed a custom BPM (`30–300`), Rollkomat preserves your manual BPM and automatically re-aligns only **`Beat Offset (s)`**. Click **`Detect BPM`** anytime to force a fresh full re-analysis.
4. **Project Load Behavior:** Loading a saved `.rkmproj` with an `.mp3` track automatically reconstructs the amplitude waveform in the background without overwriting your saved `Audio Start`, `BPM`, or `Beat Offset`.
5. **Cut Cadence:** Controls how frequently cuts happen relative to the beat:
   - Fixed beat intervals: **`1`, `2`, `4`, `8`, `16`, `32`, `64`, `128` beats** (e.g., at 120 BPM, 1 beat = 0.5 s, so `4 beats` cuts every 2 seconds).
   - **`AI Mode`:** Lets the Text LLM vary shot lengths musically (shorter cuts for energetic moments, longer holds for calmer scenes).

### Step 4: Iterative Variety, Generation, Fault Recovery, Shot Locking & Preview

1. **Choose Clip Selection Mode, Variety Level & Seed:**
   - **Clip Selection Mode (Slot-by-Slot):**
     - **Mini-Pool Iterative:** For each slot, draws a small random mini-pool of healthy scanned workspace clips and asks the local LLM to pick the best shot and slice in one short JSON response (fast and immune to large-JSON truncation).
     - **Single-Clip Iterative:** Draws 1 random scanned clip per query, asks the LLM whether it matches the prompt (`match: true/false`), and re-draws on mismatch until a matching shot is placed.
   - **Variety Level:** Choose one of 4 user-editable presets configured in **`LM Studio Settings` -> Module 2 Variety Presets** (`Temperature` `0.0–1.5`, mini-pool size `2–8`, slice policy, and previous-run clip avoidance). The active parameters are displayed live right below the selector.
   - **Seed:** Leave blank to generate a fresh random seed on every run (maximizing variety on the same prompt), or enter a positive integer to reproduce a combination.
2. Enter your **Editorial / Assembly Prompt** (e.g., *"Open with the title card, build with calm scenic shots, then accelerate into high-energy action clips"*) and click **`Generate Reel`**.
3. **Defective File Handling & LM Studio Health Check:**
   - If an **optional (unlocked, non-`Must-include`)** file is missing, zero-byte, has a broken sidecar, or fails FFmpeg preview rendering, Rollkomat logs its exact filename, full path, and reason, and **automatically draws another healthy scanned clip from Workspace** without interrupting you.
   - If a **`Must-include`** or **`Locked`** file is defective, Rollkomat **immediately aborts** assembly or preview rendering and displays a full **copyable diagnostic report** (`Copy Status / Error` button or selectable status text box) so you can inspect and repair the file.
   - If the local LLM returns truncated (`finish_reason=length`) or invalid JSON for a slot, Rollkomat runs 1 compact retry, logs the error, and draws another clip; after repeated consecutive LLM failures, it automatically checks LM Studio health and aborts cleanly with diagnostics if LM Studio is unreachable or the model is no longer loaded.
4. **`Must-include` Overflow Warning:** If you checked more `Required` assets than fit inside your target duration, Rollkomat offers:
   - **Cancel** — uncheck some items or increase `Target Duration`.
   - **Generate with Overflow** — appends extra slots beyond target duration badged **`[Overflow]`** so you can review and remove unwanted ones with **`Remove Slot`**.
5. **Iterative Refinement (`Lock / Unlock` & `Regenerate Unlocked`):**
   - Mark any great slots as **Locked**.
   - Click **`Regenerate Unlocked`**. Rollkomat keeps locked slots immutable and iteratively regenerates only unlocked positions while respecting `Must-include`, `Start`/`End` still placements, and `Min Repeat Gap`.
6. **Fast 540p Preview:** Renders a lightweight temporary `.mp4` preview (`ultrafast`, `%TEMP%\Rollkomat\preview-<guid>`) honoring your orientation, scaling, muted clip audio, and `.mp3` segment. Clicking any slot row immediately seeks the embedded player to that cut.
7. **Save / Load Project (`.rkmproj` v2.0):** Saves both your Module 2 workspace/slots and your Module 3 multi-track Video Editor timeline in a single unified `.rkmproj` v2.0 file outside your source media folders (older v1.0 `.rkmproj` files remain 100% compatible).
8. **Send to Video Editor (`Send to Video Editor →`):** Performs a clean **one-way copy** of your Module 2 reel (`V1` video/stills, `A1` linked clip audio honoring mute state, `A2` `.mp3` soundtrack with `Audio Start Offset`, empty `T1` text track, and your BPM Beat Grid) into **Module 3: Video Editor** without linking or mutating Module 2.

---

## 5A. Module 3: Standalone Video Editor (`Module 3: Video Editor`)

Module 3 brings a widescreen multi-track non-linear video editor directly into Rollkomat so you can refine reels without needing external editors (delivered in stages: **3A Timeline Foundation**, **3B Real-Time Option B Engine + Live Adjustments + Auto-Proxy**, and **3C Live Transitions, Audio Fades/Crossfades & Pitch-Preserved WSOLA Audio** are active now; **3D Standalone MP4 + VEGAS PNG-Title Export** follows on the next branch).

### Widescreen NLE Workspace Layout (1920×1080)
- **Top-Left — Editor Media Bin:** Click **`+ Media`** or drag video, still image (`.jpg`/`.png`/`.bmp`), or audio (`.mp3`/`.wav`) files from Windows Explorer. Drag items from the bin straight onto any compatible timeline track (or double-click / click **`→ Timeline`**). Click **`+ Text`** to insert a caption/title clip at the playhead, or click **`Generate Proxy`** for any selected video clip to create a lightweight fast-seek proxy stored strictly inside `<CacheDir>\proxies\` (rows display **`[PROXY]`** / **`[PROXY...]`** badges; original source files remain untouched).
- **Top-Center — Live Preview Monitor (Option B Engine):** Powered by **`FFmpeg.AutoGen 8.1` + `SkiaSharp` + `NAudio`**. Composites all visible video/still layers (`V1..Vn`) and title overlays (`T1..Tn`) using **VEGAS Pro Z-Order** (top track covers lower track: `V1` over `V2`, `T1` over `T2`, all `T*` over `V*`) with PNG alpha transparency, Picture-in-Picture, and an **Audio Master Clock** keeping music synchronized to beats.
  - **Transport & Shortcuts:** **`Play / Pause` (`Space`)**, **`Stop`**, **`Loop`**, **`⏮ 0:00` (`Home`)**, **`◀ -1f` (`Left`)**, **`+1f ▶` (`Right`)**, **`⏭ End` (`End`)**, and classic NLE **`J / K / L`** shuttle (reverse / pause / forward 1×–4×). All playback shortcuts automatically pause when typing in text fields, and starting playback automatically pauses Module 2 players (and vice versa).
  - **Live Telemetry Strip:** Displays project resolution/FPS, active decoder (`NVDEC`, `D3D11VA`, or `CPU`), Skia compositor mode, `PROXY` indicator, live measured FPS, and audio backend (`WASAPI` / `WaveOut`). If FFmpeg 8.1 Shared DLLs are not staged yet, Rollkomat safely degrades to Stage 3A single-frame preview without crashing.
- **Top-Right — Live Clip Inspector:**
  - **Live Scrubbing + Single-Step Undo:** Dragging **Color & Geometry** sliders (`Brightness`, `Contrast`, `Saturation`, `Exposure`, `Temperature`, `Tint`, `Scale`, `Position X`, `Position Y`, `Rotation`, `Opacity`), **Text / Title Overlay** controls (caption text, font, size, hex colors, **Outline Color**, **Outline Thickness**, bold, smooth 0–100% X/Y positioning), **Transitions In / Out (Live)**, **Speed (`0.25x–4.0x`)**, or **Audio `Volume` / `Mute` / `Fade In` / `Fade Out` / `Fade Curve`** updates preview immediately while recording **one clean Undo step** when you release the slider or leave the field.
  - **Live Transitions In / Out (Video, Stills & Text `T1..Tn`):** Supports all **11 transition types** (`Crossfade`, `FadeToBlack`, `FadeToWhite`, `SlideLeft/Right/Up/Down`, `WipeLeft/Right`, `ZoomIn`, `ZoomOut`) with independent **In Duration** and **Out Duration** sliders (`0.1–5.0s`), **`Use Default`**, **`Apply to All Cuts`** (applies the chosen transition to every cut on that track in 1 Undo step), and **`Clear Track`**. On beat-aligned abutting cuts, transitions center cleanly on the cut (`[T - D/2 .. T + D/2]`) using real media handles (and smooth first/last-frame freeze if a short clip has no handle) without shifting clips off the beat; dragging one clip physically over another creates a VEGAS-style overlap transition (defaulting to `Crossfade`); standalone clip edges and Text titles animate smoothly over underlying tracks with full alpha transparency.
  - **Audio Fades, Curves & Beat-Preserving Crossfade:** Control per-sample click-free **`Fade In`** / **`Fade Out`** durations with selectable **`Fade Curve`** (**Smooth S-Curve**, **Equal-Power**, or **Linear**). Dragging two audio clips to overlap on the same `A*` track automatically engages a constant-volume **Equal-Power Audio Crossfade** (`X` indicator). Click **`Crossfade Cut`** or **`Crossfade Track`** to create beat-preserving Equal-Power crossfades by extending available audio handles (`±D/2`) without shifting video timing (falling back to anti-click micro-fades when no handle exists).
  - **Beat-Friendly Speed (`0.25x–4.0x`) & Stereo WSOLA Audio:** Changing `Speed` preserves the clip's timeline window (`Duration`) so beat-synced cuts stay aligned (clamping duration only if `SourceOut` would reach the end of the source file). When **Pitch-Preserved Time Stretch (WSOLA)** is enabled in `Video Editor Settings`, speed-adjusted audio plays cleanly at natural pitch (`0.25x–4.0x`) without the chipmunk/slow-mo pitch shift. Numeric `Start (s)` and `Duration (s)` fields commit on `Enter`, focus loss, or **`Apply Inspector Changes`**. Missing source files are safely badged **`[OFFLINE]`** without crashing.
- **Bottom — Interactive Multi-Track Timeline:**
  - **Dynamic Tracks (`+ Video Track`, `+ Audio Track`, `+ Text Track`):** Every track header includes clickable **`M`** (Mute), **`S`** (Solo), **`L`** (Lock), and **`×`** (Remove) controls.
  - **Direct Manipulation, Corner Fade Handles & Shortcuts:** Drag clips horizontally or across compatible unlocked tracks; drag the **lower left/right clip edges** to trim (strictly clamped within source media duration); drag the **top-left / top-right clip corners** (VEGAS Pro style) to adjust Audio `Fade In/Out` or Video/Text `Transition In/Out` live (auto-creating `Crossfade` when dragged from `None`, and clearing at `0s`) with live fade curves, transition ribbons, and overlap **`X`** markers drawn directly on the timeline; press **`S`** (`Split`) to cut at the playhead; **`Delete`** to remove a clip; **`Ctrl+Z` / `Ctrl+Y`** for bounded Undo/Redo; **`Ctrl + Mouse Wheel`** to zoom; **`Mouse Wheel`** to pan.
  - **Snap to Beats & Ripple Edit:** When a Beat Grid is present (copied from Module 2), translucent beat/bar lines guide cuts cleanly; **Ripple Edit** automatically closes gaps or shifts downstream clips on the same track during deletions and right-edge trims.

---

## 5B. `Video Editor Settings` Tab — Standalone Portability, Shared DLLs & Hardware Profiles

All Module 3 performance, standalone path, proxy cache, and hardware adaptation knobs are grouped in the dedicated **`Video Editor Settings`** tab:

- **1-Click Hardware Profiles:**
  - **`⚡ RTX 3060 / High Perf`:** Optimizes for modern NVIDIA GPUs (`720p` preview, `Match Project FPS`, `CUDA / NVDEC` decode, `1024 MB` frame cache, `50 ms` WASAPI audio, `NVENC H.264` export).
  - **`🛡 Legacy GPU / GT 540M Safe`:** Conservative CPU-safe profile for older laptops lacking NVENC/HEVC hardware decoding (`360p` Draft preview, `15 FPS` cap, `Software CPU Only` decode, `CPU Raster` compositor, **Auto-Proxy for 4K / HEVC clips enabled**, `WaveOut` `150 ms` latency buffer, `CPU libx264` export).
- **Auto-Proxy & Proxy Cache Management:**
  - When **Auto-generate lightweight playback proxies for 4K / HEVC clips** is enabled, Rollkomat automatically generates fast-seek H.264 proxies in the background for clips `>= 2160p` or HEVC/H.265 strictly inside `<CacheDir>\proxies\` (final exports always read original source files). View live disk usage in MB and click **`Clear Proxy Cache`** anytime to delete only cached proxies.
- **Audio Speed Policy:** Choose **`Auto-Mute Original Audio when Speed != 1.0x`** (recommended for beat-driven reels) or **`Pitch-Preserved Time Stretch (Real-Time Stereo WSOLA)`** (pure-C# real-time pitch-preserving audio stretching across `0.25x–4.0x` with zero extra native DLL requirements).
- **Zero-Friction `FFmpeg 8.1 Shared DLLs` Setup & Standalone Portability:**
  - Rollkomat resolves `ffmpeg.exe`, `ffprobe.exe`, and ABI-matched **FFmpeg 8.1 Shared DLLs** (`avcodec-62.dll`, `avformat-62.dll`, `avutil-60.dll`, `swscale-9.dll`, `swresample-6.dll`) in standalone-first order: **`<AppDir>\ffmpeg\`** → custom folder in settings → `%LocalAppData%\Rollkomat\ffmpeg-shared\` → system `PATH`.
  - Click **`Download FFmpeg 8.1 Shared DLLs`** to download the official `BtbN/FFmpeg-Builds` archive directly into your target folder (always displays an explicit URL & destination confirmation prompt first, with Zip-Slip protection), OR run `powershell -ExecutionPolicy Bypass -File .\scripts\setup-tools.ps1 -PortableOutputDir "<AppDir>"` to stage a fully portable folder for another PC.
  - Enable **Prefer portable `<AppDir>\cache\`** to keep cache/proxies inside the application folder, and optionally create an empty **`portable.mode`** file beside `Rollkomat.App.exe` to store `local-settings.json` inside `<AppDir>\data\`.
- **Diagnostics:** Click **`Check Video Engine & Portable Tools`** to verify active FFmpeg/FFprobe binaries, FFmpeg 8.1 Shared DLL ABI parity, proxy cache size, and D3D11VA/CUDA/NVENC flags, then click **`Apply Recommended Profile`** if desired.

---

## 6. Exporting & Importing into VEGAS Pro 19

Click **`Export to VEGAS Pro 19`** when your rough cut is ready. Exports default to `%LocalAppData%\Rollkomat\Exports\<ProjectName>_VEGAS.<ext>` (you can pick any destination; Rollkomat strictly refuses to overwrite source media, `.rollkomat.json` sidecars, or `.rkmproj` files).

> If unremoved `[Overflow]` slots remain on the timeline, Rollkomat shows an interactive prompt before exporting: **Export All**, **Skip Overflow**, or **Cancel**.

### Comparison of the 4 Export Formats

| Format | Extension | Best For | Still Images (`.jpg`/`.png`/`.bmp`) | Muted Clip Audio (`A1`) + Music (`A2`) | Non-ASCII / Polish Paths | How to Open in VEGAS Pro 19 |
|---|---|---|---|---|---|---|
| **VEGAS Pro Text EDL** *(default)* | `.txt` | Native 30-column VEGAS Pro text format (direct Windows disk paths and full clip handle lengths) | **Yes** | **Yes** (`SustainGain=0.000000` on `A1`) | **Yes** (native UTF-8) | `File -> Open...` (select `.txt`) |
| **FCP7 / Premiere XML (`xmeml` v4)** | `.xml` | Universal pure-C# NLE export (no Python needed) | **Yes** | **Yes** (`A1` muted, `A2` active) | **Yes** (RFC-3986 UTF-8 URIs) | `File -> Import -> Premiere/After Effects (*.prproj, *.xml)...` |
| **AAF (via `pyaaf2`)** | `.aaf` | Pro NLE interchange (external-link only — never copies 4K files) | **Yes** | **Yes** (with `.mp3` compatibility note) | **Yes** (`file:///...`) | `File -> Import -> AAF...` |
| **CMX 3600 EDL** | `.edl` | Classic simple video cut list | **Limited** *(advisory shown)* | **Limited** *(advisory shown)* | **Limited** *(ASCII recommended)* | `File -> Open...` or EDL import |

### Track Layout & Safety Guarantees in VEGAS Pro 19
- **Track `V1`:** All video clips and still images.
- **Track `A1`:** Linked original clip audio — **muted** by default when muting is enabled. Clips with no audio stream (verified read-only via `ffprobe`) and still images do not create empty `A1` events.
- **Track `A2`:** Active `.mp3` music track starting from your configured `Audio Start Offset`.
- **"Media Out of Bounds" Prevention:** Before exporting, `ffprobe` verifies real file durations. Rollkomat enforces `SourceOut <= clipDuration`, leaving a clean gap to the next beat if a source clip is shorter than its slot rather than causing out-of-bounds errors in VEGAS Pro 19.
- **Timecode Standard:** All 8 supported frame rates (`23.976`–`60`) use pure **Non-Drop-Frame (NDF)** timecode.

After export, a summary dialog displays exported event counts, any format advisories, and an **`Open Export Folder`** button.

---

## 7. How Rollkomat Talks to Local AI (Prompts & JSON Schemas)

A core design principle of Rollkomat is that **you write in plain language, while the app wraps your intent in a strict technical contract** so the local AI model returns predictable **JSON** data that can be turned directly into a VEGAS Pro 19 timeline.

### Two-Layer Prompt Architecture

Every request sent to `/v1/chat/completions` contains two messages:
1. **System Prompt (`Master Skill Prompt`)** — Defines the AI's editorial role, enforces strict JSON-only output with exact keys, and forbids markdown fences or extra commentary. Viewable and editable in **LM Studio Settings**.
2. **User Prompt** — Dynamically assembled by Rollkomat from your text prompt, technical metadata (resolution, FPS, timecode, BPM, compact catalog), and (in Module 1) the attached JPEG frame.

> **Why does the AI always reply in English, even if you write your prompt in Polish?**
> Consumer local models (especially 7B–14B models targeting 12 GB VRAM) adhere far more reliably to strict JSON schemas and film terminology in English. Standardizing all `.rollkomat.json` sidecars in English ensures Module 2 receives clean, consistent metadata.

---

### Stage 1A — Per-Frame Analysis (Module 1, Vision LLM)

#### What Rollkomat Sends
- **System Prompt:** `FrameAnalysisSystemPrompt` (role: *professional video logging analyst*, English-only values, strict JSON schema).
- **User Prompt (text + attached max-1024px JPEG image):**

```text
Clip file: concert_01.mp4
Resolution: 3840x2160 (hevc, 30 fps)
Sampled frame #120 at 4.0s (timecode 00:00:04:00)
User scanning focus: Look for dynamic concert shots and vibrant stage lighting

Analyze the attached image frame and return ONLY the required JSON object in English.
```

#### Expected JSON Response

```json
{
  "visual_description": "Wide shot of a rock guitarist illuminated by blue and magenta stage spotlights with crowd silhouettes in the foreground.",
  "editor_notes": "Strong match for dynamic concert lighting; crisp focus on performer, ideal for high-energy beat cuts.",
  "sharpness_score": 5,
  "motion_level": "dynamic"
}
```

| JSON Key | Type & Allowed Values | Purpose |
|---|---|---|
| `visual_description` | non-empty string (EN) | Factual description of subjects, actions, lighting, framing, and environment. |
| `editor_notes` | non-empty string (EN) | Actionable guidance for Module 2: prompt relevance, focus sharpness, mood, cut suitability. |
| `sharpness_score` | integer `1`–`5` | Sharpness rating (`1` = very blurry/unusable, `3` = acceptable, `5` = razor sharp). |
| `motion_level` | `"static"` \| `"slow"` \| `"medium"` \| `"dynamic"` | Subject or camera motion intensity. |

---

### Stage 1B — Clip-Level Summary (Module 1)

After all sampled frames of a clip are logged, Rollkomat sends **one lightweight text-only request** summarizing the frame observations (no images attached).

#### What Rollkomat Sends
- **System Prompt:** `ClipSummarySystemPrompt` (role: *lead assistant video editor*).
- **User Prompt:** Clip metadata, your scanning focus, and the bulleted list of validated frame observations.

#### Expected JSON Response

```json
{
  "clip_summary": "High-energy concert footage featuring a guitarist under vibrant blue and magenta stage lights. The camera pans smoothly across the illuminated crowd before returning to a sharp close-up of the performer.",
  "overall_editor_notes": "Best usable segment is between 00:00:04:00 and 00:00:09:00 where focus is razor sharp. Avoid the first second due to camera shake.",
  "tags": ["concert", "guitarist", "stage-lights", "dynamic", "crowd"]
}
```

> If the local model fails to return valid summary JSON, Rollkomat applies a **deterministic fallback** built from the validated frame entries so your scan work is never lost.

---

### Stage 2 — Reel Timeline Planning (Module 2, Text LLM)

Module 2's Text LLM **never opens raw video files** — it receives a compact, token-budgeted editorial brief.

#### What Rollkomat Sends
- **System Prompt:** `ReelAssemblySystemPrompt` (role: *senior short-form video editor*, requires exact short IDs `C01`/`IMG01`, valid time ranges, `MUST_INCLUDE` compliance, locked-slot preservation, and repeat-gap respect).
- **User Prompt** organized into 5 sections:
  1. `=== REEL PROJECT PARAMETERS ===` — project name, target duration, orientation, FPS, BPM (with 1-beat duration), `Beat Offset`, `Cut Cadence`, `Minimum Clip Repeat Gap`.
  2. `=== EDITORIAL PROMPT ===` — your creative editing instructions.
  3. `=== SLOT PLAN ===` — computed beat-grid slot blueprint.
  4. `=== LOCKED SLOTS ===` *(during `Regenerate Unlocked`)* — immutable locked shots the AI must not alter.
  5. `=== AVAILABLE ASSET CATALOG ===` — **compact media catalog** with short IDs (`C01`, `C02`, `IMG01`), automatically compressed within a ~**24,000-character budget** (`6 -> 3 -> 1 -> 0` frames per clip) to fit comfortably inside 12 GB VRAM context limits:

```text
- IMG01 | STILL_IMAGE | name="intro_logo.png" | default_duration=2s | placement=Start [MUST_INCLUDE]
- C01 | VIDEO | name="concert_01.mp4" | duration=12.4s | 3840x2160 | 30fps | tags=[concert, guitarist, dynamic] [MUST_INCLUDE]
  summary: High-energy concert footage featuring a guitarist under vibrant blue and magenta stage lights.
  editor_notes: Best usable segment is between 00:00:04:00 and 00:00:09:00 where focus is razor sharp.
  @ 4s (sharp=5/5, motion=dynamic): Wide shot of a rock guitarist illuminated by blue and magenta stage spotlights. | Strong match for beat cuts.
```

#### Expected JSON Response

```json
{
  "slots": [
    {
      "slot_index": 1,
      "asset_id": "IMG01",
      "duration_beats": 4,
      "source_in_seconds": 0.0,
      "source_out_seconds": 2.0,
      "rationale": "Opening title card placed at Start as requested."
    },
    {
      "slot_index": 2,
      "asset_id": "C01",
      "duration_beats": 4,
      "source_in_seconds": 4.0,
      "source_out_seconds": 6.0,
      "rationale": "Sharp dynamic concert shot matching the first strong beat drop."
    }
  ]
}
```

| Slot Field | Meaning |
|---|---|
| `slot_index` | Sequential timeline slot index (`1, 2, 3...`). |
| `asset_id` | Exact short ID from the catalog (`C01`, `IMG01`). The AI must never invent filenames or paths. |
| `duration_beats` | Slot duration measured in musical beats. |
| `source_in_seconds` | In-point in seconds within the source clip (`0.0` for still images). |
| `source_out_seconds` | Out-point in seconds within the source clip (must satisfy `0 <= SourceIn < SourceOut <= clip.DurationSeconds`). |
| `rationale` | Concise English note explaining why this shot fits the prompt and rhythm. |

---

### Automatic Error Recovery (1-Shot JSON Repair Retry) & C# Guardrails

Local models occasionally wrap JSON in markdown fences, drop a comma, or pick an out-of-bounds timestamp. Rollkomat protects your workflow at three levels:
1. **Defensive Parser:** Strips markdown fences and validates every field type and numeric range.
2. **1-Shot JSON Repair Retry:** On malformed or invalid output, Rollkomat automatically sends a follow-up repair prompt containing the exact validation error and a snippet of the malformed reply so the model can self-correct.
3. **Deterministic C# Enforcement:** Locked slots are merged deterministically in C#, source ranges are clamped to actual clip durations, and `Minimum Clip Repeat Gap` is enforced.

### Safely Editing Master Prompts in `LM Studio Settings`

You can customize all 3 system prompts in **LM Studio Settings** to match your personal editing taste.

> **Safety Rules for Editing Master Prompts:**
> - **DO** add stylistic guidance (e.g., *"Prioritize warm golden-hour shots and smiling faces"*, *"Favor slower, cinematic pacing"*).
> - **DO NOT** rename or remove required JSON keys (`visual_description`, `editor_notes`, `sharpness_score`, `motion_level`, `clip_summary`, `overall_editor_notes`, `tags`, `slots`, `slot_index`, `asset_id`, `duration_beats`, `source_in_seconds`, `source_out_seconds`, `rationale`) or the strict JSON-only output rule.
> - If an edited prompt causes parse failures, click **`Reset to Default`** to restore the tested built-in prompt immediately.

---

## 8. Technical Glossary (For Video Editing Beginners)

- **Non-Destructive Editing:** Working with metadata and timeline references without ever altering original source files.
- **Sidecar JSON (`.rollkomat.json`):** A companion metadata file stored beside its video clip so you only need to scan each clip once.
- **Frame Sampling:** Extracting representative still frames at fixed intervals (e.g., every 2 s) instead of feeding raw video streams into the AI model.
- **FPS (Frames Per Second) / Timebase:** Number of video frames shown per second (`25`, `30`, `60`, etc.). Matching FPS between Rollkomat and VEGAS Pro 19 keeps cuts crisp and smooth.
- **NDF Timecode (Non-Drop-Frame):** `HH:MM:SS:FF` timecode notation where no frame numbers are skipped.
- **BPM (Beats Per Minute):** Musical tempo — how many beats occur per minute.
- **Beat Grid & Beat Offset:** The musical cut grid aligned to your `.mp3` track; `Beat Offset` shifts the grid to land precisely on the first downbeat.
- **Cut Cadence:** Cut frequency measured in beats per shot (e.g., `4 beats` = a cut every 4 beats).
- **Fill (Center Crop) vs Fit (Letterbox):** Two ways to handle aspect-ratio mismatches. *Fill* zooms to fill the screen (cropping edges); *Fit* preserves the whole frame (adding black bars).
- **Min Repeat Gap:** Minimum seconds on the timeline before the same video clip may be reused.
- **Overflow Slot (`[Overflow]`):** Extra slot appended beyond target duration when `Must-include` items exceed the base beat grid.
- **Model Guard / VRAM:** Automatic LM Studio model unloading/loading to prevent out-of-memory errors on consumer GPUs.
- **Windows DPAPI:** Built-in Windows encryption tied to your user account, used to protect your optional LM Studio Bearer Token.
- **Z-Order (Layer Stacking):** Vertical track priority during multi-layer compositing. Module 3 follows VEGAS Pro convention: upper tracks cover lower tracks (`V1` over `V2`, `T1` over `T2`, and all Text tracks above all Video tracks).
- **Audio Master Clock:** Synchronizing timeline playback to the real-time audio stream so music never stutters or drifts off the beat; under heavy CPU/GPU load, video drops preview frames cleanly rather than stalling audio.
- **Playback Proxy:** A lightweight, temporary fast-seek H.264 copy stored strictly in `<CacheDir>\proxies\` for smooth scrubbing of heavy 4K/HEVC footage on older laptops — original source files are never modified and final exports always use the originals.
- **Media Handles (Transition Handles):** Unused source frames before a clip's `Source In` (head handle) or after `Source Out` (tail handle) that allow beat-preserving transitions and audio crossfades to blend smoothly across a cut without shifting clips off the music grid.
- **Equal-Power Crossfade:** A sine/cosine (`sin² + cos² = 1`) audio crossfade curve that keeps perceived loudness steady across the midpoint of two overlapping audio clips instead of dipping by `-3 dB` like a linear fade.
- **WSOLA (Waveform Similarity Overlap-Add):** A real-time audio time-stretching algorithm that speeds up or slows down playback (`0.25x–4.0x`) by splicing phase-matched waveform segments so speech and music keep their natural pitch.

---

## 9. Troubleshooting

| Symptom | Likely Cause | Fix |
|---|---|---|
| **Cannot connect to LM Studio** | Local Server is stopped, wrong port, or auth token mismatch. | Start Local Server in LM Studio, verify `Base URL` (usually `http://localhost:1234/v1`), enter `API Bearer Token` if enabled, and click `Test Connection & Load Models`. |
| **Model load failure / VRAM error** | Selected model exceeds free GPU memory or another large model is loaded. | Pick a smaller quantization (e.g., Q4/Q5), confirm LM Studio supports `/api/v1/models/load`, and close other GPU-heavy apps. |
| **Frequent invalid JSON from AI** | Small/weak model or accidentally broken Master Prompt. | Click `Reset to Default` in **LM Studio Settings**, or switch to a stronger JSON-capable model (7B+ recommended). |
| **FFmpeg missing or `pyaaf2` error** | Companion tools have not been installed yet. | Run `powershell -ExecutionPolicy Bypass -File .\scripts\setup-tools.ps1` and verify via `Check Python / pyaaf2` in Settings. |
| **Module 3 plays in Fallback Mode / cannot start real-time Play** | ABI-matched `FFmpeg 8.1 Shared DLLs` (`avcodec-62.dll`, etc.) are not staged yet or belong to a different FFmpeg major version. | Open **`Video Editor Settings`** and click **`Download FFmpeg 8.1 Shared DLLs`** (or run `.\scripts\setup-tools.ps1`), then verify via **`Check Video Engine & Portable Tools`**. |
| **Clips appear grayed-out (`Not analyzed`) in Module 2** | Those clips do not have `.rollkomat.json` sidecar files yet. | Click `Analyze Missing Clips` in Module 2 (or scan the folder in Module 1). |
| **Only music is audible in VEGAS Pro 19 (silent clips)** | Default `Mute original clip audio (keep tracks)` option was enabled. | This is intentional! Original clip audio is preserved on track `A1` as muted — unmute any event directly in VEGAS Pro 19 whenever needed. |
