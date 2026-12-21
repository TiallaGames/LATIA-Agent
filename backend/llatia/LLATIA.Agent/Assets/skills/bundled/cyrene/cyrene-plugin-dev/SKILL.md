---
name: cyrene-plugin-dev
description: 为 LLATIA 开发、验证和安装原生插件时使用。使用 C# Plugin SDK 和隔离插件宿主，不生成无法由 LLATIA 加载的 Cyrene TypeScript 插件。
version: 1.0.0-llatia.1
license: MIT
metadata:
  llatia:
    category: software-development
    adapted_by: TIALLA
---

# LLATIA 插件开发

该工作流从 Cyrene 的插件开发流程改编。原始说明保存在 `UPSTREAM_SKILL.md`，用于追溯来源。当前执行目标是 LLATIA。

1. 先明确插件需要提供工具、MCP、提示词、后台任务还是工作区界面贡献。检查当前 LLATIA 版本和已有工具，避免重复实现宿主已经提供的能力。
2. LLATIA 原生代码插件使用 .NET 10 与 `LLATIA.PluginSdk`。实现 `ILlatiaPlugin` 的初始化、调用、停止和释放生命周期。不要使用 `@playa0v0/cyrene-plugin-sdk`、`ctx.registerTool` 或 Cyrene 的 Electron IPC 通道作为 LLATIA 插件接口。
3. 在源码工作区检查 `LLATIA.PluginSdk/PluginContracts.cs`、`PluginRpcContracts.cs` 与 `LLATIA.Core/Plugins/PluginManifestParser.cs`。只有安装包时，使用随包提供的 SDK 程序集和公开类型；无法取得相应 SDK 时，先说明缺少的构建依赖。以当前版本契约为准，不猜字段。
4. 检查开发机是否有 .NET SDK。将插件放在独立目录，提供根目录 `plugin.json`、许可证和构建产物。manifest 中声明的工具名称、输入 schema、入口、版本与初始化返回的描述必须一致。
5. 使用宿主 broker 申请文件、网络、凭据及后台能力，声明所需范围。不得把账号密钥写进源码、manifest、日志或样例。插件停止时取消任务、释放订阅和进程资源。
6. 执行构建和插件验证。测试参数校验、正常调用、取消、失败和重复启停，避免插件异常阻塞 Agent。
7. 在 LLATIA 设置中的“扩展库与插件 → 原生插件管理”检查权限预览后安装，再单独启用。确认运行状态和工具注册结果。

纯工作流优先交付 `SKILL.md`；已有 MCP 服务优先提供 MCP 配置。不要为了一个静态工作流增加代码宿主。
