import { Menu, nativeImage, Tray, type MenuItemConstructorOptions } from "electron";
import { type WindowActivationRequest } from "./application/window-activation";
import { uiText } from "./ui-text";
import { getCurrentAppIconPath } from "./windows/window-state";

export interface CreateTrayDependencies {
  /** 托盘窗口类菜单统一走激活请求；是否立即打开由 activation broker 决定。 */
  requestActivation(request: WindowActivationRequest): void;
  /** 桌宠开关保持立即执行：桌宠不接收通用主窗口激活请求。 */
  togglePetWindow(): void;
  quit(): void;
}

let activeTray: Tray | null = null;
let activeDeps: CreateTrayDependencies | null = null;

export function buildTrayMenuTemplate(deps: CreateTrayDependencies): MenuItemConstructorOptions[] {
  return [
    {
      label: uiText("tray.openChat"),
      click: () => { deps.requestActivation({ kind: "chat" }); },
    },
    {
      label: uiText("tray.openMusic"),
      click: () => { deps.requestActivation({ kind: "music" }); },
    },
    {
      label: uiText("tray.settings"),
      click: () => { deps.requestActivation({ kind: "settings" }); },
    },
    {
      label: uiText("tray.togglePet"),
      click: () => { deps.togglePetWindow(); },
    },
    { type: "separator" },
    {
      label: uiText("tray.quit"),
      click: () => { deps.quit(); },
    },
  ];
}

export function refreshTrayMenu(): void {
  if (!activeTray || activeTray.isDestroyed?.() || !activeDeps) return;
  activeTray.setToolTip(uiText("app.name"));
  activeTray.setContextMenu(Menu.buildFromTemplate(buildTrayMenuTemplate(activeDeps)));
}

export function createTray(deps: CreateTrayDependencies): Tray {
  const icon = nativeImage.createFromPath(getCurrentAppIconPath());
  const tray = new Tray(icon);
  activeTray = tray;
  activeDeps = deps;
  refreshTrayMenu();
  return tray;
}
