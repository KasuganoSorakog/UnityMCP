# Sora Unity MCP

Unity 编辑器与 AI 助手之间的 MCP (Model Context Protocol) 桥接工具。

Fork 自 [CoplayDev/unity-mcp](https://github.com/CoplayDev/unity-mcp)（MIT），面向多 Unity 项目并行开发和长期稳定连接做了深度架构强化：

- **独立端口与身份隔离**：默认使用 `http://127.0.0.1:18080/mcp`，在 Windows/macOS/Linux 上同时双栈监听 `127.0.0.1` 与 `[::1]`（消除 `localhost` IPv4/IPv6 串台），并通过 `/health` 的 `server_flavor: "sora-unity-mcp"` 严格区分上游 CoplayDev（8080）或其他服务，绝不误连、绝不误杀。
- **全机共享中心 Server 运行时**：包内 `Server~/` 首次启动时自动同步到本机共享目录（Windows `%LOCALAPPDATA%/SoraUnityMCP/Server`，macOS `~/Library/Application Support/SoraUnityMCP/Server`，Linux `~/.local/share/SoraUnityMCP/Server`），不再向每个 Unity 项目拷贝 `Tools/MCPForUnityServer`。内置跨进程文件锁、SHA256 源码指纹、旧版本自动升级与“只升不降”保护。
- **独立脱离式进程生命周期**：中心 Server 以无父进程管道绑定的脱离方式启动（日志直接重定向到文件），彻底消除 Unity 域重载或关闭编辑器后 Windows 4KB 管道写满导致的服务假死；停止 Server 通过带本机 token 鉴权的 `POST /admin/shutdown` 优雅退出。
- **双向心跳与域重载无缝恢复**：WebSocket 双向心跳（`pong` ↔ `pong_ack` / `session_invalid`）+ 40s 静默半开检测 + 显式 `goodbye`（区分域重载 / 关编辑器 / 手动断开）；域重载期间 AI 工具调用自动短等重连，关闭编辑器则立即返回 `unity_editor_closed` 与当前在线实例列表。
- **工作区自动路由与防自锁写锁**：多项目并行时优先按 AI 客户端工作区自动匹配对应 Unity 实例，显式传入 `unity_instance` 不再被失效默认实例阻塞；单次写入仅持调用级短锁（结束即释放，解决 Paseo/MCP Hub 断线重连后被旧会话自锁 5 分钟的问题），多步独占修改仍支持显式 `claim_instance`。
- **工具可靠性与隐私**：超时优雅期重分类（`cancelled_before_execution` / `execution_state_unknown` / 迟到成功结果原样返回）、64MB WebSocket 帧上限、默认彻底关闭上游 telemetry 上报，不向任何第三方发送数据。

## 前置要求

- Unity ≥ 2021.3
- 系统已安装 **git**（UPM 通过 git 拉取本包；若网络无法直连 GitHub，也可将包内联到 `Packages/com.sora.unitymcp/`）
- 系统已安装 **[uv](https://docs.astral.sh/uv/)**（uv 会按 `pyproject.toml` 自动准备 Python 3.11–3.14 运行时，无需手动配置虚拟环境）

## 安装（Unity Package Manager）

在项目的 `Packages/manifest.json` 中添加（`#release` 跟踪正式发版分支）：

```json
"com.sora.unitymcp": "https://github.com/KasuganoSorakog/UnityMCP.git#release"
```

或在 Package Manager 窗口 `+` → `Add package from git URL...` 粘贴上面的 URL。

升级：在 Package Manager 选中本包点 **Update** 即可拿到最新正式版；下次启动/打开编辑器时，若当前包版本高于正在运行的共享 Server，会自动同步源码并优雅重启（保留 `.venv`）；多项目混用新旧包版本时遵循“只升不降”原则。需要锁定/回滚到历史版本时，把 `#release` 改成 `#v<版本号>` 即可。

## 使用

1. 打开 **Window → Unity MCP Window**（快捷键 Ctrl+Shift+M）。
2. 点 **启动 Server**（或保持默认的自动启动与自动重连）：
   - 首次启动：自动把包内 `Server~/` 部署到本机共享目录（例如 `%LOCALAPPDATA%/SoraUnityMCP/Server`），优先从包内 `Server~/offline/wheels` 离线安装依赖，无需访问 PyPI。
   - 后续启动 / 打开其他 Unity 项目：直接复用全机同一个中心 Server（监听 `127.0.0.1:18080` 及 `[::1]:18080`），按项目路由会话、互不顶替。
   - 已有旧项目配置（原 `project-local` / `http://localhost:8080`）会在打开编辑器后自动迁移到共享运行时与 `http://127.0.0.1:18080`。
3. 在你的 AI 客户端配置 MCP HTTP 端点 **`http://127.0.0.1:18080/mcp`**（支持 Paseo / Claude Code / Codex / Cursor / Kimi Code / Qoder / WorkBuddy 等；旧项目的 `Tools/MCPForUnityServer` 目录在确认迁移正常后可安全删除）。

### 首次启动的网络说明

包内 wheelhouse 覆盖 **Windows x64、CPython 3.11–3.14**，命中时依赖安装通常只需数秒，不访问网络。其他平台、其他 Python 版本或 wheelhouse 损坏时自动回退到联网安装（最长等待 15 分钟）。

联网回退和首次安装 Python 运行时仍可配置镜像：

```bash
# PyPI 镜像（清华）
setx UV_DEFAULT_INDEX "https://pypi.tuna.tsinghua.edu.cn/simple"
# uv 下载 Python 的镜像（南京大学）
setx UV_PYTHON_INSTALL_MIRROR "https://mirror.nju.edu.cn/github-release/astral-sh/python-build-standalone"
```

## 目录结构

```
UnityMCP/
├── package.json      # UPM 包清单（com.sora.unitymcp）
├── Editor/           # 编辑器端 C#（桥接、UI、服务定位）
├── Runtime/          # 运行时 C#
└── Server~/          # Python MCP 服务端（~ 目录 Unity 不导入，随包分发）
    ├── offline/wheels/  # 离线依赖 wheelhouse（Windows x64, CPython 3.11–3.14）
    ├── scripts/         # wheelhouse 重建脚本
    ├── pyproject.toml
    ├── src/
    └── tests/
```

## 版本约定

- 包版本与服务端版本对齐，格式 `yyyyMMdd.N.0`（如 `20260921.3.0`）。
- 每次发布打 git tag `v<版本号>`，并把 `release` 分支推进到该 tag；各项目通过 `#release` 跟踪（点 Update 升级），需要固定版本时改用 `#v<版本号>`。
- `main` 为开发分支，不保证随时可分发；请勿跟踪 `#main`。

## 运行时检查与安全操作

先调用 `health`，确认目标项目、包/Server 版本、编译与 Play 状态、命令队列和写锁。每个实例的 `connection_history` 包含最近 20 条断线/重连事件（含原因和重连耗时）；日志写入本地滚动文件，不上传。

- **写锁**：跨会话修改同一项目前调用 `claim_instance(action="claim", owner="任务名", ttl_seconds=300)`。活跃调用会续租；完成后 `release`。其他会话的写操作会收到持有者信息，只读工具不受影响。锁只协调 MCP 会话，不能代替人工协调 Unity 编辑器操作。
- **原子 Play/Stop**：`manage_editor(action="play"或"stop", wait_for_completion=true)` 等待状态真正切换；若请求被客户端中断，用 `action="operation_status"` 和返回的 `operation_id` 查询，不要重复发送 Play/Stop。
- **限定模拟**：`play_simulation(entry="Namespace.Type::Method", duration=10)` 只执行明确指定的公开静态无参入口，并按请求截图/采样后自动 Stop、恢复编辑模式。没有合适的业务入口时，不会通过私有方法或修改业务对象来伪造模拟。
- **机位截图**：`capture_view(target="层级路径/骨骼名", angles=["front", "45"], grid=true)` 使用非 XR 临时相机。`angles` 也接受逗号分隔字符串。可用 `preset` 复用已保存的固定或跟随机位（位置和旋转）；Scene 视角可在 **Unity MCP Window → 相机快照** 面板保存。跟随目标未激活时须显式 `include_inactive=true`。`include_overlay=true` 可带字幕层，但与 Game View 的 UI/世界深度可能不同。
- **运行时采样**：`sample_runtime(target=..., properties=["transform.position", "animator"], duration=10)` 返回统计、帧间尖峰和 Animator 状态事件。可用 `ComponentType.field` 读取公开或 `[SerializeField]` 字段，`animator.layer1.normalized_time` 指定层；原始样本默认不返回，必要时设 `include_samples=true`。Animator 未初始化或无 controller 时会给出警告，其他可读字段仍可采样。
- **中断恢复**：采样中退出 Play 或域重载时，结果标记 `partial=true`，可用返回的 `sampleId` 调用 `action="result"` 取回；它不会自行重新进入 Play 或重启采样。临时队列 busy 只在已有样本的结果轮询中等待，不会把新采样误当成已启动。

截图统一保存在 `<项目>/Library/MCPScreenshots/`，返回绝对路径，不导入生成的 PNG。`manage_scene(action="screenshot")` 也使用同步相机渲染；无可用相机时会明确失败并建议 `capture_view`。

### Kimi Code、Qoder、WorkBuddy 与 Paseo 配置

- **Paseo / Claude Code / Codex / Cursor**：将 HTTP MCP URL 配置为 `http://127.0.0.1:18080/mcp` 即可，所有并行打开的 Unity 项目共用此入口。
- **Kimi Code / Qoder / WorkBuddy**：可在 **Unity MCP Window → 客户端配置** 面板中一键配置 `http://127.0.0.1:18080/mcp`，保留已有 MCP Server、权限和其他配置。Kimi 使用 `~/.kimi-code/mcp.json` 与 `config.toml`；Qoder 使用其项目设置；WorkBuddy 使用 `~/.workbuddy/mcp.json`。

自动配置会复用已有 Server 名称，并为只读工具添加允许规则。它不会关闭写操作审批，也不会覆盖无效 JSON/TOML。若 Qoder 已存在 `mcp__UnityMCP_8080__*` 等旧通配允许规则，该规则仍会绕过写操作审批，需要手动收窄；自动配置不会擅自删除。WorkBuddy 的审批文件格式未被本工具假定为已支持，因此不修改其审批文件。

运行时与日志位置：
- **共享服务端目录**：Windows `%LOCALAPPDATA%/SoraUnityMCP/Server`；macOS `~/Library/Application Support/SoraUnityMCP/Server`；Linux `$XDG_DATA_HOME/SoraUnityMCP/Server`（默认 `~/.local/share/SoraUnityMCP/Server`）。
- **日志目录**：Windows `%LOCALAPPDATA%/SoraUnityMCP/Logs`；macOS `~/Library/Application Support/SoraUnityMCP/Logs`；Linux `$XDG_STATE_HOME/SoraUnityMCP/Logs`（默认 `~/.local/state/SoraUnityMCP/Logs`），可通过 `UNITY_MCP_LOG_DIR` 覆盖。`unity_mcp_server.log` 是运行日志，`unity_connection_events.jsonl` 是连接事件日志，`server-launch-<port>.log` 是启动输出日志。

排查探针日志可用 `read_console(filter_text="[Probe]", since_timestamp=<进入 Play 的时间>)`，配合 `types` 和分页缩小范围，避免一次拉取整个 Console。`since_timestamp` 接受 UTC ISO-8601（不带时量按 UTC 读）或 unix 秒/毫秒，由编辑器内的**时间戳控制台镜像**提供（Unity 自身的 LogEntry 没有时间戳），因此只覆盖本次域重载之后、且包已加载的日志；响应里的 `coverage_start_utc` 与 `possibly_incomplete` 会说明这一点。`read_console` 与 `manage_asset(action="search")` 还支持 `regex`（大小写不敏感、≤200 字符、单次匹配 1 秒超时，非法或灾难回溯表达式直接报错，不返回半截结果）；`regex` 与 `filter_text` 同时给出时两者都要命中。若 Unity Console 窗口关掉了 Info 开关，`read_console` 会自动用时间戳镜像补齐被隐藏的普通日志，并在消息里注明有多少条来自镜像。

## 服务端开发自测

```bash
cd Server~
uv run --extra dev pytest
```

## 许可

MIT。保留上游 CoplayDev 版权声明，见 [LICENSE](LICENSE)。
