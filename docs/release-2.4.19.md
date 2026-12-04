# Codex Account Manager 2.4.19

发布日期：2026-12-04

基于 2.4.17 轻量构建标准发布，保留完整账号隔离切换、两级自动轮换、本地网关、原生 Fast 模式、主题库与内置 Codex CLI 0.163.0（支持同 CLI 版本轻量更新包硬链接复用）。本次更新针对 Windows 端恢复紧凑舒适的账号与额度卡片尺寸比例，并在本地网关及管理界面新增可选的**满载快重试（Capacity Relay）**能力。

## 紧凑卡片布局恢复（Windows）

- **恢复 900px 单行横向布局断点与紧凑行高**：修复 2.4.18 在高分屏（如 150% DPI）常规窗口下将横向断点重复乘以 DPI 缩放因子、导致「额度显示」「账号切换」「状态与凭据」「账号轮换」及「代理节点」退化为超长纵向堆叠卡片并产生大面积留白的问题，完整恢复 2.4.17 紧凑利落的单行卡片比例。
- **保留 2.4.18 视觉与交互打磨**：继续保留圆角输入外壳（`ModernInputShell`）、深色自绘表格、搜索框一键清空（`×`）与防抖、重复启动自动唤醒已有窗口、状态栏语义指示点以及 `UiFontCache` 零 GDI 字体句柄泄漏机制。

## 新增「满载快重试（Capacity Relay）」选项（Windows）

- **双入口可视化开关（即时生效）**：
  - **账号轮换页**：顶部「轮换状态」汇总卡片右侧新增 **「满载快重试 / 快重试关闭」** 拨动开关。
  - **系统配置页**：「网关与会话粘性」卡片内新增 **「满载快重试」** 状态行与 **「开启快重试 / 关闭快重试」** 快捷按钮（持久化至 `appsettings.json` 的 `CapacityRelayEnabled`，默认关闭，切换后无需重启 Codex 或本地网关立即生效）。
- **首包前 HTTP / SSE 过载毫秒级快重试**：开启后，Windows 本地网关对尚未向客户端发出任何实质输出内容的请求（含 HTTP `429/500/502/503/504/529` 容量过载响应，以及 HTTP `200 text/event-stream` 握手阶段 2 MiB 预提交缓冲内的 `response.failed` / `error` 过载帧），自动以 `0.3s → 0.5s → 0.7s → 0.9s → 1.0s → 1.2s`（最多 6 次，带 ±15% 抖动，总窗口上限 55s）快速重试。
- **精准过载识别与零误封冷却**：严格仅对 `server_is_overloaded`、`overloaded_error`、`policy_capacity_unavailable`、`model_overloaded`、`service_unavailable`、`CPA upstream HTTP 502/503/504/529` 等瞬态容量过载生效，**不触发 60 秒账号冷却、不污染本地额度耗尽信号**；真实额度或计费限制（`usage_limit_reached`、`insufficient_quota`、`insufficient_balance`、`rate_limit_exceeded` 等）完全原样交由既有轮换或返回逻辑处理。
- **`Retry-After` 1 秒封顶保护**：当快重试次数耗尽仍过载，或 SSE 流已经开始输出正文后中途遭遇过载错误帧时，自动将下游响应头 `Retry-After: 1` / `Retry-After-Ms: 1000` 及错误 JSON / SSE 帧内的重试等待提示封顶为 `1s`（`1000ms`），避免 Codex 客户端进入长达数十秒的退避等待。
- **网关无损协议升级**：本地网关协议平滑演进至 `request-boundary-v21` 并向后兼容运行中的 `request-boundary-v20`，活跃请求结束后自动热交接。

## macOS 版本同步

- macOS 安装包同步递增版本号至 `2.4.19`，保持双端发布与自动更新清单版本一致（注：本次满载快重试与紧凑卡片布局调整为 Windows 端功能，macOS 端未包含本地多账号轮换与满载快重试网关）。

## 安装与自动更新

手动全新安装请下载 `CodexAccountManager-Windows-2.4.19.zip`（或 `CodexAccountManager-macOS-2.4.19.zip`）；已安装包含 Codex CLI 0.163.0 的 Windows 客户端在检查更新时将自动选用轻量的 `CodexAccountManager-Windows-AppUpdate-2.4.19.zip` 快速升级。
