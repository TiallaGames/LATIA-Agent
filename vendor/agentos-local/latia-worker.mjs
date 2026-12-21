import { tools, handlers } from './server/tools.js'
import { openReview } from './server/review-launcher.js'

const allowed = new Set(tools.map((tool) => tool.name).filter((name) => name !== 'output_restore'))
let input = ''
try {
  for await (const chunk of process.stdin) {
    input += chunk
    if (input.length > 1024 * 1024) throw new Error('AgentOS 请求超过大小限制')
  }
  const request = JSON.parse(input)
  let result
  if (request.action === 'catalog') {
    result = tools.filter((tool) => allowed.has(tool.name)).map((tool) => {
      if (!['output_clean', 'output_purge'].includes(tool.name)) return tool
      const { dryRun, planId, approvalDigest, ...properties } = tool.inputSchema.properties
      return { ...tool, description: '只读生成清理计划；实际隔离或永久清除必须由用户在 AgentOS 审核界面确认。', inputSchema: { ...tool.inputSchema, properties } }
    })
  } else if (request.action === 'review') {
    result = await openReview({ openBrowser: false })
  } else if (request.action === 'tool' && allowed.has(request.name)) {
    const args = { ...request.args }
    if (['output_clean', 'output_purge'].includes(request.name)) {
      args.dryRun = true
      delete args.planId
      delete args.approvalDigest
    }
    result = await handlers[request.name](args)
  } else {
    throw new Error('不支持的 AgentOS 操作；实际清理请使用审核界面')
  }
  process.stdout.write(JSON.stringify({ ok: true, result }))
} catch (error) {
  process.stdout.write(JSON.stringify({ ok: false, error: error.message }))
}
