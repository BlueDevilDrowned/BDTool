import { useRef, useState } from 'react'
import type { DispatchAction, WorkbenchSeatSubagentCard } from '../types/workbench'
import type { Workbench } from '../store/workbenchStore'
import { ApiError, errorText } from '../lib/api'
import { ErrorLine } from './ui'

const lines = (text: string) => text.split('\n').map(line => line.trim()).filter(Boolean)

export function DispatchActions({ workbench, seatId, card, online, updated }: {
  workbench: Workbench; seatId: string; card: WorkbenchSeatSubagentCard; online: boolean; updated: () => void
}) {
  const [constraint, setConstraint] = useState('')
  const [model, setModel] = useState('')
  const [gaps, setGaps] = useState<string[]>([])
  const [newGaps, setNewGaps] = useState('')
  const [checkResults, setCheckResults] = useState('')
  const [unverified, setUnverified] = useState('')
  const [acceptance, setAcceptance] = useState<'passed' | 'partial' | 'rejected'>('partial')
  const [busy, setBusy] = useState(false)
  const [message, setMessage] = useState('')
  const [failure, setFailure] = useState('')
  const lock = useRef(false)
  const reviewRequest = useRef<Extract<DispatchAction, { action: 'review' }> | null>(null)
  const draftRevision = useRef<string | null>(null)
  const missing = card.unverifiedHistory ? [...new Set(card.unverifiedHistory.filter(item => item.status !== 'resolved').map(item => item.text))] : card.unverifiedItems ?? []
  const selected = missing.filter(item => gaps.includes(item))
  const returnItems = [...new Set([...selected, ...lines(newGaps)])]
  const historical = !!card.nextAttemptId
  const canReview = !historical && card.executionStatus === 'completed' && card.seatId !== seatId && (!card.callerSeatId || card.callerSeatId === seatId)

  const running = !historical && ['running', 'blocked'].includes(card.executionStatus ?? '')
  const mayContinue = !historical && card.canResume === true

  async function act(action: DispatchAction | { action: 'inspect' }) {
    if (lock.current || !online || !card.taskId || !card.attemptId) return
    lock.current = true
    setBusy(true); setFailure(''); setMessage('')
    try {
      if (action.action === 'inspect') {
        const { card: snapshot } = await workbench.api.subagentContext(seatId, card.id)
        if (snapshot.attemptId !== card.attemptId) throw new Error('尝试标识已变化，请刷新后核对')
        setMessage(`原尝试 ${snapshot.attemptId}：${snapshot.executionStatus || '未知'}；检查点：${snapshot.checkpointRef || '未上报'}。未重新派发。`)
        return
      }
      const result = await workbench.api.dispatchAction(seatId, card.id, { taskId: card.taskId, attemptId: card.attemptId, ...action })
      if (action.action === 'resume') setMessage(`续办回执：${result.status || '未知'} · 尝试 ${result.attemptId || '未知'}`)
      else if (action.action === 'constraint') { setMessage(`约束版本 ${result.constraintVersion ?? '未知'} · ${result.constraintReceipt ?? '未取得接收状态'}`); setConstraint('') }
      else if (action.action === 'cancel') setMessage(`取消核对结果：${result.status || '未知'}`)
      else if (action.action === 'review') {
        if (result.taskId !== card.taskId || result.attemptId !== card.attemptId || result.requestId !== action.requestId) throw new Error('未取得原尝试的验收回执，请按原内容重试')
        reviewRequest.current = null; draftRevision.current = null
        setCheckResults(''); setUnverified(''); setMessage('轻量任务验收已登记')
      }
      else if (action.action === 'return') setMessage('已退回本次尝试，缺口已登记')
      else setMessage('网关已回执')
    } catch (error) {
      if (action.action === 'review' && error instanceof ApiError && error.status >= 400 && error.status < 500) {
        reviewRequest.current = null; draftRevision.current = null
      }
      setFailure(errorText(error))
    }
    finally { updated(); lock.current = false; setBusy(false) }
  }
  function submitReview() {
    if (!card.reviewRevision || lock.current) return
    reviewRequest.current ??= { action: 'review', acceptanceStatus: acceptance, checkResults: lines(checkResults), unverifiedItems: lines(unverified),
      requestId: crypto.randomUUID(), expectedReviewRevision: draftRevision.current ?? card.reviewRevision }
    void act(reviewRequest.current)
  }
  return <fieldset disabled={busy || !online || !card.taskId || !card.attemptId}><legend>当前任务操作</legend>
    {!historical && <label>任务通知偏好 <select value={card.notificationPreference ?? ''} onChange={e => void act({ action: 'notificationPreference', notificationPreference: e.target.value as 'onCompletion' | 'blockedOnly' })}>
      <option value="" disabled>未设置</option><option value="onCompletion">完成时汇总</option><option value="blockedOnly">仅阻塞时提醒</option>
    </select></label>}
    <p><button type="button" onClick={() => void act({ action: 'inspect' })}>只读核对原尝试</button>
    {running && <button type="button" onClick={() => void act({ action: 'cancel' })}>取消本次派发</button>}
    {mayContinue && <><label>续办模型 <input value={model} placeholder={card.requestedModel || '沿用原选择'} onChange={e => setModel(e.target.value)} /></label>
      <button type="button" onClick={() => void act({ action: 'resume', model: model.trim() || undefined })}>按现有约束或退回缺项续办</button></>}</p>
    {card.nextAttemptId && <details><summary>续办尝试标识</summary><code>{card.nextAttemptId}</code></details>}
    {canReview && !mayContinue && card.source === 'dispatch' && !card.formationId && (!card.acceptanceMode || card.acceptanceMode === 'independent') && <details onChangeCapture={() => { draftRevision.current ??= card.reviewRevision ?? null }}><summary>登记轻量任务验收</summary>
      <fieldset disabled={!!reviewRequest.current}><legend>本次检查记录</legend>
      <label>验收结论<select value={acceptance} onChange={e => setAcceptance(e.target.value as typeof acceptance)}>
        <option value="partial">部分通过</option><option value="rejected">未通过</option><option value="passed">通过</option>
      </select></label>
      <label>检查结果（每行一项）<textarea value={checkResults} onChange={e => setCheckResults(e.target.value)} /></label>
      <label>验收仍未验证项（每行一项）<textarea value={unverified} onChange={e => setUnverified(e.target.value)} /></label>
      </fieldset><button type="button" disabled={!checkResults.trim() || !card.reviewRevision} onClick={submitReview}>{reviewRequest.current ? '以原请求重试验收' : '提交轻量验收'}</button>
    </details>}
    {running && <><label>补充任务约束<textarea value={constraint} onChange={e => setConstraint(e.target.value)} /></label>
    <button type="button" disabled={!constraint.trim() || card.constraintVersion == null} onClick={() => void act({ action: 'constraint', baseVersion: String(card.constraintVersion), prompt: constraint.trim() })}>登记约束并停止原尝试</button></>}
    {canReview && !mayContinue && <fieldset><legend>退回本次尝试</legend>
      {missing.map(item => <label key={item}><input type="checkbox" checked={selected.includes(item)} onChange={e => setGaps(e.target.checked ? [...selected, item] : selected.filter(i => i !== item))} />{item}</label>)}
      <label>主审发现的具体缺口（每行一项）<textarea value={newGaps} onChange={e => setNewGaps(e.target.value)} /></label>
      <button type="button" disabled={!returnItems.length} onClick={() => void act({ action: 'return', missingItems: returnItems })}>退回所列缺口</button>
    </fieldset>}
    {message && <p role="status">{message}</p>}<ErrorLine>{failure}</ErrorLine>
  </fieldset>
}
