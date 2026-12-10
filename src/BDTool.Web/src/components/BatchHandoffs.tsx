import { useCallback, useEffect, useId, useState } from 'react'
import { errorText } from '../lib/api'
import type { Workbench } from '../store/workbenchStore'
import type { BatchHandoff } from '../contracts/batchHandoff'
import { validBatch } from '../contracts/batchHandoff'
import { ErrorLine } from './ui'
import { taskStatusLabels } from './TaskInspection'
import { SubagentContextDrawer } from './SubagentContextDrawer'
import type { WorkbenchSubagentContextResponse } from '../types/workbench'

// One request at a time; closing a detail or changing seats drops the old response.
function useHandoffRead<T>(read: () => Promise<T>, poll = true) {
  const [value, setValue] = useState<T>()
  const [error, setError] = useState('')
  useEffect(() => {
    let live = true
    let timer: ReturnType<typeof setTimeout>
    async function refresh() {
      try {
        const next = await read()
        if (live) { setValue(next); setError('') }
      } catch (cause) {
        if (live) { setValue(undefined); setError(errorText(cause)) }
      } finally {
        if (live && poll) timer = setTimeout(refresh, 4_000)
      }
    }
    void refresh()
    return () => { live = false; clearTimeout(timer) }
  }, [read, poll])
  return { value, error }
}

const progressLabels: Record<string, string> = {
  running: '正在执行', waiting: '已登记，等待触发', paused: '已暂停，需人介入', completed: '交接已完成',
}

function progress(batch: BatchHandoff) {
  if (batch.state === 'running' && !batch.nextBatch.some(item => item.dispatchId && item.status === 'running')) return '执行回执待核对'
  return progressLabels[batch.state] ?? '状态待核对'
}

function nextStep(batch: BatchHandoff) {
  if (batch.state === 'completed') return batch.nextBatch.length > 0 && batch.nextBatch.every(item => item.acceptanceBasis === 'current' && item.currentAcceptanceStatus === 'passed' && item.finalAcceptanceCurrent === true)
    ? '后继当前最终验收已全部通过' : '由后继审核责任人核对各尝试的当前最终验收'
  if (batch.state === 'paused') return '核对异常原因后处理'
  if (batch.phase === 'first') return '第一批执行结束后，唤醒父席位复核'
  if (batch.phase === 'parent') return '父席位核对证据，最终验收通过后交接下一批'
  if (batch.phase === 'next') return batch.nextBatch.every(item => item.dispatchId) ? '等待下一批执行回执' : '等待剩余任务的派发回执'
  return '待核对'
}

function owner(batch: BatchHandoff) {
  const executors = batch.nextBatch.filter(item => item.dispatchId && item.status === 'running' && item.seatId)
  if (batch.state === 'running' && executors.length) return [...new Set(executors.map(item => item.seatId))].join('、')
  return batch.reviewerSeatId || '待明确'
}

const retryStages: Record<string, string> = { none: '未登记重试', backoff: '等待已登记的重试', claimed: '已认领', running: '替代尝试执行中', completed: '替代尝试已结束', paused: '已暂停' }
const phases: Record<string, string> = { first: '第一批执行', parent: '父席位审核', next: '后继派发与执行' }

function FailureInfo({ batch }: { batch: BatchHandoff }) {
  const failures = batch.firstBatch?.filter(item => item.failedAttemptId || item.retryStage !== 'none' || item.noRetryReason || item.recoveryAction) ?? []
  return <>
    {batch.state === 'paused' && <p>交接暂停阶段：{phases[batch.phase] ?? batch.phase}</p>}
    {failures.map(item => <div key={item.dispatchId}>
      {item.failedAttemptId && <p>故障阶段：{item.failedAttemptId === item.attemptId ? '首批原尝试执行' : item.failedAttemptId === item.effectiveAttemptId ? '首批替代尝试执行' : '首批执行（尝试待核对）'}</p>}
      <p>第一批故障尝试：{item.failedAttemptId || '未取得'} · 重试阶段：{retryStages[item.retryStage] ?? item.retryStage}</p>
      <p>可自动重试：{item.retryable ? '是' : '否'} · 重试责任人：{item.responsibleSeatId}</p>
      {(item.upstreamHttpStatus || item.upstreamStage) && <p>上游回执：{[item.upstreamHttpStatus && `HTTP ${item.upstreamHttpStatus}`, item.upstreamStage].filter(Boolean).join(' · ')}</p>}
      {item.noRetryReason && <p>当前不自动重试的依据：{item.noRetryReason}</p>}
      {item.recoveryAction && <p>恢复动作：{item.recoveryAction}</p>}
      {item.retryStage === 'backoff' && item.retryRequestId && item.nextRetryAt && <p>已登记的重试时间：<time dateTime={item.nextRetryAt}>{item.nextRetryAt}</time></p>}
    </div>)}
  </>
}

function SuccessorResult({ item }: { item: BatchHandoff['nextBatch'][number] }) {
  const execution = item.dispatchId && (item.executionStatus ?? item.status)
  const current = item.dispatchId && item.acceptanceBasis === 'current' && item.currentAcceptanceStatus
  const recorded = item.dispatchId && item.acceptanceBasis !== 'unavailable' && item.recordedAcceptanceStatus
  let conclusion = '未取得'
  if (current === 'pending') conclusion = '待验收'
  else if (current && (current !== 'passed' || item.finalAcceptanceCurrent === true)) conclusion = taskStatusLabels[current] ?? '状态待核对'
  return <>
    <p>后继执行：{execution ? taskStatusLabels[execution] ?? '状态待核对' : '未取得执行回执'}</p>
    <p>后继当前最终验收：{execution === 'failed' ? '执行失败，未完成交付' : conclusion}</p>
    {recorded && <p>后继最终验收记录快照：{recorded === 'pending' ? '尚无最终决定' : taskStatusLabels[recorded] ?? '状态待核对'}</p>}
  </>
}

function SuccessorReview({ workbench, item, seatId, refresh }: { workbench: Workbench; item: BatchHandoff['nextBatch'][number]; seatId: string; refresh: () => void }) {
  const [context, setContext] = useState<WorkbenchSubagentContextResponse>()
  const [error, setError] = useState('')
  const [loading, setLoading] = useState(false)
  const target = item.reviewTarget
  if (!target || target.reviewerSeatId !== seatId || target.dispatchId !== item.dispatchId || target.taskId !== item.taskId || target.attemptId !== item.attemptId) return null
  async function open() {
    if (!target) return
    setLoading(true); setError('')
    try {
      const next = await workbench.api.subagentContext(target.reviewerSeatId, `dispatch:${target.dispatchId}`)
      const card = next.card
      if (card.source !== 'dispatch' || card.id !== `dispatch:${target.dispatchId}` || card.dispatchId !== target.dispatchId || card.attemptId !== target.attemptId || card.taskId !== target.taskId ||
        (item.seatId && card.seatId !== item.seatId) || (card.callerSeatId && card.callerSeatId !== seatId)) throw new Error('审核记录与所选派发或尝试不一致')
      setContext(next)
    } catch (cause) { setError(errorText(cause)) }
    finally { setLoading(false) }
  }
  return <><button type="button" className="text-button" aria-haspopup="dialog" disabled={loading} onClick={() => void open()}>打开后继审核详情</button>
    <ErrorLine>{error}</ErrorLine>
    {context && <SubagentContextDrawer workbench={workbench} seatId={seatId} card={context.card} initialContext={context} onUpdated={refresh} close={() => setContext(undefined)} />}
  </>
}

function HandoffDetail({ workbench, seatId, batchId }: { workbench: Workbench; seatId: string; batchId: string }) {
  const [revision, setRevision] = useState(0)
  const load = useCallback(async () => {
    const batch = await workbench.api.batchHandoff(seatId, batchId)
    if (!validBatch(batch) || batch.handoffId !== batchId || batch.reviewerSeatId !== seatId) throw new Error('交接详情格式不兼容')
    return batch
  }, [workbench, seatId, batchId, revision])
  const loadCards = useCallback(async () => {
    const result = await workbench.api.subagents(seatId)
    if (!Array.isArray(result?.cards) || result.seatId !== seatId) throw new Error('验收记录格式不兼容')
    return result
  }, [workbench, seatId, revision])
  const { value: batch, error } = useHandoffRead(load, false)
  const { value: tasks, error: taskError } = useHandoffRead(loadCards, false)
  const refresh = () => setRevision(value => value + 1)
  const refreshButton = <button type="button" className="text-button" onClick={refresh}>刷新审核详情</button>
  if (error) return <><ErrorLine>无法读取交接详情：{error}</ErrorLine>{refreshButton}</>
  if (!batch) return <p>正在读取交接详情…</p>
  const receipt = batch.parentReceipt
  const wakeConfirmed = receipt && receipt.seatId === seatId && batch.parentTurnId && receipt.turnId === batch.parentTurnId
  return <>
    <p>交接记录：{batch.handoffId}</p>
    {refreshButton}
    <h4>第一批派发与验收记录</h4>
    {taskError && <ErrorLine>无法读取验收记录：{taskError}</ErrorLine>}
    <ul>{batch.dispatchIds.map(id => {
      const first = batch.firstBatch?.find(entry => entry.dispatchId === id)
      const effectiveId = first ? first.effectiveDispatchId : id
      const card = effectiveId ? tasks?.cards.find(entry => entry?.dispatchId === effectiveId && (!first || entry.attemptId === first.effectiveAttemptId)) : undefined
      return <li key={id}>
        {card && <strong>{card.taskTitle || card.title}</strong>}
        <p>dispatchId：{id}</p>
        {first?.effectiveDispatchId && first.effectiveDispatchId !== id && <p>有效替代派发：{first.effectiveDispatchId} · {first.effectiveAttemptId}</p>}
        <p>登记的最终验收：{taskStatusLabels[card?.acceptanceStatus ?? ''] ?? '未取得结论'}</p>
        {card?.acceptanceReason && <p>验收依据：{card.acceptanceReason}</p>}
      </li>
    })}</ul>
    <h4>父席位唤醒</h4>
    {wakeConfirmed ? <p>唤醒对象：{receipt.seatId} · 父轮回执：{receipt.state} · {receipt.turnId}</p>
      : <p>{receipt ? '父轮唤醒回执待核对' : '未取得父轮唤醒回执'}</p>}
    <h4>下一批任务</h4>
    <ul>{batch.nextBatch.map(item => <li key={item.requestId}>
      <strong>{item.taskCard.goal}</strong>
      <p>{item.dispatchId ? `dispatchId：${item.dispatchId}` : item.status === 'pending' ? '尚未派发' : '派发回执待核对'}</p>
      <SuccessorResult item={item} />
      {item.acceptanceReason && <p>后继验收依据：{item.acceptanceReason}</p>}
      {(item.reviewRevision || item.reviewedAt || item.checkedAt) && <details><summary>后继审核版本与时间</summary>
        {item.reviewRevision && <p>审核版本：{item.reviewRevision}</p>}
        {item.reviewedAt && <p>签核登记时间：{item.reviewedAt}</p>}
        {item.checkedAt && <p>本次核对时间：{item.checkedAt}</p>}
      </details>}
      <SuccessorReview key={`${item.dispatchId}:${item.attemptId}`} workbench={workbench} item={item} seatId={seatId} refresh={refresh} />
      {item.reason && <p>{item.reason}</p>}
    </li>)}</ul>
    <p>下一步：{nextStep(batch)}</p>
  </>
}

export function BatchHandoffs({ workbench, seatId }: { workbench: Workbench; seatId: string }) {
  const load = useCallback(async () => {
    const result = await workbench.api.batchHandoffs(seatId)
    if (!Array.isArray(result?.items) || !result.items.every(batch => validBatch(batch) && batch.reviewerSeatId === seatId)) throw new Error('交接列表格式不兼容')
    return result
  }, [workbench, seatId])
  const { value, error } = useHandoffRead(load)
  const [selected, setSelected] = useState<string>()
  const id = useId()
  return <section className="inspector-card batch-handoffs" aria-label="批次交接">
    <header className="inspector-section-header"><h3>批次交接</h3></header>
    {error && <ErrorLine>无法读取批次交接：{error}</ErrorLine>}
    {!error && !value && <p className="subagent-empty">正在读取批次交接…</p>}
    {value?.items.length === 0 && <p className="subagent-empty">暂无已登记的批次交接</p>}
    {value?.items.map((batch, index) => {
      const open = selected === batch.handoffId
      const detailId = `${id}-detail-${index}`
      return <article key={batch.handoffId}>
        <h4>批次 {index + 1} · 交接：{progress(batch)}</h4>
        {batch.recoveryOwnerHandoffId && <p>同一逻辑工作的恢复交接：{batch.recoveryOwnerHandoffId}</p>}
        {!open && batch.nextBatch.map(item => <div key={item.requestId}><strong>{item.taskCard.goal}</strong><SuccessorResult item={item} /></div>)}
        {batch.state === 'completed' ? <p>调度已结束 · 后继验收负责人：{batch.reviewerSeatId}（详情核对当前验收）</p> : <p>下一责任人：{owner(batch)}</p>}
        {batch.reason && <p>{batch.state === 'paused' ? '异常原因' : '进展'}：{batch.reason}</p>}
        <FailureInfo batch={batch} />
        <button type="button" className="text-button" aria-expanded={open} aria-controls={detailId}
          onClick={() => setSelected(open ? undefined : batch.handoffId)}>{open ? '收起详情' : '查看详情'}</button>
        {open && <div id={detailId}><HandoffDetail workbench={workbench} seatId={seatId} batchId={batch.handoffId} /></div>}
      </article>
    })}
  </section>
}
