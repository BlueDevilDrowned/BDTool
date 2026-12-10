import { useRef, useState } from 'react'
import type { DispatchAction, WorkbenchSeatSubagentCard } from '../types/workbench'
import type { Workbench } from '../store/workbenchStore'
import { ApiError, errorText } from '../lib/api'
import { ErrorLine } from './ui'
import { StyledSelect } from './StyledSelect'
import { taskStatusLabels } from './TaskInspection'

const lines = (text: string) => text.split('\n').map(line => line.trim()).filter(Boolean)

export function DispatchActions({ workbench, seatId, card, online, updated }: {
  workbench: Workbench; seatId: string; card: WorkbenchSeatSubagentCard; online: boolean; updated: () => void
}) {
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
        setMessage(`原尝试：${taskStatusLabels[snapshot.executionStatus || 'unknown'] || '未知'}；检查点：${snapshot.checkpointRef || '未上报'}。未重新派发。`)
        return
      }
      const result = await workbench.api.dispatchAction(seatId, card.id, { taskId: card.taskId, attemptId: card.attemptId, ...action })
      if (action.action === 'cancel') setMessage(`取消核对结果：${taskStatusLabels[result.status || 'unknown'] || result.status}`)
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
  return <fieldset className="task-actions task-input-form" disabled={busy || !online || !card.taskId || !card.attemptId}><legend>操作员处理</legend>
    <p className="muted">AI 负责调度、续办和补证。你可以查看记录，并在需要时停止任务或作出验收决定。</p>
    {!historical && <label>任务通知偏好 <StyledSelect aria-label="任务通知偏好" value={card.notificationPreference ?? ''} onChange={value => void act({ action: 'notificationPreference', notificationPreference: value as 'onCompletion' | 'blockedOnly' })}>
      <option value="" disabled>未设置</option><option value="onCompletion">完成时汇总</option><option value="blockedOnly">仅阻塞时提醒</option>
    </StyledSelect></label>}
    <div className="task-action-buttons"><button type="button" className="secondary-button" onClick={() => void act({ action: 'inspect' })}>只读核对原尝试</button>
      {running && <button type="button" className="secondary-button" onClick={() => void act({ action: 'cancel' })}>取消本次派发</button>}</div>
    {canReview && !mayContinue && card.source === 'dispatch' && !card.formationId && (!card.acceptanceMode || card.acceptanceMode === 'independent') && <details onChangeCapture={() => { draftRevision.current ??= card.reviewRevision ?? null }}><summary>登记轻量任务验收</summary>
      <fieldset disabled={!!reviewRequest.current}><legend>本次检查记录</legend>
      <label>验收结论<StyledSelect aria-label="验收结论" value={acceptance} onChange={value => { draftRevision.current ??= card.reviewRevision ?? null; setAcceptance(value as typeof acceptance) }}>
        <option value="partial">部分通过</option><option value="rejected">未通过</option><option value="passed">通过</option>
      </StyledSelect></label>
      <label>检查结果（每行一项）<textarea value={checkResults} onChange={e => setCheckResults(e.target.value)} /></label>
      <label>验收仍未验证项（每行一项）<textarea value={unverified} onChange={e => setUnverified(e.target.value)} /></label>
      </fieldset><button type="button" className="primary-button" disabled={!checkResults.trim() || !card.reviewRevision} onClick={submitReview}>{reviewRequest.current ? '以原请求重试验收' : '提交轻量验收'}</button>
    </details>}
    {canReview && !mayContinue && <details><summary>退回本次尝试</summary>
      {missing.map(item => <label className="task-gap" key={item}><input type="checkbox" checked={selected.includes(item)} onChange={e => setGaps(e.target.checked ? [...selected, item] : selected.filter(i => i !== item))} />{item}</label>)}
      <label>主审发现的具体缺口（每行一项）<textarea value={newGaps} onChange={e => setNewGaps(e.target.value)} /></label>
      <button type="button" className="secondary-button" disabled={!returnItems.length} onClick={() => void act({ action: 'return', missingItems: returnItems })}>退回所列缺口</button>
    </details>}
    {message && <p role="status">{message}</p>}<ErrorLine>{failure}</ErrorLine>
  </fieldset>
}
