<div align="center">

# LATIA-Agent

**能聊天、能写代码、能操作本地工作区，也能驱动 3D AI 虚拟伙伴的桌面 AI Agent 工作台。**

[下载安装包](https://tialla.org/latia-agent#downloads) · [TIALLA 账号与云端 AI](https://tialla.org/account) · [Twitch 观看拉蒂娅直播](https://twitch.tv/latia_tialla) · [LATIA 3D 桌宠游戏](https://tialla.org/games/latia?utm_source=github#early-access) · [English](README.md)

![LATIA Agent 工作区](https://tialla.org/assets/official/latia/e5a122490626aa5b-llatia-workspace-en.webp)

</div>

---

## 核心特性

- **完整 AgentWorkspace（Work / Code / Learn / Chat）**：在工作目录内查资料、读写修改文件、查看结构化 Transcript 与实时 Todo，支持上下文压缩与分级执行权限（`Manual` / `Smart` / `Auto` / `Full Access`）。
- **独立非阻塞终端（`Ctrl+\``）**：内置独立 OS 交互终端（PowerShell / Bash / CMD），`Grep`、`AST-Grep`、`Glob` 与 Shell 命令全部异步执行，不卡顿主界面。
- **本地 GGUF 推理 + 多云端模型接入**：内置 `llama-server` 推理管理（自动发现多分片模型、`mmproj` 视觉、MoE 混合卸载、KV 缓存量化），同时支持 OpenAI、Anthropic、Gemini、DeepSeek、Kimi Code 与任意自定义 OpenAI 兼容接口。
- **可选 TIALLA 云端 AI**：本地模型与自带 API **无需登录**；登录 [TIALLA 账号](https://tialla.org/account) 可享**每日 5 次免费云端体验**，并支持按需升级 **\$4/月 TIALLA AI 订阅**（每日 100 次 + 预付额度包），桌面端与网页端共用额度。
- **MCP、Skills、插件与跨会话记忆**：灵活接入常用工具，持续保留重要项目上下文与长期记忆。

![LATIA Agent 记忆与设置](https://tialla.org/assets/official/latia/48a261863b562466-llatia-memory-en.webp)

---

## 快速开始

需要开箱即用的桌面安装包，可直接前往官网下载：**[tialla.org/latia-agent](https://tialla.org/latia-agent#downloads)**。

从源码构建需要 **Node.js 24**、**pnpm 10.33**（`corepack`）以及 **.NET 10 SDK**（构建 C# 后端详见 [LLATIA-DEVELOPMENT.md](LLATIA-DEVELOPMENT.md)）：

```bash
git clone https://github.com/TiallaGames/LATIA-Agent.git
cd LATIA-Agent
corepack pnpm install
corepack pnpm run build
```

配置 `LLATIA_LLAMA_SOURCE` 后构建 C# 后端并启动：

```bash
corepack pnpm build:backend
corepack pnpm dev
```

---

## 认识 LATIA —— 住在电脑里的 3D AI 伙伴 & 24/7 虚拟主播

**LATIA-Agent** 同时也是 TIALLA 正在开发的 3D 桌面陪伴游戏 **LATIA** 与 **Twitch 24/7 3D AI 虚拟主播** 的底层驱动引擎：

<div align="center">

![LATIA — 3D 桌面陪伴游戏](https://tialla.org/assets/official/latia/46f95ce818dc214d-front.jpg)

| 一起专注 | 拍立得留念 | 布置她的房间 |
| :---: | :---: | :---: |
| ![一起专注](https://tialla.org/assets/official/latia/6e7beee4b735264e-focus.jpg) | ![拍立得留念](https://tialla.org/assets/official/latia/8718da9f37d47cb4-polaroid.jpg) | ![布置房间](https://tialla.org/assets/official/latia/898b92e862af0c03-room.jpg) |

</div>

- **Twitch 直播间**：[twitch.tv/latia_tialla](https://twitch.tv/latia_tialla)（支持中/英/日三语互动、弹幕五子棋、茶室专注陪伴）
- **LATIA 3D 桌宠游戏（Steam 筹备中）**：[前往官网预约抢先体验](https://tialla.org/games/latia?utm_source=github#early-access)
- **TIALLA 官网**：[tialla.org](https://tialla.org) · **ELENOA 幻想动作 RPG**：[tialla.org/games/elenoa](https://tialla.org/games/elenoa)

---

## 开源许可与安全说明

- 本仓库应用源码采用 **[GNU Affero General Public License v3.0 (AGPL-3.0)](LICENSE)** 许可协议。
- 第三方组件与素材声明见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) 与 [MODEL_LICENSE.md](MODEL_LICENSE.md)。
- 数据处理与安全漏洞反馈见 [DATA_FLOW.md](DATA_FLOW.md) 与 [SECURITY.md](SECURITY.md)。
