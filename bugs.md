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

*(No defects logged yet.)*
