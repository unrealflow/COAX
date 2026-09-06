// 工具状态 → 词汇表映射（图标本体已迁至 @lucide/vue 组件：ToolIcon.vue /
// MessageRow / ToolGroupRow 直接引用 lucide 图标，ChatACP ToolStatus 同款）。

/** ChatACP statusAttr 词汇表映射（completed/failed/running/cancelled）。 */
export function toolStatusIconKey(status: string | undefined | null): 'ok' | 'err' | 'run' | 'cancelled' | null {
  const s = String(status || '').toLowerCase();
  if (/^(completed|done|success|ok)$/.test(s)) return 'ok';
  if (/^(error|failed)$/.test(s)) return 'err';
  if (/^(pending|running|in_progress)$/.test(s)) return 'run';
  if (/^(cancelled|canceled|aborted)$/.test(s)) return 'cancelled';
  return null;
}
