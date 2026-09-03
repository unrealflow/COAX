<script setup lang="ts">
// COAX 品牌 mark：三节点蜂群网络（几何无衬线，唯一点缀色 = 蜂蜜点）。
// variant：plain = currentColor 线框（chrome 内）；tile = 深底圆角块（lockup / favicon 同源）。
withDefaults(defineProps<{ size?: number; tile?: boolean }>(), { size: 20, tile: false });
</script>

<template>
  <svg
    :width="size"
    :height="size"
    viewBox="0 0 32 32"
    fill="none"
    aria-hidden="true"
    class="coax-mark"
    :class="{ tile }"
  >
    <rect v-if="tile" x="1.5" y="1.5" width="29" height="29" rx="7" class="tile-bg" />
    <g class="mark-g">
      <circle cx="11" cy="16" r="2.6" fill="currentColor" />
      <circle cx="21" cy="11" r="2.6" fill="currentColor" />
      <circle cx="21" cy="21" r="2.6" fill="currentColor" />
      <path d="M13.4 15l5.4-3.1M13.4 17l5.4 3.1" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" />
    </g>
    <!-- 唯一品牌点缀色：蜂蜜点（面积 ≤ lockup 4%） -->
    <circle cx="26.4" cy="5.6" r="2.1" class="honey-dot" />
  </svg>
</template>

<style scoped>
.coax-mark {
  display: inline-flex;
  flex: none;
  color: var(--wcs-alias-fg);
}
.coax-mark.tile {
  color: #f5f5f3;
}
.tile-bg {
  fill: #1f1f1e;
}
html[data-theme='light'] .tile-bg {
  fill: #1f1f1e;
}
.honey-dot {
  fill: #d29922;
}
</style>
