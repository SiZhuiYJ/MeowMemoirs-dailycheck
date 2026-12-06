<script setup lang="ts">
import { computed, nextTick, reactive, ref } from "vue";
import type { ComponentPublicInstance } from "vue";
import gsap from "gsap";
import MessageItem from "./messageItem.vue";
import type {
  NotificationMessage,
  NotificationOptions,
} from "./types";

const MAX_VISIBLE_MESSAGES = 5;
const DEFAULT_NOTIFICATION_DURATION = 5000;
const DEFAULT_NOTIFICATION_COLOR = "#3b82f6";

const messages = ref<NotificationMessage[]>([]);
const itemRefs = new Map<number, HTMLElement>();

let nextMessageId = 0;

const activeMessages = computed(() => messages.value.slice(0, MAX_VISIBLE_MESSAGES));

const setItemRef = (
  el: Element | ComponentPublicInstance | null,
  id: number,
) => {
  if (el instanceof HTMLElement) {
    itemRefs.set(id, el);
    return;
  }

  itemRefs.delete(id);
};

type LayoutAnimationOptions = {
  startIndex?: number;
  staggerDirection?: "top-to-bottom" | "from-index";
};

const getMessageBodyElement = (id: number) => {
  const el = itemRefs.get(id);
  return el?.querySelector<HTMLElement>(".message-body") ?? null;
};

const captureActiveLayout = () => {
  const state = new Map<number, number>();

  activeMessages.value.forEach((msg) => {
    const bodyEl = getMessageBodyElement(msg.id);
    if (bodyEl) state.set(msg.id, bodyEl.getBoundingClientRect().top);
  });

  return state;
};

const playLayoutAnimation = (
  state: Map<number, number>,
  { startIndex = 0, staggerDirection = "top-to-bottom" }: LayoutAnimationOptions = {},
) => {
  const movingItems = activeMessages.value
    .map((msg, index) => {
      const bodyEl = getMessageBodyElement(msg.id);
      const oldTop = state.get(msg.id);

      if (!bodyEl || oldTop === undefined) return null;

      const newTop = bodyEl.getBoundingClientRect().top;
      const deltaY = oldTop - newTop;

      if (Math.abs(deltaY) < 1) return null;

      return { bodyEl, deltaY, index };
    })
    .filter((item): item is { bodyEl: HTMLElement; deltaY: number; index: number } => Boolean(item));

  movingItems.forEach(({ bodyEl, deltaY, index }, orderIndex) => {
    gsap.killTweensOf(bodyEl, "y");

    const step =
      staggerDirection === "from-index"
        ? Math.max(0, index - startIndex)
        : orderIndex;

    gsap.fromTo(
      bodyEl,
      { y: deltaY },
      {
        y: 0,
        duration: 0.48,
        delay: step * 0.07,
        ease: "back.out(1.1)",
      },
    );
  });
};

const playRevealedMessageAnimation = (
  state: Map<number, number>,
  { startIndex = 0 }: LayoutAnimationOptions = {},
) => {
  const revealedItems = activeMessages.value
    .map((msg, index) => {
      if (state.has(msg.id)) return null;

      const bodyEl = getMessageBodyElement(msg.id);
      if (!bodyEl) return null;

      return { bodyEl, index };
    })
    .filter((item): item is { bodyEl: HTMLElement; index: number } => Boolean(item));

  revealedItems.forEach(({ bodyEl, index }) => {
    gsap.killTweensOf(bodyEl);

    gsap.fromTo(
      bodyEl,
      {
        y: 18,
        scale: 0.88,
        opacity: 0,
      },
      {
        y: 0,
        scale: 1,
        opacity: 1,
        duration: 0.42,
        delay: Math.max(0, index - startIndex) * 0.04,
        ease: "back.out(2.2)",
      },
    );
  });
};

const animateLayout = (
  callback: () => void,
  options?: LayoutAnimationOptions,
) => {
  const state = captureActiveLayout();

  callback();

  nextTick(() => playLayoutAnimation(state, options));
};

/**
 * 倒计时只驱动 DOM 上的 CSS 变量 `--p`（1 → 0），不碰响应式数据。
 *
 * 旧实现 `gsap.to(message, { progress })` 每帧改 reactive 字段：最多 5 条通知
 * × 60fps 会让整个列表反复重渲染，手机上明显抢主线程。现在 gsap 直接写元素的
 * 自定义属性，进度条 / 光晕 / 淡出全部由 CSS 读 `var(--p)` 完成，Vue 一次都不重渲染。
 */
const startCountdown = (message: NotificationMessage, duration: number) => {
  message.tween?.kill();
  message.tween = null;

  if (duration <= 0) return;

  const el = itemRefs.get(message.id);
  if (!el) {
    // 元素还没挂上（极少见）：退化成纯计时器，至少保证到点移除
    message.tween = gsap.delayedCall(duration / 1000, () => {
      removeMessage(message.id);
    });
    return;
  }

  message.tween = gsap.fromTo(
    el,
    { "--p": 1 } as any,
    {
      "--p": 0,
      duration: duration / 1000,
      ease: "none",
      onComplete: () => removeMessage(message.id),
    } as any,
  );
};

const animateDuplicateMessage = (message: NotificationMessage) => {
  const bodyEl = getMessageBodyElement(message.id);
  if (!bodyEl) return;

  gsap.to(bodyEl, {
    scale: 1.05,
    duration: 0.1,
    yoyo: true,
    repeat: 1,
    overwrite: "auto",
  });
};

const createMessage = (
  id: number,
  options: Required<NotificationOptions>,
) =>
  reactive<NotificationMessage>({
    id,
    content: options.content,
    color: options.color,
    duration: options.duration,
    closable: options.closable,
    direction: options.direction,
    count: 1,
    isRemoving: false,
    tween: null,
  });

const addMessage = (options: NotificationOptions) => {
  const {
    content,
    color = DEFAULT_NOTIFICATION_COLOR,
    duration = DEFAULT_NOTIFICATION_DURATION,
    closable = true,
    direction = "rtl",
  } = options;

  const existing = messages.value.find(
    (m) =>
      m.content === content &&
      m.color.toLowerCase() === color.toLowerCase() &&
      m.closable === closable &&
      m.direction === direction &&
      !m.isRemoving,
  );

  if (existing) {
    existing.count++;
    existing.duration = duration;
    startCountdown(existing, duration);
    animateDuplicateMessage(existing);

    return;
  }

  animateLayout(() => {
    const id = ++nextMessageId;
    const newMessage = createMessage(id, {
      content,
      color,
      duration,
      closable,
      direction,
    });

    messages.value.unshift(newMessage);

    // 下一帧添加动画（只做位移 / 缩放 / 透明度，不糊字）
    nextTick(() => {
      const el = itemRefs.get(id);
      if (!el) return;

      const bodyEl = getMessageBodyElement(id);
      if (!bodyEl) return;
      gsap.fromTo(
        bodyEl,
        {
          y: -18,
          opacity: 0,
          scale: 0.94,
        },
        {
          y: 0,
          opacity: 1,
          scale: 1,
          duration: 0.42,
          ease: "back.out(2.2)",
          onComplete: () => {
            startCountdown(newMessage, duration);
          },
        },
      );
    });
  });
};

const removeMessageFromList = (id: number, index: number) => {
  const state = captureActiveLayout();

  messages.value = messages.value.filter((m) => m.id !== id);

  nextTick(() => {
    playLayoutAnimation(state, {
      startIndex: index,
      staggerDirection: "from-index",
    });
    playRevealedMessageAnimation(state, { startIndex: index });
  });
};

const removeMessage = (id: number) => {
  const index = messages.value.findIndex((m) => m.id === id);
  if (index === -1) return;

  const message = messages.value[index];
  if (!message || message.isRemoving) return;

  message.isRemoving = true;
  message.tween?.kill();

  const bodyEl = getMessageBodyElement(id);

  if (!bodyEl) {
    removeMessageFromList(id, index);
    return;
  }

  const tl = gsap.timeline({
    onComplete: () => removeMessageFromList(id, index),
  });

  tl.to(bodyEl, {
    y: -10,
    scale: 0.94,
    opacity: 0,
    duration: 0.22,
    ease: "power2.in",
  });
};

defineExpose({
  addMessage,
  removeMessage,
});
</script>

<template>
  <Teleport to="body">
    <div class="notification-container" role="status" aria-live="polite"
      :style="{ '--visible-count': `${MAX_VISIBLE_MESSAGES}` }">
      <MessageItem v-for="(msg, index) in activeMessages" :key="msg.id" :message="msg" :index="index"
        @remove="removeMessage" @set-item-ref="setItemRef" />

      <div v-if="messages.length > MAX_VISIBLE_MESSAGES" class="hidden-count-badge">
        + {{ messages.length - MAX_VISIBLE_MESSAGES }} 条未显示通知
      </div>
    </div>
  </Teleport>
</template>

<style scoped lang="scss">
@use "@/styles/responsive-mixins" as rp;

.notification-container {
  --item-height: 42px;
  --item-gap: 6px;
  --main-radius: 14px;

  pointer-events: none;
  position: fixed;
  top: 0;
  // 刘海屏 / 全面屏：从状态栏安全区下方开始（不支持 env() 的浏览器保持 0）
  top: env(safe-area-inset-top, 0px);
  display: flex;
  justify-content: center;
  z-index: 9999;
  width: 100%;
}

// 手机 / 横屏手机 / 被拉扁的窗口：整组尺寸收一档，少占垂直空间。
// 尺寸都走容器上的 CSS 变量，messageItem 里的卡片、圆角、间距会自动跟着缩。
@include rp.compact(640px) {
  .notification-container {
    --item-height: 38px;
    --item-gap: 5px;
    --main-radius: 12px;
  }
}

// 「+N 条未显示通知」是容器的绝对定位子元素：固定在 5 条可见通知的下方
// （容器上已注入 --visible-count），否则会叠在第一条通知上。
.hidden-count-badge {
  position: absolute;
  left: 50%;
  top: calc((var(--item-height) + var(--item-gap)) * var(--visible-count));
  transform: translateX(-50%);
  padding: 2px 10px;
  border-radius: 999px;
  font-size: 10px;
  font-weight: 600;
  color: var(--text-muted);
  background-color: var(--bg-elevated);
  border: 1px solid var(--border-color);
  box-shadow: 0 2px 8px -4px rgba(0, 0, 0, 0.25);
}
</style>
