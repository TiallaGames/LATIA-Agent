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

Requires Node.js 24, pnpm 10.33, .NET 10 SDK, and a compatible patched LLamaSharp source checkout for the C# build. The latter is an external build prerequisite, not included in this repository. See [development setup](LLATIA-DEVELOPMENT.md) before building; local models and inference environments are prepared separately.

```powershell
git clone https://github.com/TiallaGames/LATIA-Agent.git
cd LATIA-Agent
corepack pnpm install --frozen-lockfile
$env:LLATIA_LLAMA_SOURCE = 'C:/path/to/LLamaSharp'
corepack pnpm build:backend
corepack pnpm build
corepack pnpm dev
```

Application source uses [AGPL-3.0](LICENSE). Third-party code, models and character assets keep their respective terms. [Third-party notices](THIRD_PARTY_NOTICES.md) · [Model/asset terms](MODEL_LICENSE.md) · [Data flow](DATA_FLOW.md) · [Security](SECURITY.md).
