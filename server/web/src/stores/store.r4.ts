import { rpc } from '../api/rpc';
import { store, selectedWorker, toastError } from './store';

/**
 * R4-P0-1：更新排队消息文本（trim；空文本仅当仍有图片时允许）。
 */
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

/** R4-P0-3：重命名会话 Tab 标题。 */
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
