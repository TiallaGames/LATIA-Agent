import { updateSession } from './session-review.js'
import { openReview } from './review-launcher.js'

export const REVIEW_PROMPT = '请做一次产出收尾：本轮创建或下载了哪些临时脚本、测试数据、日志、截图、构建缓存、复制件或一次性清理报告？哪些是用户需要保留的真实交付物？请用 AgentOS output_finalize 登记实际存在的路径、类型、保留建议和具体理由。项目源码和最新安装包保留；一次性 QA 脚本、清理脚本及审计报告按用途登记为 scratch/test/log，不要因为它是代码或报告就一律永久保护。不确定的列为 review。不要自动删除，不要创建清理脚本或独立清理报告，实际清理必须使用插件内置的审核、隔离和清除功能。没有产出时提交 items:[] 与 noOutputsReason。保留以前延期的记录。'

export async function handleLifecycleEvent(event, options = {}) {
  if (!event || event.agent_id || event.agent_type) return {}
  if (event.hook_event_name === 'SessionStart') {
    return { hookSpecificOutput: { hookEventName: 'SessionStart', additionalContext:
      'AgentOS 已启用产出收尾。完成任务后登记新增临时产物与真实交付物。审核决定保存在本地，跳过项目持续积累。工具自身的测试脚本和清理报告也要登记，避免额外生成报告。' } }
  }
  if (event.hook_event_name !== 'Stop' || !event.session_id || !event.turn_id) return {}
  const action = await updateSession(event.session_id, (state) => {
    const same = state.turnId === event.turn_id
    if (same && state.popupAttemptedAt) return { state, value: 'none' }
    if (same && state.requestedAt && !state.completedAt && !event.stop_hook_active) return { state, value: 'none' }
    if (!event.stop_hook_active && (!same || !state.requestedAt && !state.completedAt)) {
      return { state: { turnId: event.turn_id, requestedAt: new Date().toISOString() }, value: 'prompt' }
    }
    return { state: { ...(same ? state : {}), turnId: event.turn_id, popupAttemptedAt: new Date().toISOString() }, value: 'popup' }
  })
  if (action === 'prompt') return { decision: 'block', reason: `${REVIEW_PROMPT}\n本次登记使用 sessionId=${JSON.stringify(event.session_id)}，turnId=${JSON.stringify(event.turn_id)}，prepareCleanup:false。完成登记后简短结束，不要再次请求收尾。` }
  if (action === 'popup') {
    try { await (options.openReview || openReview)() } catch (error) {
      return { systemMessage: `AgentOS 审核界面未打开：${error.message}。登记内容仍保留，可运行 agentos-local review 打开。` }
    }
  }
  return {}
}
