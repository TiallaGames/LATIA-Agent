// 角色头像映射：朋友圈评论与互动通知用这份小头像（用户提供的方形头像），
// task 委托面板的立绘头像是另一套资源（character-portraits.ts），两者用途不同。
// 静态 import 保证资源进打包产物；头像池之外的角色查不到，渲染层降级为无头像。
import fengjinUrl from "./avatars/铃兰.png";
import klyUrl from "./avatars/月桂.png";
import changyeyueUrl from "./avatars/星砂.png";
import xiadiUrl from "./avatars/纸鸢.png";
import tibaoUrl from "./avatars/纽扣.png";
import aglaiyaUrl from "./avatars/琥珀.png";
import baierUrl from "./avatars/青柠.png";
import danhengUrl from "./avatars/墨墨.png";
import hysUrl from "./avatars/贝壳.png";
import nakexiaUrl from "./avatars/薄荷.png";
import saifeierUrl from "./avatars/可可.png";
import wandiUrl from "./avatars/栗子.png";
import { resolveAsset } from "../../shared/renderer-base";

/** 昵称 → 头像 url */
const avatarByNickname: Readonly<Record<string, string>> = {
  "铃兰": fengjinUrl,
  "月桂": klyUrl,
  "星砂": changyeyueUrl,
  "纸鸢": xiadiUrl,
  "纽扣": tibaoUrl,
  "琥珀": aglaiyaUrl,
  "青柠": baierUrl,
  "墨墨": danhengUrl,
  "贝壳": hysUrl,
  "薄荷": nakexiaUrl,
  "可可": saifeierUrl,
  "栗子": wandiUrl,
  "拉蒂娅": resolveAsset("avatars/latia-avatar.png"),
};

/** 角色昵称查头像；池外角色返回 null */
export function getCharacterAvatar(nickname: string): string | null {
  return avatarByNickname[nickname] ?? null;
}
