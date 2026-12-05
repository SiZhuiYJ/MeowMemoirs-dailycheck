<script setup lang="ts">

import { usePlansStore } from "@/stores";
import CalendarCell from "./CalendarCell.vue";
import {
  getPlanMonthRange,
  useYearMonthPicker,
} from "@/features/plans/composables/useYearMonthPicker";

interface Props {
  selectedPlanId: number | null;
  checkinDate: Date;
  mobileMode: "card" | "calendar";
  /** 月历数据是否加载中：移动端同样要播放整块表体的加载动画 */
  loading?: boolean;
  getDayStatusClass: (date: Date) => string;
  getDayStatusStyle: (date: Date) => string;
}

interface Emits {
  (e: "update:checkinDate", value: Date): void;
}

interface Emits {
  (e: "back"): void;
  (e: "edit"): void;
  (e: "dateClick", date: Date): void;
}

const props = withDefaults(defineProps<Props>(), {
  loading: false,
});
const emit = defineEmits<Emits>();

const localCheckinDate = computed({
  get: () => props.checkinDate,
  set: (value) => emit("update:checkinDate", value),
});

const plansStore = usePlansStore();

const selectedPlan = computed(() => {
  if (props.selectedPlanId == null) return null;
  return plansStore.PlansItems.find((x) => x.id === props.selectedPlanId) ?? null;
});

// 年 / 月快速选择：移动端一屏只有一个月，只能一个月一个月翻的话跨年很不方便。
// 可选年份/月份限制在计划范围内；选中的年月通过 localCheckinDate 回传 home，
// 由 home 拉取对应年月数据（会走加载动画）。
const {
  monthOptions,
  selectedYear,
  selectedMonth,
  yearOptions,
  handleYearChange,
  handleMonthChange,
} = useYearMonthPicker(localCheckinDate, () => getPlanMonthRange(selectedPlan.value));

function handleDateClick(date: Date): void {
  emit("dateClick", date);
}

function formatDayLabel(value: string): string {
  const parts = value.split("-");
  return parts[2]?.replace(/^0/, "") ?? value;
}

function getDayStatusClass(date: Date): string {
  return props.getDayStatusClass(date);
}
</script>

<template>
  <section v-if="selectedPlan && mobileMode === 'calendar'" class="mobile-calendar-page mobile-only">
    <div class="mobile-calendar-header">
      <button type="button" class="mobile-back" @click="emit('back')">
        ← 返回
      </button>
      <div class="mobile-calendar-title">
        {{ selectedPlan.title }}
        <span class="mobile-edit-icon" @click="emit('edit')">✎</span>
      </div>
    </div>

    <!-- 年 / 月快速选择：只提供计划范围内的年月；跳转后 home 会加载对应年月的打卡数据 -->
    <div class="mobile-month-toolbar">
      <div class="month-jump" role="group" aria-label="选择年份和月份" title="只能选择计划范围内的年月">
        <el-select :model-value="selectedYear" :disabled="yearOptions.length <= 1" class="year-select" size="small"
          aria-label="选择年份" @change="handleYearChange">
          <el-option v-for="year in yearOptions" :key="year" :label="`${year} 年`" :value="year" />
        </el-select>
        <el-select :model-value="selectedMonth" :disabled="monthOptions.length <= 1" class="month-select" size="small"
          aria-label="选择月份" @change="handleMonthChange">
          <el-option v-for="month in monthOptions" :key="month" :label="`${month} 月`" :value="month" />
        </el-select>
      </div>
      <!-- 移动端空间窄，加载提示用短文案；放不下时自动换行 -->
      <span v-if="props.loading" class="calendar-loading-hint" role="status" aria-live="polite">
        <span class="calendar-loading-spinner" aria-hidden="true"></span>
        加载中…
      </span>
    </div>

    <div class="calendar-shell" :class="{ 'is-loading': props.loading }" :aria-busy="props.loading">
      <el-calendar v-model="localCheckinDate">
        <template #date-cell="{ data }">
          <CalendarCell :date="data.date" :day-label="formatDayLabel(data.day)"
            :status-class="getDayStatusClass(data.date)" :status-style="getDayStatusStyle(data.date)"
            @click="handleDateClick" />
        </template>
      </el-calendar>
    </div>

    <div class="legend">
      <span class="dot success"></span> 正常打卡
      <span class="dot retro"></span> 补签 <span class="dot missed"></span> 错过
    </div>
  </section>
</template>

<style scoped lang="scss">
@use "@/styles/responsive-mixins" as rp;

// 说明：月历的加载动画（.calendar-shell / tbody 变暗呼吸 / 扫光）与加载提示样式
// 是桌面和移动端共用的，统一放在 features/plans/style/index.scss 里。

.mobile-calendar-page {
  padding: 12px;
}

.mobile-calendar-header {
  display: flex;
  align-items: center;
  gap: 8px;
  margin-bottom: 8px;
}

.mobile-back {
  border-radius: 999px;
  border: none;
  padding: 4px 10px;
  background: var(--theme-color-soft);
  color: var(--theme-color-strong);
  font-size: 12px;
  cursor: pointer;
  transition: background-color 0.2s ease, color 0.2s ease;

  &:hover {
    background: var(--theme-primary-bg);
    color: var(--theme-color-contrast);
  }
}

.mobile-calendar-title {
  font-size: 14px;
  font-weight: 600;
}

.mobile-edit-icon {
  margin-left: 8px;
  font-size: 15px;
  color: var(--text-muted);

  // 触屏上把点击区域撑到 44x44（W3C/Apple 的最小舒适区）。
  // 原来只有一个 16px 的字形可点，手指基本点不中。
  @include rp.coarse-pointer {
    display: inline-flex;
    align-items: center;
    justify-content: center;
    min-width: 44px;
    min-height: 44px;
    margin-left: 0;
  }
}

// 年 / 月选择条：单独占一行，避免和「返回 / 计划标题」挤在同一行
.mobile-month-toolbar {
  display: flex;
  align-items: center;
  gap: 8px;
  margin-bottom: 8px;
  flex-wrap: wrap;
  row-gap: 6px;
}

.month-jump {
  display: inline-flex;
  align-items: center;
  gap: 6px;
}

// 固定宽度，避免选中 "2025 年" / "12 月" 时按钮宽度跳动
.year-select {
  width: 88px;
}

.month-select {
  width: 70px;
}

// 加载提示靠右；其余样式（图标、颜色、动画）走全局 plans 样式
.calendar-loading-hint {
  margin-left: auto;
}

.mobile-only {
  display: none;
}

// 与 MobilePlanCards 同理：需要覆盖横屏手机，不能用纯宽度的媒体查询。
@include rp.phone {
  .mobile-only {
    display: flex;
    flex-direction: column;
    width: 100%;
  }
}
</style>
