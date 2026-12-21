import crypto from 'node:crypto'
import fs from 'node:fs/promises'
import os from 'node:os'
import path from 'node:path'

// Public Ed25519 verification key for AgentOS Local Pro / Team offline licenses.
// The matching private signing key exists ONLY on the Tialla licensing server.
export const AGENTOS_LICENSE_PUBLIC_KEY_PEM = [
  '-----BEGIN PUBLIC KEY-----',
  'MCowBQYDK2VwAyEAFNbmsrLgFW1B3l6b4qDBzYh7Haxa9ph9WaX6LYbjXNI=',
  '-----END PUBLIC KEY-----',
].join('\n')

export function userConfigDir() {
  return path.resolve(process.env.AGENTOS_USER_CONFIG_DIR || path.join(os.homedir(), '.agentos'))
}

function licenseFilePath() {
  return path.join(userConfigDir(), 'license.json')
}

function workspacesFilePath() {
  return path.join(userConfigDir(), 'workspaces.json')
}

export function verifyLicenseKey(rawKey, options = {}) {
  const trimmed = String(rawKey || '').trim()
  if (!trimmed) {
    return { valid: false, tier: 'free', reason: 'No license key provided' }
  }
  const parts = trimmed.split('.')
  if (parts.length !== 3 || parts[0] !== 'AOS1') {
    return { valid: false, tier: 'free', reason: 'Invalid license key format (expected AOS1.<payload>.<signature>)' }
  }
  const [, payloadB64, sigB64] = parts
  let payloadBytes
  let signatureBytes
  let payload
  try {
    payloadBytes = Buffer.from(payloadB64, 'base64url')
    signatureBytes = Buffer.from(sigB64, 'base64url')
    payload = JSON.parse(payloadBytes.toString('utf8'))
  } catch {
    return { valid: false, tier: 'free', reason: 'Malformed license payload encoding' }
  }
  if (!payload || typeof payload !== 'object' || !['pro', 'team'].includes(payload.plan)) {
    return { valid: false, tier: 'free', reason: 'Unsupported license plan' }
  }
  const pubPem = options.publicKey || AGENTOS_LICENSE_PUBLIC_KEY_PEM
  let ok = false
  try {
    ok = crypto.verify(null, Buffer.from(`AOS1.${payloadB64}`, 'utf8'), pubPem, signatureBytes)
  } catch {
    ok = false
  }
  if (!ok) {
    return { valid: false, tier: 'free', reason: 'Cryptographic signature verification failed' }
  }
  const updatesExpired = Boolean(payload.updatesUntil && Date.parse(payload.updatesUntil) < Date.now())
  return {
    valid: true,
    tier: payload.plan,
    seats: Number(payload.seats || 1),
    email: String(payload.email || ''),
    orderId: String(payload.orderId || ''),
    issuedAt: String(payload.issuedAt || ''),
    updatesUntil: String(payload.updatesUntil || ''),
    updatesExpired,
    offlineVerified: true,
    features: {
      multiWorkspace: true,
      handoffExport: true,
      customPolicies: true,
      bulkQuarantine: true,
      teamPolicyTemplates: payload.plan === 'team',
    },
  }
}

export async function getLicenseStatus(options = {}) {
  const envKey = process.env.AGENTOS_LICENSE_KEY
  if (envKey) {
    const verified = verifyLicenseKey(envKey, options)
    return { ...verified, source: 'env' }
  }
  try {
    const saved = JSON.parse(await fs.readFile(licenseFilePath(), 'utf8'))
    if (saved?.key) {
      const verified = verifyLicenseKey(saved.key, options)
      return { ...verified, source: 'local-file', activatedAt: saved.activatedAt || null }
    }
  } catch {
    // No saved license file -> free tier
  }
  return {
    valid: false,
    tier: 'free',
    source: 'none',
    offlineVerified: true,
    features: {
      multiWorkspace: false,
      handoffExport: false,
      customPolicies: false,
      bulkQuarantine: false,
      teamPolicyTemplates: false,
    },
    upgradeUrl: 'https://tialla.org/agentos/#pricing',
  }
}

export async function activateLicenseKey(rawKey, options = {}) {
  const verified = verifyLicenseKey(rawKey, options)
  if (!verified.valid) {
    throw new Error(`License activation failed: ${verified.reason}`)
  }
  const dir = userConfigDir()
  await fs.mkdir(dir, { recursive: true })
  const record = {
    schema: 'agentos.license.v1',
    key: String(rawKey).trim(),
    plan: verified.tier,
    activatedAt: new Date().toISOString(),
  }
  await fs.writeFile(licenseFilePath(), `${JSON.stringify(record, null, 2)}\n`, { encoding: 'utf8', mode: 0o600 })
  return { ...verified, source: 'local-file', activatedAt: record.activatedAt }
}

export async function deactivateLicense() {
  await fs.rm(licenseFilePath(), { force: true })
  return getLicenseStatus()
}

export async function loadRegisteredWorkspaces(defaultWorkspace) {
  let saved = []
  try {
    const parsed = JSON.parse(await fs.readFile(workspacesFilePath(), 'utf8'))
    if (Array.isArray(parsed?.workspaces)) saved = parsed.workspaces
  } catch {
    saved = []
  }
  const normalizedDefault = path.resolve(defaultWorkspace)
  const seen = new Set([normalizedDefault.toLowerCase()])
  const list = [{ path: normalizedDefault, label: path.basename(normalizedDefault) || normalizedDefault, primary: true }]
  for (const item of saved) {
    if (!item?.path) continue
    const resolved = path.resolve(item.path)
    if (seen.has(resolved.toLowerCase())) continue
    seen.add(resolved.toLowerCase())
    list.push({ path: resolved, label: item.label || path.basename(resolved) || resolved, primary: false })
  }
  return list
}

export async function saveRegisteredWorkspaces(workspaces) {
  const dir = userConfigDir()
  await fs.mkdir(dir, { recursive: true })
  const clean = workspaces
    .filter((w) => w && typeof w.path === 'string' && w.path.trim())
    .map((w) => ({ path: path.resolve(w.path), label: String(w.label || path.basename(w.path)) }))
  await fs.writeFile(workspacesFilePath(), `${JSON.stringify({ schema: 'agentos.workspaces.v1', workspaces: clean }, null, 2)}\n`, 'utf8')
  return clean
}
