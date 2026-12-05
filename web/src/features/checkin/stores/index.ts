import { defineStore } from "pinia";
import { checkinApi } from "../api";
import type {
  CalendarItem,
  CheckinDetail,
  CheckinRecord,
  RetroCheckinRecord,
} from "../types";


export const useCheckinsStore = defineStore("checkins", () => {
  const calendar = ref<CalendarItem[]>([]);
  const calendarByPlan = ref<Record<number, CalendarItem[]>>({});
  /**
   * 月历数据是否正在请求中。
   *
   * 桌面端 /home 的月历在请求期间要渲染骨架屏：如果直接让日历按「还没加载出来的
   * 空数据」去算状态，范围内已经过去的日期会被算成「错过」；网络慢的时候，
   * 用户会误以为这个月全都没打卡。骨架屏 + 加载动画明确告诉用户「数据还在路上」。
   */
  const calendarLoading = ref<boolean>(false);

  // 请求序号：快速翻月 / 切计划时只允许最后一次请求的响应落库。
  // 否则慢的旧响应可能后到，把新月份的数据覆盖成旧月份的。
  let calendarRequestSeq = 0;

  async function loadCalendar(
    planId: number,
    year: number,
    month: number,
  ): Promise<void> {
    const seq = ++calendarRequestSeq;
    calendarLoading.value = true;
    try {
      const response = await checkinApi.loadCalendar({
        planId, year, month,
      });
      // 过期请求：期间又发起过新的加载，丢弃本次响应
      if (seq !== calendarRequestSeq) return;
      calendar.value = response.data;
      calendarByPlan.value[planId] = response.data;
    } finally {
      // 只有最后一次请求结束时才收起 loading，避免旧请求把新请求的 loading 提前关掉
      if (seq === calendarRequestSeq) {
        calendarLoading.value = false;
      }
    }
  }

  async function dailyCheckin(payload: CheckinRecord): Promise<void> {
    await checkinApi.Checkin(payload);
  }

  async function retroCheckin(payload: RetroCheckinRecord): Promise<void> {
    await checkinApi.RetroCheckin(payload);
  }

  async function getCheckinDetail(
    planId: number,
    date: string,
  ): Promise<CheckinDetail[]> {
    const response = await checkinApi.GetCheckinDetail({
      planId, date,
    });
    return response.data;
  }

  return {
    calendar,
    calendarByPlan,
    calendarLoading,
    loadCalendar,
    dailyCheckin,
    retroCheckin,
    getCheckinDetail,
  };
});
