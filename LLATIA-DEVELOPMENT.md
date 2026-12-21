# LATIA 原生桌面分支

基线：Cyrene-Agent `a590675e8b59be4abcc51530d2755e6c013230c6`。

前端、布局、动画、会话数据库与 AG-UI 生命周期沿用上游原生实现。新增 LATIA 模型档案把主 Agent 任务交给 `backend/llatia` 内的 C# 引擎；其它模型档案继续使用原生引擎。C# 提供本地 GGUF 推理、工具循环、上下文压缩、任务记忆、账号、远程 Gateway 与 LATIA Companion API。

新增入口：设置 → LATIA Agent / 本地 AI / Agent 上下文与记忆 / TIALLA 账号。

## 开发

需要 Node.js 24、pnpm 10.33、.NET SDK 10，以及官方 C++ `llama-server` 运行时。

本地 GGUF 推理全部由 llama.cpp C++ `llama-server` 提供，包括 `qwen4exp`（例如 `Qwen4-35B-A3B`）。`build:backend` 会准备 `b12977` 运行时到 `resources/llatia/llama-server`。LLamaSharp 源码仍作为工程依赖保留，但本地加载与推理不再走 LLamaSharp。

```powershell
corepack pnpm install --frozen-lockfile
$env:LLATIA_LLAMA_SOURCE = 'D:/Projects/LLamaSharp'
$env:LLATIA_LLAMA_NATIVE_DIR = 'D:/Projects/LLamaSharp/llama.cpp/build-cuda/bin'
corepack pnpm prepare:llama-server
corepack pnpm build:backend
corepack pnpm dev
```

`LLATIA_DOTNET` 可指定 SDK 可执行文件。`LLATIA_BACKEND_EXECUTABLE` 可在开发时指定已有的 C# 主机。正式构建必须先运行 `build:backend`；安装包携带 `resources/llatia`，用户无需安装 .NET。

默认桌面数据保存在 `%APPDATA%/LATIA-Agent`，不会覆盖 Latia 或旧 LLATIA 数据。`LLATIA_USER_DATA_DIR` 可指定测试数据目录；后端继承 `LLATIA_AGENT_HOME`、`LLATIA_DATA_ROOT` 覆盖项。模型凭据保存在 C# 后端；Electron 的随机本地代理令牌不等于云服务商凭据。

## 验证

```powershell
corepack pnpm check:main
corepack pnpm check:preload
corepack pnpm check:renderer
corepack pnpm test:runtime -- src/main/llatia src/main/orchestrator/build-options.test.ts src/main/updater/update-packaging-config.test.ts
corepack pnpm build
```

原生 Agent 集成测试需要设置 `LLATIA_TEST_BACKEND` 指向构建出的 `LLATIA.Desktop.exe`。测试使用临时数据和本地假模型端点，不使用用户账号、密钥或收费模型。

`test:runtime` 使用 Electron 自带的 Node 运行完整测试，避免系统较早的 Node 24 缺少 `http.setGlobalProxyFromEnv`。完整回归使用 `corepack pnpm test:runtime`；构建完成后使用 `corepack pnpm smoke:desktop` 验证独立桌面、真实 C# 回复、TIALLA 侧栏状态和透明帧桌宠。

LATIA 集成继续由同一 C# 主机的 `--embedded` 模式及 `/api/companion/v1` 提供，鉴权和协议保持原实现。桌面使用 `--workspace-backend`，通过随机令牌保护的回环 RPC/SSE 通信，父进程退出后后端自行结束。

本分支尚未配置 LATIA 自动更新源。`LLATIA_*` 环境变量、IPC 及 C# 命名空间保留原标识，以兼容现有 LATIA 集成。

## Agent 后端对齐

本轮对照本机 Hermes `5fc5c88a30` 与 Cyrene 基线检查实际运行链路，沿用已有的 C# 工具循环、上下文压缩、会话搜索、记忆提供者、MCP 与调度能力。桌面特有的浏览器、渠道、语音与插件实现继续保留。

- 桌面 Full Access / scoped 的任务权限由调用链隔离，不会改写共享配置，也不会放行其它会话的待审批操作。未指定覆盖项的任务继续服从用户设置；显式切换 Auto 后会清理已经失效的桌面审批。
- `read_file` 发现工作区内各级子目录约定，按层级附加到工具结果。同一会话去重，保持 system 提示词不变；越界路径、重解析点和凭据文件不能成为隐式约定来源。
- `skill_manage` 已注册到全局及项目会话，经过现有审批管线执行，复用原有原子写入和 Skill 检查。默认每 10 次成功工具调用提醒整理已验证的可复用流程；高级设置 `skills.creation_nudge_interval=0` 可关闭，设置对新建的会话引擎生效。
- 远程 Gateway 保留自身策略。其协议未提供逐任务覆盖时，客户端会核对已配置的模式，不会为了单次任务修改整个远端配置。

`corepack pnpm test:runtime src/main/llatia/agent-adapter.integration.test.ts` 在配置 `LLATIA_TEST_BACKEND` 后验证真实 C# 文件执行、Skill 落盘、上下文、并行权限、取消和重启恢复。模型端使用隔离的本地测试服务。

## Chat 请求开销

桌面 Chat 模式保留角色、持久记忆及对话历史，移除完整工具说明、工具强制调用提示及全量 Skill 目录。纯问候使用不带附件、严格整句匹配的轻量路径，不广告工具，默认最大输出 256 token；下一条工作请求恢复工具。带有任务描述、附件、计划模式的请求不进入问候路径。实际工具任务仍加载项目约定，Work / Code / Learn 不受此精简影响。用户显式设置的思考模式继续生效。

本机故障会话的系统提示为 21,788 字符；默认空记忆问候的修复后请求低于 1,000 字符。真实 C# 集成测试检查请求大小、无工具问候以及同会话下一条 Chat 文件任务的恢复。性能需按具体模型、硬件和服务端负载实测，不能以本地测试服务耗时当作模型推理速度。

## 记忆链路验证

继续对照 Hermes `5fc5c88a30` 的 memory manager / memory context / checkpoint API v2。本轮修复提供者生命周期的统一脱敏边界；查询改写前后、轮次同步、压缩证据和会话结束均传递脱敏副本，不修改原始会话。展示元数据不交给记忆提供者。召回以历史数据块隔离，分区内去除完全重复的独立条目，保留带不同来源的续行。

本地 RAG 压缩前检查点现在实际消费规范化的用户/助手证据，分段送入现有提取、审查和持久化链路，单条证据也不会因常规提取阈值被忽略。严格模式下，提取器缺失、失败、取消或超时会阻止压缩替换原始上下文；普通模式继续尽力处理。`memory.checkpoint_timeout_seconds` 默认 120 秒，与召回的 8 秒默认预算分开，避免本地模型提取被短超时中断。设置对新会话引擎生效。

桌面角色的 RAG 命名空间与 LATIA 的配对/玩家私有记忆继续隔离，未将玩家资料合并进桌面全局记忆。LATIA `/api/companion/v1` 请求格式、鉴权及本地 GGUF 推理路由保持兼容。

构建后可重复运行：

```powershell
$env:LLATIA_DOTNET = 'C:/TIALLA/LLATIA/.dotnet/dotnet.exe'
node scripts/llatia/smoke-memory.mjs
corepack pnpm smoke:embedded
corepack pnpm smoke:desktop
```

`smoke-memory` 以已构建的真实 C# 程序集运行 17 项检查，覆盖真实 LiteDB 读写、重开恢复、无需向量模型的跨会话召回、角色隔离、失败、取消和独立检查点预算。提取器使用可控测试实现，不调用收费服务。`smoke:embedded` 另外验证真实 HTTP 记忆读写、玩家隔离、凭据拒绝和后端重启持久化。所有检查仅操作 `.artifacts` 下的独立临时资料。
