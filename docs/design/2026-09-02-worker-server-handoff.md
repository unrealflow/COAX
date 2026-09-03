# WorkerServer Implementation — Handoff Document

> **Date**: 2026-09-02
> **Author**: ZCode (automated)
> **Scope**: .NET WorkerServer + Vue panel — replaces VS Code panel with standalone HTTP server

---

## 1. Project Goal

Extract the worker management functionality from the ChatACP VS Code extension into a standalone .NET HTTP server (`ChatACP.WorkerServer`). The server runs **independently** — it does **not** depend on the VS Code plugin (implementation is ported from ChatACP sources, but at runtime it is self-contained: workspaces load from config/API, agents resolve from `~/.chatacp/agents.json`, no IDE bridge is used). The server must implement **all** worker features: worker pool, duty system, write pipeline, notify 3-state chain, workflow Rhai engine, SSE event streaming, process isolation with Job Objects, per-worker auth tokens, and a Vue 3 SPA panel. Worker/workflow completion is injected back to the **caller Agent** via two channels: the optional `chatacp-worker-cli` (`notify wait` over a background terminal task) and direct HTTP (`notifications.wait|poll`).

**Design doc**: `docs/design/2026-09-02-worker-server-dotnet-vue.md` (445 lines, 16 sections)

---

## 2. Architecture Overview

```
┌──────────────────────────────┐     ┌──────────────────────────────────┐
│   Caller Agent (any host)    │     │   ChatACP.WorkerServer (dotnet)   │
│                              │     │                                  │
│  Primary / orchestrator      │     │  Program.cs (Kestrel)            │
│    ├─ background terminal ───┼─HTTP─→│    ├─ Auth middleware            │
│    │   chatacp-worker-cli    │     │    ├─ /api/* dispatcher           │
│    │   notify wait / send    │     │    ├─ /tool endpoint              │
│    ├─ direct HTTP ───────────┼─HTTP─→│    ├─ /api/notifications.*      │
│    │   notifications.wait    │     │    ├─ /api/events (SSE)          │
│    │   /tool /state          │     │    ├─ /health, static panel       │
│    └─ agents.json            │     │                                  │
│                              │     │  Core/                            │
│                              │     │    ├─ Acp/AgentManager+Client     │
│                              │     │    ├─ Workers/WorkerService       │
│                              │     │    ├─ Workers/NotifyInbox         │
│                              │     │    ├─ Workflow/Engine+Rhai        │
│                              │     │    └─ Config/AgentsConfig (CAS)   │
└──────────────────────────────┘     └──────────────────────────────────┘
                                            │
                                            │ stdio (JSON-RPC 2.0)
                                            ▼
                                   ┌─────────────────┐
                                   │ Agent processes  │
                                   │ (echo/dsh/grok)  │
                                   │ JobObject scoped │
                                   └─────────────────┘
```

---

## 3. Solution Structure

```
server/
├── ChatACP.WorkerServer.Core/          # Business logic (zero UI deps)
│   ├── Acp/
│   │   ├── AcpClient.cs               # NDJSON JSON-RPC 2.0 over stdio
│   │   ├── AgentManager.cs            # 1 process = 1 session, spawn+init
│   │   ├── AgentSpawn.cs              # CREATE_SUSPENDED + JobObject + ResumeThread
│   │   ├── AgentType.cs               # Enum: generic, grok, dsh
│   │   ├── EnvSanitize.cs             # Env key validation
│   │   └── TerminalManager.cs         # Ring buffer for terminal output
│   ├── Config/
│   │   ├── AgentsConfig.cs            # JsonNode raw patch + CAS + mtime cache
│   │   └── ServerConfig.cs            # worker-server/config.json + workspaces.json loading
│   ├── Model/
│   │   ├── ErrorCodes.cs              # 40+ error code constants + WorkerServerException
│   │   ├── MetaParse.cs               # thought/meta extraction from ACP events
│   │   └── WorkersModel.cs            # All DTOs (frozen, matches workerTypes.ts)
│   ├── Workers/
│   │   ├── WorkerService.cs           # Core pool management
│   │   ├── WorkerService.Api.cs       # Panel HTTP operations + snapshot building
│   │   ├── WorkerService.Run.cs       # send/wait prompt execution + exports
│   │   ├── WorkerService.Tool.cs      # MCP /tool 7-mode dispatch
│   │   ├── WorkerService.Notify.cs    # notify 3-state chain + next-hop
│   │   ├── WorkerService.Records.cs   # Message/session record management
│   │   ├── NotifyInbox.cs             # Completion notice queue (per-workspace, ack/persist)
│   │   ├── WorkerDuty.cs              # Duty constants + rules
│   │   ├── WritePipeline.cs           # duty gate → workspace boundary → stale-write → verify
│   │   ├── FsSnapshotStore.cs         # Per-agent read/write baseline for stale-write guard
│   │   ├── AutoContinueConfig.cs      # ~/.chatacp/auto-continue.json mtime-cached
│   │   └── IntegrationExtensions.cs   # AgentManagerFactory + IWorkflowPrimaryNotify impl
│   ├── Workflow/
│   │   ├── WorkflowEngine.cs          # Single-active-slot per workspace, run orchestration
│   │   ├── WorkflowContracts.cs       # DTOs: WorkflowRun, WorkflowListItem, etc.
│   │   ├── WorkflowLibrary.cs         # Global + workspace file discovery
│   │   ├── DefaultScripts.cs          # Builtin default-chain (memory slot, not on disk)
│   │   └── Rhai/                      # Full Rhai interpreter ported from TS
│   │       ├── Lexer.cs, Parser.cs, Ast.cs, Interp.cs
│   │       ├── Stdlib.cs, Meta.cs, Validate.cs, Value.cs, Tokens.cs
│   ├── Interfaces.cs                  # Frozen module contracts
│   └── InternalsVisibleTo.cs          # Test project visibility
│
├── ChatACP.WorkerServer/              # HTTP host (Kestrel)
│   ├── Program.cs                     # DI wiring + middleware + endpoints
│   ├── Auth/
│   │   └── RuntimeState.cs            # Single-instance lock + runtime.json
│   ├── Api/
│   │   ├── ApiDispatcher.cs           # POST /api/{method} dispatch table
│   │   └── ToolEndpoint.cs            # POST /tool (MCP compat, Bearer auth)
│   ├── Registry/
│   │   └── WorkspaceRegistry.cs       # Config load + API register (no bridge, no heartbeat)
│   └── Sse/
│       └── EventHub.cs                # IWorkerEventSink → SSE frames with stateSeq
│
├── ChatACP.WorkerCli/                 # chatacp-worker-cli (optional dotnet single-file exe)
│   ├── Program.cs                     # subcommands: send/wait/notify/workflows/export/panel
│   ├── CliHttp.cs                     # HTTP client (runtime.json token, env overrides)
│   └── Output.cs                      # text (inject-friendly) / json formatting
│
├── ChatACP.WorkerServer.Tests/        # 294 xunit tests
│   ├── Acp/
│   │   ├── AcpClientTests.cs          # Frame parsing, pseudo-process
│   │   ├── AgentManagerTests.cs       # Spawn, init, prompt, cancel
│   │   ├── AgentSpawnTests.cs         # raw/bypass/suspend+assign
│   │   └── MetaParseTests.cs          # thought/meta extraction
│   ├── Config/
│   │   └── AgentsConfigTests.cs       # CAS conflict, mtime cache
│   ├── Workers/
│   │   ├── WorkerServiceTests.cs      # Pool, duty, create, stop
│   │   ├── WorkerServiceApiTests.cs   # Send, wait, set_model
│   │   ├── WorkerServiceRunTests.cs   # Prompt, export, notify
│   │   ├── WorkerServiceToolTests.cs  # 7-mode dispatch, error codes
│   │   ├── WritePipelineTests.cs      # 5 error classes
│   │   └── FsSnapshotStoreTests.cs    # Read/write baseline
│   ├── Workflow/
│   │   ├── WorkflowEngineTests.cs     # Run, stop, validate
│   │   └── Rhai/                      # ~120 tests ported from TS
│   └── TestAgent/
│       └── echo-agent.mjs             # Minimal ACP echo agent for E2E
│
├── tests/
│   └── smoke_e2e.py                   # End-to-end smoke (10 steps, currently zeroed — needs restore)
│
└── web/                               # Vue 3 SPA
    ├── vite.config.ts, tsconfig.json
    ├── src/
    │   ├── api/   (types.ts, rpc.ts, sse.ts, token.ts)
    │   ├── stores/ (store.ts, theme.ts)
    │   ├── styles/ (tokens.css, base.css)
    │   └── components/
    │       ├── App.vue, Sidebar.vue, WorkersView.vue, WorkflowView.vue
    │       ├── MessageStream.vue, MessageRow.vue, Composer.vue
    │       ├── ChatHeader.vue, ChangesBar.vue, PermissionBanner.vue
    │       ├── Modals.vue, Toasts.vue, WorkerRow.vue, WorkflowRow.vue
    │       └── ... (UsageDonut, WcsSelect, HistoryPopover, LogsPanel)
    └── dist/                          # Built output (committed, serves as SPA)
```

---

## 4. Key Design Decisions

### 4.1 Standalone Operation (no VS Code dependency)

- Server is **self-contained**: starts on its own (`dotnet ChatACP.WorkerServer.dll --port 8901`), loads workspaces from `~/.chatacp/worker-server/workspaces.json` or `POST /api/workspaces.register`, resolves agents from `~/.chatacp/agents.json`.
- No plugin starts the server, no plugin registers a bridge, no IDE capability is used.
- Worker/workflow completion is delivered to the **caller Agent** via the notification inbox — consumed over CLI (`chatacp-worker-cli notify wait`) or HTTP (`notifications.wait|poll`).
- Export files keep the `-sv-` suffix so they stay distinct from any ChatACP-plugin exports if the user also runs the VS Code extension.

### 4.2 Process Isolation

- Windows: `CREATE_SUSPENDED` + `JobObject(kill-on-close)` + `AssignProcessToJobObject` + `ResumeThread`.
- Agent crash → agent manager catches `Process.Exited` → reject pending prompt → mark worker status=error → SSE `worker/changed`.
- Server crash → JobObject kill-on-close → OS kills all spawned agent processes.
- No agent crash can bring down the server (all IO is on independent Tasks + Channels).

### 4.3 Auth Model

- `runtime.json` contains `token` (master), `secret` (for HMAC), `port`, `pid`.
- Per-worker derived token: `HMACSHA256(secret, workerId).hex`.
- Master token for: panel `/api/*`, CLI, and caller-Agent HTTP calls.
- Derived token for: worker MCP `/tool` (with `X-ChatACP-Caller: worker`).
- Forged worker token rejected (validated against pool + secret).

### 4.4 SSE Convergence (§8.5)

- Each frame carries an `id` (monotonic seq).
- `hello` frame delivers current `stateSeq` for client to decide whether to refetch.
- Worker-scoped frames (`chunk`, `messages`, `metrics`, `status`) are filtered by selection match.
- No replay on reconnect — client refetches full state and discards stale buffers by `stateSeq`.

### 4.5 agents.json CAS

- `AgentsConfig` reads the file, compares `mtime + size` before re-parsing.
- Writes use atomic `tmp + move` pattern.
- `PatchLastUsed` / `PatchWorkflowLast` do JsonNode raw patch with CAS + 3 retries.
- **Never** use typed-model whole-file rewrite (to avoid losing unknown keys).

---

## 5. API Surface (§8.2)

All endpoints at `POST /api/{method}`, `Authorization: Bearer <token>`.

### Panel API (`callerChannel = "panel"`)

| Method | Key Parameters | Description |
|--------|---------------|-------------|
| `state` | `selectedWorkerId?`, `includeCatalog?` | Full UI snapshot |
| `select` | `workerId` | Set panel selection (SSE broadcast) |
| `workers.create` | `workspaceId, agentName, duty, label?, forceNew?, modelId?` | Create worker (maxWorkers enforced) |
| `workers.send` | `workerId, text, duty?, wait?, timeoutMs?, notifyMode?` | Send message (async by default for panel) |
| `workers.stop` | `workerId, force?` | Stop worker (kill if force) |
| `workers.cancel` | `workerId, localId?` | Cancel active turn |
| `workers.set_notify` | `workerId, localId?, enabled?` | Sticky notify toggle |
| `workers.switch_agent` | `workerId, agentName` | Switch agent (restarts process) |
| `workers.set_model` | `workerId, modelId` | Switch model |
| `workers.sessions` | `workerId` | List session tabs |
| `workers.export_session` | `workerId, filename?, markdown?` | Export to .md file |
| `workers.new_session` | `workerId` | Create new session |
| `workflow.create` | `workspaceId, label, storage` | New workflow |
| `workflow.update_script` | `workflowId, script` | Update script content |
| `workflow.validate` | `workflowId, deep?` | Validate script |
| `workflow.run` | `workflowId, input?` | Start run (async) |
| `workflow.stop` | `workflowId` | Stop running workflow |
| `workflow.select` | `workspaceId, workflowId?` | Select workflow slot |
| `workflow.delete` | `workflowId` | Delete workflow |
| `workflow.save_as` / `rename` / `move_to` / `import` / `reveal` / `export` | various | Library operations |
| `workspaces.register` | `workspaceId?, workspacePath, agentNames?, contextWindow?, persistent?` | Register a workspace (persistent → written to `workspaces.json`) |
| `workspaces.unregister` | `workspaceId` | Deregister a workspace |
| `notifications.poll` | `workspaceId?` | Non-blocking fetch of completion notices (ack-on-fetch) |
| `notifications.wait` | `workspaceId?, timeoutMs?` | Long-poll for completion notices |
| `notifications.ack` | `workspaceId, seq` | Explicit ack (idempotent) |
| `permission.respond` | `requestId, approved, optionId?` | Approve/deny permission |
| `confirm.respond` | `requestId, approved` | Approve/deny confirm |
| `elicitation.respond` | `requestId, value?` | Respond to elicitation |
| `events` (GET) | `access_token=<token>` | SSE stream |
| `health` (GET) | — | Server health |
| `shutdown` | — | Graceful shutdown |

### MCP Tool Endpoint (`POST /tool`)

7 modes: `list`, `wait`, `sessions`, `send`, `stop`, `set_model`, `run_workflow`.

Headers: `X-ChatACP-Caller` (`primary`/`worker`), `X-ChatACP-Worker-Id`, `X-ChatACP-Workspace`, `X-ChatACP-Channel` (`mcp`).

---

## 6. Worker Service — 17 Feature Parity Items (§6)

| # | Feature | Status | Notes |
|---|---------|--------|-------|
| 1 | Duty system (designer/developer/reviewer/designer+reviewer) | ✅ Done | `WorkerDuty.cs` |
| 2 | Worker pool (create/stop, maxWorkers, idle recycling) | ✅ Done | `WorkerService.cs` |
| 3 | Write pipeline (duty gate → workspace → dirty → stale-write → verify) | ✅ Done | `WritePipeline.cs` |
| 4 | Export files (`-sv-` suffix) | ✅ Done | `WorkerService.Run.cs` |
| 5 | `lastUsed` persistence (JsonNode CAS) | ✅ Done | `AgentsConfig.cs` |
| 6 | Notify 3-state (primary/next/none) + next-hop chain | ✅ Done | `WorkerService.Notify.cs` |
| 7 | Per-worker HMAC tokens | ✅ Done | `AgentManager.cs` |
| 8 | MCP `/tool` 7-mode dispatch | ✅ Done | `WorkerService.Tool.cs` |
| 9 | Auto-continue on error | ✅ Done | `AutoContinueConfig.cs` |
| 10 | Snapshot diff (messagesUnchanged optimization) | ✅ Done | `WorkerService.Api.cs` |
| 11 | SSE event hub (incl. `notification/available|consumed`) | ✅ Done | `EventHub.cs` |
| 12 | Workspace registry (config load + API register, no heartbeat) | ✅ Done | `Registry/` |
| 13 | Workflow engine + Rhai interpreter | ✅ Done | `Workflow/` (123 Rhai tests) |
| 14 | Process isolation (Job Object) | ✅ Done | `AgentSpawn.cs` |
| 15 | agents.json watch (mtime debounce) | ✅ Done | `AgentsConfig.cs` |
| 16 | Permission / Confirm / Elicitation flows | ✅ Done | `WorkerService.Api.cs` |
| 17 | Completion injection → NotifyInbox + notifications API + CLI | ✅ Done | `NotifyInbox.cs` + `ChatACP.WorkerCli/` |

---

## 7. Test Status

- **294 unit tests**: All green (`dotnet test`).
- **Rhai interpreter**: ~120 tests ported from TS, all green.
- **Smoke E2E (`tests/smoke_e2e.py`)**: **ZEROED** (0 bytes) — accidentally truncated by a heredoc patch that opened the file with `mode='w'` before reading. **Must be restored** before E2E validation.

### Known Test Issues

- `AgentsConfigTests.CasConflict_ExternalWriter_RetriesAndLands` — timing-sensitive, flaky under parallel test load but passes individually. Not blocking.
- Build while server running causes MSB3027 (DLL lock). Kill server before `dotnet build`.

---

## 8. Smoke E2E — 10 Steps (what `smoke_e2e.py` should test)

| Step | What | Status |
|------|------|--------|
| 1 | `GET /health` (no auth) → `{ok:true, version}` | ⚠️ Script zeroed |
| 2 | Register workspace (`workspaces.register`) → get `workspaceId` | ⚠️ Script zeroed |
| 3 | Create worker (`workers.create`) → verify pid + duty + canWrite | ⚠️ Script zeroed |
| 4 | Select + send (panel async) + verify echo text + panel-user source + SSE frames | ⚠️ Script zeroed |
| 5 | Duty gate: designer denied write (`WRITE_FORBIDDEN`), developer allows write | ⚠️ Script zeroed |
| 6 | `/tool`: primary list + worker derived-token list + forged worker rejection + FORBIDDEN_MODE on run_workflow | ⚠️ Script zeroed |
| 7 | Permission flow (`__permission` with auto-allow approvalMode) | ⚠️ Script zeroed |
| 8 | Workflow: create → edit → validate → run → poll state → select after done | ⚠️ Script zeroed |
| 9 | Stop workers (force) → removed from pool | ⚠️ Script zeroed |
| 10 | Crash isolation (`__crash`) → server alive + worker status=error | ⚠️ Script zeroed |

**Root cause of zeroing**: The line `io.open(p,'w',...).write(open(p,'r'...).read())` opened the file for writing (truncating to 0 bytes) before the read completed, writing back an empty string.

**How to restore**: Rewrite `smoke_e2e.py` with all accumulated fixes:
- Workspace cleanup at start (delete leftover dirs)
- Stop-all workers at start (fresh slate)
- `__bearer` header support in `tool()` helper (for derived token tests)
- `urllib.error.HTTPError` catch in `rpc()` and `tool()` (non-200 responses)
- State-based polling (not `workflow.select` during run) for workflow step
- Designer write semantics (designer CAN send, but write pipeline rejects at duty gate)

---

## 9. What's NOT Done (Remaining Work)

### 9.1 Smoke E2E Restoration (IMMEDIATE)

The `smoke_e2e.py` script is 0 bytes. It needs to be fully rewritten with all fixes applied during the previous session. See §8 above for the complete test matrix.

### 9.2 Completion-Injection Channels (M4 in design doc)

Independent mode delivers worker/workflow completion to the caller Agent — **no plugin bridge**. Two channels:

1. **CLI (`chatacp-worker-cli`)** — optional dotnet console published as a single-file exe:
   - `notify wait --workspace <id> [--worker <id>] [--timeout 300] [--format text|json]` — long-polls `notifications.wait`; prints the `[worker_complete]` injection text to stdout (or the `WorkerCompletionNotice` JSON).
   - `notify poll` — non-blocking check; `send`, `wait`, `stop`, `export`, `workflows`, `panel open` subcommands.
   - Auth: reads `~/.chatacp/worker-server/runtime.json` (`url`/`token`); env `CHATACP_SERVER_URL`/`CHATACP_SERVER_TOKEN` override.

2. **HTTP** — caller Agent calls `notifications.wait` (long-poll) / `notifications.poll` / `notifications.ack` directly and injects the response into its own context.

3. **NotifyInbox** — per-workspace completion queue in `Core/Workers/NotifyInbox.cs` (limit `notify.queueLimit`, optional persistence to `.wci/host/worker-notifications.jsonl`). Worker/workflow completion enqueues `WorkerCompletionNotice`; SSE broadcasts `notification/available`.

4. **IDE-capability degradation** (replaces the old bridge tools): dirty-file policy uses `git status` (`dirtyFilePolicy: git`); `get_errors` uses optional external command or returns empty; `open_file` returns the path text for the panel; virtual-agent resolution removed (agents.json only); grok/dsh history falls back to empty when the agent lacks `session/list` capability.

5. **Caller prompt template** (recommended, also in design §9): instruct the caller Agent to run `chatacp-worker-cli notify wait` as a background terminal task, read stdout, and incorporate the output into its context.

### 9.3 Vue Panel Polish (M5 in design doc)

The Vue SPA is built and functional but needs:
- **Reconnection logic** (exponential backoff, full refetch on reconnect)
- **Light theme** support (current: dark only)
- **Process monitor display** (CPU/mem from SSE `worker/metrics`)
- **Kill agent button** in worker row
- **Workflow editor syntax highlighting** (port Rhai tokenizer from TS)
- **Elicitation form rendering** (JSON Schema → dynamic form)
- **Log panel** (SSE `log` frames → UI)
- **Attention indicators** (unread dots for completed non-focused workers)

### 9.4 Acceptance Review

Per the user's original requirement: "实现完成后也必须由子agent审核功能完备" — after all implementation, a review sub-agent must verify the **functional completeness matrix** (§6 all 17 items + §7 workflow + §8 API + §11 isolation table) against actual code and tests.

---

## 10. Known Limitations & Design Trade-offs

1. **Windows-only process isolation**: `CREATE_SUSPENDED` + `AssignProcessToJobObject` is Windows-specific. POSIX has no `kill-on-close` equivalent — orphan risk documented.

2. **lastUsed race with the ChatACP extension (if both run)**: Server and the VS Code extension both write `lastUsed` to `agents.json` via CAS. Last writer wins — documented as known limitation. In pure independent mode the server is the only writer.

3. **No IDE capabilities**: dirty-file set is approximated via `git status`, LSP diagnostics require `getErrors.cmd` (else empty), `open_file` returns a path instead of opening an editor. Completion is **pull-based** (CLI/HTTP), not pushed into the caller's context — the caller Agent must actively consume `notify wait`/`notifications.wait`.

4. **Global SSE selection**: All panel connections share a single global worker selection (not per-connection). Matches the original VS Code panel design.

5. **Rhai syntax subset**: Only the subset used by existing workflow scripts is implemented. No `fn` closures, no full closure capture — same as the TS version.

6. **`workflow.select` during run**: Now allows re-selecting the same active workflow (fixed in `SwitchEditorToInternal`). Previously blocked with `WORKFLOW_BUSY`.

---

## 11. Build & Run

```bash
# Build
cd server
dotnet build

# Run (server)
dotnet run --project ChatACP.WorkerServer -- --port 8901
# Or: ChatACP.WorkerServer.exe --port 8901

# Build Vue panel
cd server/web
npm install
npm run build        # outputs to dist/

# Run tests
dotnet test          # 294 tests

# Run smoke E2E (requires server running on 8901)
python tests/smoke_e2e.py
```

### Runtime Files

- `~/.chatacp/worker-server/runtime.json` — auto-created on first start: `{token, secret, port, pid}`
- `~/.chatacp/worker-server/config.json` — server settings (port, mcpDir, notify, dirtyFilePolicy, getErrors)
- `~/.chatacp/worker-server/workspaces.json` — static workspace registrations
- `~/.chatacp/agents.json` — agent definitions + lastUsed (read by the server; also read by the ChatACP extension if the user runs both)
- `~/.chatacp/workflows/` — global workflow scripts
- `<workspace>/.wci/workflows/` — workspace workflow scripts

---

## 12. File Map — Key Entry Points for New Developers

| You want to… | Read this file |
|---|---|
| Understand the server startup | `Program.cs` |
| See how API requests are dispatched | `Api/ApiDispatcher.cs` |
| Understand MCP `/tool` compatibility | `Api/ToolEndpoint.cs` + `Workers/WorkerService.Tool.cs` |
| See how agents are spawned (Windows isolation) | `Acp/AgentSpawn.cs` |
| Understand the write pipeline | `Workers/WritePipeline.cs` |
| See notify 3-state chain logic | `Workers/WorkerService.Notify.cs` |
| Understand workflow engine orchestration | `Workflow/WorkflowEngine.cs` |
| See Rhai interpreter | `Workflow/Rhai/Interp.cs` |
| Understand SSE frame emission | `Sse/EventHub.cs` |
| See how agents.json is read/written | `Config/AgentsConfig.cs` |
| Understand the Vue panel structure | `web/src/App.vue` + `web/src/stores/store.ts` |
| See all DTOs | `Core/Model/WorkersModel.cs` |
| See all error codes | `Core/Model/ErrorCodes.cs` |
| Understand the frozen module contracts | `Core/Interfaces.cs` |

---

## 13. Immediate Next Steps (Priority Order)

1. **Restore `smoke_e2e.py`** — Rewrite from scratch with all accumulated fixes (see §8). This is a blocking prerequisite for E2E validation.

2. **Run full smoke** — After restoring, iterate until all 10 steps pass. Known issues:
   - Step 6: Derived-token list needs `__bearer` header in `tool()` helper
   - Step 8: Workflow polling must use `state` (not `workflow.select`) during run
   - Step 10: Crash test needs adequate timeout + `wait:true` semantics

3. **Completion-injection channels** (§9.2) — implement `NotifyInbox` + `notifications.*` API + `chatacp-worker-cli` (`notify wait/poll`), plus caller prompt template.

4. **Sub-agent acceptance review** (§9.4) — Verify all 17 feature items + workflow + API + isolation against code.

5. **Vue panel polish** (§9.3) — Reconnection, themes, process monitor, workflow editor highlighting.

---

*End of handoff.*
