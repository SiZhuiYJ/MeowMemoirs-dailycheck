<script setup lang="ts">
interface Props {
    date: Date;// 日期对象
    statusClass: string;// 进度状态类名，根据状态返回不同的颜色类
    dayLabel: string;// 日期标签，通常是日期数字
    statusStyle: string;// 进度样式，格式为 '--progress: 50%;'，表示填充到50%
    // 加载中：用 shimmer 骨架屏占位。
    // 数据没回来时不渲染打卡状态（日期数字保留），避免「还没加载出来的默认格子」被误读成
    // 「这个月都错过打卡了」；同时也不允许点击，防止用旧数据/空数据打开详情。
    loading?: boolean;
    // 数据到位后的入场动画延迟（毫秒），由父组件按列错开，形成逐列淡入的波纹
    enterDelay?: number;
}

interface Emits {
    // 点击事件，传递日期对象
    (e: "click", date: Date): void;
}

const props = withDefaults(defineProps<Props>(), {
    loading: false,
    enterDelay: 0,
});
const emit = defineEmits<Emits>();

// 处理点击事件，向父组件传递日期对象
function handleClick(): void {
    emit("click", props.date);
}
</script>

<template>
    <!-- 加载中：保留日期数字（慢网络下用户还能看日历），状态部分用 shimmer 占位，
         不渲染「默认/错过」状态，避免没加载出来的格子被误读成「这个月都错过打卡了」。
         点击不弹详情，`@click.stop` 同时阻止冒泡到 el-calendar 的 td（它会顺手选中日期）。 -->
    <div v-if="loading" class="cell-skeleton" aria-hidden="true" @click.stop>
        <span class="cell-skeleton__face"></span>
        <span class="cell-skeleton__day">{{ dayLabel }}</span>
    </div>
    <div v-else :class="statusClass" :style="[
        statusStyle,
        { animationDelay: `${enterDelay}ms` },
    ]" @click.stop="handleClick">
        <span class="day-label">
            <p>{{ dayLabel }}</p>
        </span>
    </div>
</template>

<style scoped lang="scss">
.day-label {
    width: 100%;
    height: 100%;
    border-radius: 10px;
    font-size: 12px;
    display: flex;
    align-items: center;
    justify-content: center;

    p {
        color: inherit; // 继承父元素颜色
    }
}

.cell {
    .day-label {
        position: relative; // 为伪元素提供定位参考
        overflow: hidden; // 确保填充不会溢出圆角

        p {
            position: relative;
            z-index: 2;
        }

        &::after {
            content: '';
            position: absolute;
            bottom: 0;
            left: 0;
            width: 100%;
            height: var(--progress, 0);
            background-color: inherit;
            transition: height 0.3s ease;
            z-index: 1;
            pointer-events: none; // 确保点击穿透
        }
    }
}

// 加载占位：和 `.day` 的格子尺寸保持一致 —— 全局 plans/style 里 `.day` 是 8px 内边距，
// 矮视口收紧到 4px，那里同步覆盖了下面两个子元素的 inset。
.cell-skeleton {
    position: relative;
    width: 100%;
    height: 100%;
    cursor: default;
    // 自定义光标：加载中的格子不可点，用「处理中」光标，
    // 压过从 .el-calendar-day 继承下来的 link 光标，避免看起来能点。
    --miku-cursor: work;

    &__face {
        position: absolute;
        inset: 8px;
        border-radius: 10px;
        border: 1px dashed var(--border-color);
        background-color: var(--surface-soft);
        overflow: hidden;

        // 扫光层放在日期数字下面，扫光的同时数字仍然可读
        &::after {
            content: '';
            position: absolute;
            inset: 0;
            background-image: linear-gradient(100deg,
                    transparent 25%,
                    var(--theme-color-soft) 50%,
                    transparent 75%);
            background-repeat: no-repeat;
            background-size: 220% 100%;
            animation: calendar-cell-shimmer 1.15s ease-in-out infinite;
        }
    }

    &__day {
        position: absolute;
        inset: 8px;
        display: flex;
        align-items: center;
        justify-content: center;
        border-radius: 10px;
        font-size: 12px;
        color: var(--text-muted);
    }
}

@keyframes calendar-cell-shimmer {
    from {
        background-position: 150% 0;
    }

    to {
        background-position: -50% 0;
    }
}

@media (prefers-reduced-motion: reduce) {
    .cell-skeleton__face::after {
        animation: none;
    }
}
</style>
