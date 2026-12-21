import { app } from "electron";
import { mkdir, readFile, writeFile, rename, rm } from "node:fs/promises";
import path from "node:path";
import { randomUUID } from "node:crypto";

export interface LlatiaConversationBinding {
  sessionId: string;
  namespace: string;
  turns: string[];
  workspace?: string;
  permission?: "inherit"|"read-only"|"manual"|"auto"|"full_access";
  effort?: string;
}

let loaded: Promise<Record<string, LlatiaConversationBinding>> | undefined;
let writing: Promise<void> = Promise.resolve();
const bindingPath = () => path.join(app.getPath("userData"), "llatia-conversations.json");

export async function loadLlatiaBindings(): Promise<Record<string, LlatiaConversationBinding>> {
  return loaded ??= readFile(bindingPath(), "utf8").then(JSON.parse).catch(error => {
    if (error.code === "ENOENT") return {};
    throw error;
  });
}

export async function saveLlatiaBindings(): Promise<void> {
  const data = await loadLlatiaBindings();
  writing = writing.catch(() => {}).then(async () => {
    const temporary = bindingPath() + "." + randomUUID() + ".tmp";
    await mkdir(path.dirname(temporary), { recursive: true });
    try { await writeFile(temporary, JSON.stringify(data), "utf8"); await rename(temporary, bindingPath()); }
    finally { await rm(temporary, { force: true }); }
  });
  return writing;
}
