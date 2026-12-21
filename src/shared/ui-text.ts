/**
 * 主进程与独立窗口共用的界面文案。
 * 渲染端大目录仍走 i18next；这里只覆盖托盘、窗口标题、系统对话框和默认会话名。
 */
import { normalizeUiLanguage, type UiLanguage } from "./ui-language";

type Catalog = Record<string, string>;

const ZH: Catalog = {
  "app.name": "Latia",
  "tray.openChat": "打开聊天窗口",
  "tray.openMusic": "打开音乐播放器",
  "tray.settings": "设置",
  "tray.togglePet": "显示/隐藏桌宠",
  "tray.quit": "退出",
  "window.workspace": "LLATIA · 工作区",
  "window.welcome": "欢迎使用 LLATIA",
  "window.stickers": "表情包管理",
  "window.call": "LLATIA · 语音通话",
  "window.music": "Latia · 音乐",
  "window.toast": "Latia · 提醒",
  "dialog.pickAudio": "选择音频文件",
  "dialog.audioFiles": "音频文件",
  "dialog.pickGguf": "选择本地 GGUF 模型",
  "dialog.pickWorkspace": "选择工作区目录",
  "session.new": "新对话",
  "session.history": "历史对话",
  "session.untitled": "LATIA",
  "model.localAi": "本地 AI",
  "toast.approval": "拉蒂娅在等你的批准",
  "toast.choice": "拉蒂娅想问你一个问题",
  "toast.plan": "计划已写好，等你批准",
  "toast.quiz": "拉蒂娅出了道抽查题",
  "toast.taskFinished": "「{{title}}」跑完了",
  "toast.close": "关闭提醒",
  "migration.failed": "用户数据迁移未完成，已停止启动以避免使用不完整的数据目录。请关闭其他 Latia 实例及占用数据文件的程序后重试；不要删除旧数据目录。",
};

const EN: Catalog = {
  "app.name": "Latia",
  "tray.openChat": "Open chat",
  "tray.openMusic": "Open music player",
  "tray.settings": "Settings",
  "tray.togglePet": "Show/hide desktop pet",
  "tray.quit": "Quit",
  "window.workspace": "LLATIA · Workspace",
  "window.welcome": "Welcome to LLATIA",
  "window.stickers": "Sticker manager",
  "window.call": "LLATIA · Voice call",
  "window.music": "Latia · Music",
  "window.toast": "Latia · Alerts",
  "dialog.pickAudio": "Choose an audio file",
  "dialog.audioFiles": "Audio files",
  "dialog.pickGguf": "Choose a local GGUF model",
  "dialog.pickWorkspace": "Choose a workspace folder",
  "session.new": "New chat",
  "session.history": "Chat history",
  "session.untitled": "LATIA",
  "model.localAi": "Local AI",
  "toast.approval": "Latia is waiting for your approval",
  "toast.choice": "Latia has a question for you",
  "toast.plan": "The plan is ready for your approval",
  "toast.quiz": "Latia prepared a quick quiz",
  "toast.taskFinished": "“{{title}}” finished",
  "toast.close": "Dismiss alert",
  "migration.failed": "User data migration did not finish, so startup stopped to avoid an incomplete data folder. Close other Latia instances and programs locking those files, then retry. Do not delete the old data folder.",
};

const JA: Catalog = {
  "app.name": "Latia",
  "tray.openChat": "チャットを開く",
  "tray.openMusic": "ミュージックプレイヤーを開く",
  "tray.settings": "設定",
  "tray.togglePet": "デスクトップペットを表示/非表示",
  "tray.quit": "終了",
  "window.workspace": "LLATIA · ワークスペース",
  "window.welcome": "LLATIA へようこそ",
  "window.stickers": "スタンプ管理",
  "window.call": "LLATIA · 音声通話",
  "window.music": "Latia · ミュージック",
  "window.toast": "Latia · 通知",
  "dialog.pickAudio": "音声ファイルを選択",
  "dialog.audioFiles": "音声ファイル",
  "dialog.pickGguf": "ローカル GGUF モデルを選択",
  "dialog.pickWorkspace": "ワークスペースフォルダーを選択",
  "session.new": "新しい会話",
  "session.history": "会話履歴",
  "session.untitled": "LATIA",
  "model.localAi": "ローカル AI",
  "toast.approval": "ラティアが承認を待っています",
  "toast.choice": "ラティアから質問があります",
  "toast.plan": "計画ができました。承認してください",
  "toast.quiz": "ラティアが確認問題を出しました",
  "toast.taskFinished": "「{{title}}」が完了しました",
  "toast.close": "通知を閉じる",
  "migration.failed": "ユーザーデータの移行が完了しなかったため、不完全なデータフォルダーを使わないよう起動を停止しました。ほかの Latia とファイルを占有しているプログラムを終了してから再試行してください。古いデータフォルダーは削除しないでください。",
};

const CATALOGS: Record<UiLanguage, Catalog> = {
  "zh-CN": ZH,
  en: EN,
  "ja-JP": JA,
};

export function uiText(key: string, locale: unknown, vars?: Record<string, string | number>): string {
  const language = normalizeUiLanguage(locale);
  const template = CATALOGS[language][key] ?? CATALOGS["zh-CN"][key] ?? key;
  if (!vars) return template;
  return template.replace(/\{\{(\w+)\}\}/g, (_, name: string) => String(vars[name] ?? ""));
}
