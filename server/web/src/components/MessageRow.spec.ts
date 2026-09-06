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
  // 真实最小转义：恒等 mock 会让「转义后 == 原文」，XSS 回归测试假绿
  escapeHtml: (s: string) =>
    s.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;'),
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

describe('MessageRow 工具详情 v-html 转义（XSS 回归）', () => {
  const malicious = '<img src=x onerror="alert(1)"><script>alert(2)</script>';

  function toolRecord(label: string): WorkerMessageRecord {
    return {
      id: 't1',
      role: 'assistant',
      kind: 'tool',
      text: '',
      at: Date.now(),
      status: 'completed',
      label,
      detailSections: [{ label: 'output', body: malicious }],
    } as unknown as WorkerMessageRecord;
  }

  it('非 diff 详情段不注入原始 HTML', async () => {
    const wrapper = mount(MessageRow, { props: { record: toolRecord('fetch') } });
    await wrapper.find('.tool-head').trigger('click');
    const body = wrapper.find('.tool-sec-body');
    expect(body.exists()).toBe(true);
    expect(body.element.innerHTML).not.toContain('<img');
    expect(body.element.innerHTML).not.toContain('<script');
    expect(body.element.innerHTML).toContain('&lt;img');
    wrapper.unmount();
  });

  it('diff 详情段同样逐行转义', async () => {
    const wrapper = mount(MessageRow, { props: { record: toolRecord('patch') } });
    await wrapper.find('.tool-head').trigger('click');
    const body = wrapper.find('.tool-sec-body');
    expect(body.exists()).toBe(true);
    expect(body.element.innerHTML).not.toContain('<img');
    expect(body.element.innerHTML).not.toContain('<script');
    expect(body.element.innerHTML).toContain('&lt;img');
    wrapper.unmount();
  });
});
