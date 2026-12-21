import { toolRegistry } from "../orchestrator/tools/registry/tool-registry";

/** C# Agent 工具 ID 到中文卡片名。注册表已有同名工具时优先用注册表。 */
const LLATIA_TOOL_DISPLAY_NAMES: Record<string, string> = {
  terminal: "运行命令",
  process: "管理进程",
  read_terminal: "读取终端",
  close_terminal: "关闭终端",
  patch: "应用补丁",
  search_files: "搜索文件",
  find_files: "查找文件",
  list_directory: "浏览目录",
  web_search: "网页搜索",
  web_extract: "提取网页",
  todo: "更新待办",
  memory: "读写记忆",
  clarify: "询问确认",
  skills_list: "列出技能",
  skill_view: "查看技能",
  skill_manage: "管理技能",
  browser_navigate: "打开网页",
  browser_snapshot: "查看页面",
  browser_click: "点击页面",
  browser_type: "输入页面",
  browser_scroll: "滚动页面",
  browser_back: "返回页面",
  browser_press: "按键操作",
  browser_get_images: "读取页面图片",
  browser_dialog: "处理页面弹窗",
  browser_vision: "识别页面",
  computer_use: "操作电脑",
  image_gen: "生成图片",
  video_gen: "生成视频",
  tts: "语音合成",
  vision_analyze: "分析图片",
  session_search: "搜索会话",
  list_sessions: "列出可通信会话",
  send_session_message: "发送会话消息",
};

export function resolveLlatiaToolDisplayName(toolName: string): string | undefined {
  return toolRegistry.getById(toolName)?.name ?? LLATIA_TOOL_DISPLAY_NAMES[toolName];
}
