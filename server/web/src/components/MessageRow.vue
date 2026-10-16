<script setup lang="ts">
import './MessageRow.styles.css';
import type { WorkerMessageRecord } from '../api/types';
import { useMessageRow } from './messageRowSetup';

const props = defineProps<{
  record: WorkerMessageRecord;
  streaming?: boolean;
  isLastUser?: boolean;
  isTurnEnd?: boolean;
  readonly?: boolean;
  retryText?: string;
}>();

const {
  expanded,
  planFeedback,
  planText,
  dutyFold,
  mdHtml,
  thoughtTitle,
  thoughtPreview,
  isTool,
  toolExpandable,
  toolActionable,
  toolStatusCls,
  chatStatusAttr,
  statusIconComp,
  secKind,
  copiedSec,
  kindCls,
  sysLabel,
  isUser,
  isPrimaryInject,
  planPending,
  planState,
  planStateLabel,
  planItems,
  planCountLabel,
  onRetry,
  diffHtml,
  isDiffSection,
  onOpenPath,
  copied,
  moreOpen,
  onMoreClick,
  onFork,
  onDelete,
  editing,
  editText,
  editBusy,
  imgLightbox,
  recordImages,
  startEdit,
  cancelEdit,
  turnUsageLine,
  quoteSel,
  onMsgMouseUp,
  applyQuote,
  ToolIcon,
  Brain,
  ChevronRight,
  toolStatusText,
  copyDetail,
  renderMarkdown,
  planApprove,
  planReject,
  planSubmitFeedback,
  submitEdit,
  copyMessage,
  fmtFull,
  fmtRelative
} = useMessageRow(props);
</script>


<template>
  <!-- tool 脊柱行（ChatACP webview-next spine：26px 轨+珠 / 主列 / 40px 状态列） -->
  <div
    v-if="isTool"
    class="tool-row wcs-kind spine-row"
    :class="[kindCls, { 'is-open': expanded, openable: toolExpandable, 'tool-row--action': toolActionable }]"
    :data-kind="record.toolKind || ''"
    :data-status="chatStatusAttr"
  >
    <div class="spine-gut">
      <span class="spine-bead">
        <ToolIcon :kind="record.toolKind" />
      </span>
    </div>
    <div class="spine-main">
      <button
        type="button"
        class="tool-summary tool-head"
        :title="toolActionable ? `在编辑器打开：${record.path}` : (record.path || undefined)"
        @click="toolExpandable ? (expanded = !expanded) : toolActionable ? onOpenPath() : undefined"
      >
        <span class="tool-label">{{ record.label || record.toolKind || 'tool' }}</span>
        <span v-if="toolExpandable" class="tool-chevron chev" aria-hidden="true">
          <ChevronRight :size="11" :stroke-width="2.2" />
        </span>
      </button>
      <div v-if="expanded && toolExpandable" class="tool-detail">
        <div v-if="record.detail && !(record.detailSections || []).length" class="tool-detail-line">{{ record.detail }}</div>
        <div v-for="(sec, i) in record.detailSections || []" :key="i" class="tool-sec" :data-kind="secKind(sec)">
          <div v-if="sec.label" class="tool-sec-label">{{ sec.label }}</div>
          <div v-for="f in sec.fields || []" :key="f.key" class="detail-field">
            <span class="field-key">{{ f.key }}</span>
            <span class="field-val" :class="{ mono: f.mono }">{{ f.value }}</span>
          </div>
          <div v-if="sec.body" class="detail-body-wrap">
            <pre class="tool-sec-body wcs-mono" :class="{ 'is-diff': isDiffSection(sec) }" v-html="diffHtml(sec.body, sec.label || '')"></pre>
            <button
              type="button"
              class="detail-copy"
              :class="{ copied: copiedSec === i }"
              :title="copiedSec === i ? '已复制' : '复制输出'"
              aria-label="复制输出"
              @click="copyDetail(sec.body, i)"
            >
              <svg v-if="copiedSec === i" width="11" height="11" viewBox="0 0 16 16" fill="none" aria-hidden="true"><path d="M3.5 8.5l3 3 6-6.5" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"/></svg>
              <svg v-else width="11" height="11" viewBox="0 0 16 16" fill="none" aria-hidden="true"><rect x="5.5" y="5.5" width="8" height="8" rx="1.5" stroke="currentColor" stroke-width="1.4"/><path d="M10.5 5.5v-2a1 1 0 0 0-1-1h-6a1 1 0 0 0-1 1v6a1 1 0 0 0 1 1h2" stroke="currentColor" stroke-width="1.4"/></svg>
            </button>
          </div>
        </div>
      </div>
    </div>
    <div class="spine-status">
      <span class="tool-status" :class="toolStatusCls" :title="record.status || undefined">
        <component :is="statusIconComp" v-if="statusIconComp" :size="12" :stroke-width="2.1" class="tool-status-spin" />
        <template v-else>{{ toolStatusText(record.status) }}</template>
      </span>
    </div>
  </div>

  <!-- thought 脊柱行（ChatACP ThoughtRow：Thinking/Thought for · mono 预览） -->
  <div v-else-if="record.kind === 'thought'" class="thought-row spine-row" :class="{ streaming }">
    <div class="spine-gut">
      <span class="spine-bead" :class="{ 'is-run': streaming }">
        <Brain :size="11" :stroke-width="1.9" aria-hidden="true" />
      </span>
    </div>
    <div class="spine-main">
      <button type="button" class="thought-head" :aria-expanded="expanded" @click="expanded = !expanded">
        <span class="thought-title">{{ thoughtTitle }}</span>
        <span v-if="!expanded" class="thought-preview">{{ thoughtPreview }}</span>
        <span class="tool-chevron chev" aria-hidden="true">
          <ChevronRight :size="11" :stroke-width="2.2" />
        </span>
      </button>
      <div v-if="expanded" class="thought-body">{{ record.text }}</div>
    </div>
    <div class="spine-status" />
  </div>

  <!-- error 行：12px 容器 + 浅红底 + 重试（回填上一条 user 消息，不自动发送） -->
  <div v-else-if="record.kind === 'error'" class="error-row">
    <span class="error-tag">ERROR</span>
    <pre class="error-body">{{ record.text }}</pre>
    <button v-if="retryText && !readonly" type="button" class="error-retry" title="把上一条消息填回输入框（不自动发送）" @click="onRetry">
      重试
    </button>
  </div>

  <!-- plan 行：进度清单（对齐 ChatACP planUpdate）；审批按钮仅在存在 plan/requested pending 时出现 -->
  <div v-else-if="record.kind === 'plan'" class="plan-row" :class="`plan-${planState}`">
    <div class="plan-head">
      Plan
      <span v-if="planCountLabel" class="plan-count">{{ planCountLabel }}</span>
      <span v-if="planState !== 'idle'" class="plan-badge" :class="`plan-badge-${planState}`">
        {{ planStateLabel }}
      </span>
    </div>
    <ul v-if="planItems" class="plan-list">
      <li v-for="(item, i) in planItems" :key="i" class="plan-item" :class="`plan-${item.state}`" :data-state="item.state">
        <span class="plan-check" :class="`plan-check-${item.state}`" aria-hidden="true"></span>
        <span class="plan-text">{{ item.text }}</span>
      </li>
    </ul>
    <div v-else class="wcs-md plan-body" ref="mdRoot" v-html="renderMarkdown(record.text)"></div>
    <div v-if="planState === 'requested' && planPending" class="plan-actions">
      <button type="button" class="plan-btn primary" @click="planApprove">批准</button>
      <button type="button" class="plan-btn" @click="planFeedback = !planFeedback">
        {{ planFeedback ? '收起反馈' : '反馈 / 编辑' }}
      </button>
      <button type="button" class="plan-btn danger" @click="planReject">取消</button>
    </div>
    <div v-if="planFeedback" class="plan-feedback">
      <textarea
        v-model="planText"
        rows="3"
        placeholder="输入修改意见，发送给 agent 继续调整计划…"
        @keydown.enter.exact.prevent="planSubmitFeedback"
      ></textarea>
      <div class="plan-feedback-actions">
        <button type="button" class="plan-btn primary" :disabled="!planText.trim()" @click="planSubmitFeedback">
          发送意见
        </button>
        <button type="button" class="plan-btn" @click="planFeedback = false">收起</button>
      </div>
    </div>
  </div>

  <!-- message：user 右对齐 chip 气泡 / assistant 铺满无底 -->
  <div
    v-else
    class="msg"
    :class="[`role-${record.role || 'assistant'}`, `src-${record.source || 'panel'}`, { streaming }]"
    data-ds-part="message"
    @mouseup="onMsgMouseUp"
  >
    <!-- meta 行：角色标 / Primary 标签 + 操作条（时间/Copy/Edit/Fork/More，hover 显现；T10 只读隐藏） -->
    <div class="msg-meta" :class="{ right: isUser }">
      <span v-if="isUser && isPrimaryInject" class="msg-role inject">Primary</span>
      <span v-else-if="!isUser" class="msg-role">{{ sysLabel }}</span>
      <span v-if="isUser && record.at" class="msg-time" :title="fmtFull(record.at)">{{ fmtRelative(record.at) }}</span>
      <div v-if="!readonly" class="msg-actions" @click.stop>
        <span v-if="!isUser && record.at && !streaming" class="msg-time" :title="fmtFull(record.at)">{{ fmtRelative(record.at) }}</span>
        <button
          v-if="record.text"
          type="button"
          class="msg-act"
          :class="{ copied }"
          :title="copied ? '已复制' : '复制消息'"
          @click="copyMessage"
        >
          <svg v-if="copied" width="12" height="12" viewBox="0 0 16 16" fill="none" aria-hidden="true">
            <path d="M3.5 8.5l3 3 6-6.5" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" />
          </svg>
          <svg v-else width="12" height="12" viewBox="0 0 16 16" fill="none" aria-hidden="true">
            <rect x="5.5" y="5.5" width="8" height="8" rx="1.5" stroke="currentColor" stroke-width="1.4" />
            <path d="M10.5 5.5v-2a1 1 0 0 0-1-1h-6a1 1 0 0 0-1 1v6a1 1 0 0 0 1 1h2" stroke="currentColor" stroke-width="1.4" />
          </svg>
        </button>
        <button
          v-if="isUser && isLastUser && !streaming"
          type="button"
          class="msg-act"
          title="编辑并重放（回退后续内容）"
          @click="startEdit"
        >
          <svg width="12" height="12" viewBox="0 0 16 16" fill="none" aria-hidden="true">
            <path d="M11.3 2.7a1.4 1.4 0 0 1 2 2l-7.2 7.2-2.8.6.6-2.8 7.4-7z" stroke="currentColor" stroke-width="1.4" stroke-linejoin="round" />
          </svg>
        </button>
        <button
          v-if="!isUser"
          type="button"
          class="msg-act"
          title="分叉为新会话（复制到此消息的上下文）"
          @click="onFork"
        >
          <svg width="12" height="12" viewBox="0 0 16 16" fill="none" aria-hidden="true">
            <path d="M4 3v10M4 5.5h4a2 2 0 0 1 2 2V13" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" stroke-linejoin="round" />
          </svg>
        </button>
        <span class="msg-more">
          <button type="button" class="msg-act" title="更多操作" @click="onMoreClick">
            <svg width="12" height="12" viewBox="0 0 16 16" fill="none" aria-hidden="true">
              <circle cx="8" cy="3.5" r="1.1" fill="currentColor" />
              <circle cx="8" cy="8" r="1.1" fill="currentColor" />
              <circle cx="8" cy="12.5" r="1.1" fill="currentColor" />
            </svg>
          </button>
          <div v-if="moreOpen" class="msg-more-menu">
            <button type="button" class="msg-more-item danger" @click="onDelete">删除</button>
          </div>
        </span>
      </div>
      <!-- T10：只读模式无操作条，assistant 时间单独显示 -->
      <span
        v-else-if="!isUser && record.at && !streaming"
        class="msg-time"
        :title="fmtFull(record.at)"
      >{{ fmtRelative(record.at) }}</span>
    </div>
    <div v-if="isUser" class="msg-bubble">
      <template v-if="editing">
        <textarea
          v-model="editText"
          class="msg-edit"
          rows="4"
          placeholder="编辑消息…"
          @keydown.enter.exact.prevent="submitEdit"
          @keydown.esc="cancelEdit"
        ></textarea>
        <div class="msg-edit-hint">将回退此消息之后的内容，并以编辑文本重放</div>
        <div class="msg-edit-actions">
          <button type="button" class="msg-edit-btn primary" :disabled="editBusy || !editText.trim()" @click="submitEdit">
            {{ editBusy ? '重放中…' : '重放' }}
          </button>
          <button type="button" class="msg-edit-btn" @click="cancelEdit">取消</button>
        </div>
      </template>
      <template v-else>
        <div v-if="recordImages.length" class="msg-img-strip">
          <img
            v-for="(im, i) in recordImages"
            :key="i"
            :src="im.src"
            class="msg-img-thumb"
            alt="附件"
            @click="imgLightbox = im.src"
          />
        </div>
        <details v-if="dutyFold" class="duty-details">
          <summary>职责注入 prompt（已发给 agent）</summary>
          <pre>{{ dutyFold.head }}</pre>
        </details>
        <div v-if="mdHtml" ref="mdRoot" class="wcs-md" v-html="mdHtml"></div>
        <pre v-else-if="record.text" class="msg-plain">{{ dutyFold ? dutyFold.body : record.text }}</pre>
      </template>
    </div>
    <div v-else class="msg-body">
      <div v-if="mdHtml" ref="mdRoot" class="wcs-md" v-html="mdHtml"></div>
      <pre v-else class="msg-plain">{{ record.text }}</pre>
    </div>
    <div v-if="turnUsageLine" class="msg-turn-usage">{{ turnUsageLine }}</div>

    <button
      v-if="quoteSel"
      type="button"
      class="msg-quote-btn"
      :style="{ left: quoteSel.x + 'px', top: quoteSel.y + 'px' }"
      @mousedown.prevent
      @click="applyQuote"
    >引用</button>
    <Teleport to="body">
      <div v-if="imgLightbox" class="msg-lightbox" role="dialog" aria-modal="true" aria-label="图片预览" @click.self="imgLightbox = null">
        <img :src="imgLightbox" alt="图片预览" />
      </div>
    </Teleport>
  </div>
</template>

<style scoped>
.msg-quote-btn {
  position: fixed;
  z-index: 80;
  height: 28px;
  padding: 0 10px;
  border-radius: var(--wcs-specific-radius-btn);
  border: 1px solid var(--wcs-alias-line-strong);
  background: var(--wcs-specific-popover-bg);
  color: var(--wcs-alias-fg);
  font-size: var(--wcs-text-12);
  box-shadow: var(--wcs-alias-shadow-menu);
  cursor: pointer;
}
.msg-quote-btn:hover {
  background: var(--wcs-specific-row-hover);
}
</style>

