import { useRef, useState } from 'react'
import {
  Activity, AlertCircle, CheckCircle2, Clock, FileCode2, GitMerge, Loader2, PauseCircle, RotateCcw,
  ShieldCheck, Square, Wrench, XCircle,
} from 'lucide-react'
import type {
  WorkflowCatalogItem, WorkflowRecentOperation, WorkflowRun, WorkflowStepDiffResponse, WorkflowStepNode,
} from '../contracts/workflow'
import { errorText } from '../lib/api'
import type { Workbench } from '../store/workbenchStore'
import { ErrorLine } from './ui'

export function normalizeWorkflowCatalog(res: unknown): WorkflowCatalogItem[] {
  const rawList = Array.isArray(res)
    ? res
    : res && typeof res === 'object'
      ? (Array.isArray((res as { items?: unknown }).items)
        ? (res as { items: unknown[] }).items
        : Array.isArray((res as { workflows?: unknown }).workflows)
          ? (res as { workflows: unknown[] }).workflows
          : [])
      : []

  return rawList
    .filter((entry): entry is Record<string, unknown> => !!entry && typeof entry === 'object')
    .map((entry) => {
      const rawSteps = Array.isArray(entry.steps) ? entry.steps : []
      return {
        ...(entry as unknown as WorkflowCatalogItem),
        id: String(entry.id ?? entry.workflowId ?? ''),
        name: String(entry.name ?? entry.workflowName ?? entry.workflowId ?? ''),
        steps: rawSteps
          .filter((s): s is Record<string, unknown> => !!s && typeof s === 'object')
          .map((s) => ({
            id: String(s.id ?? s.stepId ?? ''),
            name: String(s.name ?? s.title ?? s.stepId ?? ''),
            kind: typeof (s.kind ?? s.stepType) === 'string' ? String(s.kind ?? s.stepType) : undefined,
            role: typeof (s.role ?? s.rolePresetId) === 'string' ? String(s.role ?? s.rolePresetId) : undefined,
            description: typeof s.description === 'string' ? s.description : undefined,
            gateRequired: typeof s.gateRequired === 'boolean' ? s.gateRequired : undefined,
          })),
      }
    })
    .filter((item) => !!item.id)
}

function normalizeRunStatus(status: unknown): string {
  const raw = String(status ?? '').trim()
  switch (raw.toLowerCase()) {
    case 'pending': return 'pending'
    case 'running': return 'running'
    case 'waiting_gate': return 'waiting_gate'
    case 'paused':
    case 'pausedforhuman': return 'paused'
    case 'completed': return 'completed'
    case 'failed': return 'failed'
    case 'cancelled': return 'cancelled'
    default: return raw || 'pending'
  }
}

function normalizeStepStatus(status: unknown): string {
  const raw = String(status ?? '').trim()
  switch (raw.toLowerCase()) {
    case 'pending':
    case 'ready': return 'pending'
    case 'running': return 'running'
    case 'passed':
    case 'completed': return 'completed'
    case 'waitingapproval':
    case 'waiting_gate': return 'waiting_gate'
    case 'pausedforhuman':
    case 'blocked': return 'blocked'
    case 'failed': return 'failed'
    case 'cancelled': return 'cancelled'
    case 'skipped': return 'skipped'
    default: return raw || 'pending'
  }
}

export function isWorkflowRunActive(status: WorkflowRun['status']): boolean {
  return ['running', 'paused', 'waiting_gate', 'pending'].includes(normalizeRunStatus(status))
}

export function normalizeWorkflowRun(rawInput: unknown): WorkflowRun {
  const container = (rawInput && typeof rawInput === 'object') ? (rawInput as Record<string, unknown>) : {}
  const unwrapped = (container.run && typeof container.run === 'object')
    ? (container.run as Record<string, unknown>)
    : (container.Run && typeof container.Run === 'object')
      ? (container.Run as Record<string, unknown>)
      : container
  const raw = unwrapped

  const rawSteps = Array.isArray(raw?.steps)
    ? raw.steps
    : Array.isArray(raw?.Steps)
      ? raw.Steps
      : []
  const steps: WorkflowStepNode[] = rawSteps
    .filter((s): s is Record<string, unknown> => !!s && typeof s === 'object')
    .map((s, index) => {
      const rawStatus = s.status ?? s.Status
      const normalizedStatus = normalizeStepStatus(rawStatus)
      const kind = typeof (s.kind ?? s.Kind ?? s.stepType ?? s.StepType) === 'string'
        ? String(s.kind ?? s.Kind ?? s.stepType ?? s.StepType)
        : undefined
      const checkpoint = (s.latestCheckpoint && typeof s.latestCheckpoint === 'object')
        ? (s.latestCheckpoint as Record<string, unknown>)
        : (s.LatestCheckpoint && typeof s.LatestCheckpoint === 'object')
          ? (s.LatestCheckpoint as Record<string, unknown>)
          : undefined
      const attempts = Array.isArray(s.attempts)
        ? (s.attempts as Array<Record<string, unknown>>)
        : Array.isArray(s.Attempts)
          ? (s.Attempts as Array<Record<string, unknown>>)
          : []
      const lastAttempt = attempts.length > 0 ? attempts[attempts.length - 1] : undefined

      const rawChangedFiles = Array.isArray(s.changedFiles)
        ? s.changedFiles
        : Array.isArray(s.ChangedFiles)
          ? s.ChangedFiles
          : Array.isArray(checkpoint?.changedFiles)
            ? checkpoint.changedFiles
            : Array.isArray(checkpoint?.ChangedFiles)
              ? checkpoint.ChangedFiles
              : undefined
      const changedFiles = rawChangedFiles?.map((item) =>
        typeof item === 'string'
          ? item
          : String((item as Record<string, unknown>)?.path ?? (item as Record<string, unknown>)?.Path ?? ''),
      ).filter(Boolean)

      const rawModifiedFiles = Array.isArray(s.modifiedFiles)
        ? s.modifiedFiles
        : Array.isArray(s.ModifiedFiles)
          ? s.ModifiedFiles
          : undefined
      const modifiedFiles = rawModifiedFiles
        ?.map((item) =>
          typeof item === 'string'
            ? item
            : String((item as Record<string, unknown>)?.path ?? (item as Record<string, unknown>)?.Path ?? ''),
        )
        .filter(Boolean)

      const rawRecentOperations = Array.isArray(s.recentOperations)
        ? s.recentOperations
        : Array.isArray(s.RecentOperations)
          ? s.RecentOperations
          : undefined
      const recentOperations: WorkflowRecentOperation[] | undefined = rawRecentOperations
        ?.filter((op): op is Record<string, unknown> => !!op && typeof op === 'object')
        .map((op) => {
          const duration = op.durationMs ?? op.DurationMs
          return {
            toolName: String(op.toolName ?? op.ToolName ?? ''),
            status: String(op.status ?? op.Status ?? ''),
            timestampUtc: String(op.timestampUtc ?? op.TimestampUtc ?? ''),
            durationMs: typeof duration === 'number' && Number.isFinite(duration)
              ? duration
              : (duration === null ? null : undefined),
          }
        })
        .filter((op) => !!op.toolName)

      const rawToolCallCount = s.toolCallCount ?? s.ToolCallCount
      const toolCallCount = typeof rawToolCallCount === 'number' && Number.isFinite(rawToolCallCount)
        ? rawToolCallCount
        : undefined

      const rawChecks = Array.isArray(checkpoint?.gateChecks)
        ? checkpoint.gateChecks
        : Array.isArray(checkpoint?.GateChecks)
          ? checkpoint.GateChecks
          : undefined
      const derivedGate = (s.gate ?? s.Gate) ?? (rawChecks
        ? {
            status: checkpoint?.gatePassed === true ? 'passed' : checkpoint?.gatePassed === false ? 'failed' : (normalizedStatus === 'waiting_gate' ? 'waiting' : 'pending'),
            checks: rawChecks.map((c) => {
              const chk = c as Record<string, unknown>
              return {
                name: String(chk.name ?? chk.Name ?? ''),
                passed: typeof (chk.passed ?? chk.Passed) === 'boolean' ? Boolean(chk.passed ?? chk.Passed) : undefined,
                detail: typeof (chk.detail ?? chk.Detail ?? chk.message ?? chk.Message) === 'string'
                  ? String(chk.detail ?? chk.Detail ?? chk.message ?? chk.Message)
                  : undefined,
              }
            }),
            requiresApproval: normalizedStatus === 'waiting_gate',
          }
        : undefined)

      const stepId = String(s.stepId ?? s.StepId ?? '')
      const titleVal = typeof (s.title ?? s.Title) === 'string' ? String(s.title ?? s.Title) : undefined
      const nameVal = String(s.name ?? s.Name ?? titleVal ?? stepId)
      const orderVal = s.order ?? s.Order

      return {
        ...(s as unknown as WorkflowStepNode),
        stepId,
        name: nameVal,
        title: titleVal ?? nameVal,
        kind,
        order: typeof orderVal === 'number' ? orderVal : index,
        status: normalizedStatus,
        role: typeof (s.role ?? s.Role ?? s.rolePresetId ?? s.RolePresetId) === 'string'
          ? String(s.role ?? s.Role ?? s.rolePresetId ?? s.RolePresetId)
          : undefined,
        seatId: (s.seatId ?? s.SeatId ?? s.assignedSeatId ?? s.AssignedSeatId ?? null) as string | null,
        attemptId: (s.attemptId ?? s.AttemptId ?? s.activeAttemptId ?? s.ActiveAttemptId ?? null) as string | null,
        worktreePath: (s.worktreePath ?? s.WorktreePath ?? null) as string | null,
        branchName: (s.branchName ?? s.BranchName ?? s.worktreeBranch ?? s.WorktreeBranch ?? null) as string | null,
        summary: (s.summary ?? s.Summary ?? lastAttempt?.summary ?? lastAttempt?.Summary ?? s.lastFeedback ?? s.LastFeedback ?? null) as string | null,
        error: (s.error ?? s.Error ?? lastAttempt?.errorMessage ?? lastAttempt?.ErrorMessage ?? null) as string | null,
        gate: derivedGate as WorkflowStepNode['gate'],
        gateSummary: (s.gateSummary ?? s.GateSummary ?? null) as string | null,
        changedFiles: changedFiles ?? null,
        diff: (s.diff ?? s.Diff ?? checkpoint?.diffText ?? checkpoint?.DiffText ?? null) as string | null,
        canRetry: typeof (s.canRetry ?? s.CanRetry) === 'boolean'
          ? Boolean(s.canRetry ?? s.CanRetry)
          : ['failed', 'blocked'].includes(normalizedStatus),
        canApprove: typeof (s.canApprove ?? s.CanApprove) === 'boolean'
          ? Boolean(s.canApprove ?? s.CanApprove)
          : (normalizedStatus === 'waiting_gate' || (kind === 'approve' && normalizedStatus === 'blocked')),
        canMerge: typeof (s.canMerge ?? s.CanMerge) === 'boolean'
          ? Boolean(s.canMerge ?? s.CanMerge)
          : (kind === 'merge' && ['waiting_gate', 'blocked'].includes(normalizedStatus)),
        startedAt: (s.startedAt ?? s.StartedAt ?? s.startedAtUtc ?? s.StartedAtUtc ?? null) as string | null,
        completedAt: (s.completedAt ?? s.CompletedAt ?? s.completedAtUtc ?? s.CompletedAtUtc ?? null) as string | null,
        updatedAt: (s.updatedAt ?? s.UpdatedAt ?? s.updatedAtUtc ?? s.UpdatedAtUtc ?? null) as string | null,
        lastActivityAtUtc: (s.lastActivityAtUtc ?? s.LastActivityAtUtc ?? null) as string | null,
        currentAction: (s.currentAction ?? s.CurrentAction ?? null) as string | null,
        lastToolCall: (s.lastToolCall ?? s.LastToolCall ?? null) as string | null,
        toolCallCount,
        recentOperations,
        modifiedFiles,
      }
    })

  const createdAt = (raw?.createdAt ?? raw?.CreatedAt ?? raw?.createdAtUtc ?? raw?.CreatedAtUtc) as string | undefined
  const updatedAt = (raw?.updatedAt ?? raw?.UpdatedAt ?? raw?.updatedAtUtc ?? raw?.UpdatedAtUtc) as string | undefined

  return {
    ...(raw as unknown as WorkflowRun),
    runId: String(raw?.runId ?? raw?.RunId ?? ''),
    workflowId: String(raw?.workflowId ?? raw?.WorkflowId ?? ''),
    workflowName: (raw?.workflowName ?? raw?.WorkflowName) as string | undefined,
    workspaceId: (raw?.workspaceId ?? raw?.WorkspaceId ?? null) as string | null,
    seatId: (raw?.seatId ?? raw?.SeatId ?? null) as string | null,
    groupId: (raw?.groupId ?? raw?.GroupId ?? null) as string | null,
    objective: (raw?.objective ?? raw?.Objective) as string | undefined,
    status: normalizeRunStatus(raw?.status ?? raw?.Status),
    currentStepId: (raw?.currentStepId ?? raw?.CurrentStepId ?? null) as string | null,
    worktreePath: (raw?.worktreePath ?? raw?.WorktreePath ?? null) as string | null,
    steps,
    createdAt,
    updatedAt,
    createdAtUtc: (raw?.createdAtUtc ?? raw?.CreatedAtUtc ?? createdAt) as string | undefined,
    updatedAtUtc: (raw?.updatedAtUtc ?? raw?.UpdatedAtUtc ?? updatedAt) as string | undefined,
  }
}

export function normalizeWorkflowList(res: unknown): WorkflowRun[] {
  const rawList = Array.isArray(res)
    ? res
    : res && typeof res === 'object'
      ? (Array.isArray((res as { items?: unknown }).items)
        ? (res as { items: unknown[] }).items
        : Array.isArray((res as { runs?: unknown }).runs)
          ? (res as { runs: unknown[] }).runs
          : Array.isArray((res as { workflows?: unknown }).workflows)
            ? (res as { workflows: unknown[] }).workflows
            : [])
      : []
  return rawList.map(normalizeWorkflowRun).filter((run) => !!run.runId)
}

export function orderedWorkflowSteps(steps: WorkflowStepNode[] | undefined): WorkflowStepNode[] {
  if (!Array.isArray(steps)) return []
  return [...steps].sort((a, b) => (a.order ?? 0) - (b.order ?? 0))
}

export function stepStatusSymbol(status: string): string {
  switch (status) {
    case 'completed': return '✓'
    case 'running': return '⟳'
    case 'waiting_gate':
    case 'blocked': return '⏳'
    case 'failed': return '✕'
    case 'cancelled':
    case 'skipped': return '⊘'
    default: return '待'
  }
}

export function stepStatusLabel(status: string): string {
  switch (status) {
    case 'completed': return '已完成'
    case 'running': return '执行中'
    case 'waiting_gate': return '待人工拍板'
    case 'blocked': return '已阻塞'
    case 'failed': return '执行失败'
    case 'cancelled': return '已取消'
    case 'skipped': return '已跳过'
    default: return '待执行'
  }
}

export function workflowRunStatusLabel(status: string): string {
  switch (status) {
    case 'completed': return '已完成'
    case 'running': return '进行中'
    case 'waiting_gate': return '待人工拍板'
    case 'paused': return '已暂停'
    case 'failed': return '失败'
    case 'cancelled': return '已取消'
    default: return '待启动'
  }
}

function StepIcon({ status }: { status: string }) {
  if (status === 'completed') return <CheckCircle2 size={13} className="worker-status-icon is-completed" aria-hidden="true" />
  if (status === 'running') return <Loader2 size={13} className="worker-status-icon is-running spin" aria-hidden="true" />
  if (status === 'failed') return <XCircle size={13} className="worker-status-icon is-failed" aria-hidden="true" />
  if (status === 'waiting_gate' || status === 'blocked') return <AlertCircle size={13} className="worker-status-icon is-attention" aria-hidden="true" />
  return <Clock size={13} className="worker-status-icon is-waiting" aria-hidden="true" />
}

function defaultExpandedStepId(steps: WorkflowStepNode[], currentStepId?: string | null): string {
  if (currentStepId && steps.some((s) => s.stepId === currentStepId)) return currentStepId
  const priority = steps.find((s) => ['waiting_gate', 'failed', 'blocked', 'running'].includes(s.status))
  return priority?.stepId ?? steps[0]?.stepId ?? ''
}

export function WorkflowPipeline({
  workbench,
  run: rawRun,
  compact = false,
  onUpdated,
}: {
  workbench: Workbench
  run: WorkflowRun
  compact?: boolean
  onUpdated?: (updated?: WorkflowRun) => void
}) {
  const run = normalizeWorkflowRun(rawRun)
  const steps = orderedWorkflowSteps(run.steps)
  const [pinnedStepId, setPinnedStepId] = useState('')
  const [confirmRetryKey, setConfirmRetryKey] = useState('')
  const [approvalComment, setApprovalComment] = useState('')
  const [busyAction, setBusyAction] = useState('')
  const [actionError, setActionError] = useState('')
  const [actionNotice, setActionNotice] = useState('')
  const [diffState, setDiffState] = useState<Record<string, { open: boolean; loading: boolean; error?: string; data?: WorkflowStepDiffResponse }>>({})
  const retryRequestIds = useRef(new Map<string, string>())

  const selectedStepId = (pinnedStepId && steps.some((s) => s.stepId === pinnedStepId))
    ? pinnedStepId
    : defaultExpandedStepId(steps, run.currentStepId)
  const selectedStep = steps.find((s) => s.stepId === selectedStepId)

  const completedCount = steps.filter((s) => s.status === 'completed').length

  async function runStepMutation(key: string, fn: () => Promise<WorkflowRun | undefined>, successText?: string) {
    if (busyAction) return
    setBusyAction(key)
    setActionError('')
    setActionNotice('')
    try {
      const updated = await fn()
      if (successText) setActionNotice(successText)
      onUpdated?.(updated)
    } catch (failure) {
      setActionError(errorText(failure))
    } finally {
      setBusyAction('')
    }
  }

  async function toggleDiff(step: WorkflowStepNode) {
    const current = diffState[step.stepId]
    if (current?.open) {
      setDiffState((prev) => ({ ...prev, [step.stepId]: { ...current, open: false } }))
      return
    }
    if (step.diff && !current?.data) {
      setDiffState((prev) => ({
        ...prev,
        [step.stepId]: { open: true, loading: false, data: { unifiedDiff: step.diff ?? undefined, worktreePath: step.worktreePath } },
      }))
      return
    }
    if (current?.data) {
      setDiffState((prev) => ({ ...prev, [step.stepId]: { ...current, open: true } }))
      return
    }
    if (typeof workbench.api?.workflowStepDiff !== 'function') {
      setDiffState((prev) => ({
        ...prev,
        [step.stepId]: { open: true, loading: false, error: '当前版本不支持查看步骤 Diff' },
      }))
      return
    }
    setDiffState((prev) => ({ ...prev, [step.stepId]: { open: true, loading: true } }))
    try {
      const data = await workbench.api.workflowStepDiff(run.runId, step.stepId)
      setDiffState((prev) => ({ ...prev, [step.stepId]: { open: true, loading: false, data } }))
    } catch (failure) {
      setDiffState((prev) => ({ ...prev, [step.stepId]: { open: true, loading: false, error: errorText(failure) } }))
    }
  }

  function retryKeyFor(step: WorkflowStepNode) {
    return `${run.runId}:${step.stepId}:${step.attemptId || step.updatedAt || ''}`
  }

  function handleRetry(step: WorkflowStepNode) {
    if (typeof workbench.api?.retryWorkflowStep !== 'function') return
    const key = retryKeyFor(step)
    let requestId = retryRequestIds.current.get(key)
    if (!requestId) {
      requestId = crypto.randomUUID()
      retryRequestIds.current.set(key, requestId)
    }
    const stableRequestId = requestId
    void runStepMutation(`retry:${step.stepId}`, async () => {
      const updated = await workbench.api.retryWorkflowStep(run.runId, step.stepId, {
        requestId: stableRequestId,
        confirmed: true,
      })
      setConfirmRetryKey('')
      return updated
    }, `已提交重跑步骤「${step.name}」`)
  }

  function handleApprove(step: WorkflowStepNode, decision: 'approve' | 'reject') {
    if (typeof workbench.api?.approveWorkflowStep !== 'function') return
    void runStepMutation(`approve:${step.stepId}:${decision}`, async () => {
      const updated = await workbench.api.approveWorkflowStep(run.runId, step.stepId, {
        decision,
        approved: decision === 'approve',
        comment: approvalComment.trim() || undefined,
      })
      setApprovalComment('')
      return updated
    }, decision === 'approve' ? `已拍板通过「${step.name}」` : `已退回「${step.name}」`)
  }

  function handleMerge(step: WorkflowStepNode) {
    if (typeof workbench.api?.mergeWorkflowStep !== 'function') return
    void runStepMutation(`merge:${step.stepId}`, async () => {
      return workbench.api.mergeWorkflowStep(run.runId, step.stepId, { confirmed: true })
    }, `已提交合入「${step.name}」`)
  }

  function handleHandoffRun() {
    const fn = typeof workbench.handoffWorkflow === 'function'
      ? () => workbench.handoffWorkflow(run.runId)
      : typeof workbench.api?.handoffWorkflow === 'function'
        ? () => workbench.api.handoffWorkflow(run.runId)
        : undefined
    if (!fn) return
    void runStepMutation(`handoff:${run.runId}`, fn, '已暂停并交回主对话接管')
  }

  function handleCancelRun() {
    const fn = typeof workbench.cancelWorkflow === 'function'
      ? () => workbench.cancelWorkflow(run.runId)
      : typeof workbench.api?.cancelWorkflow === 'function'
        ? () => workbench.api.cancelWorkflow(run.runId)
        : undefined
    if (!fn) return
    void runStepMutation(`cancel:${run.runId}`, fn, '已停止工作流')
  }

  const canCancelRun = isWorkflowRunActive(run.status)
  const canHandoffRun = run.status === 'running'
  const hasHandoffHandler = typeof workbench.handoffWorkflow === 'function' || typeof workbench.api?.handoffWorkflow === 'function'
  const hasCancelHandler = typeof workbench.cancelWorkflow === 'function' || typeof workbench.api?.cancelWorkflow === 'function'

  return (
    <div className={`workflow-pipeline-card ${compact ? 'is-compact' : ''}`} data-run-id={run.runId}>
      <div className="workflow-pipeline-header">
        <div className="workflow-pipeline-title-row">
          <strong className="workflow-pipeline-name truncate" title={run.workflowName || run.workflowId}>
            {run.workflowName || run.workflowId}
          </strong>
          <span className={`workflow-run-badge state-${run.status}`}>
            {workflowRunStatusLabel(run.status)}
          </span>
          <span className="worker-section-count">{completedCount}/{steps.length}</span>
        </div>
        {!compact && run.objective && (
          <p className="workflow-pipeline-objective">{run.objective}</p>
        )}
        {canCancelRun && (hasHandoffHandler || hasCancelHandler) && (
          <div className="workflow-pipeline-head-actions">
            {canHandoffRun && hasHandoffHandler && (
              <button
                type="button"
                className="secondary-button workflow-head-btn"
                disabled={!!busyAction}
                onClick={handleHandoffRun}
              >
                <PauseCircle size={12} aria-hidden="true" />
                {busyAction === `handoff:${run.runId}` ? '交回中…' : '暂停交回'}
              </button>
            )}
            {hasCancelHandler && (
              <button
                type="button"
                className="text-button workflow-head-stop-btn"
                disabled={!!busyAction}
                onClick={handleCancelRun}
              >
                <Square size={11} aria-hidden="true" />
                {busyAction === `cancel:${run.runId}` ? '停止中…' : '停止工作流'}
              </button>
            )}
          </div>
        )}
      </div>

      <div className="workflow-pipeline-strip" role="list" aria-label="工作流步骤流水线">
        {steps.map((step, index) => {
          const isSelected = selectedStep?.stepId === step.stepId
          return (
            <div key={step.stepId} className="workflow-pipeline-node-wrap" role="listitem">
              {index > 0 && <span className="workflow-pipeline-arrow" aria-hidden="true">→</span>}
              <button
                type="button"
                className={`workflow-step-node status-${step.status} ${isSelected ? 'is-selected' : ''}`}
                aria-expanded={isSelected}
                onClick={() => setPinnedStepId(step.stepId)}
              >
                <span className="workflow-step-marker" aria-hidden="true">{stepStatusSymbol(step.status)}</span>
                <span className="workflow-step-label">{step.name}</span>
              </button>
            </div>
          )
        })}
      </div>

      {actionError && <ErrorLine>{actionError}</ErrorLine>}
      {actionNotice && <p className="workflow-action-notice" role="status">{actionNotice}</p>}

      {selectedStep && (
        <div className="workflow-step-detail" aria-label={`步骤详情 ${selectedStep.name}`}>
          <div className="workflow-step-detail-head">
            <div className="workflow-step-detail-title">
              <StepIcon status={selectedStep.status} />
              <strong>{selectedStep.name}</strong>
              <span className={`workflow-step-status-pill status-${selectedStep.status}`}>
                {stepStatusLabel(selectedStep.status)}
              </span>
              {selectedStep.role && <span className="worker-ext-tag">{selectedStep.role}</span>}
            </div>
          </div>

          {selectedStep.worktreePath && (
            <p className="workflow-step-meta mono" title={selectedStep.worktreePath}>
              Worktree: {selectedStep.worktreePath}
            </p>
          )}
          {(selectedStep.currentAction ||
            selectedStep.lastToolCall ||
            (selectedStep.toolCallCount ?? 0) > 0 ||
            !!selectedStep.modifiedFiles?.length ||
            !!selectedStep.recentOperations?.length) && (
            <div className="workflow-step-telemetry" aria-label="步骤实时遥测">
              {selectedStep.currentAction && (
                <p className="workflow-telemetry-action">
                  <Activity size={12} aria-hidden="true" />
                  <span>{selectedStep.currentAction}</span>
                </p>
              )}
              {(selectedStep.lastToolCall || (selectedStep.toolCallCount ?? 0) > 0) && (
                <div className="workflow-telemetry-meta">
                  {selectedStep.lastToolCall && (
                    <span className="worker-ext-tag">
                      <Wrench size={11} aria-hidden="true" />
                      最近工具: {selectedStep.lastToolCall}
                    </span>
                  )}
                  {(selectedStep.toolCallCount ?? 0) > 0 && (
                    <span className="worker-ext-tag">{selectedStep.toolCallCount} 次调用</span>
                  )}
                </div>
              )}
              {!!selectedStep.modifiedFiles?.length && (
                <div className="formation-trace-paths" aria-label="实时修改文件">
                  {selectedStep.modifiedFiles.map((file) => (
                    <code key={file} className="lease-chip">{file}</code>
                  ))}
                </div>
              )}
              {!!selectedStep.recentOperations?.length && (
                <details className="workflow-telemetry-ops" open={!compact && selectedStep.status === 'running'}>
                  <summary>最近操作 ({selectedStep.recentOperations.length})</summary>
                  <ul className="workflow-telemetry-ops-list">
                    {selectedStep.recentOperations.slice(-6).reverse().map((op, idx) => (
                      <li key={`${op.toolName}:${op.timestampUtc}:${idx}`}>
                        <span className="mono">{op.toolName}</span>
                        <span className={`workflow-op-status status-${op.status.toLowerCase()}`}>{op.status}</span>
                        {typeof op.durationMs === 'number' && <small>{op.durationMs}ms</small>}
                      </li>
                    ))}
                  </ul>
                </details>
              )}
            </div>
          )}
          {selectedStep.summary && <p className="workflow-step-summary">{selectedStep.summary}</p>}
          {selectedStep.error && <p className="workflow-step-error">{selectedStep.error}</p>}

          {(selectedStep.gateSummary || selectedStep.gate) && (
            <div className="workflow-gate-box" aria-label="Gate 检查摘要">
              <div className="workflow-gate-head">
                <ShieldCheck size={13} aria-hidden="true" />
                <strong>Gate 检查摘要</strong>
                {selectedStep.gate?.status && (
                  <span className="worker-ext-tag">{selectedStep.gate.status}</span>
                )}
              </div>
              {(selectedStep.gateSummary || selectedStep.gate?.summary) && (
                <p className="workflow-gate-summary">
                  {selectedStep.gateSummary || selectedStep.gate?.summary}
                </p>
              )}
              {!!selectedStep.gate?.checks?.length && (
                <ul className="workflow-gate-checks">
                  {selectedStep.gate.checks.map((chk, idx) => (
                    <li key={`${chk.name}:${idx}`} className={chk.passed === false ? 'is-fail' : 'is-pass'}>
                      <span>{chk.passed === false ? '✕' : '✓'}</span>
                      <span>{chk.name}</span>
                      {chk.detail && <small>{chk.detail}</small>}
                    </li>
                  ))}
                </ul>
              )}
            </div>
          )}

          {(() => {
            const modifiedSet = new Set(selectedStep.modifiedFiles ?? [])
            const extraChanged = (selectedStep.changedFiles ?? []).filter((file) => !modifiedSet.has(file))
            return !!extraChanged.length && (
              <div className="formation-trace-paths">
                {extraChanged.map((file) => (
                  <code key={file} className="lease-chip">{file}</code>
                ))}
              </div>
            )
          })()}

          <div className="workflow-step-actions">
            <button
              type="button"
              className="secondary-button"
              onClick={() => void toggleDiff(selectedStep)}
            >
              <FileCode2 size={13} />
              {diffState[selectedStep.stepId]?.open ? '收起 Diff' : (compact ? '查看 Diff' : '预览 Worktree Diff')}
            </button>

            {(selectedStep.canRetry === true ||
              (selectedStep.canRetry !== false &&
                (selectedStep.stepId === run.currentStepId ||
                  ['failed', 'blocked', 'waiting_gate', 'completed', 'cancelled'].includes(selectedStep.status)))) && (
              confirmRetryKey !== retryKeyFor(selectedStep) ? (
                <button
                  type="button"
                  className="secondary-button"
                  disabled={!!busyAction}
                  onClick={() => { setActionError(''); setConfirmRetryKey(retryKeyFor(selectedStep)) }}
                >
                  <RotateCcw size={13} />重跑当前步骤
                </button>
              ) : null
            )}

            {selectedStep.canMerge === true && (
              <button
                type="button"
                className="secondary-button"
                disabled={!!busyAction}
                onClick={() => handleMerge(selectedStep)}
              >
                <GitMerge size={13} />
                {busyAction === `merge:${selectedStep.stepId}` ? '合入中…' : '合入变更'}
              </button>
            )}
          </div>

          {confirmRetryKey === retryKeyFor(selectedStep) && (
            <div className="handoff-manual-retry-confirm" role="group" aria-label="确认重跑当前步骤">
              <span>确认重跑步骤「{selectedStep.name}」？系统将复用同一幂等请求标识提交。</span>
              <div className="handoff-manual-retry-actions">
                <button
                  type="button"
                  className="secondary-button"
                  disabled={!!busyAction}
                  onClick={() => setConfirmRetryKey('')}
                >
                  取消
                </button>
                <button
                  type="button"
                  className="primary-button"
                  disabled={!!busyAction}
                  onClick={() => handleRetry(selectedStep)}
                >
                  {busyAction === `retry:${selectedStep.stepId}` ? '重跑中…' : '确认重跑'}
                </button>
              </div>
            </div>
          )}

          {(selectedStep.canApprove === true ||
            selectedStep.status === 'waiting_gate' ||
            selectedStep.gate?.requiresApproval === true ||
            (selectedStep.kind === 'gate' && !['completed', 'cancelled', 'skipped'].includes(selectedStep.status))) && (
            <div className="workflow-approval-bar" role="group" aria-label="人工拍板操作">
              <input
                type="text"
                className="workflow-approval-input"
                aria-label="审批意见"
                placeholder="审批意见（可选）"
                value={approvalComment}
                disabled={!!busyAction}
                onChange={(e) => setApprovalComment(e.target.value)}
              />
              <div className="workflow-approval-buttons">
                <button
                  type="button"
                  className="primary-button"
                  disabled={!!busyAction}
                  onClick={() => handleApprove(selectedStep, 'approve')}
                >
                  {busyAction === `approve:${selectedStep.stepId}:approve` ? '提交中…' : '人工拍板通过'}
                </button>
                <button
                  type="button"
                  className="secondary-button"
                  disabled={!!busyAction}
                  onClick={() => handleApprove(selectedStep, 'reject')}
                >
                  {busyAction === `approve:${selectedStep.stepId}:reject` ? '提交中…' : '退回'}
                </button>
              </div>
            </div>
          )}

          {diffState[selectedStep.stepId]?.open && (
            <div className="workflow-diff-box" aria-label="步骤 Diff 预览">
              {diffState[selectedStep.stepId]?.loading && <p className="muted">正在读取 Diff…</p>}
              {diffState[selectedStep.stepId]?.error && <ErrorLine>{diffState[selectedStep.stepId]?.error}</ErrorLine>}
              {diffState[selectedStep.stepId]?.data && (() => {
                const d = diffState[selectedStep.stepId]!.data!
                const files = d.files ?? d.changedFiles?.map((f) => typeof f === 'string' ? { path: f } : f)
                const rawDiff = d.unifiedDiff || d.diffText || d.diff || files?.map((f) => `--- ${f.path}\n${f.diff || ''}`).join('\n') || ''
                return (
                  <>
                    {d.worktreePath && <p className="workflow-step-meta mono">Worktree: {d.worktreePath}</p>}
                    {d.degradedMessage && <p className="workflow-step-meta">{d.degradedMessage}</p>}
                    {!!files?.length && (
                      <div className="formation-trace-paths">
                        {files.map((file) => (
                          <code key={file.path} className="lease-chip">
                            {file.path}{file.status ? ` (${file.status})` : ''}
                          </code>
                        ))}
                      </div>
                    )}
                    {rawDiff ? (
                      <pre className="workflow-diff-pre mono">{rawDiff}</pre>
                    ) : (
                      <p className="muted">暂无 Diff 变更内容</p>
                    )}
                  </>
                )
              })()}
            </div>
          )}
        </div>
      )}
    </div>
  )
}
