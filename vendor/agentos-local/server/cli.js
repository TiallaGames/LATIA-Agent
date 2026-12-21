import fs from 'node:fs/promises'
import { existingWorkspacePath } from './lib.js'
import { handlers, tools } from './tools.js'

const [name, rawArgument] = process.argv.slice(2)
if (!name || name === '--help') {
  console.log(JSON.stringify({ usage: 'node server/cli.js <tool> <JSON | @input.json>', tools: tools.map((tool) => tool.name) }, null, 2))
  process.exit(0)
}
const handler = handlers[name]
if (!handler) throw new Error(`未知工具：${name}`)
let args = {}
if (rawArgument) {
  const raw = rawArgument.startsWith('@')
    ? await fs.readFile(await existingWorkspacePath(rawArgument.slice(1)), 'utf8')
    : rawArgument
  args = JSON.parse(raw)
}
const result = await handler(args)
console.log(JSON.stringify(result, null, 2))
