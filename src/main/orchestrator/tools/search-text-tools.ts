// 文本搜索工具 — 在工作区文件内容中非阻塞搜索字面文本或正则匹配
//
// search_text / Grep 全部采用异步 I/O（fs.promises）+ 时间片让出事件循环，
// 绝不阻塞 Electron 主进程事件循环或导致 UI 卡死；同时将搜索活动镜像到独立工作区终端。

import * as fs from "fs";
import * as path from "path";
import { setImmediate as yieldToEventLoop } from "node:timers/promises";
import { toolRegistry, type ToolEffectKind, type VerificationPolicy } from "./registry/tool-registry";
import type { ToolContext } from "./registry/tool-context";
import { formatFileAccessPath, resolveFileAccessPath } from "./file-access";
import { workspaceTerminalService } from "../../terminal/workspace-terminal-service";

const LOG_PREFIX = "[SearchText]";

// ── 常量 ──────────────────────────────────────────────────

const MAX_MATCHES = 100;           // 单次最多返回匹配数
const MAX_CONTEXT_LINES = 5;       // 上下文行数上限
const MAX_LINE_LENGTH = 500;       // 单行最大字符数（超长截断）
const MAX_FILE_SIZE = 1024 * 1024; // 跳过 >1MB 的文件
const SEARCH_TIMEOUT_MS = 30000;   // 搜索超时 30s
const YIELD_SLICE_MS = 8;          // 每 8ms 让出事件循环一次，保持 UI 丝滑响应

/** 忽略的目录名 */
const IGNORED_DIRS = new Set([
  ".git", ".svn", ".hg",
  "node_modules", "bower_components",
  "dist", "build", "out", "output", "release",
  ".next", ".nuxt", ".cache",
  "__pycache__", ".pytest_cache",
  ".idea", ".vscode", ".vs",
  "coverage", ".nyc_output",
  "target", "vendor", ".venv", "venv",
  // 构建产物与 SDK 缓存：防止扫描海量 DLL / 临时产物导致卡顿
  ".artifacts", "obj", "bin", ".dotnet", "TestResults", "packages",
  // git worktree 镜像目录：内容是工作区旧副本，搜出来会伪装成"当前代码仍有残留"
  ".worktrees", "worktrees",
]);

/** 忽略的文件扩展名（二进制/生成文件） */
const IGNORED_EXTS = new Set([
  ".exe", ".dll", ".so", ".dylib", ".pdb", ".lib", ".a",
  ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".ico", ".svg",
  ".mp3", ".mp4", ".wav", ".avi", ".mov", ".ogg", ".flac",
  ".zip", ".tar", ".gz", ".rar", ".7z", ".nupkg", ".asar",
  ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx",
  ".woff", ".woff2", ".ttf", ".eot", ".otf",
  ".pyc", ".pyo", ".class", ".o", ".obj", ".node",
  ".gguf", ".onnx", ".safetensors", ".pt", ".pth", ".bin",
  ".sqlite", ".sqlite3", ".db", ".db-wal", ".db-shm",
  ".map",
]);

// ── 路径安全 ──────────────────────────────────────────────

function shouldIgnoreFile(filePath: string): boolean {
  const ext = path.extname(filePath).toLowerCase();
  return IGNORED_EXTS.has(ext);
}

function shouldIgnoreDir(dirName: string): boolean {
  return IGNORED_DIRS.has(dirName);
}

// ── Glob 匹配 ─────────────────────────────────────────────

function normalizeGlob(pattern: string): string {
  if (pattern.includes("/") || pattern.startsWith("**/")) return pattern;
  return "**/" + pattern;
}

function matchesGlob(filePath: string, pattern: string): boolean {
  const normalized = normalizeGlob(pattern);
  const regexStr = normalized
    .replace(/\./g, "\\.")
    .replace(/\*\*/g, "⟨GLOBSTAR⟩")
    .replace(/\*/g, "[^/]*")
    .replace(/⟨GLOBSTAR⟩/g, ".*")
    .replace(/\?/g, "[^/]");
  const regex = new RegExp("^" + regexStr + "$");
  return regex.test(filePath);
}

// ── 搜索结果类型 ──────────────────────────────────────────

interface SearchMatch {
  path: string;         // 相对于工作区根目录的路径
  line: number;         // 行号（1-based）
  column?: number;      // 列号（1-based，可选）
  preview: string;      // 匹配行内容
  before: string[];     // 上文行
  after: string[];      // 下文行
}

interface SearchResult {
  matches: SearchMatch[];
  totalMatches: number;
  returnedMatches: number;
  truncated: boolean;
}

interface SearchBudget {
  deadline: number;
  lastYieldAt: number;
  timedOut: boolean;
  filesScanned: number;
}

async function maybeYield(budget: SearchBudget, signal?: AbortSignal): Promise<boolean> {
  if (signal?.aborted) return false;
  const now = Date.now();
  if (now >= budget.deadline) {
    budget.timedOut = true;
    return false;
  }
  if (now - budget.lastYieldAt >= YIELD_SLICE_MS) {
    await yieldToEventLoop();
    budget.lastYieldAt = Date.now();
    if (signal?.aborted) return false;
    if (budget.lastYieldAt >= budget.deadline) {
      budget.timedOut = true;
      return false;
    }
  }
  return true;
}

// ── 核心非阻塞搜索逻辑 ────────────────────────────────────

function buildSearchRegex(query: string, mode: "literal" | "regex", caseSensitive: boolean): RegExp | null {
  try {
    if (mode === "regex") {
      return new RegExp(query, caseSensitive ? "g" : "gi");
    }
    const escaped = query.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
    return new RegExp(escaped, caseSensitive ? "g" : "gi");
  } catch {
    return null;
  }
}

async function safeStatAsync(p: string): Promise<fs.Stats | null> {
  try {
    return await fs.promises.stat(p);
  } catch {
    return null;
  }
}

async function searchInFileAsync(
  filePath: string,
  relativePath: string,
  searchRegex: RegExp,
  contextLines: number,
  remainingMatches: number,
  budget: SearchBudget,
  signal?: AbortSignal,
): Promise<SearchMatch[]> {
  if (remainingMatches <= 0 || signal?.aborted || budget.timedOut) return [];

  const stat = await safeStatAsync(filePath);
  if (!stat || !stat.isFile() || stat.size > MAX_FILE_SIZE) return [];

  let buffer: Buffer;
  try {
    buffer = await fs.promises.readFile(filePath);
  } catch {
    return [];
  }

  // 快速跳过含 NUL 字节的二进制文件
  const probeLen = Math.min(buffer.length, 4096);
  for (let i = 0; i < probeLen; i += 1) {
    if (buffer[i] === 0) return [];
  }

  budget.filesScanned += 1;
  const lines = buffer.toString("utf8").split("\n");
  const matches: SearchMatch[] = [];

  for (let i = 0; i < lines.length; i += 1) {
    if (i > 0 && (i & 127) === 0) {
      if (!(await maybeYield(budget, signal))) break;
    }
    if (signal?.aborted || budget.timedOut) break;
    if (matches.length >= remainingMatches) break;

    const line = lines[i];
    if (line.length > MAX_LINE_LENGTH) continue; // 跳过超长压缩行

    searchRegex.lastIndex = 0;
    const match = searchRegex.exec(line);
    if (!match) continue;

    const before: string[] = [];
    const after: string[] = [];
    for (let j = Math.max(0, i - contextLines); j < i; j += 1) {
      before.push(lines[j].slice(0, MAX_LINE_LENGTH));
    }
    for (let j = i + 1; j <= Math.min(lines.length - 1, i + contextLines); j += 1) {
      after.push(lines[j].slice(0, MAX_LINE_LENGTH));
    }

    matches.push({
      path: relativePath,
      line: i + 1,
      column: match.index >= 0 ? match.index + 1 : undefined,
      preview: line.slice(0, MAX_LINE_LENGTH),
      before,
      after,
    });
  }

  return matches;
}

async function walkDirAsync(
  dir: string,
  workspaceRoot: string,
  searchRegex: RegExp,
  contextLines: number,
  maxMatches: number,
  fileGlobs: string[] | undefined,
  fileExtension: string | undefined,
  budget: SearchBudget,
  signal?: AbortSignal,
  skippedDirs?: Set<string>,
  ctx?: ToolContext,
): Promise<SearchMatch[]> {
  const allMatches: SearchMatch[] = [];
  const stack: string[] = [dir];

  while (stack.length > 0) {
    if (!(await maybeYield(budget, signal))) break;
    if (allMatches.length >= maxMatches) break;

    const currentDir = stack.pop()!;
    let entries: fs.Dirent[];
    try {
      entries = await fs.promises.readdir(currentDir, { withFileTypes: true });
    } catch {
      continue;
    }

    const subdirs: string[] = [];
    for (const entry of entries) {
      if (!(await maybeYield(budget, signal))) break;
      if (allMatches.length >= maxMatches) break;
      if (entry.isDirectory() && shouldIgnoreDir(entry.name)) {
        skippedDirs?.add(entry.name);
        continue;
      }
      if (!entry.isDirectory() && !entry.isFile()) continue;
      if (
        entry.isFile()
        && (shouldIgnoreFile(entry.name)
          || (fileExtension && path.extname(entry.name).toLowerCase() !== `.${fileExtension}`))
      ) {
        continue;
      }

      const fullPath = path.join(currentDir, entry.name);
      const access = resolveFileAccessPath(fullPath, "read", ctx);
      if (!access.ok) continue;
      const relativePath = formatFileAccessPath(access.path, workspaceRoot);
      const filterPath = path.isAbsolute(relativePath)
        ? path.relative(dir, fullPath).split(path.sep).join("/")
        : relativePath;

      if (entry.isDirectory()) {
        subdirs.push(access.path);
      } else if (entry.isFile()) {
        if (fileGlobs && fileGlobs.length > 0) {
          const matchesAny = fileGlobs.some((g) => matchesGlob(filterPath, g));
          if (!matchesAny) continue;
        }

        const remaining = maxMatches - allMatches.length;
        const fileMatches = await searchInFileAsync(
          access.path,
          relativePath,
          searchRegex,
          contextLines,
          remaining,
          budget,
          signal,
        );
        allMatches.push(...fileMatches);
      }
    }

    // 逆序压栈以保持自然深度优先顺序
    for (let i = subdirs.length - 1; i >= 0; i -= 1) {
      stack.push(subdirs[i]);
    }
  }

  return allMatches;
}

// ── 工具执行器 ────────────────────────────────────────────

async function executeSearchText(args: Record<string, unknown>, ctx?: ToolContext): Promise<string> {
  const query = String(args.query || "").trim();
  if (!query) {
    return JSON.stringify({
      success: false,
      errorCode: "INVALID_QUERY",
      error: "query 不能为空",
      retryable: false,
      matches: [],
      totalMatches: 0,
      returnedMatches: 0,
      truncated: false,
    });
  }

  const mode = (args.mode === "regex" ? "regex" : "literal") as "literal" | "regex";
  const maxMatches = Math.min(MAX_MATCHES, Math.max(1, Number(args.maxMatches) || 20));
  const contextLines = Math.min(MAX_CONTEXT_LINES, Math.max(0, Number(args.contextLines) || 2));
  const caseSensitive = args.caseSensitive === true;

  const paths = Array.isArray(args.paths) ? args.paths.map(String) : ["."];
  const fileGlobs = Array.isArray(args.fileGlobs) ? args.fileGlobs.map(String) : undefined;
  const fileExtension = typeof args.fileExtension === "string"
    ? args.fileExtension.trim().replace(/^\./, "").toLowerCase()
    : undefined;

  const workspaceRoot = ctx?.resolvedWorkspaceRoot ?? path.resolve(process.cwd());
  const signal = ctx?.signal;
  const searchRegex = buildSearchRegex(query, mode, caseSensitive);

  const activityId = `grep-${Date.now()}-${Math.random().toString(36).slice(2, 7)}`;
  const targetLabel = paths.join(", ");
  workspaceTerminalService.recordAgentCommandStart({
    id: activityId,
    source: "grep",
    command: `Grep ${mode === "regex" ? "-E " : ""}"${query}" ${targetLabel}${fileGlobs?.length ? ` (${fileGlobs.join(", ")})` : ""}`,
    cwd: workspaceRoot,
  });

  if (!searchRegex) {
    workspaceTerminalService.recordAgentCommandFinish(activityId, {
      status: "error",
      summary: `无效的正则表达式：${query}`,
    });
    return JSON.stringify({
      matches: [],
      totalMatches: 0,
      returnedMatches: 0,
      truncated: false,
      searchType: "content",
      message: "未找到匹配内容。这不代表目标文件不存在——Grep 搜索的是文件内容，不是文件名。要查找文件请用 Glob。",
    });
  }

  const now = Date.now();
  const budget: SearchBudget = {
    deadline: now + SEARCH_TIMEOUT_MS,
    lastYieldAt: now,
    timedOut: false,
    filesScanned: 0,
  };

  try {
    const allMatches: SearchMatch[] = [];
    const rejectedPaths: string[] = [];
    const skippedDirs = new Set<string>();
    let accessiblePaths = 0;

    for (const p of paths) {
      if (!(await maybeYield(budget, signal))) break;
      if (allMatches.length >= maxMatches) break;

      const access = resolveFileAccessPath(path.resolve(workspaceRoot, p), "read", ctx);
      if (!access.ok) {
        console.warn(LOG_PREFIX, "文件权限拒绝:", p);
        rejectedPaths.push(p);
        continue;
      }
      const resolvedPath = access.path;

      const stat = await safeStatAsync(resolvedPath);
      if (!stat) continue;
      accessiblePaths += 1;

      if (stat.isDirectory()) {
        const dirMatches = await walkDirAsync(
          resolvedPath,
          workspaceRoot,
          searchRegex,
          contextLines,
          maxMatches - allMatches.length,
          fileGlobs,
          fileExtension,
          budget,
          signal,
          skippedDirs,
          ctx,
        );
        allMatches.push(...dirMatches);
      } else if (stat.isFile()) {
        const relativePath = formatFileAccessPath(resolvedPath, workspaceRoot);
        const filterPath = path.isAbsolute(relativePath) ? path.basename(resolvedPath) : relativePath;
        if (!shouldIgnoreFile(path.basename(resolvedPath))) {
          if (fileExtension && path.extname(resolvedPath).toLowerCase() !== `.${fileExtension}`) continue;
          if (fileGlobs && fileGlobs.length > 0) {
            const matchesAny = fileGlobs.some((g) => matchesGlob(filterPath, g));
            if (!matchesAny) continue;
          }
          const fileMatches = await searchInFileAsync(
            resolvedPath,
            relativePath,
            searchRegex,
            contextLines,
            maxMatches - allMatches.length,
            budget,
            signal,
          );
          allMatches.push(...fileMatches);
        }
      }
    }

    if (budget.timedOut && allMatches.length === 0) {
      workspaceTerminalService.recordAgentCommandFinish(activityId, {
        status: "error",
        summary: `搜索超时（已扫描 ${budget.filesScanned} 个文件）`,
      });
      return JSON.stringify({
        success: false,
        errorCode: "SEARCH_FAILED",
        error: "搜索超时",
        retryable: false,
        matches: [],
        totalMatches: 0,
        returnedMatches: 0,
        truncated: false,
      });
    }

    let message: string | undefined;
    const deniedAll = rejectedPaths.length > 0 && accessiblePaths === 0;
    if (deniedAll) {
      message = `当前权限不允许访问路径 ${rejectedPaths.join(", ")}，搜索未执行。请检查主代理当前的文件权限档位。`;
    } else if (rejectedPaths.length > 0) {
      message = `当前权限不允许访问路径 ${rejectedPaths.join(", ")}，已跳过。`;
    } else if (allMatches.length === 0) {
      message = "未找到匹配内容。这不代表目标文件不存在——Grep 搜索的是文件内容，不是文件名。要查找文件请用 Glob。";
    }
    if (skippedDirs.size > 0) {
      const note = `已排除镜像/依赖目录：${[...skippedDirs].slice(0, 5).join(", ")}。这些目录里的内容不是当前工作区代码，不参与匹配。`;
      message = message ? `${message} ${note}` : note;
    }

    const result: SearchResult & {
      success?: boolean;
      errorCode?: string;
      category?: string;
      error?: string;
      searchType?: string;
      message?: string;
      rejectedPaths?: string[];
      skippedDirs?: string[];
    } = {
      ...(deniedAll ? { success: false, errorCode: "PERMISSION_DENIED", category: "permission_denied", error: message } : {}),
      matches: allMatches.slice(0, maxMatches),
      totalMatches: allMatches.length,
      returnedMatches: Math.min(allMatches.length, maxMatches),
      truncated: allMatches.length > maxMatches || budget.timedOut,
      searchType: "content",
      ...(message ? { message } : {}),
      ...(rejectedPaths.length > 0 ? { rejectedPaths } : {}),
      ...(skippedDirs.size > 0 ? { skippedDirs: [...skippedDirs].slice(0, 10) } : {}),
    };

    const previewLines = result.matches
      .slice(0, 12)
      .map((m) => `${m.path}:${m.line}: ${m.preview.trim()}`)
      .join("\n");
    workspaceTerminalService.recordAgentCommandFinish(activityId, {
      status: signal?.aborted ? "cancelled" : deniedAll ? "error" : "success",
      exitCode: deniedAll ? 1 : 0,
      summary: `扫描 ${budget.filesScanned} 个文件，命中 ${result.returnedMatches} 处${previewLines ? `\n${previewLines}` : ""}`,
    });

    console.log(LOG_PREFIX, `搜索完成: query="${query}" mode=${mode} files=${budget.filesScanned} matches=${result.returnedMatches}/${result.totalMatches} truncated=${result.truncated}`);
    return JSON.stringify(result);
  } catch (err) {
    const msg = err instanceof Error ? err.message : String(err);
    workspaceTerminalService.recordAgentCommandFinish(activityId, { status: "error", summary: msg });
    console.error(LOG_PREFIX, "搜索失败:", msg);
    return JSON.stringify({
      success: false,
      errorCode: "SEARCH_FAILED",
      error: msg,
      retryable: false,
      matches: [],
      totalMatches: 0,
      returnedMatches: 0,
      truncated: false,
    });
  }
}

// ── 注册 ──────────────────────────────────────────────────

export function registerSearchTextTool(): void {
  toolRegistry.register({
    id: "search_text",
    name: "文本搜索",
    catalogHint: "【文本级】在工作区文件内容中搜索字面文本或正则表达式，返回路径、行号和上下文。",
    description:
      "在当前工作区的真实文件内容中实时搜索字面文本或正则表达式，返回匹配的文件路径、行号和少量上下文。\n\n" +
      "何时用：\n" +
      "- 已知某个字面文本（URL、错误消息、硬编码字符串）在哪些文件里\n" +
      "- 用正则表达式查找符合模式的文本片段\n" +
      "- 快速定位包含特定字符串的文件\n\n" +
      "不要用于：\n" +
      "- 判断某个函数/类是否存在（纯文本会命中注释/字符串）→ 用 ast_grep_search 或 lsp\n" +
      "- 读取完整文件内容 → read_file\n" +
      "- 列出目录结构 → list_dir\n" +
      "- 查找文件名 → list_dir 或 Glob\n" +
      "- 修改代码 → str_replace/apply_patch\n\n" +
      "参数：query（搜索文本），mode（可选，literal 默认 / regex 正则），paths（可选，搜索路径），" +
      "fileGlobs（可选，文件过滤如 '*.ts' 自动扩展为 '**/*.ts'），" +
      "maxMatches（可选，最多返回数），contextLines（可选，上下文行数），caseSensitive（可选，区分大小写）。",
    enabled: true,
    risk: "fs-read",
    modes: ["code", "work"],
    effectKind: "read" as const,
    isConcurrencySafe: () => true,
    verificationPolicy: "none" as const,
    needsContext: true,
    inputSchema: {
      type: "object",
      properties: {
        query: { type: "string", description: "要搜索的文本" },
        mode: { type: "string", enum: ["literal", "regex"], description: "搜索模式：literal（默认，字面匹配）或 regex（正则表达式）" },
        paths: { type: "array", description: "搜索路径（相对于工作区根目录，默认 '.'）", items: { type: "string" } },
        fileGlobs: { type: "array", description: "文件过滤 glob（如 '*.ts' 会自动扩展为 '**/*.ts' 覆盖子目录）", items: { type: "string" } },
        maxMatches: { type: "number", description: "最多返回匹配数（默认 20，上限 100）" },
        contextLines: { type: "number", description: "上下文行数（默认 2，上限 5）" },
        caseSensitive: { type: "boolean", description: "是否区分大小写（默认 false）" },
      },
      required: ["query"],
    },
    execute: executeSearchText,
  });

  console.log(LOG_PREFIX, "已注册：search_text");
}
