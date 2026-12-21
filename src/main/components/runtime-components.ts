import fs from "node:fs";
export function componentStore(): { statuses(): unknown[]; ensure(id: string): Promise<string>; cancel(id: string): void; entry(id: string): string | undefined } | undefined { return undefined; }
export function componentEntry(_id: string): undefined { return undefined; }
export async function ensureComponent(_id: string, bundled?: string): Promise<string> { if(bundled && fs.existsSync(bundled)) return bundled; throw Error("Build the local runtime from source or install the Official Edition"); }
export async function prepareLocalRuntime(_params: Record<string, unknown>) {}
