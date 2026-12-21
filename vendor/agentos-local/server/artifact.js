import fs from 'node:fs/promises'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { inspectArtifactNative } from './artifact-native.js'
import {
  DATA_DIR, PYTHON, existingWorkspacePath, hashFile, now, relativeWorkspace,
  resolveWorkspace, runProcess, writeJsonAtomic,
} from './lib.js'

const HELPER = path.join(path.dirname(fileURLToPath(import.meta.url)), 'artifact_qa.py')

async function inspectWithPython(file) {
  const result = await runProcess({
    command: PYTHON,
    args: [HELPER, file],
    cwd: path.dirname(file),
    timeoutMs: 120000,
    maxOutput: 60000,
  })
  const marker = 'AGENTOS_QA_JSON:'
  const markerIndex = result.output.lastIndexOf(marker)
  if (!result.success || markerIndex < 0) return null
  try {
    return { ...JSON.parse(result.output.slice(markerIndex + marker.length).trim()), engine: 'python' }
  } catch {
    return null
  }
}

export async function artifactQa(args) {
  const file = await existingWorkspacePath(args.filePath)
  const stat = await fs.stat(file)
  if (!stat.isFile()) throw new Error('filePath must point to a file')
  if (stat.size > 200 * 1024 * 1024) throw new Error('Maximum supported artifact size is 200 MB')
  const extension = path.extname(file).toLowerCase()
  if (!['.pptx', '.xlsx', '.pdf'].includes(extension)) {
    throw new Error('Supported real artifact types: .pptx, .xlsx, .pdf')
  }

  let inspection = null
  if (process.env.AGENTOS_USE_PYTHON_QA === '1') {
    inspection = await inspectWithPython(file)
  }
  if (!inspection) {
    inspection = await inspectArtifactNative(file)
  }

  const sha256 = await hashFile(file)
  const report = {
    schema: 'artifactqa.v1',
    file: relativeWorkspace(file),
    sha256,
    checkedAt: now(),
    ...inspection,
  }
  const defaultReport = path.join(DATA_DIR, 'artifact-reports', `${path.basename(file)}-${sha256.slice(0, 12)}.json`)
  const reportFile = args.reportPath ? resolveWorkspace(args.reportPath) : defaultReport
  if (path.extname(reportFile).toLowerCase() !== '.json') throw new Error('reportPath must be a .json file')
  await writeJsonAtomic(reportFile, report)
  return {
    ...report,
    reportPath: relativeWorkspace(reportFile),
    message: 'Report generated from real file inspection; non-rendered checks are explicitly listed in limitations.',
  }
}
