# Codex Account Manager 2.4.20

发布日期：2026-12-05

基于 2.4.17 轻量构建标准发布，保留完整账号隔离切换、两级自动轮换、本地网关、满载快重试（Capacity Relay）、紧凑卡片布局、原生 Fast 模式、主题库与内置 Codex CLI 0.163.0（支持同 CLI 版本轻量更新包硬链接复用）。本次更新专门修复**新安装管理器并登录兼容 API 中转站后原有聊天记录和自定义文件夹“看不见”**的问题（历史会话文件本身并未丢失，升级后重新点击一次「Codex 启动」即可自动找回全部历史对话）。

## 中转站与跨账号聊天记录可见性修复（Windows）

- **全量兼容任意历史 `model_provider` 迁移**：修复切换至中转站账号时 `state_5.sqlite`（及 `sqlite\state_5.sqlite`）仅迁移固定白名单 `model_provider` 的限制。无论安装本软件前使用的是官方默认 `openai`、还是其他切换工具或手动配置的第三方中转站自定义 `model_provider`（如 `sub2api`、`cpa`、`crs`、`custom` 等），切换账号时均保留每条对话原有的模型与推理强度，并将其 `model_provider` 无损对齐至当前活跃账号，避免被 Codex `thread/list`（`modelProviders: null`）过滤隐藏。
- **适配 Codex Desktop 26.1201+ 的 `.codex-global-state.sqlite` 与 `signed-out` 作用域**：
  - 新版官方桌面端已将侧边栏与全局状态迁移至 `.codex-global-state.sqlite`，且在登录 API Key / 中转站（无双登录 OAuth 身份）时切换至 `electron-owner-atoms:signed-out` 作用域与 `__local__` 目录桶。
  - `ChatSectionSynchronizationService` 现已原生支持读写 `.codex-global-state.sqlite`（带自动备份与幂等校验），即使新安装用户仅添加了中转站账号、未在管理器内登记原官方账号，也能自动从已有的官方账号作用域提取自定义聊天文件夹与对话归类同步至 `electron-owner-atoms:signed-out` / `__local__`。
  - 侧边栏状态归一化同步覆盖 `.codex-global-state.sqlite` 与 `.codex-global-state.json` 下的 `electron-owner-atoms:signed-out` 及所有已有 owner 作用域，自动展开 `chats / pinned / threads` 并设为全局时间序列表模式（`mode = "list"`），防止切到中转站后因回退到默认 `mode = "project"` 而隐藏非当前启动目录下的全部历史对话。
- **同步对齐新版桌面端 `sqlite\codex.db` 物化目录**：切换账号时同步更新正式版 `sqlite\codex.db`（及开发版 `sqlite\codex-dev.db`）中本地会话的 `local_thread_catalog.model_provider`、清除 `missing_candidate` 标记并重置 `local_thread_catalog_sync_state` 水位线，确保桌面端启动后立即全量刷新显示所有本地历史任务；删除任务墓碑清理同步覆盖 `sqlite\codex.db`。
- **补齐 CLI 启动与配置复用重启路径的历史对齐**：在「CLI 启动」（`PrepareWindowsClientAccountAsync`）及当前账号未运行客户端时的配置复用启动分支中统一执行幂等的历史数据库对齐与目录同步，即使此前运行过 CLI 扫描重置了 `model_provider`，再次启动桌面端也会自动恢复可见。
- **管理器内置「聊天记录」跨全源查询**：`CodexAppServerClient.ListThreadsAsync` 请求 `thread/list` 时显式携带 `"modelProviders": []`，确保管理器自身的「聊天记录」页面在任何时刻均能跨所有 `model_provider` 完整展示全部本地对话。

## macOS 版本同步

- macOS 安装包同步递增版本号至 `2.4.20`，保持双端发布与自动更新清单版本一致。

## 安装与自动更新

手动全新安装请下载 `CodexAccountManager-Windows-2.4.20.zip`（或 `CodexAccountManager-macOS-2.4.20.zip`）；已安装包含 Codex CLI 0.163.0 的 Windows 客户端在点击「检查更新」时将自动选用轻量的 `CodexAccountManager-Windows-AppUpdate-2.4.20.zip` 快速升级。升级完成后，点击中转站账号的「Codex 启动」即可自动恢复显示全部历史聊天记录与自定义目录。
