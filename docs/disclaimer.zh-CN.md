# LATIA 使用说明与开源许可

## 源码与许可

LATIA 自有代码采用 MIT 许可。桌面界面基于 [Cyrene-Agent](https://github.com/Playa-Cyrene/Cyrene-Agent)，Agent 后端含基于 Hermes 的实现；各组件保留各自的版权和许可。完整许可见源码中的 LICENSE 与 THIRD_PARTY_NOTICES.md，项目源码见 [GitHub](https://github.com/TiallaGames/LLATIA)。

## 本地与云端模型

本地 GGUF 推理由本机后端执行。选择云端模型、联网工具或远程 Gateway 时，请求会发送到相应服务。实际发送内容取决于模型、工具和工作区配置；请在配置服务前查看相应服务的说明。

## Agent 执行权限

Agent 可以调用工具、读写文件和执行命令。Manual、Auto 和 Full Access 的审批范围不同，请按任务选择。Full Access 关闭应用内的执行审批，但仍受操作系统权限和服务本身的访问控制约束。

## 上下文与记忆

会话上下文与持久记忆由 Agent 后端管理。可以在设置中查看上下文预算、压缩设置、记忆内容及待审核写入。切换到远程 Gateway 后，相关数据由该远程实例保存和处理。

## TIALLA 账号

TIALLA 账号用于登录与后续账号服务。账号令牌由后端保存，界面只接收公开账号资料和登录状态。账号及网站服务说明请查看 [TIALLA](https://tialla.org/)；退出账号可在账号设置中操作。

## 角色素材与反馈

此分支的拉蒂娅角色图像根据用户提供的参考图生成，导出规格和生成提示保存在 assets/latia。2D 桌宠采用透明帧动画，未提供新的 Live2D 绑定模型。功能问题请通过 [GitHub](https://github.com/TiallaGames/LLATIA) 的 Issues 反馈；提交日志前请移除密钥、令牌和个人数据。
