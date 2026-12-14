# Rollkomat

**Rollkomat** is a lightweight, offline-first **Windows desktop application** built for **Visual Studio 2026** (C# / .NET 10 LTS / WPF) that automates two non-destructive video editing workflows:

1. **Module 1 — Local AI Video Scanner:** Analyzes folders of HD or 4K video clips via a local AI model (LM Studio by default, via OpenAI-compatible API) using read-only frame sampling and saves uniform, structured sidecar descriptions next to each video file without touching the original clips.
2. **Module 2 — Beat-Aware Reel Builder & VEGAS Pro 19 Exporter:** Combines clip descriptions, optional manual still images (`.jpg`, `.png`, `.bmp`), an `.mp3` music track (with optional BPM beat-grid alignment), and an editing prompt to generate a reel preview, supports locking preferred shots across regeneration passes, and exports timelines compatible with **VEGAS Pro 19** in **EDL**, **XML**, or **AAF** format.

---

## Prerequisites

- **OS:** Windows 10 / Windows 11
- **IDE:** Visual Studio 2026 with the **.NET desktop development** workload
- **SDK:** .NET 10 LTS SDK (or newer .NET SDK with the `net10.0-windows` targeting pack)
- **Version Control:** Git (for GitHub branch-per-change workflow)
- **Local AI Runtime:** LM Studio (or any OpenAI-compatible local inference server exposing `/v1/chat/completions`)
- **Local Media & AAF Tools:**
  - **FFmpeg / FFprobe** (read-only frame extraction, metadata probing, and preview assembly)
  - **Python 3.10+** with **`pyaaf2`** inside the local `.venv` (for binary AAF export)

---

## Installing Companion Tools (FFmpeg & `pyaaf2`)

Run the included setup helper from the repository root in PowerShell to install or verify **FFmpeg** (via `winget`) and create the local `.venv` with **`pyaaf2`**:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\setup-tools.ps1
```

To verify `pyaaf2` manually at any time:

```powershell
.\.venv\Scripts\python.exe .\tools\aaf_bridge.py --check
```

> Both `.venv/` and local media files are excluded from Git via `.gitignore` and from AI indexing via `.aiignore`.

---

## Opening, Building, Running & Debugging in Visual Studio 2026

1. Open **`Rollkomat.slnx`** in **Visual Studio 2026**.
2. Confirm **`Rollkomat.App`** is set as the Startup Project in Solution Explorer.
3. Optional: adjust local endpoint or executable paths in `src/Rollkomat.App/appsettings.json` (do not store secrets in tracked files).
4. Press **F5** to build and run with the Visual Studio debugger (or **Ctrl+F5** without debugging).

### Command-Line Build Check

```powershell
dotnet build .\Rollkomat.slnx
```

---

## Project Structure

```text
Rollkomat/
├── Rollkomat.slnx                  # Visual Studio 2026 solution
├── AGENTS.md                       # AI agent contract, architecture, standards & workflow
├── README.md                       # Setup, Visual Studio 2026 & workflow guide
├── CHANGELOG.md                    # Chronological release log (maintained by scribe)
├── DOMAIN_CONTEXT.md               # Living product & domain knowledge base (project-owner)
├── bugs.md                         # QA defect log (qa-engineer)
├── .aiignore                       # AI exclusion patterns
├── .gitignore                      # Git exclusion patterns
├── .agents/                        # 6 specialized AI agent definitions
├── src/
│   ├── Rollkomat.Core/             # Pure .NET 10 domain models, settings & input validation
│   └── Rollkomat.App/              # WPF desktop UI (MVVM) & local appsettings.json
├── tools/                          # Python AAF export bridge (requirements.txt, aaf_bridge.py)
└── scripts/                        # Local companion tool setup (setup-tools.ps1)
```

---

## AI Agent Workflow & GitHub Policy

This repository uses a strict 6-agent delivery workflow defined in [AGENTS.md](AGENTS.md) and `.agents/`:

- Every feature or change starts with **`project-owner`** (2-3 phase discovery interview + explicit user sign-off).
- **`git-manager`** creates a dedicated branch from `master` (`feature/*`, `fix/*`, `refactor/*`) before any code is written.
- **`programmer`** and **`code-verificator`** iterate (max 3 rounds), followed by **`qa-engineer`** (max 3 repair cycles) and **`scribe`** documentation updates.
- **`git-manager`** pushes the verified branch to GitHub and **stops** — merging into `master` happens **only after manual user verification and an explicit merge request**.
