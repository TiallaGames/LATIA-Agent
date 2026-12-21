# 本地 AI 的推理与逐句语音

本地 GGUF（模型选择为 `local`）的 Chat 回复，使用 GPT-SoVITS 或 TIALLA AI 语音时，复用逐句音频事件与顺序播放器：

- 实时语音：完整短句合成后，一起发送该句文字与独立音频；不再等整段模型回复。
- 延迟语音：文字立即返回，语音在后台逐句生成并按顺序播放。
- 关闭语音：不启动自动合成，保留手动朗读。

本地模型生成、串行 TTS 合成和客户端播放可以重叠。按中英文句末标点切分，普通长句最多 160 字符；思考事件不进入合成，跨帧 think/analysis/reasoning 标签和代码块也不朗读。自动语音沿用每轮 2000 字符、16 MiB 音频预算。PCM16 WAV 统一为 16 kHz 单声道；完整回听合并 PCM 数据，不拼接 RIFF 容器。某句合成失败仍继续返回文字，不将不完整音频保存为完整回复的回听缓存。

为缩短首段等待，首段累计到 14 个字符（含标点）后可以在中英文逗号处提前提交，数字后的英文逗号除外。后续优先保留整句。仅含标点的片段和未闭合的围栏代码不会送去合成。GPT-SoVITS 单独判断参考音频文本和朗读文本的语言，默认日语样本可用于中文回答。纯汉字片段默认按中文处理。80 字符以内采用 cut0，避免把短句二次拆开，长段使用 cut5。

取消会传到正在执行的 GPT-SoVITS 请求，包括响应正文读取；候选正文降级为工具过程时，取消尚未交付的合成并清除旧缓冲。客户端收到本地接管事件后停止重复发起逐句合成。其他 TTS 引擎继续沿用已有流程。

文本推理沿用已有 GPU 自适应卸载、Flash Attention、默认关闭思考。客户端自管的 llama-server 请求显式启用 `cache_prompt`，提高重复系统提示与会话前缀的复用机会；显式开启思考仍被尊重，外部兼容接口不接收这些本地专用参数。不把 MLX 的专用选项直接传给 GGUF 后端。

逐句接收的 WAV 转成 16 kHz 后，只在开头 1.25 秒内寻找首次达到 48 / 32768 振幅的样本，并保留它之前的 90 毫秒。保留句尾、整段静音和更长的停顿。回听合并时不会再做一次裁剪。

### 与 TiaraMascot 茶室共用的开发环境

LLATIA 沿用所选语音服务。若本机调试使用 GPT-SoVITS v5turbo，且每次遇到新长度的句子都要等待几十秒，可在装有两个项目和现有语音环境的 Windows 上单独启动低延迟服务。使用空闲端口，避免影响已在运行的节点。

```powershell
$stack = 'D:\Projects\CodeX\voice-stack'
$env:PATH = "$stack\envs\gpt-sovits;$stack\envs\gpt-sovits\Library\bin;$stack\envs\gpt-sovits\Scripts;$env:PATH"
$env:PYTHONUTF8 = '1'
& "$stack\envs\gpt-sovits\python.exe" 'C:\TIALLA\TiaraMascot\Tools\voice\serve_api.py' --stack $stack --port 9888
```

将 LLATIA 的本地 GPT-SoVITS 地址设为 `http://127.0.0.1:9888`，保持已安装的参考音频路径及对应文稿。启动器关闭 cuDNN 对新长度的重复测速。仅首次加载和预热仍可能较慢。退出时用 Ctrl+C 停止该服务。茶室排练默认使用临时端口的独立进程，随退出释放，请勿将这个临时端口写入 LLATIA。没有手动更改配置时，LLATIA 的服务地址保持原样。

验证（仓库根目录，使用项目要求的 Node/pnpm 与 .NET SDK）：

```sh
pnpm run check:main
pnpm run check:renderer
pnpm exec vitest run src/main/llatia/agent-adapter.unit.test.ts src/main/llatia/local-reply-voice.test.ts src/main/llatia/reply-wave.test.ts src/main/tts/gptsovits-engine.test.ts src/main/services/tts/tts-voice-mode.test.ts src/renderer/react/features/chat/tts/early-tts-queue.test.ts src/renderer/react/features/chat/pages/run/AgentRunController.test.ts
# 使用本项目匹配的 LLamaSharp 源码位置
dotnet run --project scripts/llatia/tests/local-inference/LocalInferenceProbe.csproj -c Release -p:LlatiaLlamaSharpSource=/path/to/LLamaSharp
```

这些检查覆盖首句早于模型结束、两种语音模式、关闭、取消、思考过滤、预算、PCM 完整时长和客户端不重复合成。实际延迟取决于 GGUF 模型、硬件和语音服务；此前 MLX 推理节点的测速不代表这条本地 GGUF 流程的实测收益。逐句播放仍可能因下一句合成较慢而出现间隔。

## 中日英混读

GPT-SoVITS 的 WAV 合成先按标点划分短句，再将中文、日文、英文词组明确指定为 all_zh、all_ja、en，避免整段因含假名而把中文汉字按日语读。日语汉字与相邻假名保留为同一短句；相邻同语言片段合并，参考录音语言不随正文改变。数字小数不拆断，合成结果仍合并为一个合法 WAV；逐句自动合成也使用同一规则。MP3 请求使用 auto 并保留原有格式，不承诺与 WAV 相同的逐语言强制效果。

纯汉字同形词以及没有标点的中日混合仍可能有歧义，自动默认中文；底层调用可通过 textLanguage 明确指定 all_ja。测试另运行 `pnpm exec vitest run src/shared/speech-languages.test.ts src/main/tts/gptsovits-engine.test.ts`。
