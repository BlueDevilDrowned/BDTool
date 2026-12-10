import { useRef, useState } from 'react'
import type { DispatchAction, WorkbenchSeatSubagentCard } from '../types/workbench'
import type { Workbench } from '../store/workbenchStore'
import { errorText } from '../lib/api'
import { ErrorLine } from './ui'

export function DispatchActions({ workbench, seatId, card, online, updated }: {
  workbench: Workbench; seatId: string; card: WorkbenchSeatSubagentCard; online: boolean; updated: () => void
}) {
  const [constraint, setConstraint] = useState('')
  const [model, setModel] = useState('')
  const [gaps, setGaps] = useState<string[]>([])
  const [busy, setBusy] = useState(false)
  const [message, setMessage] = useState('')
  const [failure, setFailure] = useState('')
  const lock = useRef(false)
  const missing = card.unverifiedItems ?? []
  const selected = missing.filter(item => gaps.includes(item))

  const running = ['running', 'blocked'].includes(card.executionStatus ?? '')
  const mayContinue = !card.nextAttemptId && ((card.executionStatus === 'completed' && card.acceptanceStatus === 'rejected') || (card.executionStatus === 'cancelled' && !!card.latestConstraint))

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
      else setMessage('网关已回执')
    } catch (error) { setFailure(errorText(error)) }
    finally { updated(); lock.current = false; setBusy(false) }
  }
  return <fieldset disabled={busy || !online || !card.taskId || !card.attemptId}><legend>当前任务操作</legend>
    <label>任务通知偏好 <select value={card.notificationPreference ?? ''} onChange={e => void act({ action: 'notificationPreference', notificationPreference: e.target.value as 'onCompletion' | 'blockedOnly' })}>
      <option value="" disabled>未设置</option><option value="onCompletion">完成时汇总</option><option value="blockedOnly">仅阻塞时提醒</option>
    </select></label>
    <p><button type="button" onClick={() => void act({ action: 'inspect' })}>只读核对原尝试</button>
    {running && <button type="button" onClick={() => void act({ action: 'cancel' })}>取消本次派发</button>}
    {mayContinue && <><label>续办模型 <input value={model} placeholder={card.requestedModel || '沿用原选择'} onChange={e => setModel(e.target.value)} /></label>
      <button type="button" onClick={() => void act({ action: 'resume', model: model.trim() || undefined })}>按现有约束或退回缺项续办</button></>}</p>
    {card.nextAttemptId && <details><summary>续办尝试标识</summary><code>{card.nextAttemptId}</code></details>}
    {running && <><label>补充任务约束<textarea value={constraint} onChange={e => setConstraint(e.target.value)} /></label>
    <button type="button" disabled={!constraint.trim() || card.constraintVersion == null} onClick={() => void act({ action: 'constraint', baseVersion: String(card.constraintVersion), prompt: constraint.trim() })}>登记约束并停止原尝试</button></>}
    {card.executionStatus === 'completed' && missing.length > 0 && <fieldset><legend>选择需退回的缺项</legend>
      {missing.map(item => <label key={item}><input type="checkbox" checked={selected.includes(item)} onChange={e => setGaps(e.target.checked ? [...selected, item] : selected.filter(i => i !== item))} />{item}</label>)}
      <button type="button" disabled={!selected.length} onClick={() => void act({ action: 'return', missingItems: selected })}>仅退回所选缺项</button>
    </fieldset>}
    {message && <p role="status">{message}</p>}<ErrorLine>{failure}</ErrorLine>
  </fieldset>
}
