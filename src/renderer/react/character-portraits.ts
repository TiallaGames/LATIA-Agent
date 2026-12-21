// 角色立绘头像映射：task 委托面板与朋友圈评论共用同一份静态资源。
// 文件名与昵称一一对应（昵称.png）；静态 import 保证资源进打包产物，
// 不在立绘池内的角色查不到头像，渲染层降级为无头像即可。
import fengjinUrl from "../tast/铃兰.png";
import klyUrl from "../tast/月桂.png";
import changyeyueUrl from "../tast/星砂.png";
import xiadiUrl from "../tast/纸鸢.png";
import tibaoUrl from "../tast/纽扣.png";
import aglaiyaUrl from "../tast/琥珀.png";
import baierUrl from "../tast/青柠.png";
import danhengUrl from "../tast/墨墨.png";
import hysUrl from "../tast/贝壳.png";
import nakexiaUrl from "../tast/薄荷.png";
import saifeierUrl from "../tast/可可.png";
import wandiUrl from "../tast/栗子.png";

/** 立绘文件名 → 打包后 url */
const portraitByAssetFileName: Readonly<Record<string, string>> = {
  "铃兰.png": fengjinUrl,
  "月桂.png": klyUrl,
  "星砂.png": changyeyueUrl,
  "纸鸢.png": xiadiUrl,
  "纽扣.png": tibaoUrl,
  "琥珀.png": aglaiyaUrl,
  "青柠.png": baierUrl,
  "墨墨.png": danhengUrl,
  "贝壳.png": hysUrl,
  "薄荷.png": nakexiaUrl,
  "可可.png": saifeierUrl,
  "栗子.png": wandiUrl,
};

/** 立绘文件名查头像；非立绘池资源返回 null */
export function getCharacterPortraitByAssetFileName(assetFileName: string): string | null {
  return portraitByAssetFileName[assetFileName] ?? null;
}

/** 角色昵称查头像（昵称即文件名主干）；查不到返回 null */
export function getCharacterPortrait(nickname: string): string | null {
  return getCharacterPortraitByAssetFileName(`${nickname}.png`);
}
