# LATIA Agent 社区版开发

Electron / TypeScript 前端调用 `backend/llatia` 中的 C# Agent 主机，提供工具执行、上下文压缩、持久记忆、本地推理和 LATIA Companion API。社区版不包含商业多端中继和远程画面操控。

## 构建前提

- Node.js 24、pnpm 10.33、.NET SDK 10。
- 仓库包含全部 C# 工程；NuGet 仅使用公开的 nuget.org 源。无需 LLamaSharp 源码、私有补丁、账号或服务凭据。
- 模型文件与推理环境是可选运行配置，不是编译前提。Strata / MTP 仅用于已适配模型与环境；其他受支持的 GGUF 模型使用 C++ `llama-server`。首次构建不会自动下载大体积模型或 GPU 组件。

```powershell
corepack pnpm install --frozen-lockfile
# 若 dotnet 未加入 PATH，可设置 SDK 可执行文件的绝对路径。
# $env:LLATIA_DOTNET = 'C:/path/to/dotnet.exe'
corepack pnpm build
corepack pnpm dev
```

`build` 编译 C# 后端和全部前端，`dev` 自动编译后端后启动开发界面。构建会提前准备锁定版本的 Electron，避免首次启动才下载而触发启动超时。`build:backend`、`build:frontend` 可分别运行；`dev:frontend` 可复用已有后端。`LLATIA_BACKEND_EXECUTABLE` 可在开发时指向自己构建的 C# 主机。自包含发行后端不要求最终用户另装 .NET。

制作 Windows 发行包使用 `corepack pnpm package:win:dir`，另需 Rust 工具链和 MSVC 构建工具来编译仓库内的原生截图程序。普通前后端构建不要求 Rust；未构建该辅助程序时，依赖它的截图能力不可用。MinGit、mpv 等发行组件由打包命令从公开来源下载并校验。

需要本地 GGUF 推理时，Windows 可运行 `corepack pnpm prepare:llama-server` 下载经过摘要校验的公开运行时，再执行 `corepack pnpm build:backend`。其他平台可将兼容的 `llama-server` 放到 `backend/llatia/runtimes/llama-server` 后构建，或设置 `LLATIA_LLAMA_SERVER_EXECUTABLE` 指向已有程序。Strata 模型在本地 AI 设置中登记各自的运行环境；权重和运行依赖适用其自身条款。

## 数据与服务边界

社区版使用独立的 `LATIA-Agent-Community` 用户数据目录。`LLATIA_USER_DATA_DIR`、`LLATIA_AGENT_HOME`、`LLATIA_DATA_ROOT` 可将测试数据隔离到临时目录。不要将真实账号资料、密钥、模型配置或会话目录提交到仓库。

OpenRouter 使用用户自有账号和余额，与 TIALLA 套餐、文本和语音额度分开计费。桌面登录使用 PKCE S256 和随机 state，回调只监听回环地址。OpenRouter 账号凭据及密钥池使用 Windows 当前用户 DPAPI 或 macOS Keychain 保护；旧记录读取时迁移。其余旧版显式配置文件仍应按敏感数据管理。详见 [DATA_FLOW.md](DATA_FLOW.md)。

LATIA 集成由同一 C# 主机的 `--embedded` 模式和 `/api/companion/v1` 提供。桌面使用 `--workspace-backend`，通过带随机令牌的回环 RPC / SSE 通信；这些兼容标识继续保留。

## 验证

```powershell
corepack pnpm check:main
corepack pnpm check:preload
corepack pnpm check:renderer
corepack pnpm exec vitest run src/main/safe-zip.test.ts src/plugins/installer.test.ts src/renderer/react/features/settings/OpenRouterConnection.test.tsx
dotnet run --project scripts/llatia/tests/openrouter-auth/OpenRouterAuthProbe.csproj -c Release --artifacts-path .artifacts/openrouter-auth
dotnet run --project scripts/llatia/tests/openrouter-storage/OpenRouterStorageProbe.csproj -c Release --artifacts-path .artifacts/llatia
```

`node scripts/verify/community-build.mjs` 核对实际产物、内部工程引用及不再携带 LLamaSharp。CI 从全新检出执行安装、构建和验证，不依赖私有仓库或用户资料。原生 Agent 集成测试可设置 `LLATIA_TEST_BACKEND`；已有 `smoke:embedded` 检查鉴权、玩家记忆隔离及重启持久化。测试应使用独立临时数据、假模型和假凭据，不调用真实收费服务。
