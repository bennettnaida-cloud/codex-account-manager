# Codex Account Manager

[![Build and publish](https://github.com/bennettnaida-cloud/codex-account-manager/actions/workflows/build-latest.yml/badge.svg?branch=main)](https://github.com/bennettnaida-cloud/codex-account-manager/actions/workflows/build-latest.yml)
[![Latest release](https://img.shields.io/badge/release-latest-7b3fc6)](https://github.com/bennettnaida-cloud/codex-account-manager/releases/tag/latest)
[![License: MIT](https://img.shields.io/badge/license-MIT-2f855a)](LICENSE)

Codex Account Manager 是一个在本机运行的 Codex 多账号管理器。它把每个账号的登录凭据隔离保存，同时让 Codex 桌面客户端和 CLI 共用同一份聊天记录，并提供账号切换、额度查看、本地用量统计、模型价格同步、代理配置和自动更新。

> 本项目是非官方工具，与 OpenAI 没有隶属或背书关系。请只使用自己有权使用的账号、Access Token 或 API Key，并遵守相关服务条款。

## 下载

| 平台 | 安装包 | 校验文件 | 要求 |
| --- | --- | --- | --- |
| Windows | [下载最新一键安装包](https://github.com/bennettnaida-cloud/codex-account-manager/releases/download/latest/CodexAccountManager-Windows-latest.zip) | [SHA-256](https://github.com/bennettnaida-cloud/codex-account-manager/releases/download/latest/CodexAccountManager-Windows-latest.zip.sha256) | Windows 10/11 x64 |
| macOS | [下载最新 Apple Silicon 安装包](https://github.com/bennettnaida-cloud/codex-account-manager/releases/download/latest/CodexAccountManager-macOS-latest.zip) | [SHA-256](https://github.com/bennettnaida-cloud/codex-account-manager/releases/download/latest/CodexAccountManager-macOS-latest.zip.sha256) | macOS 12+，Apple Silicon |

也可以打开 [Latest Release](https://github.com/bennettnaida-cloud/codex-account-manager/releases/tag/latest) 查看版本、发布时间和全部文件。

当前发布版本为 **2.4.41**，Windows 和 macOS 均内置 Codex CLI `0.177.4`。本次更新要求同步升级内置 CLI，Windows 自动更新将下载完整安装包。首次安装请使用上方完整安装包。

### 2.4.41 的更新

- Windows 和 macOS 的内置 Codex CLI 升级至 `0.177.4`，本地网关的备用版本同步更新。新版不会改变账号的模型权限。
- 本次 Windows 自动更新使用完整包替换旧 CLI。手动安装请选择完整包，后续版本在 CLI 匹配时仍可使用轻量更新。
- Windows 管理器优先使用随包安装的 CLI，避免旧的桌面缓存覆盖它。显式指定的 CLI 路径仍然优先。

### 2.4.40 的 Windows 更新

- 启动新窗口时优先使用经过校验的 Windows 应用执行别名。入口不可用时保留原有启动方式。系统响应慢时单独显示等待时长，避免重复打开。
- 输入框统计条可恢复当前登录期间同一对话最近 15 分钟内的有效计时，切换对话后无需等待下一次回复。延迟写入的计时会自动重试。缺少可靠记录时仍显示空值。

### 2.4.39 的 Windows 更新

- 管理器运行期间，在支持的 Codex 桌面版输入框旁显示当前对话的输出速度、缓存和上下文使用情况。点击 `tok/s` 查看最近 15 分钟的速度。有可用 5 小时额度的非 API 账号还会显示剩余比例。
- 打开“额度显示”中的任一账号详情，点击“本轮监测”右侧的 `tok/s`，查看本机全部账号和对话的整体速度。可切换 5 分钟、15 分钟、1 小时、5 小时和今天，并导出 CSV。
- 平均速度为有效请求的输出 Token 总数除以请求总秒数，包含首个 Token 前的等待。本机计时与中转站的计时边界可能不同。缺少可靠计时的请求不参与计算，空闲时段留空。整体速度记录在本机保留 32 天，导出文件仅包含时间、输出 Token、请求时长和速度。
- 减少切换账号时的重复进程检查，改进启动就绪判断，分别提示窗口、后台服务和页面的状态。

## 这个项目解决什么问题

直接使用多个 Codex 账号时，登录文件、账号配置、模型选择和聊天记录通常都位于同一个 `CODEX_HOME`，切换账号容易覆盖凭据，也容易让历史任务跟着账号目录分散。

本项目将这两类数据分开处理：

- 每个账号拥有独立的凭据目录，登录状态、API Key、Access Token 和账号配置互不覆盖。
- 聊天记录集中保存在默认 Codex 目录，切换账号后仍可查看原来的任务。
- 启动 Codex 前只投放当前账号所需的登录与模型配置，不复制或删除共享聊天记录。
- 额度与成本页面只读取官方额度信息和本地自然产生的用量日志，不会为了测额度主动调用模型。
- 模型与价格目录可以通过配置的代理检查官方页面，也允许手动修正并保留内置价格作为离线后备。

## 主要功能

- 管理多个 Access Token 或兼容 OpenAI API 的 API Key 账号。
- 在账号之间切换，并启动官方 Codex 桌面应用或 CLI。Windows 启动过程中可点击其他账号，连续改选仅保留最后一次选择，关闭旧客户端后再启动所选账号。
- Windows 兼容 API 账号通过“Codex 启动”可使用原生 Standard/Fast 选项并保留所选服务层级，无需额外 ChatGPT 双登录；原生 ChatGPT 和普通 PAT 登录保留原有权限规则。
- 聊天页先显示本地缓存，再通过当前 Codex app-server 在后台同步共享目录与短标题；支持打开、归档、取消归档和永久删除，Codex 暂不可用时仍可使用缓存。
- 按账号读取官方额度窗口、重置时间、Credits 和可重置次数。
- 提供使用池与备用池两级账号轮换；PAT、官方 ChatGPT OAuth 和兼容 API 可自定义参与状态与顺序。默认 CPA fill-first 优先使用池内第一个可用账号，失败账号进入短暂冷却，主池不可用时才使用备用池。普通会话标识不覆盖调度顺序；`previous_response_id` 使用独立的已确认绑定，不能跨账号重放。
- Windows 仅在 5h 剩余 ≤10% 时保留额度并暂停账号，周额度不设保留线、用尽后换号，保留对应重置时间。确认的额度耗尽和临时服务故障分开记录；恢复的账号按池内优先顺序重新参与调度。
- 对经本地网关转发的账号，可逐账号选择 `gateway_default / off / device / session / full`：`gateway_default` 沿用旧版客户端元数据过滤，`off` 转发网关允许的指纹字段但不收敛，`device` 只收敛 installation，`session` 还固定账号 session 并按客户端 session 派生 thread，`full` 将 thread/window 收敛到账号 session。可安全重写时，`device / session / full` 对请求头和 JSON 请求体使用同一计划；官方 OAuth 原生直连不受此设置影响。授权、Cookie 以及 ChatGPT/组织/项目/工作区身份头始终不会跨账号透传。
- 会话与 response 粘性缓存只持久化 HMAC 摘要和账号哈希，不保存原始 session、conversation、prompt-cache 或 response ID。
- 从本地 JSONL 与 SQLite 日志统计 Token、缓存写入和逐模型 API 等值成本。
- 提供 1h、5h、今天、本周、本月趋势、模型分布和 CSV 导出。
- 在系统配置中管理项目目录、启动目录、HTTP/SOCKS5 上游代理和自动检测；本地账号网关默认随软件启动，也可手动打开或关闭；PAT 和 API 账号启动需要开启网关。
- 通过代理检查官网模型及价格；价格表可手动编辑、恢复内置值，并按最新模型优先显示。
- 支持暖米白（默认）、紫晶星环（深色）与星梦浅色三种外观模式。
- 从 GitHub `latest` Release 检查更新，显示下载进度，校验 SHA-256 后原位升级并自动重启。
- Windows 更新成功后清理管理器下载缓存和受管旧版本程序；运行中的旧网关、账号、凭据与聊天数据保留，文件被占用时后续启动重试清理。

## 工作原理

```mermaid
flowchart LR
    U["用户选择账号"] --> M["Account Manager"]
    M --> A["账号 A 独立凭据目录"]
    M --> B["账号 B 独立凭据目录"]
    A --> P["投放当前登录与模型配置"]
    B --> P
    P --> H["共享 CODEX_HOME"]
    H --> C["Codex App / CLI"]
    C --> L["共享聊天记录与本地用量日志"]
    L --> S["额度与成本统计"]
    C --> G["本机账号网关（PAT / API）"]
    G --> X["配置的上游代理"]
    X --> O["官方服务 / 所选 API 上游"]
```

### 1. 凭据隔离与聊天共享

账号目录只保存该账号的登录凭据和账号配置。真正启动 Codex 时，管理器会先备份需要保护的现有登录状态，再把当前账号的必要配置原子投放到共享 `%USERPROFILE%\.codex`。历史会话不会随账号切换，也不会因为切换凭据而删除。

### 2. 本机账号网关与中转兼容

Access Token 模式使用只监听回环地址的本机网关。网关校验当前账号及工作区标识，并将请求转发到固定的官方后端；如果配置了上游代理，请求会通过该代理发送。网关不向局域网开放，也不会把多个账号合并成同一份凭据。

Windows 兼容 API 账号同样经过本机网关，再转发至账号自身配置的 API 地址，使用其 API Key、模型和代理。仅清理已确认的两种空页面状态，不生成调用编号，不删除真实工具结果或页面内容，并保留续聊关联。此修复独立于中转站服务器补丁；其他协议差异仍由具体上游决定。

升级后请自行重启管理器，再点击所用 API 账号的启动按钮，使旧版直连配置迁移到本机网关。网关关闭或等待升级时会明确提示，不静默退回直连。

### 3. 官方 Codex 的 Standard/Fast 兼容层

Windows 兼容 API 账号由管理器启动官方 Codex 时，程序会核验进程身份、回环端口和页面目标，在新页面首次加载时通过 CDP 替换匹配已审阅哈希的脚本响应；不会修改已签名的 MSIX 或 ASAR 文件。已打开的窗口不会被自动刷新，错过首次加载不会报告生效。若 Codex 更新后代码契约不再匹配，兼容层会原样放行并记录本机诊断，等待管理器更新。

此功能是非官方的本地界面兼容层。Fast 仍对应 Codex 使用的 `priority` 服务层级；实际端点是否支持、是否可用以及如何计费，始终由服务端或第三方兼容 API 决定，看到按钮不代表获得了额外权限。

### 4. 额度与本地用量

官方额度由每个账号自己的凭据通过只读接口刷新。Token 与成本统计来自本机自然使用产生的日志，并通过增量索引避免每次重新扫描全部历史。界面中的美元金额是按模型价格换算的 API 等值估算，不是官方美元余额或实际账单。

被动额度监测必须由用户手动开启。软件不会发送测试提示、进行压力测试或为了测量而额外调用模型。

### 5. 模型与价格同步

系统配置中的“通过代理检查官网”会执行以下流程：

1. 使用当前代理读取官方模型目录和模型页面。
2. 发现受支持的新模型并解析输入、缓存输入、缓存写入、输出及长上下文价格。
3. 校验结果完整性，成功后保存为本机官网校验目录；失败时保留当前价格，不覆盖可用配置。
4. 模型按版本从新到旧显示，并同步官网推荐的默认模型。

价格表可以手动编辑并保存，也可以恢复安装包内置值。再次成功检查官网后，以官网校验结果为准。这样既能跟随官方更新，也能在官网页面或网络暂时不可用时继续工作。

## Windows 安装与使用

1. 下载 `CodexAccountManager-Windows-latest.zip`，并核对同名 `.sha256` 文件。
2. 完整解压 ZIP，不要直接在压缩软件预览窗口中运行。
3. 双击 `一键安装 Codex Account Manager.cmd`。
4. 安装完成后，从桌面或开始菜单打开 Codex Account Manager。
5. 首次使用先进入“系统配置”，设置项目目录、启动目录和需要的代理。
6. 点击“新增账号”，填写账号名称和独立凭据目录，再录入 Access Token 或 API Key。
7. 在账号卡片检查状态，然后选择“Codex 启动”或 CLI。

默认安装目录是 `%LOCALAPPDATA%\Programs\CodexAccountManager`，不需要管理员权限。程序没有商业代码签名证书；SmartScreen 提示时，请先确认下载地址和 SHA-256，再选择“更多信息 → 仍要运行”。

## 更新与卸载

- 软件会检查 GitHub `latest` Release；确认有新版本后，可在界面中下载并安装。
- Windows 自动更新会在当前安装目录完成覆盖升级并自动重启；账号、设置、工作目录和本地统计都会保留。更新失败时会重新打开原版本并给出日志位置。
- 也可以重新下载并运行一键安装包完成覆盖升级。
- 可从 Windows“设置 → 应用 → 已安装的应用”卸载，或运行安装目录中的卸载脚本。
- 卸载默认保留账号配置、凭据目录和聊天记录，避免误删用户数据。

## 数据与安全边界

公开仓库和 Release 安装包不应包含任何真实账号或运行时数据，包括：

- `accounts.json`、`appsettings.json` 和真实账号目录；
- `auth.json`、Access Token、API Key、Cookie 或代理凭据；
- `sessions`、`archived_sessions`、JSONL、SQLite 和聊天记录；
- 额度快照、本地日志、缓存与用户绝对路径。

发布脚本会检查默认配置、敏感字段、私钥、个人邮箱、本机路径、聊天数据库和调试文件，并在隔离目录执行安装与应用自检。安装包及更新清单都包含 SHA-256 校验值。

请不要把安装后生成的数据目录、Token、日志或整个个人工作目录上传到 Issue、PR 或 Release。

## 从源码构建

Windows：

```powershell
.\Build-CodexAccountManager.ps1
.\Build-OneClickInstallerPackage.ps1
```

构建脚本会下载或使用固定版本的 Codex CLI 运行组件。第三方组件说明见 [THIRD_PARTY_LICENSES.md](THIRD_PARTY_LICENSES.md)。

## 发布方式

仓库使用 [Build and publish latest packages](https://github.com/bennettnaida-cloud/codex-account-manager/actions/workflows/build-latest.yml) 自动发布：

1. 将经过测试的源码和 README 推送到 `main`。
2. 发布前同步根目录 `VERSION`、Windows 运行时版本和 macOS 包版本；GitHub Actions 分别构建并验证两平台安装包，均通过后统一发布。
3. 工作流覆盖 `latest` Release 中固定名称的 ZIP、SHA-256 和 `update-manifest.json`。
4. README 的下载链接始终指向 `latest`，以后无需修改下载地址，也不要把大型 ZIP 提交到 Git 仓库。

因此后续维护时，项目介绍只需更新本 README；安装包由工作流根据 `main` 自动生成并替换。

## 参与和许可

- 开源协作规则：[CONTRIBUTING.md](CONTRIBUTING.md)
- 安全问题：[SECURITY.md](SECURITY.md)
- 开源许可：[MIT License](LICENSE)
