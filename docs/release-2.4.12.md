# 2.4.12

修复兼容 API 账号的远程压缩 (`compact_remote_v2`) 与内置网页搜索 (`/backend-api/codex/alpha/search`) 兼容性，使其使用体验对齐官方账号：

- **内置网页搜索修复 (`/backend-api/codex/alpha/search`)**：
  - 本地 PAT 网关兼容 API 路由白名单新增 `/alpha/search`，不再一刀切拦截返回 `502 Bad Gateway`。
  - 针对兼容 API 上游自动保留搜索请求体并按已同步模型列表安全归一化 `model` 字段（不误触模型额度计数或会话亲和）。
  - 优先转发到兼容 API 上游（例如支持 `/v1/alpha/search` 的 `sub2api`）；若上游明确返回不支持（`404`/`405`/`501` 或不支持端点错误），在双登录模式下自动透明回退到本机共享官方 ChatGPT OAuth 转发至 `https://chatgpt.com/backend-api/codex/alpha/search`（该回退仅限搜索端点，绝不触碰模型请求 `/responses`）。
- **兼容 API 远程压缩 (`compact_remote_v2`) 可靠性加固**：
  - 降低兼容 API 大请求体自动 `gzip` 压缩门槛（由 `32 MiB` 降至 `1 MiB`），并跨请求记忆不支持压缩的账号（遇 `400`/`415` 自动无缝回退明文），大幅降低超大上下文压缩上传耗时。
  - 为兼容 API 的 `compact_remote_v2` 流式压缩增加网关侧缓冲校验、无实质进展（180s）/ 单次总上限（300s）僵死检测与断流/卡死自动重试（期间用合规 SSE 注释保活，完成后一次性回放完整压缩流并过滤无意义 `keepalive` 事件，消除 `unhandled responses event: "keepalive"` 与 15 分钟干等卡死）。
  - 为通用 `text/event-stream` 透传补充逐块 `FlushAsync` 及 360s 纯心跳/静默僵死流看门狗，避免上游保活帧无限续命导致长时间无响应。
- 保留 2.4.11 新增兼容 API 默认模型 `gpt-6.2-astra`、2.4.10 手动回传回调入口、2.4.9 新版 Codex 就绪检测与启动提速，以及既有模型同步、账号轮换、额度统计、代理和主题功能。
- macOS 同步版本号为 `2.4.12`。
