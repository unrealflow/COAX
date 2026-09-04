# COAX Dev routine 2026-09-04 — Round-3 implement plan

## Benchmarks
- **Cindy**: conversation maturity (turn footer duration/usage, queue dock, cmdk Ctrl+Shift+O, session tab lifecycle)
- **DSH**: completed-turn status (Ran for Xs / tok/s feel), session disk history honesty
- **ChatACP**: Changes review bulk Keep/Undo, ACP client polish

## Status entering this run
Most historical P0/P1/D items DONE. Remaining commercial pain:

| ID | Gap | Impact |
|----|-----|--------|
| R3-P0-1 | Turn end shows only output tok | Post-turn clarity |
| R3-P0-2 | Session tabs add-only, no close | Tab hygiene |
| R3-P0-3 | ChangesBar per-file only | Multi-file trust |
| R3-P0-4 | NewHub attach stub | Beta smell (source already cleaned) |
| R3-P1-1 | Approve EN | Cheap/broken feel |
| R3-P1-3 | Ctrl+Shift+O not wired | Broken advertised shortcut |

## Implementation path this run
Cloud Agents not on plan → local `/workspace/COAX` + GitHub MCP PR + Reviewer loop.

## Reviewer pass criteria
PASS only if all MUST items evidenced in PR/diff and no regressions to zh-CN primary UI.
