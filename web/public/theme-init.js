/**
 * 首屏主题初始化（从 index.html 内联脚本外移）。
 *
 * 为什么外移：内联脚本会迫使 CSP 放开 `script-src 'unsafe-inline'`；
 * 拆成同源静态文件后，生产可以直接用严格的 CSP（安全审计 FE-02/FE-16）。
 *
 * 逻辑与 src/composables/use-theme.ts 保持一致（存储键 "theme" / "themeColor"）。
 * 必须保持「普通脚本」并在 CSS / Vue 之前同步执行：
 * 否则记住夜间模式或自定义色的用户会先看到一帧默认主题。
 */
(function () {
  try {
    var saved = localStorage.getItem("theme");
    var theme = saved === "dark" ? "dark" : "light";
    var root = document.documentElement;
    root.setAttribute("data-theme", theme);
    if (theme === "dark") root.classList.add("dark");

    var savedColor = localStorage.getItem("themeColor");
    if (/^#[0-9a-f]{6}$/i.test(savedColor || "")) {
      root.style.setProperty("--theme-color", savedColor);
      var color = savedColor.slice(1);
      root.style.setProperty(
        "--theme-color-rgb",
        parseInt(color.slice(0, 2), 16) +
          ", " +
          parseInt(color.slice(2, 4), 16) +
          ", " +
          parseInt(color.slice(4, 6), 16),
      );
    }
  } catch (error) {
    /* 存储不可用时保持默认日间主题 */
    try {
      document.documentElement.setAttribute("data-theme", "light");
    } catch (nestedError) {
      /* documentElement 不可用：交给后续脚本 */
    }
  }
})();
