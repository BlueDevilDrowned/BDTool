import { lazy, Suspense, useEffect, useId, useMemo, useRef, useState } from 'react'
import {
  AlertCircle, CheckCircle2, ChevronDown, ChevronRight, Clock, FileCode2, FileText,
  Folder, Loader2, Network, Paperclip, PauseCircle, XCircle,
} from 'lucide-react'
import { useStore } from 'zustand'
import { useShallow } from 'zustand/react/shallow'
import { validBatch } from '../contracts/batchHandoff'
import type { BatchHandoff } from '../contracts/batchHandoff'
import { errorText } from '../lib/api'
import type { WorkflowRun } from '../contracts/workflow'
import type { Workbench } from '../store/workbenchStore'
import type { WorkbenchSeatSubagentCard as Card, WorkbenchSeatSubagentsResponse } from '../types/workbench'
import type { OpenOutputTarget } from './ChatOutput'
import { isContentLayerEmpty } from './HandoffDiagnostics'
import { taskStatusLabels } from './TaskInspection'
import { normalizeWorkflowList, orderedWorkflowSteps, WorkflowPipeline } from './WorkflowPipeline'
import { AgentMark } from './ui'

const ContextDrawer = lazy(() => import('./SubagentContextDrawer').then(module => ({ default: module.SubagentContextDrawer })))

const SUBAGENT_DEFAULT_LIMIT = 5
const SUBAGENT_POPOVER_MAX = 8
const RECENT_COMPLETED_PROGRESS_LIMIT = 3
const RECENT_FILE_OUTPUTS_LIMIT = 4
const RECENT_DRAFT_OUTPUTS_LIMIT = 2
const LATEST_WORK_WINDOW_MS = 5 * 60 * 1000
const RECENT_CONTEXT_TURN_LIMIT = 3
const RECENT_MOUNTED_CONTEXT_LIMIT = 5

function timestampMs(value?: string | null): number {
  if (!value) return 0
  const parsed = Date.parse(value)
  return Number.isFinite(parsed) ? parsed : 0
}

function cardRecencyMs(card: Card): number {
  return Math.max(
    timestampMs(card.updatedAt),
    timestampMs(card.startedAt),
  )
}

function sortCardsNewestFirst(cards: Card[]): Card[] {
  return cards
    .map((card, index) => ({ card, index, ts: cardRecencyMs(card) }))
    .sort((a, b) => (b.ts !== a.ts ? b.ts - a.ts : b.index - a.index))
    .map(entry => entry.card)
}

function workflowRecencyMs(run: WorkflowRun): number {
  const raw = run as WorkflowRun & { updatedAtUtc?: string; createdAtUtc?: string }
  return Math.max(
    timestampMs(raw.updatedAt ?? raw.updatedAtUtc),
    timestampMs(raw.createdAt ?? raw.createdAtUtc),
  )
}

function scopedCards(result: WorkbenchSeatSubagentsResponse) {
  return result.cards.filter(card => {
    if (!card || card.callerSeatId && card.callerSeatId !== result.seatId) return false
    if (card.source === 'dispatch') return card.callerSeatId === result.seatId
    return card.source === 'native' || card.source === 'relay'
  })
}

function terminalFollowUp(card: Card) {
  const state = card.executionStatus || card.state
  const contentEmpty = isContentLayerEmpty(card.contentLayer) || card.contentEmpty === true
  if (contentEmpty) return '内容层无产出 · 待核对或人工恢复'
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

function fileInfo(rawPath: string) {
  const normalized = rawPath.replaceAll('\\', '/').replace(/\/+$/, '')
  const slash = normalized.lastIndexOf('/')
  const fileName = slash >= 0 ? normalized.slice(slash + 1) : normalized
  const dot = fileName.lastIndexOf('.')
  const ext = dot > 0 ? fileName.slice(dot).toLowerCase() : ''
  return { path: rawPath, fileName: fileName || rawPath, ext: ext || '文件' }
}

function looksLikePath(value: string) {
  const trimmed = value.trim()
  return !!trimmed && !/\s/.test(trimmed) && (/[\\/]/.test(trimmed) || /\.[a-z0-9]{1,8}$/i.test(trimmed))
}

function subagentBadge(card: Card) {
  if (isContentLayerEmpty(card.contentLayer) || card.contentEmpty === true) {
    return { key: 'failed', label: '无产出' }
  }
  const exec = card.executionStatus || card.state
  if (exec === 'running') return { key: 'running', label: '运行中' }
  if (exec === 'completed') return { key: 'completed', label: '已完成' }
  if (exec === 'failed') return { key: 'failed', label: '失败' }
  if (exec === 'cancelled') return { key: 'cancelled', label: '已取消' }
  if (card.state === 'attention' || card.needsIntervention) return { key: 'attention', label: '待介入' }
  if (exec === 'idle') return { key: 'idle', label: '空闲' }
  return { key: card.state, label: taskStatusLabels[exec] || card.stage || '未知' }
}

type Props = {
  workbench: Workbench
  seatId: string
  online: boolean
  open?: boolean
  onOpenChange?: (open: boolean) => void
  openHistory: () => void
  onPreviewOutput?: (target: OpenOutputTarget) => void
  onOpenChanges?: () => void
}

type SectionKey = 'progress' | 'outputs' | 'subagents' | 'sources'

export function ConversationWorkers(props: Props) {
  return <WorkerPanel key={props.seatId} {...props} />
}

function WorkerPanel({ workbench, seatId, online, open, onOpenChange, openHistory, onPreviewOutput, onOpenChanges }: Props) {
  const [uncontrolledExpanded, setUncontrolledExpanded] = useState(false)
  const isControlled = open !== undefined
  const expanded = isControlled ? open : uncontrolledExpanded
  const setExpanded = (next: boolean | ((prev: boolean) => boolean)) => {
    const resolved = typeof next === 'function' ? next(expanded) : next
    if (!isControlled) setUncontrolledExpanded(resolved)
    onOpenChange?.(resolved)
  }
  const [cards, setCards] = useState<Card[]>([])
  const [batches, setBatches] = useState<BatchHandoff[]>([])
  const [waits, setWaits] = useState<Wait[]>([])
  const [workflowRuns, setWorkflowRuns] = useState<WorkflowRun[]>([])
  const [loaded, setLoaded] = useState(false)
  const [error, setError] = useState('')
  const [selected, setSelected] = useState<Card>()
  const [revision, setRevision] = useState(0)
  const [showAllSubagents, setShowAllSubagents] = useState(false)
  const [collapsedSections, setCollapsedSections] = useState<Record<SectionKey, boolean>>({
    progress: false,
    outputs: false,
    subagents: false,
    sources: false,
  })
  const rootRef = useRef<HTMLDivElement>(null)
  const id = useId()

  const { items, seats, workspaces, workflowRunsById, workflowRevision } = useStore(workbench.store, useShallow(state => ({
    items: state.transcripts[seatId]?.items,
    seats: state.seats,
    workspaces: state.workspaces,
    workflowRunsById: state.workflowRunsById,
    workflowRevision: state.workflowRevision ?? 0,
  })))
  const currentSeat = seats.find(s => s.id === seatId)
  const workspace = workspaces.find(w => w.id === currentSeat?.workspaceId)
  const goal = items?.filter(item => item.seatId === seatId && item.kind === 'userMessage').at(-1)?.text
  const parentResult = items?.filter(item => item.seatId === seatId && item.kind === 'assistantMessage' && item.status === 'completed' && item.phase !== 'commentary' && !!item.text?.trim()).at(-1)

  useEffect(() => {
    if (!expanded) return
    function onPointerDown(event: PointerEvent) {
      if (event.target instanceof Node && !rootRef.current?.contains(event.target)) setExpanded(false)
    }
    function onKeyDown(event: KeyboardEvent) {
      if (event.key === 'Escape' && !event.defaultPrevented && !document.querySelector('dialog[open]')) {
        event.preventDefault()
        setExpanded(false)
      }
    }
    document.addEventListener('pointerdown', onPointerDown)
    document.addEventListener('keydown', onKeyDown)
    return () => {
      document.removeEventListener('pointerdown', onPointerDown)
      document.removeEventListener('keydown', onKeyDown)
    }
  }, [expanded])

  useEffect(() => {
    if (!online) return
    let live = true
    let timer: ReturnType<typeof setTimeout>
    async function read() {
      const hasWorkflowsApi = typeof workbench.api?.listWorkflows === 'function'
      const [tasks, handoffs, workflows] = await Promise.allSettled([
        Promise.resolve().then(() => workbench.api.subagents(seatId)),
        Promise.resolve().then(() => workbench.api.batchHandoffs(seatId)),
        hasWorkflowsApi
          ? Promise.resolve().then(() => workbench.api.listWorkflows(seatId))
          : Promise.resolve(undefined),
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
      if (workflows.status === 'fulfilled' && workflows.value !== undefined) {
        const matched = normalizeWorkflowList(workflows.value)
          .filter(run => !run.seatId || run.seatId === seatId)
          .sort((a, b) => workflowRecencyMs(b) - workflowRecencyMs(a))
        setWorkflowRuns(matched)
      } else if (workflows.status === 'rejected') {
        setWorkflowRuns([])
      }
      setError(issues.join('；')); setLoaded(true)
      timer = setTimeout(read, 4000)
    }
    void read()
    return () => { live = false; clearTimeout(timer) }
  }, [workbench, seatId, online, revision])

  const replaced = new Set(cards.map(card => card.previousAttemptId).filter(Boolean))
  const latest = cards.filter(card => !card.nextAttemptId && !replaced.has(card.attemptId))
  const collapsedSeats = new Set(seats.filter(seat => seat.ownerSeatId === seatId && seat.collapsed).map(seat => seat.id))
  const active = latest.filter(card => !(card.seatId && collapsedSeats.has(card.seatId)) && !['completed', 'cancelled', 'failed', 'idle'].includes(card.executionStatus || card.state))
  const pending = latest.flatMap(card => {
    const action = terminalFollowUp(card)
    return action ? [{ card, action }] : []
  })
  const mergedWorkflowRuns = useMemo(() => {
    const byId = new Map<string, WorkflowRun>()
    for (const run of workflowRuns) {
      if (run?.runId) byId.set(run.runId, run)
    }
    for (const run of Object.values(workflowRunsById ?? {})) {
      if (!run?.runId) continue
      if (run.seatId && run.seatId !== seatId) continue
      if (!run.seatId && currentSeat?.workspaceId && run.workspaceId && run.workspaceId !== currentSeat.workspaceId) continue
      const existing = byId.get(run.runId)
      if (!existing || workflowRecencyMs(run) >= workflowRecencyMs(existing)) {
        byId.set(run.runId, run)
      }
    }
    return [...byId.values()].sort((a, b) => workflowRecencyMs(b) - workflowRecencyMs(a))
  }, [workflowRuns, workflowRunsById, workflowRevision, seatId, currentSeat?.workspaceId])

  const activeWorkflow = mergedWorkflowRuns.find(run => !['completed', 'cancelled'].includes(run.status)) ?? mergedWorkflowRuns[0]
  const workflowSteps = orderedWorkflowSteps(activeWorkflow?.steps)
  const workflowCompletedCount = workflowSteps.filter(step => step.status === 'completed').length
  const workflowActiveCount = workflowSteps.filter(step => ['running', 'waiting_gate', 'blocked', 'failed'].includes(step.status)).length

  const followUps = batchTodos(batches)
  for (const wait of waits) {
    const action = wakeAction(wait)
    if (action) followUps.set(wait.waitId, `${action} · 下一责任：${wait.callerSeatId}`)
  }
  const count = active.length + pending.length + followUps.size
  const triggerCount = count > 0 ? count : workflowActiveCount

  const preRegisteredSuccessors = useMemo(() => {
    const existingDispatchIds = new Set(latest.map(c => c.dispatchId).filter(Boolean))
    return batches.flatMap(batch =>
      batch.recoveryOwnerHandoffId ? [] : batch.nextBatch
        .filter(item => (!item.dispatchId || !existingDispatchIds.has(item.dispatchId)) && (!item.dispatchId || item.status === 'pending'))
        .map(item => ({ batch, item })),
    )
  }, [batches, latest])

  const progressEntries = useMemo(
    () => sortCardsNewestFirst(latest.filter(card => (card.executionStatus || card.state) !== 'idle')),
    [latest],
  )
  const completedCount = progressEntries.filter(card => {
    const exec = card.executionStatus || card.state
    return exec === 'completed' && !isContentLayerEmpty(card.contentLayer) && card.contentEmpty !== true
  }).length
  const totalProgressCount = progressEntries.length + preRegisteredSuccessors.length
  const displayCompletedCount = activeWorkflow && totalProgressCount === 0 ? workflowCompletedCount : completedCount
  const displayTotalCount = activeWorkflow && totalProgressCount === 0 ? workflowSteps.length : totalProgressCount

  // Keep all active/attention/follow-up entries plus only the most recent few terminal items.
  const { visibleProgressEntries, trimmedProgressCount } = useMemo(() => {
    const ongoingOrAttention: Card[] = []
    const terminal: Card[] = []
    for (const card of progressEntries) {
      const exec = card.executionStatus || card.state
      const contentEmpty = isContentLayerEmpty(card.contentLayer) || card.contentEmpty === true
      const isTerminal = ['completed', 'cancelled'].includes(exec) && !contentEmpty && !terminalFollowUp(card)
      if (isTerminal) terminal.push(card)
      else ongoingOrAttention.push(card)
    }
    const keptTerminal = terminal.slice(0, RECENT_COMPLETED_PROGRESS_LIMIT)
    return {
      visibleProgressEntries: [...ongoingOrAttention, ...keptTerminal],
      trimmedProgressCount: Math.max(0, terminal.length - keptTerminal.length),
    }
  }, [progressEntries])

  // Outputs show only the latest work batch's artifacts (bounded by latest work window & item caps).
  const latestNewestOutputFirst = useMemo(() => sortCardsNewestFirst(latest), [latest])

  const { fileOutputs, draftOutputs, trimmedOutputsCount } = useMemo(() => {
    const withFiles = latestNewestOutputFirst.filter(
      card => (card.changedPaths?.length ?? 0) > 0 || (card.evidenceRefs ?? []).some(looksLikePath),
    )
    const withDrafts = latestNewestOutputFirst.filter(
      card => card.outputPreview?.trim() && !(card.changedPaths?.length),
    )
    const newestFileTs = withFiles.length > 0 ? cardRecencyMs(withFiles[0]) : 0
    const recentFileCards = withFiles.filter((card, idx) =>
      idx === 0 || newestFileTs === 0 || cardRecencyMs(card) === 0 || newestFileTs - cardRecencyMs(card) <= LATEST_WORK_WINDOW_MS,
    )

    const seen = new Map<string, { path: string; fileName: string; ext: string; card: Card }>()
    for (const card of recentFileCards) {
      const paths = [
        ...(card.changedPaths ?? []),
        ...(card.evidenceRefs ?? []).filter(looksLikePath),
      ]
      for (const rawPath of paths) {
        const key = rawPath.replaceAll('\\', '/')
        if (!seen.has(key)) {
          seen.set(key, { ...fileInfo(rawPath), card })
        }
      }
    }
    const allRecentFiles = [...seen.values()]
    const cappedFiles = allRecentFiles.slice(0, RECENT_FILE_OUTPUTS_LIMIT)

    const newestDraftTs = withDrafts.length > 0 ? cardRecencyMs(withDrafts[0]) : 0
    const recentDraftCards = withDrafts.filter((card, idx) =>
      idx === 0 || newestDraftTs === 0 || cardRecencyMs(card) === 0 || newestDraftTs - cardRecencyMs(card) <= LATEST_WORK_WINDOW_MS,
    )
    const cappedDrafts = recentDraftCards.slice(0, RECENT_DRAFT_OUTPUTS_LIMIT)

    const totalAllOutputs = withFiles.reduce((acc, c) => acc + (c.changedPaths?.length ?? 0), 0) + withDrafts.length
    const shownOutputs = cappedFiles.length + cappedDrafts.length
    return {
      fileOutputs: cappedFiles,
      draftOutputs: cappedDrafts,
      trimmedOutputsCount: Math.max(0, totalAllOutputs - shownOutputs),
    }
  }, [latestNewestOutputFirst])
  const subagentOutputCount = fileOutputs.length + draftOutputs.length

  const orderedSubagents = useMemo(() => {
    const priority = (card: Card) => {
      const exec = card.executionStatus || card.state
      if (exec === 'running') return 0
      if (card.state === 'attention' || card.needsIntervention || exec === 'failed') return 1
      if (exec === 'completed') return 2
      return 3
    }
    return [...latestNewestOutputFirst].sort((a, b) => priority(a) - priority(b))
  }, [latestNewestOutputFirst])
  const recentSubagents = useMemo(() => orderedSubagents.slice(0, SUBAGENT_POPOVER_MAX), [orderedSubagents])
  const trimmedSubagentHistoryCount = Math.max(0, orderedSubagents.length - recentSubagents.length)
  const visibleSubagents = showAllSubagents ? recentSubagents : recentSubagents.slice(0, SUBAGENT_DEFAULT_LIMIT)
  const hiddenSubagentCount = Math.max(0, recentSubagents.length - visibleSubagents.length)

  const hasProblem = latest.some(c => {
    const exec = c.executionStatus || c.state
    return exec === 'failed' || c.state === 'attention' || isContentLayerEmpty(c.contentLayer) || c.contentEmpty === true
  }) || batches.some(b => b.state === 'paused') || workflowSteps.some(s => ['failed', 'waiting_gate', 'blocked'].includes(s.status))
  const triggerTone = !online ? 'offline' : hasProblem ? 'attention' : active.length > 0 || batches.some(b => b.state === 'running' || b.state === 'waiting') || workflowSteps.some(s => s.status === 'running') ? 'running' : displayCompletedCount > 0 ? 'ready' : 'idle'

  const toggleSection = (key: SectionKey) => {
    setCollapsedSections(prev => ({ ...prev, [key]: !prev[key] }))
  }

  function triggerFilePreview(path: string, fileName: string) {
    if (onPreviewOutput) {
      onPreviewOutput({ path, label: fileName })
      return
    }
    window.dispatchEvent(new CustomEvent('bdtool:preview-output', { detail: { path, label: fileName } }))
  }

  function renderProgressIcon(card: Card) {
    const exec = card.executionStatus || card.state
    const contentEmpty = isContentLayerEmpty(card.contentLayer) || card.contentEmpty === true
    if (contentEmpty || exec === 'failed') return <XCircle size={14} className="worker-status-icon is-failed" aria-hidden="true" />
    if (card.state === 'attention' || card.needsIntervention) return <AlertCircle size={14} className="worker-status-icon is-attention" aria-hidden="true" />
    if (exec === 'cancelled') return <PauseCircle size={14} className="worker-status-icon is-paused" aria-hidden="true" />
    if (exec === 'completed') return <CheckCircle2 size={14} className="worker-status-icon is-completed" aria-hidden="true" />
    return <Loader2 size={14} className="worker-status-icon is-running spin" aria-hidden="true" />
  }

  function renderProgressRow(card: Card) {
    const exec = card.executionStatus || card.state
    const contentEmpty = isContentLayerEmpty(card.contentLayer) || card.contentEmpty === true
    const isCompleted = exec === 'completed' && !contentEmpty
    const followUp = terminalFollowUp(card)
    const statusLabel = contentEmpty
      ? '内容层无产出（未完成）'
      : followUp ?? (exec === 'failed' ? '执行失败，未完成交付' : (taskStatusLabels[exec] || card.stage || '进行中'))
    const title = card.taskCard?.objective || card.taskTitle || card.title
    const isActiveRow = !(card.seatId && collapsedSeats.has(card.seatId)) && !['completed', 'cancelled', 'failed', 'idle'].includes(exec)

    return (
      <article key={card.id} className={`worker-progress-item ${isCompleted ? 'is-completed' : ''}`}>
        <div className="worker-progress-main">
          {renderProgressIcon(card)}
          <div className="worker-progress-copy">
            <strong className={`worker-task-title ${isCompleted ? 'is-completed' : ''}`}>{title}</strong>
            <p className="worker-progress-meta">
              {statusLabel}
              {card.blockerReason && ` · ${card.blockerReason}`}
            </p>
            {card.progressNow && isActiveRow && <p className="worker-progress-meta">进展：{card.progressNow}</p>}
            {(card.nextResponsibleSeatId || card.nextAction || card.nextStep) && (
              <p className="worker-progress-meta">
                下一责任：{card.nextResponsibleSeatId || '未上报'} · 下一步：{card.nextAction || card.nextStep || '未上报'}
              </p>
            )}
          </div>
          <button type="button" className="text-button worker-detail-link" onClick={() => setSelected(card)}>详情</button>
        </div>
      </article>
    )
  }

  const workspacePath = workspace?.rootPath || currentSeat?.workingDirectory || latest.find(c => c.workingDirectory)?.workingDirectory || ''
  const mountedContexts = useMemo(() => {
    const byId = new Map<string, NonNullable<typeof currentSeat>['linkedContexts'] extends (infer T)[] | null | undefined ? T : never>()
    for (const ctx of currentSeat?.linkedContexts ?? []) {
      if (ctx?.contextId) byId.set(ctx.contextId, ctx)
    }
    const recentItemsWithContext = (items ?? [])
      .filter(entry => (entry.contextAttachments?.length ?? 0) > 0)
      .slice(-RECENT_CONTEXT_TURN_LIMIT)
      .reverse()
    for (const entry of recentItemsWithContext) {
      for (const ctx of entry.contextAttachments ?? []) {
        if (ctx?.contextId && !byId.has(ctx.contextId)) byId.set(ctx.contextId, ctx)
        if (byId.size >= RECENT_MOUNTED_CONTEXT_LIMIT) break
      }
      if (byId.size >= RECENT_MOUNTED_CONTEXT_LIMIT) break
    }
    return [...byId.values()].slice(0, RECENT_MOUNTED_CONTEXT_LIMIT)
  }, [currentSeat?.linkedContexts, items])

  return (
    <div className="conversation-workers context-popover-anchor" ref={rootRef}>
      <button
        type="button"
        className={`worker-trigger tone-${triggerTone}`}
        aria-label={online && triggerCount > 0 ? `当前对话工作 · ${triggerCount}` : '当前对话工作'}
        aria-expanded={expanded}
        aria-controls={expanded ? id : undefined}
        aria-haspopup="dialog"
        title={online && triggerCount > 0 ? `当前对话工作 · ${triggerCount} 项待跟进或进行中` : '当前对话工作'}
        onClick={() => setExpanded(open => !open)}
      >
        <Network size={15} />
        <span className={`worker-trigger-dot tone-${triggerTone}`} aria-hidden="true" />
        {online && triggerCount > 0 && <span className="worker-trigger-count">{triggerCount}</span>}
      </button>

      {expanded && (
        <section className="context-popover worker-popover" role="region" aria-label="当前对话工作" id={id}>
          <header className="worker-popover-header">
            <div className="worker-popover-title">
              <h3>当前对话工作</h3>
              {displayTotalCount > 0 && <span className="worker-progress-ratio">{displayCompletedCount} of {displayTotalCount}</span>}
            </div>
            <p className="worker-popover-goal truncate" title={goal || undefined}>当前目标：{goal || activeWorkflow?.objective || '未取得当前对话目标'}</p>
          </header>

          {!online ? (
            <p className="worker-popover-notice">等待网关连接</p>
          ) : error ? (
            <p className="worker-popover-notice is-error">{error}</p>
          ) : null}

          <section className="worker-section" aria-label="Progress 任务进度">
            <button type="button" className="worker-section-toggle" aria-expanded={!collapsedSections.progress} onClick={() => toggleSection('progress')}>
              {collapsedSections.progress ? <ChevronRight size={13} /> : <ChevronDown size={13} />}
              <span>Progress · 任务进度</span>
              <span className="worker-section-count">{displayTotalCount > 0 ? `${displayCompletedCount} of ${displayTotalCount}` : '0'}</span>
            </button>
            <div className="worker-section-body" hidden={collapsedSections.progress}>
              {online && (
                <>
                  {activeWorkflow && (
                    <WorkflowPipeline
                      workbench={workbench}
                      run={activeWorkflow}
                      compact
                      onUpdated={(updated) => {
                        if (updated) {
                          setWorkflowRuns(prev => prev.some(r => r.runId === updated.runId)
                            ? prev.map(r => r.runId === updated.runId ? updated : r)
                            : [updated, ...prev])
                        } else {
                          setRevision(value => value + 1)
                        }
                      }}
                    />
                  )}
                  {visibleProgressEntries.map(renderProgressRow)}
                  {trimmedProgressCount > 0 && (
                    <button
                      type="button"
                      className="text-button worker-history-hint"
                      onClick={() => { setExpanded(false); openHistory() }}
                    >
                      仅保留最近 {RECENT_COMPLETED_PROGRESS_LIMIT} 条已结束任务（另有 {trimmedProgressCount} 条见工作视察）→
                    </button>
                  )}
                  {preRegisteredSuccessors.map(({ batch, item }) => (
                    <article key={`${batch.handoffId}:${item.requestId}`} className="worker-progress-item is-preregistered">
                      <div className="worker-progress-main">
                        <Clock size={14} className="worker-status-icon is-waiting" aria-hidden="true" />
                        <div className="worker-progress-copy">
                          <strong className="worker-task-title">{item.taskCard.goal}</strong>
                          <div className="worker-successor-tags">
                            <span className="worker-status-pill">后继已登记</span>
                            <span className="worker-status-pill is-muted">后继未启动（等待首批验收通过）</span>
                          </div>
                        </div>
                      </div>
                    </article>
                  ))}
                  {Array.from(followUps, ([followId, text]) => (
                    <article key={followId} className="worker-progress-item is-followup">
                      <div className="worker-progress-main">
                        <PauseCircle size={14} className="worker-status-icon is-paused" aria-hidden="true" />
                        <p className="worker-progress-meta">{text}</p>
                      </div>
                    </article>
                  ))}
                  {!activeWorkflow && !totalProgressCount && !followUps.size && !error && (
                    <p className="worker-section-empty">{loaded ? '暂无进行中的子任务或待办' : '正在读取子任务…'}</p>
                  )}
                </>
              )}
            </div>
          </section>

          <section className="worker-section" aria-label="Outputs 输出内容">
            <button type="button" className="worker-section-toggle" aria-expanded={!collapsedSections.outputs} onClick={() => toggleSection('outputs')}>
              {collapsedSections.outputs ? <ChevronRight size={13} /> : <ChevronDown size={13} />}
              <span>Outputs · 输出内容</span>
              <span className="worker-section-count">{subagentOutputCount}</span>
            </button>
            <div className="worker-section-body" hidden={collapsedSections.outputs}>
              {fileOutputs.map(entry => (
                <div key={entry.path} className="worker-output-item">
                  <button
                    type="button"
                    className="worker-output-row"
                    title={entry.path}
                    onClick={() => triggerFilePreview(entry.path, entry.fileName)}
                  >
                    <FileCode2 size={14} aria-hidden="true" />
                    <span className="worker-output-name truncate">{entry.fileName}</span>
                    <span className="worker-ext-tag">{entry.ext}</span>
                  </button>
                  {onOpenChanges && (
                    <button type="button" className="text-button worker-diff-btn" onClick={() => { setExpanded(false); onOpenChanges() }}>
                      Diff
                    </button>
                  )}
                </div>
              ))}
              {draftOutputs.map(card => (
                <button
                  key={`draft:${card.id}`}
                  type="button"
                  className="worker-output-row"
                  onClick={() => setSelected(card)}
                >
                  <FileText size={14} aria-hidden="true" />
                  <span className="worker-output-name truncate">{card.taskTitle || card.title}</span>
                  <span className="worker-ext-tag">草稿</span>
                </button>
              ))}
              {subagentOutputCount === 0 && parentResult && (
                <div className="worker-parent-only" aria-label="父席位独立成果">
                  <span className="worker-parent-badge">父席位独立成果</span>
                  <p className="worker-parent-note">当前无子智能体产出文件，以下仅为父席位独立回复，不混充子产出。</p>
                  <details open>
                    <summary>查看父席位独立回复</summary>
                    <p className="worker-parent-text">{parentResult.text}</p>
                  </details>
                </div>
              )}
              {subagentOutputCount > 0 && parentResult && (
                <details className="worker-parent-only">
                  <summary>父席位独立成果（非子产出）</summary>
                  <p className="worker-parent-text">{parentResult.text}</p>
                </details>
              )}
              {subagentOutputCount === 0 && !parentResult && (
                <p className="worker-section-empty">暂无子智能体产出文件或草稿</p>
              )}
              {trimmedOutputsCount > 0 && (
                <button
                  type="button"
                  className="text-button worker-history-hint"
                  onClick={() => { setExpanded(false); openHistory() }}
                >
                  仅展示最近工作产物（另有 {trimmedOutputsCount} 项见工作视察）→
                </button>
              )}
            </div>
          </section>

          <section className="worker-section" aria-label="Subagents 子智能体">
            <button type="button" className="worker-section-toggle" aria-expanded={!collapsedSections.subagents} onClick={() => toggleSection('subagents')}>
              {collapsedSections.subagents ? <ChevronRight size={13} /> : <ChevronDown size={13} />}
              <span>Subagents · 子智能体</span>
              <span className="worker-section-count">{orderedSubagents.length}</span>
            </button>
            <div className="worker-section-body" hidden={collapsedSections.subagents}>
              {online && visibleSubagents.map(card => {
                const badge = subagentBadge(card)
                const name = card.taskCard?.objective || card.taskTitle || card.title
                return (
                  <button
                    key={card.id}
                    type="button"
                    className="worker-subagent-row"
                    onClick={() => setSelected(card)}
                  >
                    <AgentMark provider={card.provider} avatarUrl={card.avatarUrl} name={card.agentName} />
                    <span className="worker-subagent-name truncate" title={name}>{name}</span>
                    <span className={`worker-subagent-badge state-${badge.key}`}>{badge.label}</span>
                  </button>
                )
              })}
              {online && hiddenSubagentCount > 0 && (
                <button type="button" className="text-button worker-show-more" onClick={() => setShowAllSubagents(true)}>
                  再显示 {hiddenSubagentCount} 个
                </button>
              )}
              {online && showAllSubagents && recentSubagents.length > SUBAGENT_DEFAULT_LIMIT && (
                <button type="button" className="text-button worker-show-more" onClick={() => setShowAllSubagents(false)}>
                  收起至前 {SUBAGENT_DEFAULT_LIMIT} 个
                </button>
              )}
              {online && trimmedSubagentHistoryCount > 0 && (
                <button
                  type="button"
                  className="text-button worker-history-hint"
                  onClick={() => { setExpanded(false); openHistory() }}
                >
                  其余 {trimmedSubagentHistoryCount} 条较早记录见工作视察 →
                </button>
              )}
              {(!online || orderedSubagents.length === 0) && (
                <p className="worker-section-empty">{online ? '暂无关联子智能体' : '等待网关连接'}</p>
              )}
            </div>
          </section>

          <section className="worker-section" aria-label="Sources & Context 来源与上下文">
            <button type="button" className="worker-section-toggle" aria-expanded={!collapsedSections.sources} onClick={() => toggleSection('sources')}>
              {collapsedSections.sources ? <ChevronRight size={13} /> : <ChevronDown size={13} />}
              <span>Sources & Context · 来源与上下文</span>
            </button>
            <div className="worker-section-body" hidden={collapsedSections.sources}>
              <div className="worker-source-row" title={workspacePath || '自由对话（无绑定工作区目录）'}>
                <Folder size={13} aria-hidden="true" />
                <span className="truncate">{workspacePath || '自由对话（无绑定工作区目录）'}</span>
              </div>
              {mountedContexts.length > 0 ? (
                <ul className="worker-context-list" aria-label="挂载上下文">
                  {mountedContexts.map(ctx => (
                    <li key={ctx.contextId} className="worker-source-row" title={ctx.path}>
                      <Paperclip size={12} aria-hidden="true" />
                      <span className="truncate">{ctx.name}</span>
                      <span className="worker-ext-tag">{ctx.kind === 'folder' ? `${ctx.fileCount} 文件` : '文件'}</span>
                    </li>
                  ))}
                </ul>
              ) : (
                <p className="worker-section-empty">未挂载额外上下文</p>
              )}
              <button
                type="button"
                className="text-button worker-history-link"
                onClick={() => { setExpanded(false); openHistory() }}
              >
                历史审核与追溯（工作视察）→
              </button>
            </div>
          </section>
        </section>
      )}

      {selected && online && (
        <Suspense fallback={null}>
          <ContextDrawer
            key={selected.id}
            workbench={workbench}
            seatId={seatId}
            card={cards.find(card => card.id === selected.id) ?? selected}
            close={() => setSelected(undefined)}
            onUpdated={() => setRevision(value => value + 1)}
            findAttempt={attemptId => cards.find(card => card.attemptId === attemptId)}
            onOpenAttempt={setSelected}
          />
        </Suspense>
      )}
    </div>
  )
}
