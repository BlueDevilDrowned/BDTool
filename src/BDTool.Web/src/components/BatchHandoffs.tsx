import { useCallback, useEffect, useId, useState } from 'react'
import { errorText } from '../lib/api'
import type { Workbench } from '../store/workbenchStore'
import type { BatchHandoff } from '../contracts/batchHandoff'
import { validBatch } from '../contracts/batchHandoff'
import { ErrorLine } from './ui'
import { taskStatusLabels } from './TaskInspection'

// One request at a time; closing a detail or changing seats drops the old response.
function useHandoffRead<T>(read: () => Promise<T>) {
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
        if (live) timer = setTimeout(refresh, 4_000)
      }
    }
    void refresh()
    return () => { live = false; clearTimeout(timer) }
  }, [read])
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
  if (batch.state === 'completed') return '交接已结束'
  if (batch.state === 'paused') return '核对异常原因后处理'
  if (batch.phase === 'first') return '第一批执行结束后，唤醒父席位复核'
  if (batch.phase === 'parent') return '父席位核对证据，最终验收通过后交接下一批'
  if (batch.phase === 'next') return batch.nextBatch.every(item => item.dispatchId) ? '等待下一批执行回执' : '等待剩余任务的派发回执'
  return '待核对'
}

function owner(batch: BatchHandoff) {
  if (batch.state === 'completed') return '无需接手'
  const executors = batch.nextBatch.filter(item => item.dispatchId && item.status === 'running' && item.seatId)
  if (batch.state === 'running' && executors.length) return [...new Set(executors.map(item => item.seatId))].join('、')
  return batch.reviewerSeatId || '待明确'
}

function HandoffDetail({ workbench, seatId, batchId }: { workbench: Workbench; seatId: string; batchId: string }) {
  const load = useCallback(async () => {
    const batch = await workbench.api.batchHandoff(seatId, batchId)
    if (!validBatch(batch) || batch.handoffId !== batchId || batch.reviewerSeatId !== seatId) throw new Error('交接详情格式不兼容')
    return batch
  }, [workbench, seatId, batchId])
  const loadCards = useCallback(async () => {
    const result = await workbench.api.subagents(seatId)
    if (!Array.isArray(result?.cards) || result.seatId !== seatId) throw new Error('验收记录格式不兼容')
    return result
  }, [workbench, seatId])
  const { value: batch, error } = useHandoffRead(load)
  const { value: tasks, error: taskError } = useHandoffRead(loadCards)
  if (error) return <ErrorLine>无法读取交接详情：{error}</ErrorLine>
  if (!batch) return <p>正在读取交接详情…</p>
  const receipt = batch.parentReceipt
  const wakeConfirmed = receipt && receipt.seatId === seatId && batch.parentTurnId && receipt.turnId === batch.parentTurnId
  return <>
    <p>交接记录：{batch.handoffId}</p>
    <h4>第一批派发与验收记录</h4>
    {taskError && <ErrorLine>无法读取验收记录：{taskError}</ErrorLine>}
    <ul>{batch.dispatchIds.map(id => {
      const card = tasks?.cards.find(entry => entry?.dispatchId === id)
      return <li key={id}>
        {card && <strong>{card.taskTitle || card.title}</strong>}
        <p>dispatchId：{id}</p>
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
      {item.dispatchId && <p>执行：{taskStatusLabels[item.status] ?? '状态待核对'}</p>}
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
        <h4>{batch.nextBatch[0]?.taskCard.goal || `批次 ${index + 1}`} · {progress(batch)}</h4>
        <p>下一责任人：{owner(batch)}</p>
        {batch.reason && <p>{batch.state === 'paused' ? '异常原因' : '进展'}：{batch.reason}</p>}
        <button type="button" className="text-button" aria-expanded={open} aria-controls={detailId}
          onClick={() => setSelected(open ? undefined : batch.handoffId)}>{open ? '收起详情' : '查看详情'}</button>
        {open && <div id={detailId}><HandoffDetail workbench={workbench} seatId={seatId} batchId={batch.handoffId} /></div>}
      </article>
    })}
  </section>
}
