// ─────────────────────────────────────────────────────────────────────────────
// unary RPC 客户端（设计文档 §8.1/§8.2）：POST /api/<method>，Bearer token，
// 响应信封 {ok:true,result} | {ok:false,error:{code,message}}。
// 载体错误才用 HTTP 4xx/5xx——两种形态都归一为 RpcError。
// ─────────────────────────────────────────────────────────────────────────────

import { getToken } from './token';

export class RpcError extends Error {
  readonly code: string;
  constructor(code: string, message: string) {
    super(message);
    this.name = 'RpcError';
    this.code = code;
  }
}

interface RpcEnvelope<T> {
  ok: boolean;
  result?: T;
  error?: { code: string; message: string };
}

/** 业务错误（.error.code 有值）应作为可预期的分支处理（如 WORKER_BUSY）。 */
export function isRpcError(e: unknown, ...codes: string[]): e is RpcError {
  if (!(e instanceof RpcError)) return false;
  return codes.length === 0 || codes.includes(e.code);
}

/** FE-25：默认请求超时（网络挂起时 busy 状态永久 pending 的保护）。 */
const RPC_TIMEOUT_MS = 20_000;
/** 已知慢方法豁免（长轮询 / 大导出按需加入）。 */
const NO_TIMEOUT_METHODS = new Set<string>([]);

export async function rpc<T = unknown>(method: string, params?: unknown): Promise<T> {
  let res: Response;
  try {
    res = await fetch(`/api/${method}`, {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        Authorization: `Bearer ${getToken()}`,
      },
      body: JSON.stringify(params ?? {}),
      signal: NO_TIMEOUT_METHODS.has(method) ? undefined : AbortSignal.timeout(RPC_TIMEOUT_MS),
    });
  } catch (cause) {
    if (cause instanceof DOMException && cause.name === 'TimeoutError') {
      throw new RpcError('TIMEOUT', `请求超时（${RPC_TIMEOUT_MS / 1000}s）：/api/${method}`);
    }
    throw new RpcError('NETWORK', `网络请求失败：${String(cause)}`);
  }

  let body: RpcEnvelope<T> | null = null;
  try {
    body = (await res.json()) as RpcEnvelope<T>;
  } catch {
    body = null;
  }

  if (body && typeof body === 'object' && 'ok' in body) {
    if (body.ok) return body.result as T;
    throw new RpcError(body.error?.code || 'INTERNAL', body.error?.message || '未知业务错误');
  }
  // 非 JSON / 缺信封：按 HTTP 状态归一（dsh 语义——载体错误用 4xx/5xx）。
  const code = res.status === 401 || res.status === 403 ? 'UNAUTHORIZED' : 'INTERNAL';
  throw new RpcError(code, `HTTP ${res.status} ${res.statusText || ''}`.trim());
}

export async function rpcOk(method: string, params?: unknown): Promise<void> {
  await rpc(method, params);
}
