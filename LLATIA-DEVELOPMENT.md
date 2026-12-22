# LATIA Agent 社区版开发

Electron / TypeScript 前端调用 `backend/llatia` 中的 C# Agent 主机，提供工具执行、上下文压缩、持久记忆、本地推理和 LATIA Companion API。社区版不包含商业多端中继和远程画面操控。

## 构建前提

- Node.js 24、pnpm 10.33、.NET SDK 10。
- 与当前 C# 接口兼容的已修补 LLamaSharp 源码目录，其中必须存在 `LLama/LLamaSharp.csproj`。此依赖仍用于编译，不代表推理必须经过 LLamaSharp。它不随本仓库提供；仅克隆本仓库尚不足以完成后端构建。不要随意替换为旧的 NuGet 二进制来绕过依赖检查。
- 使用本地模型时，另外准备模型文件和适配的推理环境。Strata / MTP 仅用于已适配模型与环境；llama.cpp 路径使用 C++ `llama-server`。构建脚本会验证或准备对应运行组件，不包含模型授权。

```powershell
corepack pnpm install --frozen-lockfile
$env:LLATIA_LLAMA_SOURCE = 'C:/path/to/LLamaSharp'
# 若 dotnet 未加入 PATH，可设置 SDK 可执行文件的绝对路径。
# $env:LLATIA_DOTNET = 'C:/path/to/dotnet.exe'
corepack pnpm build:backend
corepack pnpm build
corepack pnpm dev
```

`LLATIA_LLAMA_NATIVE_DIR` 可指定自行准备的兼容 llama.cpp 原生库目录。`LLATIA_BACKEND_EXECUTABLE` 可在开发时指向已构建的 C# 主机。正式打包前需要生成 `resources/llatia`；自包含后端不要求最终用户另装 .NET。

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

存储验证需要上述 LLamaSharp 构建依赖。原生 Agent 集成测试另需设置 `LLATIA_TEST_BACKEND`；已有 `smoke:embedded` 检查鉴权、玩家记忆隔离及重启持久化。测试应使用独立临时数据、假模型和假凭据，不调用真实收费服务。
