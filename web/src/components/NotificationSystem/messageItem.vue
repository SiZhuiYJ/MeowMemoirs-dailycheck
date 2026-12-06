<script setup lang="ts">
import { gsap } from "gsap";
import { onBeforeUnmount, onMounted, useTemplateRef } from "vue";
import type { CSSProperties } from "vue";
import type { NotificationMessage } from "./types";

interface Props {
  message: NotificationMessage;
  index: number;
}

const props = defineProps<Props>();

const emit = defineEmits<{
  remove: [id: number];
  setItemRef: [el: HTMLElement | null, id: number];
}>();

const itemElement = useTemplateRef("itemElement");
const messageSurfaceElement = useTemplateRef("messageSurfaceElement");

/**
 * 颜色语言：卡片保持中性色，语义色只出现在「左侧强调条 + 底部进度条」上。
 *
 * 旧版把调用方传的绿 / 红 / 黄 / 蓝直接铺满整块气泡，再按亮度决定文字深浅：
 * 大面积高饱和色 + 深色文字叠在一起会显脏（典型是警告的琥珀色配深色字）。
 * 现在大面积只留中性卡片色，调用方传的语义色退到 3px 细条上 —— 和 uni-app
 * 通知条一致，深浅主题都干净。
 */
const resolveAccent = (color?: string): string => {
  const value = (color || "").trim();
  if (value.startsWith("var(")) return value;

  const hex = value.replace("#", "");
  const normalized = /^[\da-f]{3}$/i.test(hex)
    ? hex
        .split("")
        .map((char) => char + char)
        .join("")
    : hex;

  return /^[\da-f]{6}$/i.test(normalized)
    ? `#${normalized}`
    : "var(--theme-primary)";
};

const getItemBaseStyle = (msg: NotificationMessage, index: number) =>
  ({
    zIndex: 100 - index,
    "--accent": resolveAccent(msg.color),
  }) as CSSProperties;

const animateMessagePress = (scale: number, duration: number, ease: string) => {
  const surfaceEl = messageSurfaceElement.value;
  if (!surfaceEl || props.message.isRemoving) return;

  gsap.to(surfaceEl, {
    scale,
    duration,
    ease,
    overwrite: "auto",
  });
};

const shrinkMessage = () => {
  animateMessagePress(0.97, 0.1, "power2.out");
};

const restoreMessage = () => {
  animateMessagePress(1, 0.18, "back.out(2.4)");
};

const closeMessage = () => {
  if (props.message.isRemoving) return;

  restoreMessage();
  emit("remove", props.message.id);
};

onMounted(() => {
  emit("setItemRef", itemElement.value, props.message.id);
});

onBeforeUnmount(() => {
  [itemElement.value, messageSurfaceElement.value].forEach((el) => {
    if (el) gsap.killTweensOf(el);
  });

  emit("setItemRef", null, props.message.id);
});
</script>

<template>
  <div ref="itemElement" class="notification-item" :style="getItemBaseStyle(message, index)">
    <div class="message-body" :style="{ '--top-index': `${index}` }">
      <div ref="messageSurfaceElement" class="message-surface">
        <div class="progress-layer" :class="`dir-${message.direction}`"></div>

        <div class="content-wrapper">
          <span class="text-content" :title="message.content">
            {{ message.content }}
          </span>
          <span v-if="message.count > 1" class="count-badge">×{{ message.count }}</span>
          <button v-if="message.closable" class="close-btn" type="button" aria-label="关闭通知"
            @pointerdown="shrinkMessage" @pointerup="restoreMessage" @pointercancel="restoreMessage"
            @pointerleave="restoreMessage" @click="closeMessage">
            ×
          </button>
        </div>
      </div>
    </div>
  </div>
</template>

<style scoped lang="scss">
.notification-item {
  pointer-events: auto;
  position: absolute;
  top: calc(var(--item-height) - var(--item-height) * 2);
  width: max-content;
  max-width: calc(100vw - 40px);
  min-width: 140px;
  min-height: var(--item-height);
  user-select: none;
  /* 倒计时进度（1 → 0），由 index.vue 的 startCountdown 用 gsap 直接写在这个元素上。
     progress-layer 只读 var(--p)，Vue 不参与动画、不重渲染。 */
  --p: 1;
}

.message-body {
  --top-index: 0;
  position: relative;
  top: calc((var(--item-height) + var(--item-gap)) * (var(--top-index) + 1));
  left: 50%;
  transform: translateX(-50%);
  width: fit-content;
  max-width: 100%;
  height: 100%;
  display: flex;
  align-items: center;
  justify-content: center;
  will-change: transform, opacity;
}

/* 单色卡片语言：中性底 + 1px 描边 + 左侧语义强调条（颜色来自 --accent）。 */
.message-surface {
  position: relative;
  box-sizing: border-box;
  width: fit-content;
  max-width: 100%;
  height: var(--item-height);
  display: flex;
  align-items: center;
  padding: 0 12px 0 13px;
  border-radius: var(--main-radius);
  background-color: var(--bg-elevated);
  border: 1px solid var(--border-color);
  border-left: 3px solid var(--accent, var(--theme-primary));
  box-shadow: 0 10px 24px -14px rgba(0, 0, 0, 0.35),
    0 2px 6px -4px rgba(0, 0, 0, 0.18);
  overflow: hidden;
  transform-origin: center center;
  will-change: transform;
}

/* 倒计时进度层：贴底 3px 细条，只读 --p。 */
.progress-layer {
  position: absolute;
  left: 0;
  right: 0;
  bottom: 0;
  height: 3px;
  background-color: var(--accent, var(--theme-primary));
  opacity: 0.75;
  transform: scaleX(var(--p, 1));
  transform-origin: left center;
  will-change: transform, opacity;
}

/* 细条只能横向收缩，方向只决定从哪边开始缩。 */
.progress-layer.dir-rtl {
  transform-origin: right center;
}

.progress-layer.dir-center,
.progress-layer.dir-vSplit {
  transform-origin: center center;
}

.progress-layer.dir-fade {
  opacity: calc(var(--p, 1) * 0.75);
}

.content-wrapper {
  position: relative;
  z-index: 10;
  display: flex;
  align-items: center;
  justify-content: center;
  gap: 8px;
  width: 100%;
  height: 100%;
  min-width: 0;
  color: var(--text-color);
}

.text-content {
  font-size: 13px;
  font-weight: 600;
  line-height: 1.4;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
  flex: 1 1 auto;
  min-width: 0;
}

/* 重复计数徽标：中性浅底，保持单色语言。 */
.count-badge {
  flex-shrink: 0;
  padding: 1px 7px;
  border-radius: 999px;
  font-size: 11px;
  font-weight: 600;
  color: var(--text-muted);
  background-color: var(--surface-soft);
  border: 1px solid var(--border-color);
}

.close-btn {
  flex: 0 0 auto;
  width: 22px;
  height: 22px;
  padding: 0;
  border: 0;
  border-radius: 50%;
  background: transparent;
  color: var(--text-muted);
  font-size: 16px;
  line-height: 22px;
  text-align: center;
  cursor: pointer;
  opacity: 0.75;
  transition: opacity 0.2s ease, transform 0.2s ease, background-color 0.2s ease;

  &:hover {
    opacity: 1;
    background-color: var(--surface-soft);
    transform: scale(1.06);
  }

  &:focus-visible {
    outline: 2px solid var(--theme-primary);
    outline-offset: 1px;
  }
}
</style>
