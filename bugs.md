# Defect Log (`bugs.md`)

This defect tracker is maintained exclusively by `qa-engineer`. Every defect discovered during QA must be recorded here before returning work to `programmer`, and updated to `Verified` only after a fix passes `code-verificator` and is retested by `qa-engineer`.

## Status Definitions

- **`Open`** — Newly discovered defect awaiting assignment/fix by `programmer`.
- **`In Progress`** — Currently being investigated or fixed by `programmer`.
- **`Fixed - Awaiting Retest`** — Fix implemented by `programmer` and approved by `code-verificator`; ready for `qa-engineer` retest.
- **`Verified`** — Retested by `qa-engineer` and confirmed resolved with no regressions.

---

## Defect Entry Template

Copy this template for each defect logged:

```markdown
### [BUG-XXX] Short, specific bug title
- **Date/Time:** YYYY-MM-DD HH:MM
- **Bug Title:** Short, specific summary
- **Platform / Environment:** Windows 10/11, .NET 10 WPF (Visual Studio 2026), FFmpeg/pyaaf2/LM Studio version if relevant
- **Reproduction Steps:**
  1. Step one
  2. Step two
  3. Step three
- **Expected Result:** Clear description of expected behavior
- **Actual Result:** Clear description of observed failure/behavior
- **Status:** Open
```

---

## Logged Defects

### [BUG-001] Saving .rkmproj v2.0 fails validation when Module 3 A1 audio clips reference source video containers (.mp4/.mov)
- **Date/Time:** 2026-12-18 20:23
- **Bug Title:** Saving `.rkmproj` v2.0 rejects linked `EditorClipKind.Audio` clips referencing video files (`.mp4`, `.mov`, etc.)
- **Platform / Environment:** Windows 10/11, .NET 10 (`Rollkomat.Core`), QA Cycle 1/3 (`feature/module3-timeline-foundation`)
- **Reproduction Steps:**
  1. Generate a Module 2 timeline containing a video clip (`klip1.mp4`) with an audio stream.
  2. Click `Send to Video Editor →` (`Module2ToEditorMapper.MapFromModule2`), which creates a linked `EditorClipKind.Audio` event on `A1` pointing to `klip1.mp4`.
  3. Click `Save Project (.rkmproj)` (`ReelProjectStore.SaveAsync`).
- **Expected Result:** `.rkmproj` v2.0 passes validation and saves atomically, allowing `EditorClipKind.Audio` timeline clips to reference audio streams inside allow-listed video containers as well as standalone `.mp3`/`.wav` files.
- **Actual Result:** `EditorTimelineValidator.ValidateMediaPathMatchesKind` rejects the linked clip with `Editor clip #3 uses unsupported extension '.mp4' for Audio.`
- **Status:** Verified *(Fixed in `EditorTimelineValidator.cs`, approved by `code-verificator`, and retested in QA Cycle 1/3 with 48/48 passing assertions including `.rkmproj` v2.0 round-trip and live WPF startup smoke test.)*

### [BUG-002] Startup InvalidOperationException on VideoEditorSettingsView ProgressBar TwoWay binding to read-only SharedDownloadProgressPercent
- **Date/Time:** 2026-12-18 21:51
- **Bug Title:** WPF `ProgressBar.Value` defaults to `TwoWay` binding and throws `InvalidOperationException` on read-only `VideoEditorSettingsViewModel.SharedDownloadProgressPercent`
- **Platform / Environment:** Windows 10/11, .NET 10 WPF (Visual Studio 2026), QA Repair Cycle 1/3 (`feature/module3-timeline-foundation`)
- **Reproduction Steps:**
  1. Launch `Rollkomat.App` under Visual Studio 2026 debugger (`F5`).
  2. `MainWindow.Show()` initializes layout and attaches bindings inside `VideoEditorSettingsView`.
- **Expected Result:** `ProgressBar` binds `Value` one-way (`Mode=OneWay`) to `SharedDownloadProgressPercent` (`private set`) without throwing any exception during layout or startup.
- **Actual Result:** WPF throws `System.InvalidOperationException: A TwoWay or OneWayToSource binding cannot work on the read-only property 'SharedDownloadProgressPercent' of type 'Rollkomat.App.ViewModels.VideoEditorSettingsViewModel'.`
- **Status:** Verified *(Fixed in `src/Rollkomat.App/Views/VideoEditorSettingsView.xaml` with explicit `Mode=OneWay`, approved by `code-verificator`, and verified in QA Cycle 1/3 via live STA WPF layout & `FirstChanceException` + `PresentationTraceSources.DataBindingSource` audit across all 5 tabs with zero binding errors.)*
