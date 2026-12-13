import { useRef, useState } from 'react'
import {
  AlertCircle, CheckCircle2, Clock, FileCode2, GitMerge, Loader2, RotateCcw,
  ShieldCheck, XCircle,
} from 'lucide-react'
import type {
  WorkflowCatalogItem, WorkflowRun, WorkflowStepDiffResponse, WorkflowStepNode,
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

export function normalizeWorkflowRun(rawInput: unknown): WorkflowRun {
  const raw = (rawInput && typeof rawInput === 'object' && 'run' in rawInput && (rawInput as { run?: unknown }).run && typeof (rawInput as { run?: unknown }).run === 'object')
    ? (rawInput as { run: Record<string, unknown> }).run
    : (rawInput as Record<string, unknown>)

  const rawSteps = Array.isArray(raw?.steps) ? raw.steps : []
  const steps: WorkflowStepNode[] = rawSteps
    .filter((s): s is Record<string, unknown> => !!s && typeof s === 'object')
    .map((s, index) => {
      const rawStatus = s.status
      const normalizedStatus = normalizeStepStatus(rawStatus)
      const kind = typeof (s.kind ?? s.stepType) === 'string' ? String(s.kind ?? s.stepType) : undefined
      const checkpoint = (s.latestCheckpoint && typeof s.latestCheckpoint === 'object')
        ? (s.latestCheckpoint as Record<string, unknown>)
        : undefined
      const attempts = Array.isArray(s.attempts) ? (s.attempts as Array<Record<string, unknown>>) : []
      const lastAttempt = attempts.length > 0 ? attempts[attempts.length - 1] : undefined

      const rawChangedFiles = Array.isArray(s.changedFiles)
        ? s.changedFiles
        : Array.isArray(checkpoint?.changedFiles)
          ? checkpoint.changedFiles
          : undefined
      const changedFiles = rawChangedFiles?.map((item) =>
        typeof item === 'string' ? item : String((item as Record<string, unknown>)?.path ?? ''),
      ).filter(Boolean)

      const rawChecks = Array.isArray(checkpoint?.gateChecks)
        ? checkpoint.gateChecks
        : undefined
      const derivedGate = s.gate ?? (rawChecks
        ? {
            status: checkpoint?.gatePassed === true ? 'passed' : checkpoint?.gatePassed === false ? 'failed' : (normalizedStatus === 'waiting_gate' ? 'waiting' : 'pending'),
            checks: rawChecks.map((c) => {
              const chk = c as Record<string, unknown>
              return {
                name: String(chk.name ?? ''),
                passed: typeof chk.passed === 'boolean' ? chk.passed : undefined,
                detail: typeof (chk.detail ?? chk.message) === 'string' ? String(chk.detail ?? chk.message) : undefined,
              }
            }),
            requiresApproval: normalizedStatus === 'waiting_gate',
          }
        : undefined)

      return {
        ...(s as unknown as WorkflowStepNode),
        stepId: String(s.stepId ?? ''),
        name: String(s.name ?? s.title ?? s.stepId ?? ''),
        kind,
        order: typeof s.order === 'number' ? s.order : index,
        status: normalizedStatus,
        role: typeof (s.role ?? s.rolePresetId) === 'string' ? String(s.role ?? s.rolePresetId) : undefined,
        seatId: (s.seatId ?? s.assignedSeatId ?? null) as string | null,
        attemptId: (s.attemptId ?? s.activeAttemptId ?? null) as string | null,
        branchName: (s.branchName ?? s.worktreeBranch ?? null) as string | null,
        summary: (s.summary ?? lastAttempt?.summary ?? s.lastFeedback ?? null) as string | null,
        error: (s.error ?? lastAttempt?.errorMessage ?? null) as string | null,
        gate: derivedGate as WorkflowStepNode['gate'],
        changedFiles: changedFiles ?? null,
        diff: (s.diff ?? checkpoint?.diffText ?? null) as string | null,
        canRetry: typeof s.canRetry === 'boolean' ? s.canRetry : ['failed', 'blocked'].includes(normalizedStatus),
        canApprove: typeof s.canApprove === 'boolean'
          ? s.canApprove
          : (normalizedStatus === 'waiting_gate' || (kind === 'approve' && normalizedStatus === 'blocked')),
        canMerge: typeof s.canMerge === 'boolean'
          ? s.canMerge
          : (kind === 'merge' && ['waiting_gate', 'blocked'].includes(normalizedStatus)),
        startedAt: (s.startedAt ?? s.startedAtUtc ?? null) as string | null,
        completedAt: (s.completedAt ?? s.completedAtUtc ?? null) as string | null,
      }
    })

  return {
    ...(raw as unknown as WorkflowRun),
    runId: String(raw?.runId ?? ''),
    workflowId: String(raw?.workflowId ?? ''),
    status: normalizeRunStatus(raw?.status),
    steps,
    createdAt: (raw?.createdAt ?? raw?.createdAtUtc) as string | undefined,
    updatedAt: (raw?.updatedAt ?? raw?.updatedAtUtc) as string | undefined,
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

  function handleCancelRun() {
    if (typeof workbench.api?.cancelWorkflow !== 'function') return
    void runStepMutation(`cancel:${run.runId}`, () => workbench.api.cancelWorkflow(run.runId), '已取消工作流')
  }

  const canCancelRun = !['completed', 'cancelled', 'failed'].includes(run.status)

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
        {!compact && canCancelRun && (
          <div className="workflow-pipeline-head-actions">
            <button
              type="button"
              className="text-button"
              disabled={!!busyAction}
              onClick={handleCancelRun}
            >
              取消工作流
            </button>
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

          {!!selectedStep.changedFiles?.length && (
            <div className="formation-trace-paths">
              {selectedStep.changedFiles.map((file) => (
                <code key={file} className="lease-chip">{file}</code>
              ))}
            </div>
          )}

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
