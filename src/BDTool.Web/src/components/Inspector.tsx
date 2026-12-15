import { memo, useCallback, useEffect, useId, useMemo, useState } from 'react'
import { useStore } from 'zustand'
import { PanelRightClose, Pencil, RefreshCw } from 'lucide-react'
import type {
  WorkbenchAgentTarget, WorkbenchSeatSession, WorkbenchSeatSubagentCard, WorkbenchSeatSubagentsResponse, WorkbenchShadowPatch, WorkbenchWorkspace,
} from '../types/workbench'
import type { WorkflowRun } from '../contracts/workflow'
import { TaskInspection } from './TaskInspection'
import { BatchHandoffs } from './BatchHandoffs'
import { SingleTaskDispatch } from './SingleTaskDispatch'
import { WorkflowPipeline, normalizeWorkflowList } from './WorkflowPipeline'
import { StyledSelect } from './StyledSelect'
import { readTaskNotificationMode, writeTaskNotificationMode } from '../lib/taskNotifications'
import type { TaskNotificationMode } from '../lib/taskNotifications'
import { totalBadgeCounts } from '../store/workbenchStore'
import type { Workbench } from '../store/workbenchStore'
import { errorText } from '../lib/api'
import { relativeTime } from '../lib/time'
import { AgentMark, ErrorLine, IconButton } from './ui'
import { RedDotBadge } from './NotificationCenter'
import { paneStyle } from './PaneResize'
import { SubagentContextDrawer } from './SubagentContextDrawer'
import GitPanel from './GitPanel'
import { UnityPanel } from './UnityPanel'
import { ActivityArtifactsPanel } from './ActivityArtifactsPanel'
import type { BdtoolUnityStatus } from '../lib/bdtoolApi'
import { pluginApi } from '../lib/pluginApi'
import { usePluginHost } from '../plugins/pluginRegistry'
import { PLUGIN_IDS } from '../plugins/types'

function Elapsed({ startedAt }: { startedAt: string }) {
  const [now, setNow] = useState(Date.now)
  useEffect(() => {
    const timer = setInterval(() => setNow(Date.now()), 1_000)
    return () => clearInterval(timer)
  }, [])
  const difference = now - Date.parse(startedAt)
  if (!Number.isFinite(difference) || difference < 0) return null
  const seconds = Math.floor(difference / 1_000)
  return <span className="elapsed">{seconds >= 3600 ? `${Math.floor(seconds / 3600)}h ` : ''}{seconds >= 60 ? `${Math.floor(seconds / 60) % 60}m ` : ''}{seconds % 60}s</span>
}

const SubagentCard = memo(function SubagentCard({ card, open }: { card: WorkbenchSeatSubagentCard; open: (card: WorkbenchSeatSubagentCard) => void }) {
  const leaseCount = card.heldLeases?.length ?? 0
  const changedCount = card.changedPaths?.length ?? 0
  const metaBits = [
    leaseCount > 0 ? `租约 ${leaseCount}` : '',
    changedCount > 0 ? `改动 ${changedCount}` : '',
    (card.messageCount ?? 0) > 0 ? `${card.messageCount} 消息` : '',
  ].filter(Boolean)
  return <button type="button" className={`subagent-header subagent-${card.state}`} aria-label={card.title} aria-haspopup="dialog" onClick={() => open(card)}>
    <AgentMark avatarUrl={card.avatarUrl} provider={card.provider} name={card.agentName} />
    <strong className="truncate" title={card.title}>{card.title}
      <TaskInspection card={card} compact />
      {metaBits.length > 0 && (leaseCount > 0 || changedCount > 0 || !!card.model || (card.messageCount ?? 0) > 0) &&
        <small className="subagent-action truncate">{metaBits.join(' · ')}</small>}
    </strong>
    <RedDotBadge count={card.attentionCount ?? (card.state === 'attention' ? 1 : 0)} tone="red" pulse={card.state === 'attention'} />
    {card.state === 'running' ? <Elapsed startedAt={card.startedAt} /> :
      <time dateTime={card.updatedAt} title={card.updatedAt}>{relativeTime(card.updatedAt)}</time>}
  </button>
})

function SubagentGroup({ label, cards, open }: {
  label: string; cards: WorkbenchSeatSubagentCard[]; open: (card: WorkbenchSeatSubagentCard) => void
}) {
  if (!cards.length) return null
  return <section className="subagent-group" aria-label={label}>
    <h4>{label} · {cards.length}</h4>
    <div className="subagent-list">{cards.map((card) => <SubagentCard key={card.id} card={card} open={open} />)}</div>
  </section>
}

function SeatSubagents({ workbench, seatId, active, revision, onJumpActivity }: {
  workbench: Workbench; seatId: string; active: boolean; revision: number; onJumpActivity?: (activityId: string) => void
}) {
  const [result, setResult] = useState<WorkbenchSeatSubagentsResponse>()
  const [failure, setFailure] = useState<{ seatId: string; detail: string }>()
  const [selected, setSelected] = useState<WorkbenchSeatSubagentCard>()
  const [refreshTick, setRefreshTick] = useState(0)
  const [notificationMode, setNotificationMode] = useState(readTaskNotificationMode)
  useEffect(() => {
    if (!seatId || !active) return
    let live = true
    let loading = false
    async function load() {
      if (loading) return
      loading = true
      try {
        const next = await workbench.api.subagents(seatId)
        if (live && next.seatId === seatId) { setResult(next); setFailure(undefined) }
      } catch (error) {
        if (live) setFailure({ seatId, detail: errorText(error) })
      } finally {
        loading = false
      }
    }
    void load()
    const timer = setInterval(() => void load(), 4_000)
    return () => { live = false; clearInterval(timer) }
  }, [workbench, seatId, active, revision, refreshTick])
  const visible = active && result?.seatId === seatId ? result : undefined
  const error = active && failure?.seatId === seatId ? failure.detail : undefined
  const trace = visible?.collaborationTrace ?? []
  const leases = visible?.activeLeases ?? []
  const bundle = visible?.reviewBundle

  function jumpToSeat(targetId?: string) {
    if (!targetId) return
    const matchedCard = visible?.cards.find((c) => c.seatId === targetId || c.id === `formation:${targetId}`)
    const destId = matchedCard?.seatId ?? targetId
    if (workbench.store.getState().seats.some((s) => s.id === destId)) {
      workbench.selectSeat(destId)
    } else if (matchedCard) {
      setSelected(matchedCard)
    }
  }

  return <div className="bdtool-stack">
    <section className="inspector-card" aria-label="子智能体">
      <header className="inspector-section-header">
        <h3 className="subagent-section-title" title={visible?.formationObjective || undefined}>子智能体{visible?.formationObjective ? ` · ${visible.formationObjective}` : ''}</h3>
        <div className="workspace-toolbar">
          {visible && <span className="count">{visible.totalCount}</span>}
          {visible?.formationRunId && (
            <IconButton label="编辑编队与席位" onClick={() => window.dispatchEvent(new CustomEvent('bdtool:edit-formation', { detail: visible.formationRunId }))}>
              <Pencil size={13} />
            </IconButton>
          )}
          <IconButton label="刷新子智能体" onClick={() => setRefreshTick((value) => value + 1)}><RefreshCw size={13} /></IconButton>
        </div>
      </header>
      <label className="task-notification">席位通知（此浏览器） <StyledSelect aria-label="席位通知（此浏览器）" value={notificationMode} onChange={value => {
        const mode = value as TaskNotificationMode
        writeTaskNotificationMode(mode)
        setNotificationMode(mode)
      }}><option value="completionSummary">完成时汇总</option><option value="blockedOnly">仅阻塞时提醒</option></StyledSelect></label>
      {error && visible && <ErrorLine>刷新失败，正在显示上次结果：{error}</ErrorLine>}
      {visible ? <>
        {visible.canDispatch === true && (
          <details className="manual-fallback-section">
            <summary>高级 / 手动兜底派发</summary>
            <SingleTaskDispatch workbench={workbench} seatId={seatId} defaultOpen updated={() => setRefreshTick(value => value + 1)} />
          </details>
        )}
        {!visible.cards.length && <p className="panel-empty">此会话暂无子任务</p>}
        <SubagentGroup open={setSelected} label="已开启" cards={visible.cards.filter((card) => card.state === 'running')} />
        <SubagentGroup open={setSelected} label="执行结束" cards={visible.cards.filter((card) => card.state === 'completed')} />
        <SubagentGroup open={setSelected} label="已取消" cards={visible.cards.filter((card) => card.state === 'cancelled')} />
        <SubagentGroup open={setSelected} label="编队成员" cards={visible.cards.filter((card) => card.state === 'idle')} />
        <SubagentGroup open={setSelected} label="异常与待核对" cards={visible.cards.filter((card) => card.state === 'failed' || card.state === 'attention' || card.state === 'unknown')} />
      </> : <p className="panel-empty" title={error}>{!seatId ? '选择会话后查看子智能体' : !active ? '等待网关连接' : error ? '暂时无法读取子智能体' : '正在读取会话活动…'}</p>}
      {selected && active && <SubagentContextDrawer key={selected.id} workbench={workbench} seatId={seatId}
         formationRunId={visible?.formationRunId}
        findAttempt={attemptId => visible?.cards.find(card => card.attemptId === attemptId)} onOpenAttempt={setSelected}
        onUpdated={() => setRefreshTick((value) => value + 1)}
        card={visible?.cards.find(card => card.id === selected.id) ?? selected} close={() => setSelected(undefined)} />}
    </section>

    {!!trace.length && (
      <section className="inspector-card" aria-label="AI 间协作轨迹">
        <header className="inspector-section-header">
          <h3>AI 间协作轨迹 (Trace)</h3>
          <span className="count">{trace.length}</span>
        </header>
        <details><summary>展开协作记录</summary><ol className="formation-trace-list">
          {trace.map((evt, idx) => (
            <li key={`${evt.kind}-${evt.taskId}-${idx}`} className={`formation-trace-item trace-${evt.kind.replace('.', '-')}`}>
              <div className="formation-trace-head">
                <span className="bdtool-badge">{evt.kind}</span>
                <time dateTime={evt.timestamp}>{relativeTime(evt.timestamp)}</time>
              </div>
              <div className="formation-trace-route">
                {evt.fromSeatId && <button type="button" className="trace-seat-link" onClick={() => jumpToSeat(evt.fromSeatId)}>{evt.fromSeatId}</button>}
                {evt.toSeatId && evt.toSeatId !== evt.fromSeatId && <>
                  <span aria-hidden="true">→</span>
                  <button type="button" className="trace-seat-link" onClick={() => jumpToSeat(evt.toSeatId)}>{evt.toSeatId}</button>
                </>}
              </div>
              <p className="formation-trace-summary">{evt.summary}</p>
              {!!evt.changedPaths?.length && (
                <div className="formation-trace-paths">{evt.changedPaths.map((p) => <code key={p} className="lease-chip">{p}</code>)}</div>
              )}
            </li>
          ))}
        </ol></details>
      </section>
    )}

    {!!leases.length && (
      <section className="inspector-card" aria-label="文件写租约">
        <header className="inspector-section-header">
          <h3>文件写租约</h3>
          <span className="count">{leases.length}</span>
        </header>
        <div className="bdtool-sublist">
          {leases.map((lease) => (
            <div key={lease.leaseId} className="bdtool-mini-row">
              <div className="task-lease">
                <strong className="mono">{lease.relativePath}</strong>
                <small>持有者：{lease.holderId}{lease.worktreePath ? ` · ${lease.worktreePath}` : ''}</small>
              </div>
            </div>
          ))}
        </div>
      </section>
    )}

    {bundle && (
      <section className="inspector-card" aria-label="统一交付审查包">
        <header className="inspector-section-header">
          <h3>交付审查包 (Review Bundle)</h3>
          <span className={`bdtool-badge ${bundle.unityZeroErrorsVerified ? 'ready' : ''}`}>
            {bundle.unityZeroErrorsVerified ? 'Console 零报错' : '待核验 Console'}
          </span>
        </header>
        <p className="subagent-empty">{bundle.message}</p>
        {!!bundle.changedFiles.length && (
          <div className="review-bundle-block">
            <strong>变更文件 ({bundle.changedFiles.length})</strong>
            <div className="formation-trace-paths">{bundle.changedFiles.slice(0, 8).map((p) => <code key={p} className="lease-chip">{p}</code>)}</div>
          </div>
        )}
        {!!bundle.activityIds.length && (
          <div className="review-bundle-block">
            <strong>关联 Activity ({bundle.activityIds.length})</strong>
            <div className="formation-trace-paths">
              {bundle.activityIds.slice(0, 6).map((actId) => (
                <button key={actId} type="button" className="trace-seat-link mono" onClick={() => onJumpActivity?.(actId)}>{actId}</button>
              ))}
            </div>
          </div>
        )}
        {!!bundle.unverifiedItems.length && (
          <div className="review-bundle-block">
            <strong>未验证项</strong>
            <ul className="review-bundle-unverified">{bundle.unverifiedItems.map((item) => <li key={item}>{item}</li>)}</ul>
          </div>
        )}
      </section>
    )}
  </div>
}

export type InspectorTab = 'changes' | 'unity' | 'subagents' | `ext:${string}`

function ShadowPatchesPanel({ workbench, workspaceId, active, revision }: {
  workbench: Workbench; workspaceId: string; active: boolean; revision: number
}) {
  const [patches, setPatches] = useState<WorkbenchShadowPatch[]>([])
  const [loading, setLoading] = useState(false)
  const [busyId, setBusyId] = useState('')
  const [error, setError] = useState('')
  const [expandedIds, setExpandedIds] = useState<Record<string, boolean>>({})
  const patchRevision = useStore(workbench.store, (state) => state.patchRevision ?? 0)
  const supported = typeof workbench.api?.listShadowPatches === 'function'

  const load = useCallback(async (surfaceError = false) => {
    if (!supported || !workspaceId || !active) return
    setLoading(true)
    if (surfaceError) setError('')
    try {
      const list = typeof workbench.listShadowPatches === 'function'
        ? await workbench.listShadowPatches(workspaceId)
        : (await workbench.api.listShadowPatches(workspaceId)).patches ?? []
      setPatches(list)
      setError('')
    } catch (failure) {
      if (surfaceError) setError(errorText(failure))
    } finally {
      setLoading(false)
    }
  }, [supported, workbench, workspaceId, active])

  useEffect(() => {
    if (!supported || !workspaceId || !active) return
    void load(false)
  }, [load, revision, patchRevision, supported, workspaceId, active])

  if (!supported || !workspaceId) return null

  const pendingPatches = patches.filter((patch) => patch.status !== 'applied')

  async function applyPatch(patchId: string) {
    if (busyId || !active) return
    setBusyId(patchId)
    setError('')
    try {
      const updated = typeof workbench.applyShadowPatch === 'function'
        ? await workbench.applyShadowPatch(workspaceId, patchId)
        : (await workbench.api.applyShadowPatch(workspaceId, patchId)).patch
      setPatches((current) => updated
        ? current.map((entry) => entry.patchId === patchId ? updated : entry)
        : current.filter((entry) => entry.patchId !== patchId))
    } catch (failure) {
      setError(errorText(failure))
    } finally {
      setBusyId('')
    }
  }

  async function discardPatch(patchId: string) {
    if (busyId || !active) return
    setBusyId(patchId)
    setError('')
    try {
      if (typeof workbench.deleteShadowPatch === 'function') {
        await workbench.deleteShadowPatch(workspaceId, patchId)
      } else {
        await workbench.api.deleteShadowPatch(workspaceId, patchId)
      }
      setPatches((current) => current.filter((entry) => entry.patchId !== patchId))
    } catch (failure) {
      setError(errorText(failure))
    } finally {
      setBusyId('')
    }
  }

  return (
    <section className="inspector-card shadow-patches-card" aria-label="暂存补丁 (Shadow Patches)">
      <header className="inspector-section-header">
        <h3>暂存补丁 (Shadow Patches)</h3>
        <div className="bdtool-actions">
          {pendingPatches.length > 0 && <span className="count">{pendingPatches.length}</span>}
          <IconButton label="刷新暂存补丁" disabled={loading || !active} onClick={() => void load(true)}>
            <RefreshCw size={14} className={loading ? 'spin' : ''} />
          </IconButton>
        </div>
      </header>
      <p className="panel-hint">补丁直接原位合入主工作区，无需创建或维护分散的 Git Worktree。</p>
      <ErrorLine>{error}</ErrorLine>
      {!pendingPatches.length ? (
        <p className="panel-empty">{loading ? '正在读取暂存补丁…' : '暂无待审阅的暂存补丁'}</p>
      ) : (
        <div className="shadow-patch-list">
          {pendingPatches.map((patch) => {
            const expanded = !!expandedIds[patch.patchId]
            return (
              <article key={patch.patchId} className="shadow-patch-item">
                <div className="shadow-patch-header">
                  <strong className="truncate" title={patch.title}>{patch.title || patch.patchId}</strong>
                  <span className="bdtool-badge">{patch.status === 'pending' ? '待合入' : patch.status}</span>
                </div>
                {!!patch.targetFiles?.length && (
                  <div className="formation-trace-paths">
                    {patch.targetFiles.map((file) => <code key={file} className="lease-chip">{file}</code>)}
                  </div>
                )}
                <div className="shadow-patch-actions">
                  <button
                    type="button"
                    className="text-button"
                    aria-expanded={expanded}
                    onClick={() => setExpandedIds((prev) => ({ ...prev, [patch.patchId]: !expanded }))}
                  >
                    {expanded ? '收起 Diff' : '预览 Diff'}
                  </button>
                  <div className="bdtool-actions">
                    <button
                      type="button"
                      className="secondary-button"
                      disabled={busyId === patch.patchId || !active}
                      onClick={() => void discardPatch(patch.patchId)}
                    >
                      丢弃
                    </button>
                    <button
                      type="button"
                      className="primary-button"
                      disabled={busyId === patch.patchId || !active}
                      onClick={() => void applyPatch(patch.patchId)}
                    >
                      {busyId === patch.patchId ? '正在合入…' : '应用到主工作区'}
                    </button>
                  </div>
                </div>
                {expanded && <pre className="shadow-patch-diff mono">{patch.unifiedDiff}</pre>}
              </article>
            )
          })}
        </div>
      )}
    </section>
  )
}

function workflowRunRecencyMs(run: WorkflowRun): number {
  const raw = run.updatedAtUtc ?? run.updatedAt ?? run.createdAtUtc ?? run.createdAt
  if (!raw) return 0
  const parsed = Date.parse(raw)
  return Number.isFinite(parsed) ? parsed : 0
}

function WorkflowTracePanel({ workbench, seatId, workspaceId, active, revision }: {
  workbench: Workbench; seatId: string; workspaceId: string; active: boolean; revision: number
}) {
  const [runs, setRuns] = useState<WorkflowRun[]>([])
  const [loading, setLoading] = useState(false)
  const [refreshTick, setRefreshTick] = useState(0)
  const workflowRunsById = useStore(workbench.store, (state) => state.workflowRunsById)
  const workflowRevision = useStore(workbench.store, (state) => state.workflowRevision ?? 0)
  const supported = typeof workbench.api?.listWorkflows === 'function'

  const load = useCallback(async () => {
    if (!supported || !active || (!seatId && !workspaceId)) return
    setLoading(true)
    try {
      const res = await workbench.api.listWorkflows(seatId || undefined, workspaceId || undefined)
      const list = normalizeWorkflowList(res).filter((run) => !seatId || !run.seatId || run.seatId === seatId)
      setRuns(list)
    } catch {
      // Silently ignore if workflow endpoint is unavailable on legacy backends or mocks
    } finally {
      setLoading(false)
    }
  }, [supported, workbench, seatId, workspaceId, active])

  useEffect(() => {
    if (!supported || !active || (!seatId && !workspaceId)) return
    void load()
  }, [load, revision, refreshTick, supported, active, seatId, workspaceId])

  const mergedRuns = useMemo(() => {
    const byId = new Map<string, WorkflowRun>()
    for (const run of runs) {
      if (run?.runId) byId.set(run.runId, run)
    }
    for (const run of Object.values(workflowRunsById ?? {})) {
      if (!run?.runId) continue
      const matchesSeat = !seatId || !run.seatId || run.seatId === seatId
      const matchesWorkspace = !workspaceId || !run.workspaceId || run.workspaceId === workspaceId
      if (!matchesSeat || !matchesWorkspace) continue
      const existing = byId.get(run.runId)
      if (!existing || workflowRunRecencyMs(run) >= workflowRunRecencyMs(existing)) {
        byId.set(run.runId, run)
      }
    }
    return [...byId.values()].sort((a, b) => workflowRunRecencyMs(b) - workflowRunRecencyMs(a))
  }, [runs, workflowRunsById, workflowRevision, seatId, workspaceId])

  if (!supported && !mergedRuns.length) return null
  if (!mergedRuns.length) return null

  return (
    <section className="inspector-card" aria-label="工作流步骤追溯">
      <header className="inspector-section-header">
        <h3>工作流步骤追溯</h3>
        <div className="bdtool-actions">
          <span className="count">{mergedRuns.length}</span>
          <IconButton label="刷新工作流追溯" disabled={loading || !active} onClick={() => setRefreshTick((v) => v + 1)}>
            <RefreshCw size={13} className={loading ? 'spin' : undefined} />
          </IconButton>
        </div>
      </header>
      <div className="bdtool-stack">
        {mergedRuns.map((run) => (
          <WorkflowPipeline
            key={run.runId}
            workbench={workbench}
            run={run}
            onUpdated={(updated) => {
              if (updated) {
                setRuns((prev) => prev.some((entry) => entry.runId === updated.runId)
                  ? prev.map((entry) => (entry.runId === updated.runId ? updated : entry))
                  : [updated, ...prev])
              } else {
                setRefreshTick((v) => v + 1)
              }
            }}
          />
        ))}
      </div>
    </section>
  )
}

export default function Inspector({ workbench, workspace, seat, visible, online, revision, width, close, tabRequest, onUnityStatus }: {
  workbench: Workbench; workspace?: WorkbenchWorkspace; seat?: WorkbenchSeatSession; target?: WorkbenchAgentTarget;
  visible: boolean; online: boolean; revision: number; width: number; close: () => void
  tabRequest?: { tab: InspectorTab; activityId?: string; nonce: number }
  onUnityStatus?: (status: BdtoolUnityStatus) => void
}) {
  const [tab, setTab] = useState<InspectorTab>('changes')
  const [focusedActivityId, setFocusedActivityId] = useState<string>()
  const id = useId()
  const active = visible && online
  const { isEnabled, externalInspectorTabs } = usePluginHost()
  const gitEnabled = isEnabled(PLUGIN_IDS.git)
  const unityEnabled = isEnabled(PLUGIN_IDS.unity)
  const formationEnabled = isEnabled(PLUGIN_IDS.formation)
  const workflowEnabled = isEnabled(PLUGIN_IDS.workflow)
  const attentionTotal = useStore(workbench.store, (state) => totalBadgeCounts(state).attentionTotal)
  const gitRevision = useStore(workbench.store, (state) => state.gitRevision ?? 0)
  const unityRevision = useStore(workbench.store, (state) => state.unityRevision ?? 0)
  const showSubagentsTab = formationEnabled || workflowEnabled || attentionTotal > 0 || tabRequest?.tab === 'subagents'

  const visibleTabs: Array<{ id: InspectorTab; label: string }> = [
    ...(gitEnabled ? [{ id: 'changes' as const, label: '变更' }] : []),
    ...(unityEnabled ? [{ id: 'unity' as const, label: 'Unity' }] : []),
    ...(showSubagentsTab ? [{ id: 'subagents' as const, label: '工作视察' }] : []),
    ...externalInspectorTabs.map((ext) => ({ id: `ext:${ext.pluginId}:${ext.id}` as InspectorTab, label: ext.title })),
  ]
  const currentTab: InspectorTab = visibleTabs.some((t) => t.id === tab) ? tab : (visibleTabs[0]?.id ?? 'changes')

  useEffect(() => {
    if (!tabRequest) return
    setTab(tabRequest.tab)
    if (tabRequest.activityId) setFocusedActivityId(tabRequest.activityId)
  }, [tabRequest])
  return <aside id="workbench-inspector" className="git-panel inspector" style={paneStyle('inspectorWidth', width)} aria-label="会话检视" hidden={!visible}>
    <header className="panel-header inspector-tabs-header">
      <div className="inspector-tabs" role="tablist" aria-label="检视分类" onKeyDown={(event) => {
        if (event.key !== 'ArrowLeft' && event.key !== 'ArrowRight') return
        event.preventDefault()
        const keys = visibleTabs.map((t) => t.id)
        if (!keys.length) return
        const next = keys[(keys.indexOf(currentTab) + keys.length + (event.key === 'ArrowRight' ? 1 : -1)) % keys.length]
        setTab(next)
        document.getElementById(`${id}-${next}-tab`)?.focus()
      }}>
        {visibleTabs.map(({ id: key, label }) => <button type="button" role="tab" key={key} id={`${id}-${key}-tab`}
          aria-selected={currentTab === key} aria-controls={`${id}-${key}`} tabIndex={currentTab === key ? 0 : -1} onClick={() => setTab(key)}>
          {label}
          {key === 'subagents' && attentionTotal > 0 && <RedDotBadge count={attentionTotal} tone="red" />}
        </button>)}
      </div>
      <IconButton label="关闭检视面板" onClick={close}><PanelRightClose size={16} /></IconButton>
    </header>
    {gitEnabled && <div className="inspector-scroll" role="tabpanel" id={`${id}-changes`} aria-labelledby={`${id}-changes-tab`} hidden={currentTab !== 'changes'}>
      <GitPanel workbench={workbench} workspaceId={workspace?.id ?? ''} active={active} revision={revision + gitRevision} />
      <ShadowPatchesPanel workbench={workbench} workspaceId={workspace?.id ?? ''} active={active && currentTab === 'changes'} revision={revision} />
    </div>}
    {unityEnabled && <div className="inspector-scroll" role="tabpanel" id={`${id}-unity`} aria-labelledby={`${id}-unity-tab`} hidden={currentTab !== 'unity'}>
      <UnityPanel workbench={workbench} seatId={seat?.id} workspaceId={workspace?.id} active={active && currentTab === 'unity'} unityRevision={unityRevision} onStatusLoaded={onUnityStatus} />
    </div>}
    {externalInspectorTabs.map((ext) => {
      const extKey: InspectorTab = `ext:${ext.pluginId}:${ext.id}`
      return (
        <div key={extKey} className="inspector-scroll" role="tabpanel" id={`${id}-${extKey}`} aria-labelledby={`${id}-${extKey}-tab`} hidden={currentTab !== extKey}>
          <section className="inspector-card bdtool-plugin-frame-card">
            <header className="inspector-section-header">
              <h3>{ext.title}</h3>
              <span className="bdtool-badge">{ext.pluginName}</span>
            </header>
            <iframe
              className="bdtool-plugin-iframe"
              title={`${ext.pluginName} - ${ext.title}`}
              sandbox="allow-scripts"
              src={pluginApi.externalUiUrl(ext.pluginId, ext.entryHtml, workspace?.id)}
            />
          </section>
        </div>
      )
    })}
    {showSubagentsTab && <div className="inspector-scroll" role="tabpanel" id={`${id}-subagents`} aria-labelledby={`${id}-subagents-tab`} hidden={currentTab !== 'subagents'}>
      <header className="inspector-section-header"><h3>历史审核与操作员兜底</h3></header>
      <WorkflowTracePanel workbench={workbench} seatId={seat?.id ?? ''} workspaceId={workspace?.id ?? ''} active={active && currentTab === 'subagents'} revision={revision} />
      {active && currentTab === 'subagents' && seat && <BatchHandoffs key={`handoffs:${seat.id}`} workbench={workbench} seatId={seat.id} />}
      <SeatSubagents key={seat?.id} workbench={workbench} seatId={seat?.id ?? ''} active={active && currentTab === 'subagents'} revision={revision} onJumpActivity={(actId) => {
        setFocusedActivityId(actId)
        setTab('subagents')
      }} />
      {unityEnabled && (
        <div className="bdtool-mt">
          <ActivityArtifactsPanel workspaceId={workspace?.id} active={active && currentTab === 'subagents'} focusedActivityId={focusedActivityId} />
        </div>
      )}
    </div>}
  </aside>
}
