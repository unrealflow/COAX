// ─────────────────────────────────────────────────────────────────────────────
// SSE 下行客户端（设计文档 §8.1/§8.5）。
//
// 收敛时序（防 refetch 与帧竞态）：
//   ① 先开 EventSource 并【缓冲】收到的帧
//   ② POST /api/state 返回 stateSeq（由 getState 回调负责拉取并应用快照）
//   ③ 应用 state
//   ④ 丢弃缓冲中 seq <= stateSeq 的帧（无 id 的帧视为不可丢弃，顺序应用）
//   ⑤ 顺序应用其余帧，随后进入实时模式
//
// 重连：指数退避 500ms×2^n + 抖动，上限 10s；重连成功 = 重开流 + 全量 refetch
//（重新走收敛时序）。UI 只有 connected / reconnecting 两态。
// ─────────────────────────────────────────────────────────────────────────────

import { getToken } from './token';

export interface SseFrame {
  /** SSE id: 行（十进制 seq）；无 id 时为 null（不可丢弃）。 */
  seq: number | null;
  event: string;
  data: unknown;
}

export type SseStatus = 'connected' | 'reconnecting';

export interface SseClientOptions {
  /** 拉取全量快照并应用；返回应用后的 stateSeq。 */
  getState: () => Promise<number>;
  /** 帧处理器（收敛完成后逐帧调用；缓冲回放也走这里）。 */
  onFrame: (frame: SseFrame) => void;
  /** 连接状态变化（connected / reconnecting）。 */
  onStatus: (status: SseStatus) => void;
  /** 首个收敛周期完成（含 workers.select 恢复等收尾由调用方处理）。 */
  onReady?: () => void;
}

const RETRY_BASE_MS = 500;
const RETRY_CAP_MS = 10_000;

export interface SseClient {
  close(): void;
}

export function connectSse(opts: SseClientOptions): SseClient {
  let es: EventSource | null = null;
  let closed = false;
  let attempt = 0;
  let buffering = false;
  let buffer: SseFrame[] = [];
  let retryTimer: number | null = null;
  let generation = 0; // 会话代数：旧连接的回调全部作废

  function delayForRetry(): number {
    const exp = RETRY_BASE_MS * 2 ** Math.min(attempt, 10);
    const jitter = Math.random() * 250;
    return Math.min(RETRY_CAP_MS, exp) + jitter;
  }

  function scheduleReconnect(): void {
    if (closed || retryTimer !== null) return;
    attempt += 1;
    opts.onStatus('reconnecting');
    retryTimer = window.setTimeout(() => {
      retryTimer = null;
      void cycle();
    }, delayForRetry());
  }

  // FE-27：页面重新可见 / 网络恢复时立即重连（笔记本唤醒不必等 EventSource 自行超时）。
  function onWake(): void {
    if (closed || es) return;
    if (retryTimer !== null) {
      window.clearTimeout(retryTimer);
      retryTimer = null;
    }
    void cycle();
  }
  const onVisibility = (): void => {
    if (document.visibilityState === 'visible') onWake();
  };
  document.addEventListener('visibilitychange', onVisibility);
  window.addEventListener('online', onWake);

  function handleRawEvent(ev: MessageEvent): void {
    let data: unknown = null;
    try {
      data = ev.data ? JSON.parse(ev.data as string) : null;
    } catch {
      data = null;
    }
    const seqRaw = ev.lastEventId;
    const seq = seqRaw && /^\d+$/.test(seqRaw) ? Number(seqRaw) : null;
    const frame: SseFrame = { seq, event: ev.type || 'message', data };
    if (buffering) {
      buffer.push(frame);
      return;
    }
    opts.onFrame(frame);
  }

  function openEventSource(): Promise<void> {
    return new Promise((resolve, reject) => {
      const gen = generation;
      const source = new EventSource(`/api/events?access_token=${encodeURIComponent(getToken())}`);
      es = source;
      let opened = false;
      source.onopen = () => {
        if (gen !== generation) return;
        opened = true;
        resolve();
      };
      source.onerror = () => {
        if (gen !== generation) return;
        source.close();
        if (es === source) es = null;
        if (!opened) reject(new Error('sse open failed'));
        else scheduleReconnect();
      };
      // EventSource 对任意命名 event 都派发 message 兜底；显式监听具名事件。
      // 用 addEventListener('*') 不可行——逐个注册 §8.3 帧名。
      // 注意：EventSource 的 onmessage 兜底只对【无 event: 字段】的帧触发，
      // 服务端具名帧（plan/*、notification/*、config/*）必须逐一在此注册，
      // 清单与 store.applyFrame 的 case 同源维护，漂移即静默失联。
      const EVENTS = [
        'hello',
        'workspace/changed',
        'worker/changed',
        'worker/removed',
        'worker/focus',
        'worker/messages',
        'worker/chunk',
        'worker/status',
        'worker/metrics',
        'permission/requested',
        'permission/resolved',
        'confirm/requested',
        'confirm/resolved',
        'elicitation/requested',
        'elicitation/resolved',
        'plan/requested',
        'plan/resolved',
        'notification/available',
        'notification/consumed',
        'config/changed',
        'workflow/changed',
        'workflow/script',
        'workflow/state',
        'workflow/focus',
        'workflow/diagnostics',
        'workflow/exported',
        'spectator/changed',
        'agents/changed',
        'log',
      ];
      for (const name of EVENTS) {
        source.addEventListener(name, (ev) => {
          if (gen !== generation) return;
          handleRawEvent(ev as MessageEvent);
        });
      }
      // 服务器未按具名 event 发送时的兜底（默认 message 事件）。
      source.onmessage = (ev) => {
        if (gen !== generation) return;
        handleRawEvent(ev);
      };
    });
  }

  async function cycle(): Promise<void> {
    if (closed) return;
    const gen = generation;
    buffering = true;
    buffer = [];
    try {
      await openEventSource();
      if (gen !== generation || closed) return;
      attempt = 0;
      opts.onStatus('connected');
      // ②③ 拉取并应用全量快照，得到 stateSeq。
      const stateSeq = await opts.getState();
      if (gen !== generation || closed) return;
      // ④⑤ 丢弃 seq <= stateSeq 的缓冲帧，顺序应用其余；随后解除缓冲。
      const pending = buffer;
      buffer = [];
      for (const frame of pending) {
        if (closed) return;
        if (frame.seq !== null && frame.seq <= stateSeq) continue;
        opts.onFrame(frame);
      }
      buffering = false;
      opts.onReady?.();
    } catch {
      if (gen !== generation || closed) return;
      buffering = false;
      buffer = [];
      if (es) {
        es.close();
        es = null;
      }
      scheduleReconnect();
    }
  }

  void cycle();

  return {
    close(): void {
      closed = true;
      generation += 1;
      document.removeEventListener('visibilitychange', onVisibility);
      window.removeEventListener('online', onWake);
      if (retryTimer !== null) {
        window.clearTimeout(retryTimer);
        retryTimer = null;
      }
      if (es) {
        es.close();
        es = null;
      }
    },
  };
}
