# macOS ARM64 本机构建

支持 Apple Silicon；完整保留 Electron 界面和独立的 .NET 后端。需要 Node 24、pnpm 10、.NET SDK 10。不需要修改系统默认工具链。

## 准备 LLamaSharp

在仓库外克隆 `https://github.com/SciSharp/LLamaSharp.git`，检出提交 `f3f05eca7abbf50a659d9021dc50b2536b55760e`（0.28.0 发布提交）。以下命令在该依赖目录执行，`LLATIA_ROOT` 指向本项目绝对路径：

```sh
git checkout f3f05eca7abbf50a659d9021dc50b2536b55760e
python3 - <<'PY'
from pathlib import Path
p = Path('LLama/Native/LLamaModelParams.cs')
p.write_text(p.read_text())  # 将 CRLF 标准化为 LF，使补丁可精确应用
PY
git apply --exclude=LLama/LLamaSharp.csproj "$LLATIA_ROOT/backend/llatia/third-party/llamasharp/llatiasdk.patch"
python3 - <<'PY'
from pathlib import Path
p = Path('LLama/LLamaSharp.csproj')
s = p.read_text().replace('    <PackageReference Include="System.Text.Json" Version="10.0.8" />\n', '')
s = s.replace('<PackageReference Include="CommunityToolkit.HighPerformance"', '<PackageReference Include="System.Text.Json" Version="10.0.16" />\n    <PackageReference Include="CommunityToolkit.HighPerformance"')
for name, old, new in [('Microsoft.Bcl.AsyncInterfaces','10.0.8','10.0.16'), ('Microsoft.Bcl.Memory','10.0.8','10.0.9'), ('Microsoft.Extensions.AI.Abstractions','10.6.0','10.7.0'), ('Microsoft.Extensions.Logging.Abstractions','10.0.5','10.0.9')]:
    s = s.replace(f'Include="{name}" Version="{old}"', f'Include="{name}" Version="{new}"')
p.write_text(s)
PY
```

项目补丁的 csproj 上下文来自稍后的依赖版本，因此单独调整包版本；保留 NuGet 安全审计，不降低既有依赖版本。

## 构建和打包

准备官方 llama.cpp macOS ARM64 Metal 发行运行库目录（本机构建已使用 b13465），需同时包含 `llama-server`、dylib 和 Metal 资源。不要仅复制主程序。

```sh
export LLATIA_LLAMA_SOURCE=/absolute/path/to/LLamaSharp
export LLATIA_LLAMA_SERVER_SOURCE=/absolute/path/to/llama-b13465
# 可选：export LLATIA_DOTNET=/absolute/path/to/dotnet
pnpm install --frozen-lockfile
pnpm run package:mac:dir
codesign --verify --deep --strict release-mac/mac-arm64/LLATIA.app
```

产物为 `release-mac/mac-arm64/LLATIA.app`，可复制到 `/Applications`。运行库复制时会解引用链接，产物不依赖开发目录。提示词和技能放在 `Contents/Resources`，客户端在 Mac 上从该目录读取内置资源。

优先复用本机固定签名身份；未配置本地身份或外部证书时才使用 ad-hoc。本机测试包未使用 Developer ID 公证。PluginHost 使用 .NET SDK 原签名，打包时不重签该目录，以保持后端绑定的可执行文件哈希有效。

## 验证

```sh
pnpm run test:runtime -- src/main/llatia/agent-adapter.unit.test.ts src/main/llatia/tool-display-name.test.ts src/main/external-content-paths.test.ts
node scripts/llatia/smoke-macos.cjs /Applications/LLATIA.app/Contents/Resources/llatia/LLATIA.Desktop
dotnet run --project scripts/llatia/tests/network/NetworkProbe.csproj -- "$PWD/resources/llatia"
dotnet run --project scripts/llatia/tests/keychain/KeychainProbe.csproj -- save
dotnet run --project scripts/llatia/tests/keychain/KeychainProbe.csproj --no-build
```

Keychain 检查使用合成令牌，验证跨进程恢复、用途隔离和密文篡改拒绝；不读取账号令牌。macOS 凭据使用登录钥匙串保护密钥，Windows 继续使用 DPAPI。

打开应用后使用自己的 TIALLA 账号登录，再选择线上 AI 进行聊天和语音测试。Mac 版不包含 Windows 原生 Computer Use 和 Windows 安装器；相关能力明确返回不可用。不要从推理节点的 worker 注册文件提取凭据作为客户端登录凭据。

## 减少钥匙串重复提示

`package:mac:dir` 通过统一打包入口选择签名。已有固定签名证书时，在本机设置 `CSC_NAME` 为证书名称，或使用 electron-builder 支持的 `CSC_LINK`，并在以后更新中复用相同身份。配置专用本地身份后自动复用；未配置任何身份时采用 ad-hoc 本地签名；临时签名在代码变化后可能重新触发钥匙串确认，不能承诺只确认一次。

不要为减少提示而禁用钥匙串、改用明文保存，或给所有应用开放凭据。系统安全确认由用户在 macOS 提示中完成；不同组件的确认无法由应用强制合并。构建、验证完成后再统一替换一次 `/Applications/LLATIA.app`，避免中间包反复安装。仅修改打包设置时不重新安装正在使用的应用。

可在不打包、不访问钥匙串的情况下检查签名选择：

```sh
node scripts/llatia/package-macos.mjs --print-signing-mode
```

TIALLA 网络回归检查使用真实默认网络规则和流式限长器：验证超过旧 2 MiB 的响应可读取、超过新预算仍被拒绝，以及方法和重定向限制保持。云端单段音频最多 16 MiB，Base64 和 SSE 封装计入 24 MiB 总响应预算。

## 多设备互联（上游 987f553）

Mac 以 `pc / macOS` 上线，使用已验证 TIALLA 账号的独立会话获取一次性连接票据。主工作区的后台定时器保持运行，以维护设备发现和跨端任务唤醒；退出账号会撤销旧连接。一次性票据只供 preload 内部连接使用，不向普通渲染页 RPC 暴露。

在“TIALLA 账号 → 在线设备”查看连接。同账号互联默认开启，可在设备面板关闭本机远程访问；任务目录位于文稿目录的 `LATIA/Tasks`。安装包提供相应文稿访问用途说明。

Mac 可作为会话/任务执行端并查看、操作用户已授权的 Android。Mac 桌面共享使用上游 `mac-desktop.ts`，在已有系统录屏和辅助功能权限后工作；菜单栏显示共享状态并可停止。锁屏、挂起、断线或退出账号会停止共享，不打包 Windows ShadowDesk。

```sh
pnpm run test:runtime -- src/main/llatia/device-host.test.ts src/main/llatia/panel-methods.test.ts src/main/storage/conversation-database.test.ts
cd mobile
npm ci
npm test
npm run build
```

真机互通还需另一台设备分别登录同一账号，并同时打开新版主工作区。上游提供同账号跨网中继；“在线”与会话/屏幕实际连接须分别核对。服务器上线、权限单测不能替代两台物理设备的会话与任务验收。详细协议与 Android 使用步骤见 `mobile/MACOS.md` 和 `mobile/README.md`。

## 固定本机签名与按需安全存储（987f553）

运行 `python3 scripts/llatia/setup-local-signing.py` 创建或复用专用构建钥匙串。私钥仅用于本机 LLATIA 签名；独立构建凭据和元数据位于 `~/.local/share/TIALLA/CodeSigning`，目录 0700、文件 0600，不进入 Git 或应用包。无需登录钥匙串密码，不改动系统信任根。已有身份不自动再生成。

`package:mac:dir` 自动使用该身份，或优先使用显式指定的 CSC_NAME / CSC_LINK。构建期间临时把专用钥匙串加入搜索列表，完成后恢复列表并锁定专用钥匙串。自签名证书以固定指纹用于代码身份，签后验证完整包和证书绑定；不关闭系统校验。PluginHost 不重签，以保持后端哈希绑定。

两个不同程序已验证能在无登录钥匙串提示的情况下签名，并具有相同的证书绑定标识。应用首次从临时签名迁移到固定身份时，现有受保护条目的最终系统决定不由应用控制；不能将此迁移当成以后每次启动都要重新授权。更新时持续复用同一证书。

浏览器面板现在首次使用才恢复加密会话，隐藏的面板不启动安全存储；未连接 Gmail、音乐及未取用的插件密钥不在启动时初始化安全存储。已有密文的加密存储要求保留，拒绝访问时不降级成明文。上述延迟读取、恢复、失败边界及跨账号设备隔离均有测试。

上游 987f553 已去掉同账号重复匹配和共享确认，默认同账号互联可用，并保留关闭本机远程访问、断线/退出清理，以及 Mac 系统级权限检查。

## 本机启动验收

固定签名安装后两次正常退出、启动，均自动恢复 TIALLA 账号且未出现密码请求；设备页显示 Windows TIARA 和 Android NX809J 在线。同账号配对确认不再出现。未执行远程屏幕控制，不能据此声称完整跨设备操作已验收。

原先空的模型目录在文稿目录中，模型监听初始化卡住后端启动。已将本机设置改到 `~/Library/Application Support/LATIA-Agent/Models`，保留原设置备份；没有移动或删除模型。打包后的真实后端握手与 RPC 自检通过。

## 三种回复语音模式

设置页与 Chat 输入框提供实时、延迟、关闭三个图标按钮；同一设置跨窗口同步并持久化。实时模式提示回复会大幅减慢，等待附带音频后显示与播放；延迟模式显示先到的文字，收到完整音频后自动播放；关闭模式保持语音引擎配置和消息手动朗读入口。TIALLA 引擎按整段回复工作，不显示无效的按句切分选项。Chat 朗读上限与独立语音接口统一为 2000 字。

主进程在每次运行时读取设置，后端在运行作用域内传递 voice_mode，音频直接绑定该 runtime.run 的返回结果，避免全局最近音频在并发会话间串音。节点和中转须同时更新；旧中转拒绝该新字段，需要部署 TiallaOps 的 inference-relay 包。

验证：`pnpm run test:runtime -- src/shared/voice-mode.test.ts src/main/settings/settings-facade.test.ts src/main/services/tts/tts-voice-mode.test.ts src/renderer/react/components/VoiceModeSwitch.test.tsx src/renderer/react/features/chat/pages/run/AgentRunController.test.ts`；`dotnet run --project scripts/llatia/tests/voice/VoiceProbe.csproj` 检查请求模式、并发音频隔离、作用域清理。真实合成与系统播放状态单独在安装包验收。

Windows 远端曾返回 EBUSY：每个设备 RPC 都调用凭据同步并改写 agent/.env。现在后端客户端存在时不再重复同步，匹配的环境变量值不再重写。远端 Windows 必须更新这一修复才能复验；不能仅靠更新 Mac 宣称远端问题已消失。

### 本机语音验收记录

实时短句：界面处理 10 秒，生成 257324 字节 / 2.68 秒 WAV；延迟短句：界面处理 15 秒，文字在运行期间已可见，生成 453164 字节 / 4.72 秒 WAV。关闭模式 3 秒返回纯文字，手动点击后生成 276524 字节 / 2.88 秒 WAV 并播放完成。上述耗时对应不同测试文本，仅是单次记录，不作性能对比。

实时长回复：界面处理 36 秒，生成 1528364 字节 / 15.92 秒 WAV；未点击消息朗读按钮即观察到「暂停朗读」，随后自动播放结束。最终包重启自动恢复账号和实时模式，旧回复缓存可再次播放，未出现钥匙串密码请求。

Windows 屏幕未通过，实际错误为远端配置文件 EBUSY；独立修复提交 de215ec。手机测试按所有者要求跳过，手机版正在更新互联模式，不继续要求系统共享确认。客户端最终 108 项测试通过，节点 10 项通过 / 1 项可选联测跳过，中转 7+2 项通过，后端并发音频作用域检查通过。

### 主分支依赖合并

语音及 Mac 修复直接并入 main，并保留上游 e12197e 的依赖更新。修正 @types/ws 清单与锁文件的版本偏差和缺失的 peer 快照。应用 IPC 扫描器和构建脚本使用 TypeScript 编译器 API，TypeScript 7 的入口不再提供该 API，因此固定 6.0.3；其余上游依赖升级保留。适配 Nodemailer 10 的命名类型导出，并在 DOMPurify 返回 null 时拒绝渲染。冻结安装、全量构建及相关回归重新验证。

## Windows 远程点击修复

远程桌面点击使用独立 `/api/remote/click` 输入路径，移动对方真实指针并使用 SendInput；Agent 的后台虚拟鼠标 API 保持原行为。新路径在注入前隐藏本机虚拟光标覆盖层，按捕获屏幕的物理尺寸映射归一化坐标，屏幕尺寸变化即拒绝点击；系统拒绝或部分接受输入均返回失败，部分输入会补发松开按钮。进程使用 PerMonitorV2 DPI 清单，不申请管理员权限，也不尝试操作高权限或安全桌面。

Windows 主进程检查 ShadowDesk 的 remoteClick 能力；旧组件明确要求更新，不回退到不可靠的虚拟点击。点击失败保留共享画面，错误持续显示。Mac 端隐藏观看时无效的设备列表，使完整画面更易显示，并只在当前图片加载后按其实际显示矩形提交左键/右键。请求返回正常仅表示已发送，真实交互需观察目标控件变化。

验证：`pnpm run test:runtime -- src/main/llatia/windows-desktop.test.ts src/main/llatia/device-host.test.ts src/renderer/react/features/settings/RemoteScreen.test.tsx`；`dotnet run --project scripts/llatia/tests/remote-pointer/RemotePointerProbe.csproj`；`dotnet build native/ShadowDesk/ShadowDesk.csproj -p:EnableWindowsTargeting=true -c Release`。Windows 端需拉取 main 并重建/安装客户端（含 ShadowDesk）；仅更新 Mac 无法替换另一台电脑上的输入组件。

### 逐句语音流

TIALLA Qwen4 聊天默认请求 `voice_stream:true`，需要配套新版 inference-relay 和声明 voiceStream 能力的 Inference Node。后端按句组装 WAV，立刻发布会话隔离的 voice.segment；客户端共用自动朗读的顺序播放/取消/暂停机制，首句就绪后显示文字，不等待 runtime.run 终态。结束时合并 PCM 数据保存为一个可回听 WAV，不把各句 RIFF 文件直接拼接；保存完整缓存不阻塞首句播放。旧整段音频仍兼容。

验证：`pnpm exec vitest run src/renderer/react/features/chat/tts/early-tts-queue.test.ts src/renderer/react/features/chat/pages/run/AgentRunController.test.ts`，以及 `dotnet run --project scripts/llatia/tests/voice/VoiceProbe.csproj`。测试包含早到片段、重复片段、播放中断、跨请求隔离、WAV 分片组装和 PCM 合并。
