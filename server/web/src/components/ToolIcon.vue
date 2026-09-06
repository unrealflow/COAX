<script setup lang="ts">
// 工具 kind 图标（ChatACP Transcript TOOL_KIND_ICON 同款 lucide 集）：
// read→BookOpen / list→FolderOpen / search→Search / fetch→Globe /
// execute→Terminal / write·edit→FilePen / think→Brain / subagent→Bot / 默认→Wrench。
import { computed, type Component } from 'vue';
import { BookOpen, Bot, Brain, FilePen, FolderOpen, Globe, Search, Terminal, Wrench } from '@lucide/vue';

const props = defineProps<{ kind?: string | null }>();

const MAP: Record<string, Component> = {
  read: BookOpen,
  list: FolderOpen,
  search: Search,
  fetch: Globe,
  execute: Terminal,
  write: FilePen,
  think: Brain,
  subagent: Bot,
};

const comp = computed<Component>(() => {
  const k = String(props.kind || '').toLowerCase();
  if (/^read$/.test(k)) return MAP.read;
  if (/^(list|ls|glob|stat)$/.test(k)) return MAP.list;
  if (/^(search|grep|query)$/.test(k)) return MAP.search;
  if (/^(fetch|web|webfetch|websearch)$/.test(k)) return MAP.fetch;
  if (/^(exec|execute|bash|sh|shell|terminal|run|command|build|test)$/.test(k)) return MAP.execute;
  if (/^(edit|write|patch|multiedit|apply|create|delete|remove|rename|move)$/.test(k)) return MAP.write;
  if (/^think$/.test(k)) return MAP.think;
  if (/^(task|subagent|agent|dispatch|spawn)$/.test(k)) return MAP.subagent;
  return Wrench;
});
</script>

<template>
  <component :is="comp" :size="13" :stroke-width="1.9" aria-hidden="true" />
</template>
