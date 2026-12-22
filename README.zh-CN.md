# LATIA Agent

本地优先的 AI Agent 工作区，支持本地推理、云端模型、工具执行、上下文与长期记忆，以及个性化角色陪伴。

[下载官方版](https://tialla.org/latia-agent) · [English](README.md) · [简体中文](README.zh-CN.md)

- **Agent 工作区**：Chat / Work / Code / Learn 模式，项目文件、结构化 Transcript、实时待办、异步系统 Terminal、浏览器工具和分级执行权限。
- **本地 AI**：支持 Qwen4 等适配模型的 Strata 与 MTP，共享模型管理、上下文控制和结构校验；其他受支持的 GGUF 模型可使用 llama.cpp。
- **记忆与扩展**：长期记忆、上下文压缩、项目约定、MCP、Skills 和插件。
- **角色陪伴**：表情、桌面伙伴，以及通过配置的语音服务进行对话和重播。
- **可选云服务**：自备服务商账号或 API Key。OpenRouter 官方 OAuth PKCE 登录消耗本人 OpenRouter 余额，与 TIALLA AI 分开计费。TIALLA 登录可选，文本和语音合成共用额度，合成另扣、缓存重播不扣；方案以付款页为准，托管 GPT/Claude 暂未开通。

社区版不包含官方版的多端操控。LATIA 3D 是独立产品；Agent 保留兼容的伙伴通信接口。

## 构建

需要 Node.js 24、Corepack / pnpm 10.33 和 .NET 10 SDK。仓库已包含全部 C# 工程源码；构建不需要 LLamaSharp、私有仓库、账号或 API Key。模型权重与推理运行时另行配置。详见[开发说明](LLATIA-DEVELOPMENT.md)。

```powershell
git clone https://github.com/TiallaGames/LATIA-Agent.git
cd LATIA-Agent
corepack pnpm install --frozen-lockfile
corepack pnpm build
corepack pnpm dev
```

`build` 同时编译 C# 后端与 Electron 前端；`dev` 也会自动准备后端。仅开发前端可用 `corepack pnpm build:frontend`。CI 检查 Windows、macOS、Linux 源码构建；原生桌面集成能力依平台而定。

应用源码采用 [AGPL-3.0](LICENSE)。第三方代码、模型和角色素材保留各自的许可条件。[第三方声明](THIRD_PARTY_NOTICES.md) · [模型与素材条款](MODEL_LICENSE.md) · [数据流](DATA_FLOW.md) · [安全反馈](SECURITY.md)。
