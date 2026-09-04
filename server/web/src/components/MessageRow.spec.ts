import { describe, it, expect, vi } from 'vitest';
import { mount } from '@vue/test-utils';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import MessageRow from './MessageRow.vue';
import type { WorkerMessageRecord } from '../api/types';

vi.mock('../stores/store', () => ({
  store: {
    selectedWorkerId: 'w1',
    pending: { plans: [] },
    lastTurnElapsedMs: {},
  },
  activeSessionOf: () => null,
  confirmModal: vi.fn(),
  deleteMessage: vi.fn(),
  findWorker: () => null,
  forkSession: vi.fn(),
  openFile: vi.fn(),
  respondPlan: vi.fn(),
  rewindMessage: vi.fn(),
  sendText: vi.fn(),
  toast: vi.fn(),
}));

vi.mock('../util/markdown', () => ({
  renderMarkdown: (t: string) => `<p>${t}</p>`,
  escapeHtml: (s: string) => s,
  enhanceMarkdown: vi.fn(),
}));

function assistantStreaming(): WorkerMessageRecord {
  return {
    id: 'm1',
    role: 'assistant',
    kind: 'message',
    text: '流式输出中的内容',
    at: Date.now(),
    status: 'completed',
  } as WorkerMessageRecord;
}

function userStreaming(): WorkerMessageRecord {
  return {
    id: 'm2',
    role: 'user',
    kind: 'message',
    text: '用户消息',
    at: Date.now(),
    status: 'completed',
  } as WorkerMessageRecord;
}

describe('MessageRow 输出消息无尾部光标闪烁', () => {
  it('assistant 流式消息不渲染 stream-caret 光标', () => {
    const wrapper = mount(MessageRow, {
      props: { record: assistantStreaming(), streaming: true },
    });
    expect(wrapper.find('.msg').exists()).toBe(true);
    expect(wrapper.find('.stream-caret').exists()).toBe(false);
    wrapper.unmount();
  });

  it('user 流式消息不渲染 stream-caret 光标', () => {
    const wrapper = mount(MessageRow, {
      props: { record: userStreaming(), streaming: true },
    });
    expect(wrapper.find('.msg-bubble').exists()).toBe(true);
    expect(wrapper.find('.stream-caret').exists()).toBe(false);
    wrapper.unmount();
  });

  it('样式文件中不存在 caret-blink 闪烁动画', () => {
    const css = readFileSync(join(process.cwd(), 'src/components/MessageRow.styles.css'), 'utf-8');
    expect(css).not.toMatch(/caret-blink/);
    expect(css).not.toMatch(/stream-caret/);
  });
});
