// ─────────────────────────────────────────────────────────────────────────────
// DTO 类型基准：server/ChatACP.WorkerServer.Core/Model/WorkersModel.cs（camelCase）。
// 与 src/acp-module/workers/workerTypes.ts 同名同义；仅补充前端渲染所需的可选字段。
// ─────────────────────────────────────────────────────────────────────────────

export type WorkerSlotStatus = 'starting' | 'idle' | 'running' | 'error' | 'stopped';
export type WorkerNotifyMode = 'primary' | 'next' | 'none';
export type WorkerDutyId = 'designer' | 'developer' | 'reviewer' | 'designer+reviewer';
export type WorkflowRunStatus = 'running' | 'paused' | 'done' | 'error' | 'stopped';
export type WorkflowStorage = 'workspace' | 'global' | 'builtin';

/** 回合 usage（usageStats.TurnUsage 同构）。 */
export interface TurnUsage {
  inputTokens?: number;
  outputTokens?: number;
  totalTokens?: number;
  cacheReadTokens?: number;
  cacheWriteTokens?: number;
}

/** Host 计算的 donut 数字。 */
export interface UsageDisplay {
  contextTokens?: number;
  contextWindow?: number;
  cacheReadRate?: number;
  turnInputTokens?: number;
  turnOutputTokens?: number;
}

export interface WorkerMessageDetailSection {
  kind?: string;
  label?: string;
  body?: string;
  /** 结构化 key-value 字段行（ChatACP ToolDetailField 同形：Input/Terminal 参数等）。 */
  fields?: Array<{ key: string; value: string; mono?: boolean }>;
}

/** 回合 transcript 记录。 */
export interface WorkerMessageRecord {
  id: string;
  role: string;
  text: string;
  /** 语义渲染类型，绝不从呈现文本反推。 */
  kind?: 'message' | 'thought' | 'tool' | 'plan' | 'error';
  label?: string;
  toolKind?: string;
  status?: string;
  detail?: string;
  detailSections?: WorkerMessageDetailSection[];
  path?: string;
  variant?: string;
  /** primary = MCP/编排注入；panel = 面板输入；system = 宿主备注。 */
  source?: 'primary' | 'panel' | 'system';
  /** 客户端接收时间（本地补齐，用于消息操作条时间显示）。 */
  at?: number;
  /** R4-P0-5：用户消息附带图片（SSE/snapshot 缩略图）。 */
  images?: WorkerMessageImage[];
}

/** R4-P0-5：用户消息图片载荷。 */
export interface WorkerMessageImage {
  mimeType?: string;
  dataUrl?: string;
  data?: string;
}

export interface WorkerSessionInfo {
  localId: string;
  sessionId?: string;
  title?: string;
  busy: boolean;
  pendingPermission: boolean;
  status: WorkerSlotStatus;
  queueDepth: number;
  notifyMode?: WorkerNotifyMode;
  notifyEnabled?: boolean;
  notifyPending?: boolean;
  usage?: TurnUsage;
  usageDisplay?: UsageDisplay;
}

export interface WorkerWriteRecord {
  path: string;
  at: number;
  localId?: string;
}

export interface WorkerModelInfo {
  modelId: string;
  name?: string;
}

/** agent 斜杠命令（available_commands_update 捕获）。 */
export interface AgentCommandInfo {
  name: string;
  description?: string;
}

export interface WorkerListItem {
  workerId: string;
  workspaceId: string;
  label: string;
  agentName: string;
  duty: WorkerDutyId;
  /** worker（duty 池）| hub（专属 Primary 会话，不参与 duty 池）。 */
  role?: 'worker' | 'hub';
  canWrite: boolean;
  status: WorkerSlotStatus;
  busy: boolean;
  pendingPermission: boolean;
  lastActiveAt?: number;
  sessionCount: number;
  activeLocalId?: string;
  activeSessionId?: string;
  cwd?: string;
  modelId?: string;
  availableModels?: WorkerModelInfo[];
  /** agent 斜杠命令（session/update available_commands_update 捕获）。 */
  availableCommands?: AgentCommandInfo[];
  writtenFiles?: WorkerWriteRecord[];
  notifyMode?: WorkerNotifyMode;
  notifyEnabled?: boolean;
  notifyPending?: boolean;
  pid?: number;
  processStartTime?: number;
}

/** 快照里带 messages 的 worker 条目（仅订阅选中者携带 messages）。 */
export interface WorkerUiEntry extends WorkerListItem {
  sessions: WorkerSessionInfo[];
  messages?: WorkerMessageRecord[];
  messagesRevision?: number;
  messagesOmitted?: boolean;
  messagesUnchanged?: boolean;
  messagesTruncated?: boolean;
  lastError?: string;
}

export interface WorkerDutyInfo {
  id: string;
  label: string;
  labelZh: string;
  canWrite: boolean;
  summary: string;
  isDefault: boolean;
}

export interface SubagentSpectatorUi {
  id: string;
  label: string;
  status: string;
  startedAt: number;
  toolLineId: string;
  toolCallId?: string;
  messages: WorkerMessageRecord[];
  messagesTruncated?: boolean;
}

export interface WorkflowStepRun {
  id: string;
  duty: string;
  label?: string;
  status: string;
  skippedReason?: string;
  exportPath?: string;
  lastError?: string;
}

export interface WorkflowEventRecord {
  at: number;
  kind: string;
  message: string;
}

export interface WorkflowPauseInfo {
  kind: string;
  message?: string;
}

export interface WorkflowRun {
  runId: string;
  workflowId: string;
  name: string;
  status: WorkflowRunStatus;
  steps: WorkflowStepRun[];
  events: WorkflowEventRecord[];
  currentPhase?: string;
  reportPath?: string;
  lastError?: string;
  result?: unknown;
  pause?: WorkflowPauseInfo;
  // 面板渲染辅助字段（服务端可能附带；缺省时面板本地计时）。
  startedAt?: number;
  finishedAt?: number;
}

export interface WorkflowListItem {
  workflowId: string;
  workspaceId: string;
  name: string;
  description?: string;
  builtin: boolean;
  scriptFile?: string;
  storage?: WorkflowStorage;
  dirty: boolean;
  runStatus?: string;
  updatedAt: number;
  // 由 workflow/state 帧或快照补充的运行态。
  run?: WorkflowRun;
  lastError?: string;
  reportPath?: string;
}

export interface WorkflowScriptCatalogEntry {
  scriptFile: string;
  stem: string;
  storage: WorkflowStorage;
  updatedAt: number;
}

export interface WorkflowDiagnosticsInfo {
  ok: boolean;
  error?: string;
  name?: string;
  description?: string;
}

/** B14：run 历史条目（前端按 workflowId 保留最近 5 次终态摘要）。 */
export interface WfRunSummary {
  runId: string;
  status: WorkflowRunStatus;
  name: string;
  startedAt?: number;
  finishedAt?: number;
  lastError?: string;
  reportPath?: string;
  /** 步骤总数（终态快照）。 */
  steps: number;
}

/** B15：设置弹窗 Server 区只读配置（server.config）。 */
export interface ServerConfigInfo {
  configDir: string;
  port: number;
  host: string;
  maxWorkers: number;
  maxAgentProcesses: number;
  themePacksDir: string;
  dirtyFilePolicy: string;
  runtimeJson: string;
}

export interface AgentNameEntry {
  name: string;
  displayName?: string;
  virtual?: boolean;
}

export interface WorkspaceInfo {
  workspaceId: string;
  workspacePath: string;
  name: string;
  online: boolean;
  registeredAt: number;
  lastHeartbeat: number;
  capabilities: string[];
  contextWindow?: number;
  pluginPid?: number;
  virtualAgents: AgentNameEntry[];
}

export interface WorkerUiConfig {
  maxWorkers: number;
  maxAgentProcesses: number;
  enabled: boolean;
}

export interface PermissionOptionInfo {
  id: string;
  label: string;
}

export interface PendingPermissionInfo {
  workspaceId: string;
  workerId: string;
  localId?: string;
  requestId: string;
  toolName: string;
  description: string;
  options: PermissionOptionInfo[];
}

export interface PendingConfirmInfo {
  workspaceId: string;
  workerId: string;
  requestId: string;
  kind: string;
  path: string;
}

export interface ElicitationSchemaProperty {
  type?: string;
  title?: string;
  description?: string;
  enum?: string[];
  default?: unknown;
  minimum?: number;
  maximum?: number;
}

export interface ElicitationSchema {
  type?: string;
  properties?: Record<string, ElicitationSchemaProperty>;
  required?: string[];
  [key: string]: unknown;
}

export interface PendingElicitationInfo {
  workspaceId: string;
  requestId: string;
  mode: 'form' | 'url';
  message?: string;
  schema?: ElicitationSchema;
  url?: string;
}

/** plan 审批（ExitPlanMode 语义）：agent 提出计划后等用户 approve/reject/edit。 */
export interface PendingPlanInfo {
  workspaceId: string;
  workerId: string;
  localId?: string;
  requestId: string;
  planText: string;
}

/** open_diff 行级 diff 响应（A3：磁盘 vs agent 改动前基线）。 */
export interface FileDiffLine {
  type: 'ctx' | 'add' | 'del';
  text: string;
}

export interface FileDiffHunk {
  lines: FileDiffLine[];
}

export interface FileDiffResult {
  path: string;
  exists?: boolean;
  hasBaseline?: boolean;
  added?: number;
  removed?: number;
  hunks?: FileDiffHunk[];
  opened?: boolean;
}

/** 完成通知（NotifyInbox WorkerCompletionNotice 同构，camelCase）。 */
export interface WorkerCompletionNotice {
  seq: number;
  workspaceId: string;
  workerId: string;
  localId?: string;
  duty: string;
  label?: string;
  status: string;
  ok: boolean;
  lastError?: string;
  exportPath?: string;
  assistantText?: string;
  writtenFiles?: string[];
  chain?: string;
  nextHop?: string;
  finishedAt: number;
  text?: string;
}

/** notifications.poll 响应。 */
export interface NotificationsPollResult {
  notices: WorkerCompletionNotice[];
  nextSeq: number;
  enabled: boolean;
}

export interface PendingInteractions {
  permissions: PendingPermissionInfo[];
  confirms: PendingConfirmInfo[];
  elicitations: PendingElicitationInfo[];
  plans: PendingPlanInfo[];
}

/** GET /api/state 全量快照（§8.2）。 */
export interface WorkerUiSnapshot {
  serverVersion: string;
  stateSeq: number;
  workspaces: WorkspaceInfo[];
  workers: WorkerUiEntry[];
  spectators: SubagentSpectatorUi[];
  uiPumpEnabled: boolean;
  primaryCreateLocked: boolean;
  config: WorkerUiConfig;
  agentNames: AgentNameEntry[];
  contextWindow?: number;
  duties: WorkerDutyInfo[];
  defaultDuty: string;
  pendingPermissionCount: number;
  workflows: WorkflowListItem[];
  workflowScripts: WorkflowScriptCatalogEntry[];
  pending: PendingInteractions;
}

/** worker/metrics 帧（2s 节流，仅订阅者）。 */
export interface WorkerMetrics {
  workerId: string;
  pid?: number;
  cpuPercent?: number;
  memBytes?: number;
  uptime?: number;
  /** 客户端接收时间（本地补齐，用于微标渲染）。 */
  at?: number;
}

/** workers.sessions.list 条目（宽松形状：不同 agent 字段有差异）。 */
export interface SessionListEntry {
  sessionId: string;
  title?: string;
  updatedAt?: number;
  modifiedAt?: number;
  createdAt?: number;
  [key: string]: unknown;
}

export interface SessionListResult {
  entries: SessionListEntry[];
  activeId?: string;
  hasMore: boolean;
  nextCursor?: string;
  /** false = agent 无会话列表能力；缺省/true = 支持（可为空）。 */
  supported?: boolean;
}

/** send 的普通回执（panel 异步通道）。 */
export interface WorkerSendData {
  workerId: string;
  localId: string;
  sessionId?: string;
  reused?: boolean;
  delivered?: boolean;
  queued?: boolean;
  timedOut?: boolean;
  exportPath?: string;
  resultText?: string;
  assistantText?: string;
  hint?: string;
}

/** B3：附件图片（ACP image content block 同构；data 为 base64，或 dataUrl）。 */
export interface AttachImage {
  data?: string;
  dataUrl?: string;
  mimeType: string;
}

/** workspaces.files 返回（B3 @ 引用数据源）。 */
export interface WorkspaceFilesResult {
  workspaceId: string;
  root: string;
  files: string[];
}

/** fs.list_dir 返回（添加工作区「浏览」目录窗）。 */
export interface DirListEntry {
  name: string;
  path: string;
  isDir: boolean;
}

export interface DirListResult {
  path: string;
  parent: string | null;
  isRoots: boolean;
  entries: DirListEntry[];
}
