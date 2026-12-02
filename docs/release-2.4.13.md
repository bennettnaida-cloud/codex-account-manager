# Codex Account Manager 2.4.13 更新说明

## 修复内容

1. **兼容 API 流式输出前瞬时上游失败（`CPA upstream HTTP 503` 等）自动安全重试**
   - 针对中转/号池网关先返回 `HTTP 200 text/event-stream`、随后在未产生任何生成内容（无 `response.created`）前直接下发 `event: response.failed`（如 `CPA upstream HTTP 503`、`HTTP 502/504`、过载或纯保活后空流断开）的场景，本地网关在向 Codex 提交下游响应头前（`downstream_bytes == 0`）对 SSE 前导帧做有界窥视。
   - 正常请求收到首个实质事件（如 `response.created`）后透传；命中明确的开场瞬时上游故障时，自动释放失败流并做退避重试（最多重试 2 次，配合 CPA 候补切换），减少 `stream_max_retries = 0` 下偶发 503 直接中断对话的问题。上游是否计费取决于服务商，不能保证失败尝试不计费。
   - 明确排除 `HTTP 400 / 401 / 403 / 404 / 413 / 422` 及 `invalid_request_error`、`authentication_error`、`insufficient_quota` 等确定性错误，绝不盲目重放。

2. **单中转 HTTP `502 / 503 / 504` 与远程压缩重试退避补齐**
   - 兼容 API 在单中转模式（无其它可切换候补账号）遇到直接 HTTP `502 / 503 / 504` 时，新增同中转最多 2 次短暂退避重试（1.0s / 2.2s）。
   - `compact_remote_v2` 远程压缩重试次数提升至 2 次并增加短暂退避，降低瞬时上游拥塞时的连续撞车概率。

## 验证覆盖
- 新增 `IsRetryablePreOutputSseFailure` 与 `PeekCompatibleSsePreludeAsync` 自动化自测（覆盖 `CPA upstream HTTP 503/502/504`、确定性 400 放行不重试、正常流零丢字节透传及纯保活空流 EOF 重试）。
- 完整通过 Windows 全量自测套件与 macOS 单元测试套件。

## 平台与发布范围
- 上述网关压缩与重试修复适用于 Windows；macOS 本次仅同步版本号，尚未包含这些修复。
- GitHub macOS 15 构建任务曾因无法分配托管运行器而取消，发布流程改用 macOS 26 Apple Silicon，保留原生安装、渲染和包校验步骤。
- 本次不修复 HTTP 400 或加密上下文无法解析的问题，也不保证所有长对话压缩均成功。
