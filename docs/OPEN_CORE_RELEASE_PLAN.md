# LATIA-Agent Open-Core 开源规划与安装包瘦身方案

> 本文档供开发与发布自动化（含 GPT / CI）直接执行。  
> 私有主仓库：`D:\Projects\LATIA-Agent`  
> 公开社区仓库目标目录：`D:\Projects\LATIA-Agent-Community`

---

## 一、开源策略与商业边界（Open-Core + AGPL-3.0）

为避免全量 MIT 开源导致竞品零成本闭源套壳，采用 **Open-Core（开源内核 + 闭源官方增值）** 模式，开源社区版协议切换为 **GNU AGPL-3.0**（附商业双许可说明）。

| 能力模块 | 开源社区版（AGPL-3.0） | 官方发行版（`tialla.org/latia-agent`） |
| --- | :---: | :---: |
| **AgentWorkspace 核心**（对话、Transcript、文件/非阻塞终端、MCP、Skills、记忆） | 完整保留 | 完整包含 |
| **本地 GGUF 推理（`llama-server`）与 BYOK 自带 API** | 完整保留（源码自编译） | 官方预编译一键安装 + 自动更新 |
| **TIALLA 账号、每日 5 次免费云端额度、Stripe 订阅与额度包** | **完整保留**（客户端直连 `tialla.org`） | 内置无缝体验 |
| **跨设备互联 & 远程控屏**（`device-host.ts` / `desktop-devices.ts` / `mac-desktop.ts` / `DevicePanel.tsx`） | **已剥离**（保留编译用空桩） | 独家包含 |
| **Android 移动端工程（`mobile/`）** | **已移除** | 独家包含 |
| **跨账号 OBS 直播音视频中继**（`broadcast-capture.ts` / `broadcast-client.ts` / `BroadcastPanel.tsx`） | **已剥离**（面板引导至官网官方版） | 独家包含 |
| **云端推理服务端（`LLATIA.Inference/`）** | **已移除**（仅部署在 TIALLA VPS，不影响用户端使用云端 AI） | 私有部署 |
| **预编译 CUDA/CPU 运行时与内部设计稿（`docs/design/`、`AGENTS.md`）** | **已移除** | 私有 / 按需组件分发 |

---

## 二、本次安装包与仓库瘦身清单

### 1. 移除无用生产依赖（`package.json`）
- **删除完全未引用依赖**：`llamaindex`（连带移除 `js-tiktoken` 21 MB 与大量传递依赖）、`@anthropic-ai/sdk`、`wink-bm25-text-search`。
- **移入 `devDependencies`（仅构建期/测试期使用）**：`@modelcontextprotocol/server-filesystem`（已打入独立 `filesystem-mcp.mjs`）、`js-yaml`。

### 2. 排除 Windows x64 安装包中的跨平台死二进制与浏览器 WASM（`electron-builder.yml`）
- 排除 `node_modules/onnxruntime-web/**/*`（~50 MB 浏览器 WASM，Electron Node 环境不使用）。
- 排除非 `win32-x64` 平台的 `@ast-grep/napi-*`、`@node-rs/jieba-*`、`@img/sharp-*`（~65 MB 跨平台原生库）。
- 排除仅 macOS 使用的 `node_modules/@nut-tree-fork/**/*` 与 `node_modules/@types/**/*`。

### 3. 压缩超大未压缩 PNG 素材（保持原路径与文件名不变）
- `src/renderer/react/assets/`、`src/renderer/public/stickers/`、`src/renderer/public/avatars/`、`src/renderer/public/context-usage/`（原 2040×2040 5–6 MB/张 → 512px Retina 高清优化 PNG）。
- `assets/latia/`、`assets/ui/`（限制最大边 1024px + PNG 9 级压缩）。
- `models/` 下的 Live2D 贴图原样保留不改动，且已在 `electron-builder.yml` 中排除。

### 4. 官网版发布体量建议（Standard vs Offline）
- **Offline 全量离线版**之所以达到 1.28 GB，主因是打包了 `llama-server` 的 CUDA DLL（744 MB：`cublasLt64_13.dll` 476 MB + `ggml-cuda.dll` 215 MB + `cublas64_13.dll` 53 MB）+ `shadowdesk`（160 MB）+ `mpv`（122 MB）+ `mingit`（90 MB）。
- **强烈建议官网默认提供 `LLATIA_RELEASE_EDITION=standard` 在线组件版**（首次运行按需拉取 `runtime-components.json` 对应组件），配合本次 `app.asar` 瘦身，**官网标准版下载体积可压到 ~150 MB 级别**，极大提升官网下载转化率；离线全量版作为“离线安装包”备用入口提供。

---

## 三、给 GPT / CI 的一键导出与 Git 发布操作步骤

### 步骤 1：更新依赖并校验私有版构建
```powershell
cd D:\Projects\LATIA-Agent
corepack pnpm install
corepack pnpm run build
```

### 步骤 2：一键导出纯净 Open-Core 社区版
```powershell
cd D:\Projects\LATIA-Agent
node scripts/packaging/export-community-opencore.mjs --target D:\Projects\LATIA-Agent-Community --apply
```
> 脚本会自动同步源码、写入 AGPL-3.0 `LICENSE` 与 `OPEN_CORE_BOUNDARY.md`，并保持社区版独立 `README.md` / `README.zh-CN.md` 不被覆盖。

### 步骤 3：校验社区版 TypeScript 编译（必须全部退出码 0）
```powershell
cd D:\Projects\LATIA-Agent-Community
corepack pnpm install
corepack pnpm check:main
corepack pnpm check:preload
corepack pnpm check:renderer
```

### 步骤 4：发布社区版到公开 GitHub 仓库
```powershell
cd D:\Projects\LATIA-Agent-Community
git status
git add -A
git commit -m "chore(open-core): switch to AGPL-3.0, slim assets/deps, and isolate proprietary modules"
git push origin main
```

### 步骤 5：确认检查项（发布前核对）
- [ ] `D:\Projects\LATIA-Agent-Community` 中不存在 `mobile/`、`LLATIA.Inference/`、`docs/design/`、`latia.sqlite`、`AGENTS.md`。
- [ ] `LICENSE` 为 **GNU AGPL-3.0**。
- [ ] `AiUsagePanel.tsx` 与 `TiallaVoiceRelay.cs` 完整保留，社区版可正常登录 TIALLA 账号、使用云端 AI 及 Stripe 订阅/额度包。
- [ ] 私有主仓库仍保持 **Private**，仅公开 `LATIA-Agent-Community` 对应仓库。
