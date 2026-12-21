import { taskledgerCheckpoint, taskledgerEvent, taskledgerList, taskledgerResume } from './taskledger.js'
import { evidenceIngest, evidenceList, evidencePack } from './evidence.js'
import { envDiagnose, envVerify } from './env.js'
import { artifactQa } from './artifact.js'
import { receiptVerify } from './receipt.js'
import { outputClean, outputFinalize, outputList, outputPurge, outputRestore, outputScan, outputTrack } from './outputledger.js'
import { outputHandoffReport } from './handoff.js'

const object = (properties, required = []) => ({ type: 'object', properties, required, additionalProperties: false })
const string = (description) => ({ type: 'string', description })
const strings = (description) => ({ type: 'array', items: { type: 'string' }, description })
const budget = { type: 'integer', minimum: 256, maximum: 12000, description: 'Estimated max tokens returned' }
const taskId = { ...string('Task ID (default: main)'), default: 'main' }
const projectPath = { ...string('Workspace-relative project directory'), default: '.' }

export const DELIVERY_TOOL_NAMES = new Set([
  'output_finalize',
  'output_track',
  'output_scan',
  'output_clean',
  'output_restore',
  'output_purge',
  'output_list',
  'output_handoff_report',
])

export const tools = [
  {
    name: 'taskledger_checkpoint',
    description: 'Save a persistent task checkpoint (objective, nextStep, decisions, commands, tests, and file SHA-256 hashes) for cross-session resume.',
    inputSchema: object({
      taskId, projectPath,
      objective: string('Current task objective'), nextStep: string('Single next concrete step'),
      decisions: strings('Confirmed decisions'), commands: strings('Executed commands and real results'),
      tests: strings('Completed tests and real results'), openQuestions: strings('Open questions or blockers'),
      files: { type: 'array', description: 'Workspace files to track by hash', items: { anyOf: [{ type: 'string' }, object({ path: string('File path'), note: string('Role/purpose') }, ['path'])] } },
      previewBudget: { type: 'integer', minimum: 256, maximum: 6000 },
    }, ['objective', 'nextStep']),
  },
  {
    name: 'taskledger_resume',
    description: 'Resume a task within a token budget and re-hash tracked files to flag stale or missing files.',
    inputSchema: object({ taskId, tokenBudget: budget }),
  },
  {
    name: 'taskledger_event',
    description: 'Append a verified decision, command, test, blocker, or note event to an existing task.',
    inputSchema: object({
      taskId, kind: { type: 'string', enum: ['decision', 'command', 'test', 'blocker', 'note'] },
      summary: string('Event summary and real outcome'), detail: string('Optional supporting evidence'),
    }, ['kind', 'summary']),
  },
  {
    name: 'taskledger_list',
    description: 'List saved task checkpoints in the current workspace without verbose logs.',
    inputSchema: object({}),
  },
  {
    name: 'evidence_ingest',
    description: 'Store already-read document or web text locally once; retrieve targeted snippets later via evidence_pack.',
    inputSchema: object({
      topic: string('Research topic'), source: string('URL, filename, or verifiable source ID'), title: string('Source title'),
      kind: { type: 'string', enum: ['official', 'vendor', 'community', 'unverified', 'file'], default: 'file' },
      content: string('Actual source text (up to 250,000 chars)'), note: string('Caveats, scope, or conflicts'),
    }, ['topic', 'source', 'title', 'content']),
  },
  {
    name: 'evidence_pack',
    description: 'Search local evidence store and return relevant excerpts with source metadata and SHA-256 hashes within a token budget.',
    inputSchema: object({
      query: string('Question to answer'), topic: string('Optional topic filter'),
      kinds: { type: 'array', items: { type: 'string', enum: ['official', 'vendor', 'community', 'unverified', 'file'] } },
      tokenBudget: budget, maxItems: { type: 'integer', minimum: 1, maximum: 20, default: 6 },
    }, ['query']),
  },
  {
    name: 'evidence_list',
    description: 'List ingested evidence sources without returning full text.',
    inputSchema: object({ topic: string('Optional topic filter') }),
  },
  {
    name: 'env_diagnose',
    description: 'Read real Node, npm, and Python versions plus package.json manifest and diagnose common error logs.',
    inputSchema: object({ projectPath, log: string('Optional real error log') }),
  },
  {
    name: 'env_verify',
    description: 'Run an allowlisted verification command (lint, build, test, or pytest) and record real exit code and output.',
    inputSchema: object({
      projectPath, check: { type: 'string', enum: ['lint', 'build', 'test', 'pytest'] },
      timeoutMs: { type: 'integer', minimum: 1000, maximum: 300000, default: 120000 },
    }, ['check']),
  },
  {
    name: 'artifact_qa',
    description: 'Inspect real .pptx, .xlsx, or .pdf files structurally (ZIP/XML integrity, broken rels, formula errors, manual calc, blank pages) with zero external deps.',
    inputSchema: object({
      filePath: string('Workspace-relative artifact path'), reportPath: string('Optional .json report path'),
    }, ['filePath']),
  },
  {
    name: 'receipt_verify',
    description: 'Run read-only file, SHA-256, HTTP GET status, and JSON field assertions to produce a verifiable execution receipt.',
    inputSchema: object({
      object: string('Target system or file being verified'), intent: string('Original action intent'),
      assertions: {
        type: 'array', minItems: 1, maxItems: 30,
        items: object({
          type: { type: 'string', enum: ['file_exists', 'file_contains', 'file_sha256', 'http_status', 'http_json_equals'] },
          path: string('Workspace file path'), text: string('Expected substring for file_contains'),
          sha256: string('Expected 64-hex SHA-256'), url: string('HTTP GET URL'),
          expected: { description: 'Expected boolean, HTTP status code, or JSON value' },
          jsonPath: { ...string('Dot-separated JSON path e.g. data.items.0.status'), default: '' },
        }, ['type']),
      },
    }, ['object', 'assertions']),
  },
  {
    name: 'output_track',
    description: 'Record an AI output with provenance, kind, disposition, and SHA-256 fingerprint. Deliverables and sources are force-protected.',
    inputSchema: object({
      path: string('Existing workspace file or directory'), taskId,
      kind: { type: 'string', enum: ['deliverable', 'source', 'intermediate', 'test', 'cache', 'log', 'scratch', 'unknown'], default: 'unknown' },
      disposition: { type: 'string', enum: ['protected', 'review', 'disposable'], description: 'protected=keep, review=ask user, disposable=quarantine candidate' },
      reason: string('Concrete provenance and retention rationale'),
      createdBy: { ...string('Agent or author name'), default: 'agent' },
      parents: strings('Optional upstream output IDs for lineage'), tags: strings('Optional tags'),
      ttlHours: { type: 'integer', minimum: 0, maximum: 8760, default: 24 },
    }, ['path', 'reason']),
  },
  {
    name: 'output_finalize',
    description: 'Pre-delivery batch classification: agent declares deliverables, protected sources, review items, and disposable clutter; prepares a read-only quarantine plan without moving files.',
    inputSchema: object({
      taskId,
      createdBy: { ...string('Agent or author name'), default: 'agent' },
      prepareCleanup: { type: 'boolean', default: true, description: 'Prepare a read-only quarantine plan for disposable items without moving files' },
      sessionId: string('Session ID supplied by the Stop hook'),
      turnId: string('Turn ID supplied by the Stop hook'),
      noOutputsReason: string('Required when no files were produced'),
      items: {
        type: 'array', minItems: 0, maxItems: 100,
        items: object({
          path: string('Existing workspace file or directory'),
          kind: { type: 'string', enum: ['deliverable', 'source', 'intermediate', 'test', 'cache', 'log', 'scratch', 'unknown'] },
          disposition: { type: 'string', enum: ['protected', 'review', 'disposable'], description: 'deliverable and source must be protected' },
          reason: string('Why this file was created and why to keep or clean it'),
          parents: strings('Optional upstream output IDs'), tags: strings('Optional tags'),
          ttlHours: { type: 'integer', minimum: 0, maximum: 8760, default: 24, description: 'Metadata only; does not auto-delete' },
        }, ['path', 'kind', 'disposition', 'reason']),
      },
    }, ['items']),
  },
  {
    name: 'output_scan',
    description: 'Read-only workspace scan for temporary AI clutter and tracked outputs with sizes and safe disposition recommendations.',
    inputSchema: object({
      projectPath,
      minAgeMinutes: { type: 'integer', minimum: 0, maximum: 525600, default: 60 },
      maxDepth: { type: 'integer', minimum: 0, maximum: 20, default: 6 },
      maxFiles: { type: 'integer', minimum: 1, maximum: 50000, default: 5000 },
      maxItems: { type: 'integer', minimum: 1, maximum: 500, default: 100 },
      includeProtected: { type: 'boolean', default: false },
    }),
  },
  {
    name: 'output_clean',
    description: 'Two-phase reversible quarantine: dry-run builds a SHA-256 fingerprint-bound plan; confirmed execution moves items to .agentos/quarantine without permanent deletion.',
    inputSchema: object({
      paths: strings('Explicit workspace paths to inspect (1-100)'),
      dryRun: { type: 'boolean', default: true },
      planId: string('Approved quarantine plan ID'), approvalDigest: string('Full approval digest reviewed by user'),
    }),
  },
  {
    name: 'output_restore',
    description: 'Restore quarantined files or directories back to their original paths; refuses to overwrite new content.',
    inputSchema: object({ batchId: string('Quarantine batch ID'), paths: strings('Optional subset of original paths to restore') }, ['batchId']),
  },
  {
    name: 'output_purge',
    description: 'Two-phase irreversible purge of quarantined items only; defaults to dry-run preview and re-verifies fingerprints before deleting.',
    inputSchema: object({
      batchIds: strings('Optional batch ID filter'),
      olderThanDays: { type: 'integer', minimum: 0, maximum: 3650, default: 7 },
      dryRun: { type: 'boolean', default: true },
      planId: string('Approved purge plan ID'), approvalDigest: string('Full purge approval digest'),
    }),
  },
  {
    name: 'output_list',
    description: 'List tracked AI outputs, retention dispositions, byte sizes, and recent quarantine batches without returning file bodies.',
    inputSchema: object({
      taskId: string('Optional task filter'),
      disposition: { type: 'string', enum: ['protected', 'review', 'disposable'] },
      status: { type: 'string', enum: ['active', 'quarantined', 'purged'] },
    }),
  },
  {
    name: 'output_handoff_report',
    description: 'Export a verified Delivery & Artifact Handoff Report (JSON/Markdown free; branded HTML certificate in Pro) with SHA-256 fingerprints and quarantine summary.',
    inputSchema: object({
      taskId: string('Optional task filter'),
      format: { type: 'string', enum: ['json', 'markdown', 'html'], default: 'markdown' },
      reportPath: string('Optional workspace output path'),
    }),
  },
]

export function getToolsForProfile(profile = 'full') {
  if (profile === 'delivery') {
    return tools.filter((t) => DELIVERY_TOOL_NAMES.has(t.name))
  }
  return tools
}

export const handlers = {
  taskledger_checkpoint: taskledgerCheckpoint,
  taskledger_resume: taskledgerResume,
  taskledger_event: taskledgerEvent,
  taskledger_list: taskledgerList,
  evidence_ingest: evidenceIngest,
  evidence_pack: evidencePack,
  evidence_list: evidenceList,
  env_diagnose: envDiagnose,
  env_verify: envVerify,
  artifact_qa: artifactQa,
  receipt_verify: receiptVerify,
  output_track: outputTrack,
  output_finalize: outputFinalize,
  output_scan: outputScan,
  output_clean: outputClean,
  output_restore: outputRestore,
  output_purge: outputPurge,
  output_list: outputList,
  output_handoff_report: outputHandoffReport,
}
