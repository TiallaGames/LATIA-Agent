# LATIA Agent

A local-first AI Agent workspace with local inference, cloud models, tools, context, persistent memory and character companionship.

[Download Official Edition](https://tialla.org/latia-agent) · [English](README.md) · [简体中文](README.zh-CN.md)

- **Agent workspace**: Chat / Work / Code / Learn, project files, structured Transcripts, live Todos, asynchronous OS Terminal, browser tools and graded execution permissions.
- **Local AI**: Strata with MTP for supported Qwen4 models, shared model ownership, context control and schema validation; llama.cpp support for other supported GGUF models.
- **Memory & extensions**: Persistent memory, context compaction, project instructions, MCP, Skills and Plugins.
- **Companionship**: Character expressions, desktop companion, voice conversations and playback with a configured voice service.
- **Optional cloud services**: Use your own provider account or API key. OpenRouter OAuth PKCE bills your own OpenRouter credits, separately from TIALLA AI. TIALLA sign-in is optional; its cloud text and voice share an allowance, with synthesis charged separately and cached replay free. Check current plans at checkout; hosted GPT/Claude is not open yet.

This Community Edition does not include the Official Edition’s cross-device control. LATIA 3D is a separate product; compatible companion communication remains supported.

## Build

Requires Node.js 24, Corepack / pnpm 10.33 and .NET 10 SDK. The repository contains all C# project sources; no LLamaSharp checkout, private repository, account or API key is required to build. Model weights and inference runtimes are configured separately. See [development setup](LLATIA-DEVELOPMENT.md).

```powershell
git clone https://github.com/TiallaGames/LATIA-Agent.git
cd LATIA-Agent
corepack pnpm install --frozen-lockfile
corepack pnpm build
corepack pnpm dev
```

`build` compiles both the C# backend and Electron frontend. `dev` also prepares the backend automatically. To build only the frontend, use `corepack pnpm build:frontend`. Windows, macOS and Linux source builds are checked by CI; native desktop integrations depend on the platform.

Application source uses [AGPL-3.0](LICENSE). Third-party code, models and character assets keep their respective terms. [Third-party notices](THIRD_PARTY_NOTICES.md) · [Model/asset terms](MODEL_LICENSE.md) · [Data flow](DATA_FLOW.md) · [Security](SECURITY.md).
