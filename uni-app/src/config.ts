/**
 * 接口基址
 *
 * 生产 / H5 生产：`VITE_API_BASE_URL` 是单个绝对地址（如 https://meowmemoirs.cn）。
 * H5 开发：强制空串，走 Vite 同源代理（/mm → VITE_API_PROXY_TARGET）。
 * 小程序开发：`VITE_API_BASE_URL` 可以是**逗号分隔的候选列表**（由
 *   scripts/dev-env.mjs 自动扫描本机网卡生成），运行时由 libs/http/apiBase.ts
 *   并行探测、选第一个可达的地址，换网段/Wi-Fi 不用改配置。
 */
const ENV_API_BASE: string = String(import.meta.env.VITE_API_BASE_URL ?? '').trim();

let apiBaseList: string[] = ENV_API_BASE
  .split(',')
  .map((item: string) => item.trim())
  .filter(Boolean);

// #ifdef H5
// H5 开发模式强制走同源代理；生产构建仍用 .env.production 的绝对地址
if (import.meta.env.DEV) apiBaseList = [''];
// #endif

// 没配置时：先默认本机开发后端（开发环境），生产打包通常会带 .env.production
if (apiBaseList.length === 0) {
  apiBaseList = ['https://meowmemoirs.cn'];
}

// 生产/正式包强制只保留第一个候选：多候选列表只应由开发脚本为局域网探测生成，
// 若生产环境变量误带入多个地址，启动探测会把登录令牌发往不确定的主机（安全审计 FE-07）。
if (import.meta.env.PROD && apiBaseList.length > 1) {
  apiBaseList = [apiBaseList[0]!];
}

/** 候选接口基址（生产只有 1 个；小程序开发可能有多个，按顺序探测） */
export const API_BASE_CANDIDATES: readonly string[] = apiBaseList;

/** 兼容旧代码：默认取第一个候选（页面里的文件 URL 请改用 libs/http/apiBase.ts 的响应式 apiBase） */
export const API_BASE_URL = apiBaseList[0]!;

/**
 * 认证服务基址（独立 auth 服务，auth.meowmemoirs.cn）。
 *
 * - 生产：`VITE_AUTH_BASE_URL` 必须是绝对地址（构建时写死）；
 * - H5 开发：强制空串，走 Vite 同源代理（/mm/Auth、/mm/LoginRecords）；
 * - 小程序开发：没配置时从 API 候选推导同一台机器的 5212 端口，运行时探测可达性。
 */
const ENV_AUTH_BASE: string = String(import.meta.env.VITE_AUTH_BASE_URL ?? '').trim();

let authBaseList: string[] = ENV_AUTH_BASE
  .split(',')
  .map((item: string) => item.trim())
  .filter(Boolean);

// #ifdef H5
// H5 开发强制同源代理；生产构建仍用 .env.production 的绝对地址
if (import.meta.env.DEV) authBaseList = [''];
// #endif

/** 从 http://ip:5211 推导 http://ip:5212（小程序开发同一台机器）。 */
function deriveAuthBase(apiBase: string): string {
  if (!apiBase) return '';
  const matched = /^(https?:\/\/[^/:]+)(?::\d+)?\/?$/.exec(apiBase);
  return matched ? `${matched[1]}:5212` : '';
}

// 小程序开发没有代理，也没单独配置 auth 基址时，按 API 候选推导 auth 候选。
if (authBaseList.length === 0 && import.meta.env.DEV) {
  authBaseList = Array.from(
    new Set(apiBaseList.map(deriveAuthBase).filter((item) => item.length > 0)),
  );
}

if (authBaseList.length === 0) {
  authBaseList = ['https://auth.meowmemoirs.cn'];
}

// 同上：生产/正式包只允许一个认证基址，不做多候选探测。
if (import.meta.env.PROD && authBaseList.length > 1) {
  authBaseList = [authBaseList[0]!];
}

/** 候选认证服务基址（生产/H5 只有 1 个；小程序开发可能多个，运行时探测） */
export const AUTH_BASE_CANDIDATES: readonly string[] = authBaseList;

export const APP_TITLE = import.meta.env.VITE_APP_TITLE ?? '喵咪记事簿';
