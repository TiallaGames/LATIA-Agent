import { getToolsForProfile, handlers } from './tools.js'

const profileArgIdx = process.argv.indexOf('--profile')
const PROFILE = (profileArgIdx >= 0 && process.argv[profileArgIdx + 1])
  || process.env.AGENTOS_PROFILE
  || 'full'
const ACTIVE_TOOLS = getToolsForProfile(PROFILE)
const ACTIVE_NAMES = new Set(ACTIVE_TOOLS.map((t) => t.name))

let input = ''
let queue = Promise.resolve()

function send(message) {
  process.stdout.write(`${JSON.stringify(message)}\n`)
}

function errorResponse(id, code, message) {
  send({ jsonrpc: '2.0', id: id ?? null, error: { code, message } })
}

async function handle(message) {
  if (!message || message.jsonrpc !== '2.0' || typeof message.method !== 'string') {
    if (message?.id !== undefined) errorResponse(message.id, -32600, 'Invalid JSON-RPC request')
    return
  }
  const { id, method, params = {} } = message
  if (id === undefined) {
    if (method === 'exit') process.exit(0)
    return
  }
  if (method === 'initialize') {
    send({
      jsonrpc: '2.0', id,
      result: {
        protocolVersion: params.protocolVersion || '2024-11-05',
        capabilities: { tools: { listChanged: false } },
        serverInfo: { name: 'agentos-local', version: '0.5.0' },
        instructions: 'Local-first delivery-aware AI workspace guard. Only workspace paths are accepted. Call output_finalize before delivering files to separate deliverables from disposable clutter. Quarantine and permanent purge require an explicit user-approved plan.',
      },
    })
    return
  }
  if (method === 'ping') {
    send({ jsonrpc: '2.0', id, result: {} })
    return
  }
  if (method === 'tools/list') {
    send({ jsonrpc: '2.0', id, result: { tools: ACTIVE_TOOLS } })
    return
  }
  if (method === 'tools/call') {
    const handler = ACTIVE_NAMES.has(params.name) ? handlers[params.name] : null
    if (!handler) {
      errorResponse(id, -32602, `Unknown tool: ${params.name}`)
      return
    }
    try {
      const result = await handler(params.arguments || {})
      send({
        jsonrpc: '2.0', id,
        result: {
          content: [{ type: 'text', text: JSON.stringify(result, null, 2) }],
          structuredContent: result,
          isError: false,
        },
      })
    } catch (error) {
      send({
        jsonrpc: '2.0', id,
        result: {
          content: [{ type: 'text', text: `AgentOS tool error: ${error.message}` }],
          isError: true,
        },
      })
    }
    return
  }
  errorResponse(id, -32601, `Method not found: ${method}`)
}

function acceptLine(line) {
  if (!line.trim()) return
  let message
  try {
    message = JSON.parse(line)
  } catch (error) {
    errorResponse(null, -32700, `Parse error: ${error.message}`)
    return
  }
  queue = queue.then(() => handle(message)).catch((error) => {
    process.stderr.write(`AgentOS MCP internal error: ${error.stack || error.message}\n`)
    if (message.id !== undefined) errorResponse(message.id, -32603, 'Internal error')
  })
}

process.stdin.setEncoding('utf8')
process.stdin.on('data', (chunk) => {
  input += chunk
  const lines = input.split(/\r?\n/)
  input = lines.pop() || ''
  for (const line of lines) acceptLine(line)
})
process.stdin.on('end', () => {
  if (input.trim()) acceptLine(input)
})
process.on('uncaughtException', (error) => {
  process.stderr.write(`AgentOS MCP uncaught exception: ${error.stack || error.message}\n`)
})
process.on('unhandledRejection', (error) => {
  process.stderr.write(`AgentOS MCP unhandled rejection: ${error}\n`)
})
