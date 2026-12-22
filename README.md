<div align="center">

# LATIA-Agent

**A local-first desktop AI Agent workspace that works in your files, runs a real non-blocking terminal, remembers across sessions, and also powers a live 3D AI companion.**

[Download Installer](https://tialla.org/latia-agent#downloads) · [TIALLA Cloud AI & Account](https://tialla.org/account) · [Watch LATIA Live on Twitch](https://twitch.tv/latia_tialla) · [LATIA 3D Game](https://tialla.org/games/latia?utm_source=github#early-access) · [简体中文](README.zh-CN.md)

![LATIA Agent Workspace](https://tialla.org/assets/official/latia/e5a122490626aa5b-llatia-workspace-en.webp)

</div>

---

## Features

- **Real AgentWorkspace (Work / Code / Learn / Chat)**: Read and edit project files, view structured Transcripts and live Todos, manage context budgets with automatic compaction, and control execution with graded permissions (`Manual` / `Smart` / `Auto` / `Full Access`).
- **Independent Non-Blocking Terminal (`Ctrl+\``)**: Built-in OS subprocess terminal (PowerShell / Bash / CMD) so `Grep`, `AST-Grep`, `Glob`, and shell commands run asynchronously without freezing the UI.
- **Local AI & Your Own API Keys**: Strata inference with neural MTP for registered Qwen4 models, shared local model ownership, and strict JSON Schema validation. Existing llama.cpp support remains available for other GGUF models. BYOK supports OpenAI, Anthropic, Gemini, DeepSeek, Kimi Code, and custom OpenAI-compatible endpoints. See the [Strata setup guide](scripts/llatia/strata/README.md).
- **TIALLA Cloud AI (Optional)**: Local models and BYOK require **no login**. Optionally sign in to your [TIALLA Account](https://tialla.org/account) for **5 free cloud requests/day**, or upgrade to the **\$4/mo TIALLA AI subscription** (100/day + prepaid credit packs) shared across desktop and web chat.
- **Extensible Ecosystem**: Native **MCP** server support, reusable **Skills**, **Plugins**, and persistent cross-session **Memory**.

![LATIA Agent Memory & Settings](https://tialla.org/assets/official/latia/48a261863b562466-llatia-memory-en.webp)

---

## Quick Start

Want a ready-to-run desktop installer? Download directly from **[tialla.org/latia-agent](https://tialla.org/latia-agent#downloads)**.

To build from source, you need **Node.js 24**, **pnpm 10.33** (`corepack`), and **.NET 10 SDK** (for the C# backend; see [LLATIA-DEVELOPMENT.md](LLATIA-DEVELOPMENT.md)):

```bash
git clone https://github.com/TiallaGames/LATIA-Agent.git
cd LATIA-Agent
corepack pnpm install
corepack pnpm run build
```

Set `LLATIA_LLAMA_SOURCE` per [LLATIA-DEVELOPMENT.md](LLATIA-DEVELOPMENT.md), then build the C# backend and launch:

```bash
corepack pnpm build:backend
corepack pnpm dev
```

---

## Meet LATIA — 3D Desktop Companion Game & Live AI VTuber

**LATIA-Agent** also powers **LATIA**, our upcoming 3D desktop companion & creative life game from **TIALLA** — and her **24/7 autonomous 3D AI VTuber** streaming live on Twitch!

<div align="center">

![LATIA — 3D Desktop Companion](https://tialla.org/assets/official/latia/46f95ce818dc214d-front.jpg)

| Focus Together | Keep a Polaroid | Decorate Her Room |
| :---: | :---: | :---: |
| ![Focus together](https://tialla.org/assets/official/latia/6e7beee4b735264e-focus.jpg) | ![Keep a polaroid](https://tialla.org/assets/official/latia/8718da9f37d47cb4-polaroid.jpg) | ![Her room](https://tialla.org/assets/official/latia/898b92e862af0c03-room.jpg) |

</div>

- **Watch LATIA Live on Twitch**: [twitch.tv/latia_tialla](https://twitch.tv/latia_tialla) — Chat in English, Japanese, or Chinese, play Gomoku against her, or study together in her sunlit tea room.
- **LATIA 3D Game (Coming Soon on Steam)**: [Reserve Early Access at tialla.org/games/latia](https://tialla.org/games/latia?utm_source=github#early-access)
- **TIALLA Official Website**: [tialla.org](https://tialla.org) · **ELENOA (Fantasy Action RPG)**: [tialla.org/games/elenoa](https://tialla.org/games/elenoa)

---

## License & Security

- Application source code in this repository is licensed under the **[GNU Affero General Public License v3.0 (AGPL-3.0)](LICENSE)**.
- Third-party notices and asset licenses: [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) · [MODEL_LICENSE.md](MODEL_LICENSE.md)
- Data flow & security reporting: [DATA_FLOW.md](DATA_FLOW.md) · [SECURITY.md](SECURITY.md)
