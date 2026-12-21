import fs from 'node:fs/promises'
import path from 'node:path'
import {
  DATA_DIR, PYTHON, appendJsonl, boundedInteger, existingWorkspacePath, now, npmProcess,
  readJson, relativeWorkspace, requiredString, runProcess,
} from './lib.js'

async function directoryFrom(input) {
  const directory = await existingWorkspacePath(input || '.')
  if (!(await fs.stat(directory)).isDirectory()) throw new Error('projectPath 必须是目录')
  return directory
}

async function exists(file) {
  try {
    await fs.access(file)
    return true
  } catch {
    return false
  }
}

function parseLog(log) {
  if (!log) return []
  const issues = []
  const add = (code, severity, title, evidence, recommendation) => issues.push({ code, severity, title, evidence, recommendation })
  const eresolve = log.match(/npm error ERESOLVE[^\n]*/i)?.[0]
  if (eresolve) add('NPM_DEPENDENCY_CONFLICT', 'high', 'npm 依赖解析冲突', eresolve, '检查直接依赖与 peerDependencies 的主版本约束，对齐版本后重新安装并运行构建。')
  const vite = log.match(/(?:Found:|conflicting peer dependency:)\s*vite@([^\s]+)/i)
  if (vite && /vite@5\./i.test(log) && /vite@7\./i.test(log)) add('VITE_VERSION_MISMATCH', 'high', 'Vite 主版本与插件约束不一致', vite[0], '核对 Vite 与 @vitejs/plugin-react 的版本组合，并更新锁文件。')
  const pandas = log.match(/streamlit\s+\S+\s+requires\s+pandas[^\n]*/i)?.[0]
  if (pandas) add('PANDAS_CONSTRAINT_MISMATCH', 'high', 'pandas 版本超出应用约束', pandas, '在隔离虚拟环境中安装符合约束的 pandas，并写入 constraints.txt。')
  const libgl = log.match(/ImportError:\s*libGL\.so\.1[^\n]*/i)?.[0]
  if (libgl) add('LIBGL_MISSING', 'high', '系统缺少 OpenCV 动态库', libgl, '在目标 Linux 环境安装 libgl1；若是精简容器，可评估 opencv-python-headless。')
  const nodeEngine = log.match(/(?:EBADENGINE|Unsupported engine)[^\n]*/i)?.[0]
  if (nodeEngine) add('NODE_ENGINE_MISMATCH', 'high', 'Node 版本不符合引擎约束', nodeEngine, '读取 package.json 的 engines 字段，切换到符合要求的 Node 版本后重新验证。')
  return issues
}

export async function envDiagnose(args) {
  const project = await directoryFrom(args.projectPath)
  const log = typeof args.log === 'string' ? args.log.slice(0, 50000) : ''
  const [node, npm, python] = await Promise.all([
    runProcess({ command: process.execPath, args: ['--version'], cwd: project, timeoutMs: 10000, maxOutput: 1000 }),
    npmProcess(['--version'], project, 10000),
    runProcess({ command: PYTHON, args: ['--version'], cwd: project, timeoutMs: 10000, maxOutput: 1000 }),
  ])
  const issues = parseLog(log)
  let manifest = null
  try {
    const packageJson = await readJson(path.join(project, 'package.json'), null)
    if (packageJson) {
      manifest = {
        name: packageJson.name || null,
        scripts: Object.keys(packageJson.scripts || {}),
        dependencyCount: Object.keys(packageJson.dependencies || {}).length,
        devDependencyCount: Object.keys(packageJson.devDependencies || {}).length,
        engines: packageJson.engines || null,
        lockfile: (await exists(path.join(project, 'package-lock.json'))) ? 'package-lock.json' : null,
      }
    }
  } catch (error) {
    issues.push({ code: 'PACKAGE_JSON_INVALID', severity: 'high', title: 'package.json 无法解析', evidence: error.message, recommendation: '修复 JSON 语法后再运行依赖诊断。' })
  }
  return {
    projectPath: relativeWorkspace(project),
    checkedAt: now(),
    runtimes: {
      node: { version: node.output.trim(), available: node.success },
      npm: { version: npm.output.trim(), available: npm.success },
      python: { version: python.output.trim(), available: python.success },
    },
    manifest,
    pythonRequirements: await exists(path.join(project, 'requirements.txt')),
    issues,
    note: '版本与清单来自真实读取；日志建议只针对已匹配的错误模式，不代表已执行修复。',
  }
}

export async function envVerify(args) {
  const project = await directoryFrom(args.projectPath)
  const check = requiredString(args.check, '验证类型', 20)
  const allowed = ['lint', 'build', 'test', 'pytest']
  if (!allowed.includes(check)) throw new Error(`验证类型必须是：${allowed.join(', ')}`)
  const timeoutMs = boundedInteger(args.timeoutMs, 120000, 1000, 300000)
  let result
  let commandLabel
  if (check === 'pytest') {
    commandLabel = `${PYTHON} -m pytest`
    result = await runProcess({ command: PYTHON, args: ['-m', 'pytest'], cwd: project, timeoutMs, maxOutput: 8000 })
  } else {
    const packageJson = await readJson(path.join(project, 'package.json'), null)
    if (!packageJson) throw new Error('当前项目没有 package.json，不能运行 npm 验证')
    if (!packageJson.scripts?.[check]) {
      throw new Error(`package.json 没有 ${check} 脚本；可用脚本：${Object.keys(packageJson.scripts || {}).join(', ') || '无'}`)
    }
    commandLabel = `npm run ${check}`
    result = await npmProcess(['run', check], project, timeoutMs)
  }
  const record = {
    schema: 'envdoctor.verification.v1',
    projectPath: relativeWorkspace(project),
    check,
    command: commandLabel,
    ...result,
    finishedAt: now(),
  }
  const logFile = path.join(DATA_DIR, 'env-runs.jsonl')
  await appendJsonl(logFile, record)
  return {
    ...record,
    logFile: relativeWorkspace(logFile),
    message: result.success ? '真实命令执行成功。' : '真实命令未通过；请依据退出码和输出修复，不要把建议写成已验证。',
  }
}
