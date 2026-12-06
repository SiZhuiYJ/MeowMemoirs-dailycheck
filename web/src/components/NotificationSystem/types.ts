// gsap 的 `.d.ts` 在全局声明了 `gsap` 命名空间（gsap/core/Tween 等类型可直接用），
// 这里不需要再 `import type gsap from "gsap"`（strict + noUnusedLocals 下会被判未使用）。
export type NotificationDirection =
  | "ltr"
  | "rtl"
  | "ttb"
  | "btt"
  | "center"
  | "vSplit"
  | "ripple"
  | "spotlight"
  | "fade";

export interface NotificationMessage {
  id: number;
  content: string;
  color: string;
  duration: number;
  closable: boolean;
  direction: NotificationDirection;
  count: number;
  // 倒计时进度不放在响应式数据里：由 gsap 直接写元素 CSS 变量 `--p`，
  // 避免每帧触发 Vue 重渲染（见 index.vue startCountdown）。
  isRemoving: boolean;
  tween: gsap.core.Tween | null;
}

export interface NotificationOptions {
  content: string;
  color?: string;
  duration?: number;
  closable?: boolean;
  direction?: NotificationDirection;
}

export interface NotificationForm {
  content: string;
  color: string;
  duration: number;
  closable: boolean;
  direction: NotificationDirection;
}

export interface NotificationDirectionOption {
  n: string;
  v: NotificationDirection;
}
