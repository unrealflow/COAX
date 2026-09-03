// 会话导出（Primary export-session 同构）：workers.export_session 的 markdown 正文。

import type { WorkerMessageRecord } from '../api/types';
import { roleLabel } from './format';

function pad(n: number): string {
  return String(n).padStart(2, '0');
}

export function buildExportFilename(agentName: string): string {
  const safe = (agentName || 'agent').replace(/[^\w.-]+/g, '_').replace(/^_+|_+$/g, '') || 'agent';
  const now = new Date();
  const stamp =
    now.getFullYear() + pad(now.getMonth() + 1) + pad(now.getDate()) + '-' +
    pad(now.getHours()) + pad(now.getMinutes()) + pad(now.getSeconds());
  return `${safe}-export-session_-${stamp}.md`;
}

/** 把当前转录渲染为 markdown（tool/thought 压缩为行，user/assistant 保留原文）。 */
export function buildSessionMarkdown(
  agentName: string,
  messages: WorkerMessageRecord[],
  sessionId: string,
): string {
  const now = new Date();
  const lines: string[] = [
    '---',
    `session_id: ${sessionId || 'current'}`,
    `exported_at: ${now.toISOString()}`,
    `agent: ${agentName}`,
    `message_count: ${messages.length}`,
    '---',
    '',
    `# ${agentName.charAt(0).toUpperCase() + agentName.slice(1)} Session Export`,
    '',
  ];
  for (const m of messages) {
    const label = roleLabel(m);
    if (m.kind === 'tool') {
      const bits = ['[tool]', m.label || m.toolKind || ''];
      if (m.path) bits.push(m.path);
      if (m.status) bits.push(`(${m.status})`);
      lines.push(`- ${bits.filter(Boolean).join(' ')}`);
      continue;
    }
    lines.push('', `## ${label}`, '');
    const text = String(m.text ?? '').trim();
    if (m.kind === 'thought') {
      lines.push('> ' + text.split('\n').join('\n> '));
    } else if (text) {
      lines.push(text);
    } else if (m.detail) {
      lines.push('`' + m.detail + '`');
    }
  }
  lines.push('');
  return lines.join('\n');
}
