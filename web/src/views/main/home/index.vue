<script setup lang="ts">
import { usePlansStore, useCheckinsStore } from "@/stores";
import type { PlanSummary } from "@/features/plans/types";
import { notifyWarning } from "@/utils/notification";
import CreatePlanDrawer from "@/features/plans/components/CreatePlanDrawer.vue";
import CheckinDetailDrawer from "@/features/checkin/components/CheckinDetailDrawer.vue";
import DesktopMainView from "@/features/plans/components/DesktopMainView.vue";
import MobilePlanCards from "@/features/plans/components/MobilePlanCards.vue";
import MobileCalendarPage from "@/features/plans/components/MobileCalendarPage.vue";
import { usePlanCalendar } from "@/features/plans/composables/usePlanCalendar";
import {
  clampToPlanMonthRange,
  getPlanMonthRange,
} from "@/features/plans/composables/useYearMonthPicker";

// 解构获取工具函数与日历状态（只实例化一次，避免重复的 watch / 重复请求）
const {
  parseDateOnly,
  selectedPlanId,
  checkinDate,
  selectedPlan,
  miniCalendarCells,
  monthStatsByPlan,
  progressPercentByPlan,
  isInPlanRangeForPlan,
  getMiniDayClassForPlan,
  getDayStatusClass,
  getDayStatusStyle,
  calendarLoading,
} = usePlanCalendar();

const plansStore = usePlansStore();
const checkinsStore = useCheckinsStore();

const showPlanDrawer = ref(false);
const drawerPlan = ref<PlanSummary | null>(null);
const showDetailDrawer = ref(false);
const mobileMode = ref<"card" | "calendar">("card");

/**
 * 滚动区高度 = 真实视口高度（顶栏是悬浮玻璃条，不再占文档流高度）。
 *
 * 用 --app-h（由 use-device-layout 写入，跟随地址栏与软键盘变化）而不是 100vh：
 * 移动端 100vh 不随地址栏收缩，会把底部内容顶出屏幕；
 * 横屏手机上更明显 —— 视口只有 393 高，误差占比很大。
 * 内容顶部用 padding-top 让出 --header-total-h（含 --safe-top），
 * 初始位置不会被悬浮顶栏盖住，滚动时内容从顶栏底下穿过（见 .dashboard）。
 */
const scrollWrapStyle = computed(() => "height: var(--app-h)");

onMounted(async () => {
  await plansStore.fetchMyPlans();
  const first = plansStore.PlansItems[0];
  if (first) selectedPlanId.value = first.id;
});

/** 当前计划允许选择的年月范围（与桌面 / 移动端的年月下拉用同一套计算） */
const planMonthRange = computed(() => getPlanMonthRange(selectedPlan.value));

/** 当前展示年月 key，用来感知「月份变了」 */
const displayedMonthKey = computed(() => {
  const date = checkinDate.value;
  return `${date.getFullYear()}-${date.getMonth() + 1}`;
});

/**
 * 年月兜底：展示月份跑出计划范围时夹回最近的有效月份。
 *
 * 两种特殊情况：
 * 1) 切到已结束 / 还没开始的计划（当前展示月不在计划内）→ 静默跳到最近的计划月份；
 * 2) 用日历自带的上/下月、今天按钮翻出了计划范围 → 夹回并提示，
 *    避免用户点了没反应、以为按钮坏了。
 *
 * flush: "sync" 保证在下面的加载 watcher 之前完成夹紧，不会为越界月份多发一次请求。
 */
watch(
  [planMonthRange, displayedMonthKey],
  ([range], [prevRange]) => {
    if (!range) return;
    const date = checkinDate.value;
    const year = date.getFullYear();
    const month = date.getMonth() + 1;
    const clamped = clampToPlanMonthRange(year, month, range);
    if (clamped.year === year && clamped.month === month) return;

    checkinDate.value = new Date(clamped.year, clamped.month - 1, 1);

    // 计划范围没变 → 是用户手动翻月越界；计划切换导致的跳动不提示，避免打扰
    if (range === prevRange) {
      notifyWarning("所选月份超出计划范围，已跳到最近的有效月份");
    }
  },
  { flush: "sync" },
);

/**
 * 拉取「当前选中的计划 + 日历当前展示月份」的打卡数据。
 *
 * 月份来源用 el-calendar 的 v-model（checkinDate）里的年月：
 * 翻月、点相邻月份的格子时 el-calendar 都会更新 checkinDate，只有这样才能拉到
 * 与界面显示一致的月份（之前用 currentYear/currentMonth，翻月后切计划会拉到错误的月份）。
 * 依赖只取「计划 id + 年 + 月」，同月内点选日期不会重复请求。
 */
watch(
  [
    () => selectedPlanId.value,
    () => checkinDate.value.getFullYear(),
    () => checkinDate.value.getMonth() + 1,
  ],
  async ([planId, year, month]) => {
    if (planId == null) return;
    try {
      await checkinsStore.loadCalendar(planId, year, month);
    } catch {
      // 错误提示由 http 层统一处理（业务/网络错误已 toast，401 会走登录流程）。
      // 这里吞掉 rejection：否则 watcher 的异步失败会冒到全局 errorHandler，
      // 被误报成「页面渲染异常，请刷新后重试」。
    }
  },
  { immediate: true },
);

function handleDateClick(date: Date): void {
  // 检查计划范围和未来日期
  const todayOnly = getDateWithoutTime(new Date());
  // 获取当前时间的年月日，构造一个新的日期对象，时间部分为00:00:00
  const targetOnly = getDateWithoutTime(date);

  // 检查计划范围
  if (selectedPlan.value) {
    const plan = selectedPlan.value;
    const startDate = parseDateOnly(plan.startDate);
    const startOnly = getDateWithoutTime(startDate);

    if (targetOnly < startOnly) {
      notifyWarning("所选日期计划未开始");
      return;
    }

    if (plan.endDate) {
      const endDate = parseDateOnly(plan.endDate);
      const endOnly = getDateWithoutTime(endDate);

      if (targetOnly > endOnly) {
        notifyWarning("所选日期计划已结束");
        return;
      }
    }
  }

  // 检查是否为未来日期
  if (targetOnly > todayOnly) {
    notifyWarning("未来日期不能打卡");
    return;
  }

  checkinDate.value = date;
  showDetailDrawer.value = true;
}

// 提取日期工具函数到组件级别
function getDateWithoutTime(date: Date): Date {
  return new Date(date.getFullYear(), date.getMonth(), date.getDate());
}

function handleCreatePlan(): void {
  drawerPlan.value = null;
  showPlanDrawer.value = true;
}

function handleEditPlan(): void {
  if (!selectedPlan.value) return;
  drawerPlan.value = selectedPlan.value;
  showPlanDrawer.value = true;
}

function handlePlanCreated(id: number): void {
  selectedPlanId.value = id;
  mobileMode.value = "card";
}

function handlePlanDeleted(id: number): void {
  if (selectedPlanId.value === id) {
    const first = plansStore.PlansItems[0];
    selectedPlanId.value = first ? first.id : null;
    if (!first) {
      mobileMode.value = "card";
    }
  }
}

function handleMobileCardSelect(planId: number): void {
  selectedPlanId.value = planId;
  handleMobileCardClick();
}

function handleMobileCardClick(): void {
  if (!selectedPlan.value) return;
  mobileMode.value = "calendar";
}

function handleMobileCalendarBack(): void {
  mobileMode.value = "card";
}

function getTimeSlotMode(): "default" | "timeSlot" {
  // 根据选中的计划是否有时段来决定模式
  const plan = selectedPlan.value;
  return plan?.timeSlots && plan.timeSlots.length > 0 ? "timeSlot" : "default";
}

function handleOpenCheckinFromDetail(): void {
  // 从详情页打开打卡页面
  showDetailDrawer.value = true;
}
</script>

<template>
  <el-scrollbar :wrap-style="scrollWrapStyle" view-class="dashboard" style="width: 100%;">
    <DesktopMainView v-model:selected-plan-id="selectedPlanId" v-model:checkin-date="checkinDate"
      :loading="calendarLoading" :get-day-status-class="getDayStatusClass"
      :get-day-status-style="getDayStatusStyle" @create="handleCreatePlan"
      @edit="handleEditPlan" @date-click="handleDateClick" />

    <MobilePlanCards :mobile-mode="mobileMode" :progress-percent-by-plan="progressPercentByPlan"
      :month-stats-by-plan="monthStatsByPlan" :mini-calendar-cells="miniCalendarCells"
      :get-mini-day-class-for-plan="getMiniDayClassForPlan" :is-in-plan-range-for-plan="isInPlanRangeForPlan"
      @select-plan="handleMobileCardSelect" @create="handleCreatePlan" />

    <MobileCalendarPage :selected-plan-id="selectedPlanId" :checkin-date="checkinDate" :mobile-mode="mobileMode"
      :loading="calendarLoading" :get-day-status-class="getDayStatusClass"
      :get-day-status-style="getDayStatusStyle"
      @update:checkin-date="(v: Date) => (checkinDate = v)" @back="handleMobileCalendarBack" @edit="handleEditPlan"
      @date-click="handleDateClick" />

    <CreatePlanDrawer v-model="showPlanDrawer" :edit-plan="drawerPlan" @created="handlePlanCreated"
      @deleted="handlePlanDeleted" />

    <CheckinDetailDrawer v-if="selectedPlanId" v-model="showDetailDrawer" :plan-id="selectedPlanId" :date="checkinDate"
      :time-slots="selectedPlan?.timeSlots" :mode="getTimeSlotMode()" @open-checkin="handleOpenCheckinFromDetail" />
  </el-scrollbar>
</template>

<style lang="scss">
@use "@/features/plans/style/index.scss";
</style>

<style scoped lang="scss">
:deep(.dashboard) {
  display: flex;
  flex-direction: column;
  background: var(--bg-color);
  color: var(--text-color);
  align-items: center;
  // 悬浮顶栏是绝对定位的毛玻璃条（不占文档流），滚动内容顶部在这里让出它的高度：
  // 初始位置不被遮住，往下滚时内容从顶栏底下穿过，玻璃的模糊效果才看得见。
  padding-top: var(--header-total-h);
}

// 这里原本有一条 scoped 的 `@media (max-width: 768px) { .desktop-only { display: none } }`，
// 用来压住 DesktopMainView 里写错的 `display: block`。现在 DesktopMainView 自己
// 用 @include rp.phone 正确隐藏，全局工具类 html[data-layout="mobile"] .desktop-only
// 也做了兜底，这条跨组件的 scoped 覆盖规则不再需要（它依赖父组件作用域属性打到子组件根元素，
// 顺序一变就失效，属于典型的隐性耦合）。
</style>
