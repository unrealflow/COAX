<script setup lang="ts" src="./Composer.setup.ts"></script>
<template>
  <div class="composer">
    <!-- D11：排队逐条可见（摘要 + 单条 ✕；busy 结束后自动按序发送） -->
    <div v-if="queuedCount" class="queue-block">
      <div class="queue-head">
        <span class="queue-info">排队中 {{ queuedCount }} 条 · 运行结束自动发送</span>
        <button type="button" class="queue-act" :disabled="props.worker.busy" @click="flushPendingQueue(props.worker.workerId)">
          立即发送
        </button>
        <button type="button" class="queue-act" @click="queued.forEach((x) => cancelPendingText(props.worker.workerId, x.id))">
          全部取消
        </button>
      </div>
      <div class="queue-list">
        <div v-for="q in queued" :key="q.id" class="queue-item" :class="{ editing: editingQueueId === q.id }">
          <input
            v-if="editingQueueId === q.id"
            v-model="editingQueueText"
            type="text"
            class="queue-item-edit"
            @keydown="onQueueEditKey"
            @blur="saveQueueEdit"
          />
          <span
            v-else
            class="queue-item-text"
            :title="q.text || '（图片）· 点击编辑'"
            @click="startQueueEdit(q)"
          >{{ q.text || '（图片）' }}</span>
          <button
            type="button"
            class="queue-item-x"
            title="移除这条排队消息"
            @click.stop="cancelPendingText(props.worker.workerId, q.id); cancelQueueEdit()"
          >
            <svg width="11" height="11" viewBox="0 0 16 16" aria-hidden="true">
              <path d="M4 4l8 8M12 4l-8 8" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" />
            </svg>
          </button>
        </div>
      </div>
    </div>
    <div
      class="composer-shell"
      :class="{ dragging }"
      data-ds-part="composer"
      @mousedown="onShellMousedown"
      @dragover="onDragOver"
      @dragleave="onDragLeave"
      @drop="onDrop"
    >
      <!-- B3：附件缩略图条（点击 lightbox，× 移除） -->
      <div v-if="images.length" class="attach-strip">
        <div v-for="(img, i) in images" :key="i" class="attach-thumb">
          <img :src="img.dataUrl" alt="附件预览" @click="lightbox = img.dataUrl ?? null" />
          <button type="button" class="thumb-x" title="移除附件" @click="removeImage(i)">
            <svg width="12" height="12" viewBox="0 0 16 16" aria-hidden="true">
              <path d="M4 4l8 8M12 4l-8 8" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" />
            </svg>
          </button>
        </div>
      </div>
      <div v-else-if="dragging" class="attach-strip">
        <div class="drop-hint">松开以添加图片</div>
      </div>
      <!-- B3：@ 文件引用 picker -->
      <div v-if="atOpen" class="at-picker" data-ds-part="at-picker">
        <div v-if="!atFiles.length" class="at-empty">无匹配文件</div>
        <button
          v-for="(f, i) in atFiles"
          :key="f"
          type="button"
          class="at-item"
          :class="{ active: i === atIndex }"
          @mousedown="onAtPick($event, f)"
        >
          <svg width="13" height="13" viewBox="0 0 16 16" fill="none" aria-hidden="true">
            <path d="M2 3.5h4l1.5 2H14v7H2z" stroke="currentColor" stroke-width="1.3" stroke-linejoin="round" />
          </svg>
          <span class="at-path">{{ f }}</span>
          <span class="at-name">{{ pathBasename(f) }}</span>
        </button>
      </div>
      <textarea
        ref="ta"
        v-model="text"
        rows="2"
        class="composer-input"
        placeholder="发送消息…（@ 引用文件，粘贴/拖拽图片）"
        @keydown="onKeydown"
        @input="syncAtState"
        @click="syncAtState"
        @paste="onPaste"
      ></textarea>
      <div class="composer-toolbar">
        <!-- B3：附件按钮（+ 只读锁） -->
        <button type="button" class="tool-btn" title="添加图片（粘贴 / 拖拽亦可）" @click="onPickFiles">
          <svg width="16" height="16" viewBox="0 0 16 16" fill="none" aria-hidden="true">
            <path d="M6 5.5 2 9.75a3.2 3.2 0 0 0 4.5 4.5l6.5-6.5a2.1 2.1 0 0 0-3-3L4 9.75" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" />
          </svg>
        </button>
        <input
          ref="fileInput"
          type="file"
          accept="image/*"
          multiple
          class="file-input"
          @change="onFileChange"
        />
        <span
          v-if="!worker.canWrite"
          class="readonly-chip"
          title="该 Worker 为只读职责（duty 不可写）"
        >
          <svg width="12" height="12" viewBox="0 0 16 16" fill="none" aria-hidden="true">
            <rect x="3.5" y="7" width="9" height="6.5" rx="1.5" stroke="currentColor" stroke-width="1.4" />
            <path d="M5.5 7V5.5a2.5 2.5 0 0 1 5 0V7" stroke="currentColor" stroke-width="1.4" />
          </svg>
          <span>只读</span>
        </span>
        <span class="spacer"></span>
        <UsageDonut :worker="worker" />
        <!-- T7：发送 ⇄ 停止同格交叉淡切（单按钮双 icon 叠放，150ms opacity+scale） -->
        <button
          type="button"
          class="send-btn"
          :class="{ busy: worker.busy }"
          :disabled="!worker.busy && !canSend"
          :title="worker.busy ? 'Stop（取消当前回合）· Ctrl+Shift+W' : '发送（Enter / Ctrl+Enter）'"
          :aria-label="worker.busy ? '停止当前回合' : '发送消息'"
          @click="onSendClick"
        >
          <span class="send-icons" aria-hidden="true">
            <svg class="icon-send" width="16" height="16" viewBox="0 0 16 16" fill="none">
              <path d="M8 12.75V3.25M4.5 6.75 8 3.25l3.5 3.5" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" />
            </svg>
            <svg class="icon-stop" width="14" height="14" viewBox="0 0 16 16">
              <rect x="4" y="4" width="8" height="8" rx="1.5" fill="currentColor" />
            </svg>
          </span>
        </button>
      </div>
    </div>
    <!-- B3：lightbox（点击遮罩关闭） -->
    <div v-if="lightbox" class="lightbox" @click.self="lightbox = null">
      <img :src="lightbox" alt="图片预览" />
    </div>
  </div>
</template>
