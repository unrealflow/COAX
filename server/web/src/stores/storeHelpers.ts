import { rpc } from '../api/rpc';
import { store, selectedWorker, toastError } from './store';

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
