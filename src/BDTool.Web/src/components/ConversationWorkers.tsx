import { lazy, Suspense, useEffect, useId, useState } from 'react'
import { ChevronDown, ChevronUp, Network } from 'lucide-react'
import { useStore } from 'zustand'
import { validBatch } from '../contracts/batchHandoff'
import type { BatchHandoff } from '../contracts/batchHandoff'
import { errorText } from '../lib/api'
import type { Workbench } from '../store/workbenchStore'
import type { WorkbenchSeatSubagentCard as Card, WorkbenchSeatSubagentsResponse } from '../types/workbench'
import { taskStatusLabels } from './TaskInspection'

const ContextDrawer = lazy(() => import('./SubagentContextDrawer').then(module => ({ default: module.SubagentContextDrawer })))

function scopedCards(result: WorkbenchSeatSubagentsResponse) {
  return result.cards.filter(card => {
    if (!card || card.callerSeatId && card.callerSeatId !== result.seatId) return false
    if (card.source === 'dispatch') return card.callerSeatId === result.seatId
    return card.source === 'native' || card.source === 'relay'
  })
}

function terminalFollowUp(card: Card) {
  const state = card.executionStatus || card.state
  if (!['failed', 'completed', 'cancelled'].includes(state)) return null
  const assigned = !!card.nextResponsibleSeatId && !!(card.nextAction || card.nextStep)
  if (state === 'failed') return assigned || card.needsIntervention ? '执行失败，未完成交付 · 待处置' : null
  if (card.canResume) return '已登记续办，等待启动后续尝试'
  if (card.needsIntervention || assigned || (state === 'completed' && card.nextResponsibleSeatId && card.currentAcceptanceStatus && card.finalAcceptanceCurrent !== true)) return card.acceptanceReason || '待责任席位跟进'
  return null
}

type Wait = NonNullable<WorkbenchSeatSubagentsResponse['backgroundWaits']>[number]

function wakeAction(wait: Wait) {
  if (wait.state === 'suppressed' || wait.parentReceiptState === 'completed') return null
  if (wait.state === 'waiting') return '等待已登记子任务的通知条件，再唤醒父席位'
  if (wait.state === 'claimed' && !wait.parentReceiptState) return '唤醒已认领，等待父轮回执'
  if (wait.state === 'delivered' && ['accepted', 'running'].includes(wait.parentReceiptState || '')) return '父轮已有回执，等待唤醒处理完成'
  return `核对后台唤醒回执（${wait.parentReceiptState || wait.state}）`
}

function batchFollowUp(batch: BatchHandoff) {
  if (batch.state === 'paused') {
    const actions = new Set(batch.firstBatch?.map(item => item.recoveryAction).filter(Boolean))
    return `交接暂停 · ${batch.reason || '原因未上报'} · ${batch.reviewerSeatId}：${[...actions].join('；') || '核对执行回执'}`
  }
  if (batch.state === 'waiting' && batch.phase === 'first') return `等待第一批执行结束，再唤醒 ${batch.reviewerSeatId}`
  if (batch.phase === 'next' && ['waiting', 'running'].includes(batch.state) && batch.nextBatch.some(item => !item.dispatchId)) {
    return `等待后继派发回执 · ${batch.reviewerSeatId} 核对尚未派发的任务`
  }
  if (batch.phase === 'parent' && batch.state !== 'completed') {
    const receipt = batch.parentReceipt
    const confirmed = receipt?.seatId === batch.reviewerSeatId && batch.parentTurnId && receipt.turnId === batch.parentTurnId
    return `${confirmed ? '已取得父轮唤醒回执' : '等待父轮唤醒回执'} · ${batch.reviewerSeatId} 核对第一批交付`
  }
  return null
}

function batchTodos(batches: BatchHandoff[]) {
  const todos = new Map<string, string>()
  for (const batch of batches) {
    if (batch.recoveryOwnerHandoffId) continue
    let retryPending = false
    for (const item of batch.firstBatch || []) {
      if (!item.retryRequestId || !['backoff', 'claimed', 'running'].includes(item.retryStage)) continue
      retryPending = true
      const progress = item.retryStage === 'running' ? '替代尝试执行中' : item.retryStage === 'claimed' ? '已认领' : '等待重试时间'
      todos.set(`retry:${item.retryRequestId}`, `已登记重试 · ${item.responsibleSeatId} · ${progress}${item.nextRetryAt ? ` · ${item.nextRetryAt}` : ''}`)
    }
    const action = batchFollowUp(batch)
    if (action && !(retryPending && batch.phase === 'first' && batch.state === 'waiting')) todos.set(batch.handoffId, action)
  }
  return todos
}

type Props = { workbench: Workbench; seatId: string; online: boolean; openHistory: () => void }

export function ConversationWorkers(props: Props) {
  return <WorkerPanel key={props.seatId} {...props} />
}

function WorkerPanel({ workbench, seatId, online, openHistory }: Props) {
  const [expanded, setExpanded] = useState<boolean>()
  const [cards, setCards] = useState<Card[]>([])
  const [batches, setBatches] = useState<BatchHandoff[]>([])
  const [waits, setWaits] = useState<Wait[]>([])
  const [loaded, setLoaded] = useState(false)
  const [error, setError] = useState('')
  const [selected, setSelected] = useState<Card>()
  const [revision, setRevision] = useState(0)
  const id = useId()
  const items = useStore(workbench.store, state => state.transcripts[seatId]?.items)
  const goal = items?.filter(item => item.seatId === seatId && item.kind === 'userMessage').at(-1)?.text
  const parentResult = items?.filter(item => item.seatId === seatId && item.kind === 'assistantMessage' && item.phase === 'final' && item.status === 'completed').at(-1)
  const seats = useStore(workbench.store, state => state.seats)

  useEffect(() => {
    if (!online) return
    let live = true
    let timer: ReturnType<typeof setTimeout>
    async function read() {
      const [tasks, handoffs] = await Promise.allSettled([
        Promise.resolve().then(() => workbench.api.subagents(seatId)),
        Promise.resolve().then(() => workbench.api.batchHandoffs(seatId)),
      ])
      if (!live) return
      const issues = []
      if (tasks.status === 'fulfilled' && tasks.value?.seatId === seatId && Array.isArray(tasks.value.cards)) {
        setCards(scopedCards(tasks.value))
        setWaits((tasks.value.backgroundWaits || []).filter(wait => wait.callerSeatId === seatId))
      } else {
        setCards([]); setWaits([])
        issues.push(tasks.status === 'rejected' ? errorText(tasks.reason) : '子任务归属无法确认')
      }
      if (handoffs.status === 'fulfilled' && Array.isArray(handoffs.value?.items) && handoffs.value.items.every(b => validBatch(b) && b.reviewerSeatId === seatId)) setBatches(handoffs.value.items)
      else { setBatches([]); issues.push('批次交接暂不可用') }
      setError(issues.join('；')); setLoaded(true)
      timer = setTimeout(read, 4000)
    }
    void read()
    return () => { live = false; clearTimeout(timer) }
  }, [workbench, seatId, online, revision])

  const replaced = new Set(cards.map(card => card.previousAttemptId).filter(Boolean))
  const latest = cards.filter(card => !card.nextAttemptId && !replaced.has(card.attemptId))
  const collapsed = new Set(seats.filter(seat => seat.ownerSeatId === seatId && seat.collapsed).map(seat => seat.id))
  const active = latest.filter(card => !(card.seatId && collapsed.has(card.seatId)) && !['completed', 'cancelled', 'failed', 'idle'].includes(card.executionStatus || card.state))
  const pending = latest.flatMap(card => {
    const action = terminalFollowUp(card)
    return action ? [{ card, action }] : []
  })
  const historical = latest.filter(card => !active.includes(card) && !pending.some(todo => todo.card === card) && (card.executionStatus || card.state) !== 'idle')
  const followUps = batchTodos(batches)
  for (const wait of waits) {
    const action = wakeAction(wait)
    if (action) followUps.set(wait.waitId, `${action} · 下一责任：${wait.callerSeatId}`)
  }
  const count = active.length + pending.length + followUps.size
  const open = expanded ?? (online && count > 0 && window.innerWidth >= 1100)
  function row(card: Card, label: string) {
    return <article key={card.id}><strong>{card.taskCard?.objective || card.taskTitle || card.title}</strong>
      <p>{label}{card.blockerReason && ` · ${card.blockerReason}`}</p>
      {card.progressNow && active.includes(card) && <p>进展：{card.progressNow}</p>}
      <p>下一责任：{card.nextResponsibleSeatId || '未上报'} · 下一步：{card.nextAction || card.nextStep || '未上报'}</p>
      <button className="text-button" type="button" onClick={() => setSelected(card)}>任务详情</button></article>
  }
  return <div className="conversation-workers"><button className="bdtool-header-pill" type="button" aria-controls={id} aria-expanded={open}
    onClick={() => setExpanded(!open)}><Network size={14} />子智能体栏{online && count > 0 && ` · ${count}`}{open ? <ChevronUp size={14} /> : <ChevronDown size={14} />}</button>
    {open && <section className="context-popover worker-popover" aria-label="当前对话工作" id={id}>
      <h3>当前对话工作</h3><p>当前目标：{goal || '未取得当前对话目标'}</p>
      {!online ? <p>等待网关连接</p> : <>{error && <p>{error}</p>}
        {active.map(card => row(card, taskStatusLabels[card.executionStatus || card.state] || card.stage))}
        {pending.length + followUps.size > 0 && <h4>待跟进</h4>}
        {pending.map(({ card, action }) => row(card, action))}
        {Array.from(followUps, ([id, text]) => <article key={id}>{text}</article>)}
        {!count && !error && <p>{loaded ? '暂无进行中的子任务或待办' : '正在读取子任务…'}</p>}</>}
      {online && historical.length > 0 && <details><summary>已结束的子任务 · {historical.length}</summary>{historical.map(card => row(card,
        (card.executionStatus || card.state) === 'failed' ? '执行失败，未完成交付' : taskStatusLabels[card.executionStatus || card.state] || card.stage))}</details>}
      {parentResult && <details><summary>父对话最近成果</summary><p>{parentResult.text}</p></details>}
      <button className="text-button" type="button" onClick={() => { setExpanded(false); openHistory() }}>历史审核与导航 →</button>
    </section>}
    {selected && online && <Suspense fallback={null}><ContextDrawer key={selected.id} workbench={workbench} seatId={seatId}
      card={cards.find(card => card.id === selected.id) ?? selected} close={() => setSelected(undefined)}
      onUpdated={() => setRevision(value => value + 1)} findAttempt={attemptId => cards.find(card => card.attemptId === attemptId)} onOpenAttempt={setSelected} /></Suspense>}
  </div>
}
