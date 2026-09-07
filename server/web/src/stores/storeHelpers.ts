import { rpc } from '../api/rpc';
import { store, selectedWorker, toastError, toast, disposeConnection, boot } from './store';

/** R5-P0-2：自 store.r4 迁入（实现体；store.ts 同 PR 再 export）。 */
export function updatePendingText(workerId: string, id: number, text: string): void {
  const list = store.pendingQueue[workerId] ?? [];
  const idx = list.findIndex((x) => x.id === id);
  if (idx < 0) return;
  const trimmed = text.trim();
  const item = list[idx];
  if (!trimmed && !(item.images && item.images.length)) return;
  const next = [...list];
  next[idx] = { ...item, text: trimmed };
  store.pendingQueue = { ...store.pendingQueue, [workerId]: next };
}

/** R5-P0-2：自 store.r4 迁入。 */
export async function renameSessionTab(localId: string, title: string): Promise<void> {
  const w = selectedWorker();
  if (!w || !localId) return;
  const t = title.trim();
  if (!t) return;
  try {
    await rpc('workers.sessions.rename', { workerId: w.workerId, localId, title: t });
  } catch (e) {
    toastError(e, '重命名会话失败');
  }
}

/** R6-P0-1：磁盘历史重命名（Grok/DSH）。 */
export async function renameHistorySession(sessionId: string, title: string): Promise<boolean> {
  const w = selectedWorker();
  if (!w || !sessionId) return false;
  const t = title.trim();
  if (!t) return false;
  try {
    await rpc('workers.sessions.history.rename', { workerId: w.workerId, sessionId, title: t });
    toast('已重命名', 'ok');
    return true;
  } catch (e) {
    toastError(e, '重命名历史失败');
    return false;
  }
}

/** R6-P0-1：磁盘历史删除（Grok/DSH）。 */
export async function deleteHistorySession(sessionId: string): Promise<boolean> {
  const w = selectedWorker();
  if (!w || !sessionId) return false;
  try {
    await rpc('workers.sessions.history.delete', { workerId: w.workerId, sessionId });
    toast('已删除历史会话', 'ok');
    return true;
  } catch (e) {
    toastError(e, '删除历史失败');
    return false;
  }
}

/** R7：断开重连 — dispose + boot（门闸页与 conn-banner / 命令面板共用）。 */
export function reconnectServer(): void {
  store.bootFailed = false;
  store.booted = false;
  disposeConnection();
  boot();
}
