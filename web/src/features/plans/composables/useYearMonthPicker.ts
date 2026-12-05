import { computed, type Ref } from "vue";

/**
 * 年 / 月快速选择。
 *
 * 桌面端和移动端的月历都需要「直接跳到某年某月」，否则只能一个月一个月地翻。
 * 选择结果写回传入的 checkinDate（el-calendar 的 v-model），
 * 数据加载与加载动画由既有逻辑处理，这里只负责年月换算。
 */
export function useYearMonthPicker(checkinDate: Ref<Date | undefined>) {
  const monthOptions: number[] = Array.from(
    { length: 12 },
    (_, index) => index + 1,
  );

  const selectedYear = computed(
    () => (checkinDate.value ?? new Date()).getFullYear(),
  );
  const selectedMonth = computed(
    () => (checkinDate.value ?? new Date()).getMonth() + 1,
  );

  /**
   * 年份候选：以「当前展示年」和「今年」为基准，各向前后扩 10 年。
   * 不写死固定区间：选到任意年份后下拉会围绕该年重新展开，计划跨到很久以前/以后也能继续选；
   * 同时保证当前选中值一定在候选里，避免下拉显示空白。
   */
  const yearOptions = computed(() => {
    const todayYear = new Date().getFullYear();
    const displayedYear = selectedYear.value;
    const start = Math.min(displayedYear, todayYear) - 10;
    const end = Math.max(displayedYear, todayYear) + 10;
    const years: number[] = [];
    for (let year = start; year <= end; year += 1) {
      years.push(year);
    }
    return years;
  });

  /** 切换年份：保留当前月份，日期落到 1 号（避免 2/29 跨年时溢出到下个月） */
  function handleYearChange(year: number): void {
    checkinDate.value = new Date(year, selectedMonth.value - 1, 1);
  }

  /** 切换月份：保留当前年份，日期落到 1 号 */
  function handleMonthChange(month: number): void {
    checkinDate.value = new Date(selectedYear.value, month - 1, 1);
  }

  return {
    monthOptions,
    selectedYear,
    selectedMonth,
    yearOptions,
    handleYearChange,
    handleMonthChange,
  };
}
