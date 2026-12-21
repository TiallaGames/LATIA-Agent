export function deviceError(error: unknown, fallback: string): string {
  const message = error instanceof Error ? error.message : "";
  if (message.includes("EBUSY")) return "对方的配置文件正被占用，请在对方更新客户端后重试。";
  if (message.includes("Windows 客户端需要更新")) return "Windows 客户端需要更新后才能可靠点击，请更新并重启对方客户端。";
  if (message.includes("屏幕尺寸已变化")) return "屏幕尺寸已变化，请等待新画面后重试。";
  if (message.includes("未接受远程点击")) return "系统未接受远程点击，请检查目标窗口是否正在请求更高权限。";
  const known = ["未安装 ShadowDesk", "ShadowDesk 未就绪", "ShadowDesk 未授权", "设备未响应", "设备已断开", "设备不可用", "这台设备已关闭远程访问", "另一台设备正在操作这台电脑"];
  return known.find(value => message.includes(value)) ?? fallback;
}
