import { computed, type Ref } from "vue";
import type { PlanSummary } from "@/features/plans/types";

/**
 * 计划可选的年月范围（闭区间，month 为 1-12）。
 * 年 / 月下拉和翻月兜底都以它为准。
 */
export interface PlanMonthRange {
  startYear: number;
  startMonth: number;
  endYear: number;
  endMonth: number;
}

/**
 * 解析计划日期（后端约定 `YYYY-MM-DD`，容错允许带时间后缀）。
 * 返回 null 表示格式不合法或日期溢出（例如 2024-02-31），由调用方按「无范围」处理。
 */
function parseDateOnly(input: string): Date | null {
  const match = /^(\d{4})-(\d{1,2})-(\d{1,2})(?:[T ].*)?$/.exec(input.trim());
  if (!match) return null;

  const year = Number(match[1]);
  const month = Number(match[2]);
  const day = Number(match[3]);
  const date = new Date(year, month - 1, day);

  // 回读校验：排除 2024-02-31 这类会被 Date 溢出成下个月的脏数据
  if (
    date.getFullYear() !== year ||
    date.getMonth() !== month - 1 ||
    date.getDate() !== day
  ) {
    return null;
  }
  return date;
}

/**
 * 计算计划允许选择的年月范围。
 *
 * 特殊处理：
 * - 没有结束日期的「长期计划」：未来月份还没有打卡数据，上限取当前月份；
 * - 计划尚未开始，或结束早于开始（异常数据）：收窄成「开始月份」这一个月，
 *   保证区间始终合法、下拉里至少有一个可选项。
 */
export function getPlanMonthRange(plan: PlanSummary | null): PlanMonthRange | null {
  if (!plan?.startDate) return null;

  const start = parseDateOnly(plan.startDate);
  if (!start) return null;

  let endYear: number;
  let endMonth: number;
  if (plan.endDate) {
    const end = parseDateOnly(plan.endDate);
    if (!end) return null;
    endYear = end.getFullYear();
    endMonth = end.getMonth() + 1;
  } else {
    const today = new Date();
    endYear = today.getFullYear();
    endMonth = today.getMonth() + 1;
  }

  const startYear = start.getFullYear();
  const startMonth = start.getMonth() + 1;
  if (endYear < startYear || (endYear === startYear && endMonth < startMonth)) {
    return { startYear, startMonth, endYear: startYear, endMonth: startMonth };
  }
  return { startYear, startMonth, endYear, endMonth };
}

/** 把一个「年 + 月」夹到计划范围内（下拉切换和越界兜底共用） */
export function clampToPlanMonthRange(
  year: number,
  month: number,
  range: PlanMonthRange,
): { year: number; month: number } {
  if (
    year < range.startYear ||
    (year === range.startYear && month < range.startMonth)
  ) {
    return { year: range.startYear, month: range.startMonth };
  }
  if (year > range.endYear || (year === range.endYear && month > range.endMonth)) {
    return { year: range.endYear, month: range.endMonth };
  }
  return { year, month };
}

/**
 * 年 / 月快速选择。
 *
 * 桌面端和移动端的月历都需要「直接跳到某年某月」，否则只能一个月一个月地翻。
 * 可选年份 / 月份会被限制在计划范围内；选择结果写回传入的 checkinDate
 * （el-calendar 的 v-model），数据加载与加载动画由既有逻辑处理。
 */
export function useYearMonthPicker(
  checkinDate: Ref<Date | undefined>,
  getPlanRange: () => PlanMonthRange | null,
) {
  const planRange = computed(getPlanRange);

  const selectedYear = computed(
    () => (checkinDate.value ?? new Date()).getFullYear(),
  );
  const selectedMonth = computed(
    () => (checkinDate.value ?? new Date()).getMonth() + 1,
  );

  /**
   * 年份候选：只包含计划覆盖到的年份。
   * 没有可用的计划范围（数据异常）时退回「前后 10 年」，避免下拉空白导致没法操作。
   */
  const yearOptions = computed(() => {
    const range = planRange.value;
    const years: number[] = [];

    if (!range) {
      const todayYear = new Date().getFullYear();
      const displayedYear = selectedYear.value;
      const start = Math.min(displayedYear, todayYear) - 10;
      const end = Math.max(displayedYear, todayYear) + 10;
      for (let year = start; year <= end; year += 1) {
        years.push(year);
      }
      return years;
    }

    for (let year = range.startYear; year <= range.endYear; year += 1) {
      years.push(year);
    }
    return years;
  });

  /**
   * 月份候选：中间年份是 1-12 月；计划开始年从开始月份起、
   * 结束年只到结束月份（同一年时两头都收）。
   */
  const monthOptions = computed(() => {
    const range = planRange.value;
    if (!range) {
      return Array.from({ length: 12 }, (_, index) => index + 1);
    }

    // 防御：正常情况展示年一定在范围内（home 的 watch 会夹紧），这里再夹一次
    const year = Math.min(
      Math.max(selectedYear.value, range.startYear),
      range.endYear,
    );
    const start = year === range.startYear ? range.startMonth : 1;
    const end = year === range.endYear ? range.endMonth : 12;

    const months: number[] = [];
    for (let month = start; month <= end; month += 1) {
      months.push(month);
    }
    return months;
  });

  function applyYearMonth(year: number, month: number): void {
    const range = planRange.value;
    if (!range) {
      checkinDate.value = new Date(year, month - 1, 1);
      return;
    }
    const clamped = clampToPlanMonthRange(year, month, range);
    checkinDate.value = new Date(clamped.year, clamped.month - 1, 1);
  }

  /** 切换年份：保留当前月份；开始/结束年不存在的月份自动夹到范围内 */
  function handleYearChange(year: number): void {
    applyYearMonth(year, selectedMonth.value);
  }

  /** 切换月份：保留当前年份 */
  function handleMonthChange(month: number): void {
    applyYearMonth(selectedYear.value, month);
  }

  return {
    planRange,
    monthOptions,
    selectedYear,
    selectedMonth,
    yearOptions,
    handleYearChange,
    handleMonthChange,
  };
}
