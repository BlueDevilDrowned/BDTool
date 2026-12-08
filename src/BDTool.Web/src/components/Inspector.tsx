import { memo, useCallback, useEffect, useId, useState } from 'react'
import { useStore } from 'zustand'
import { Download, PanelRightClose, Pencil, RefreshCw } from 'lucide-react'
import type {
  WorkbenchAgentTarget, WorkbenchSeatSession, WorkbenchSeatSubagentCard, WorkbenchSeatSubagentsResponse, WorkbenchShadowPatch, WorkbenchTranscriptItem, WorkbenchWorkspace,
} from '../types/workbench'
import { formatModelSelectionLabel } from '../lib/bdtoolApi'
import { totalBadgeCounts } from '../store/workbenchStore'
import type { Workbench } from '../store/workbenchStore'
import { errorText } from '../lib/api'
import { relativeTime } from '../lib/time'
import { AgentMark, ErrorLine, IconButton } from './ui'
import { RedDotBadge } from './NotificationCenter'
import { paneStyle } from './PaneResize'
import { SubagentContextDrawer } from './SubagentContextDrawer'
import { permissionLabels } from './PermissionPicker'
import GitPanel from './GitPanel'
import { ContextMeter } from './ContextMeter'
import { UnityPanel } from './UnityPanel'
import { OperationsPanel } from './OperationsPanel'
import { ActivityArtifactsPanel } from './ActivityArtifactsPanel'
import { PreviewPanel } from './PreviewPanel'
import type { PreviewTarget } from './PreviewPanel'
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
    card.model ? formatModelSelectionLabel(card.model) : '',
    card.stage,
    leaseCount > 0 ? `租约 ${leaseCount}` : '',
    changedCount > 0 ? `改动 ${changedCount}` : '',
    (card.messageCount ?? 0) > 0 ? `${card.messageCount} 消息` : '',
  ].filter(Boolean)
  return <button type="button" className={`subagent-header subagent-${card.state}`} aria-label={card.title} aria-haspopup="dialog" onClick={() => open(card)}>
    <AgentMark avatarUrl={card.avatarUrl} provider={card.provider} name={card.agentName} />
    <strong className="truncate" title={card.title}>{card.title}
      {card.progressNow && (card.state === 'running' || card.state === 'attention') &&
        <small className="subagent-action truncate" title={card.progressNow}>{card.progressNow}</small>}
      {metaBits.length > 0 && (leaseCount > 0 || changedCount > 0 || !!card.model || (card.messageCount ?? 0) > 0) &&
        <small className="subagent-action truncate">{metaBits.join(' · ')}</small>}
    </strong>
    <RedDotBadge count={card.attentionCount ?? (card.state === 'attention' ? 1 : 0)} tone="red" pulse={card.state === 'attention'} />
    {card.state === 'running' ? <Elapsed startedAt={card.startedAt} /> :
      <time dateTime={card.updatedAt} title={card.updatedAt}>{relativeTime(card.updatedAt)}</time>}
  </button>
})

function SubagentGroup({ label, cards, open, empty }: {
  label: string; cards: WorkbenchSeatSubagentCard[]; open: (card: WorkbenchSeatSubagentCard) => void; empty?: string
}) {
  if (!cards.length && empty === undefined) return null
  return <section className="subagent-group" aria-label={label}>
    <h4>{label} · {cards.length}</h4>
    {cards.length ? <div className="subagent-list">{cards.map((card) => <SubagentCard key={card.id} card={card} open={open} />)}</div>
      : empty && <p className="subagent-empty">{empty}</p>}
  </section>
}

function SeatSubagents({ workbench, seatId, active, revision, onJumpActivity }: {
  workbench: Workbench; seatId: string; active: boolean; revision: number; onJumpActivity?: (activityId: string) => void
}) {
  const [result, setResult] = useState<WorkbenchSeatSubagentsResponse>()
  const [failure, setFailure] = useState<{ seatId: string; detail: string }>()
  const [selected, setSelected] = useState<WorkbenchSeatSubagentCard>()
  const [refreshTick, setRefreshTick] = useState(0)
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
    const matchedCard = visible?.cards.find((c) => c.seatId === targetId || c.id === `formation:${targetId}` || c.role === targetId)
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
        <h3>子智能体{visible?.formationObjective ? ` · ${visible.formationObjective}` : ''}</h3>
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
      {visible ? <>
        <SubagentGroup open={setSelected} label="已开启" empty="没有已开启的子代理" cards={visible.cards.filter((card) => card.state === 'running')} />
        <SubagentGroup open={setSelected} label="完成" empty="" cards={visible.cards.filter((card) => card.state === 'completed')} />
        <SubagentGroup open={setSelected} label="编队成员" cards={visible.cards.filter((card) => card.state === 'idle')} />
        <SubagentGroup open={setSelected} label="异常与待核对" cards={visible.cards.filter((card) => card.state === 'failed' || card.state === 'attention')} />
      </> : <p className="panel-empty" title={error}>{!seatId ? '选择会话后查看子智能体' : !active ? '等待网关连接' : error ? '暂时无法读取子智能体' : '正在读取会话活动…'}</p>}
      {selected && active && <SubagentContextDrawer key={selected.id} workbench={workbench} seatId={seatId}
        formationRunId={visible?.formationRunId}
        onUpdated={() => setRefreshTick((value) => value + 1)}
        card={visible?.cards.find(card => card.id === selected.id) ?? selected} close={() => setSelected(undefined)} />}
    </section>

    {!!trace.length && (
      <section className="inspector-card" aria-label="AI 间协作轨迹">
        <header className="inspector-section-header">
          <h3>AI 间协作轨迹 (Trace)</h3>
          <span className="count">{trace.length}</span>
        </header>
        <ol className="formation-trace-list">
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
        </ol>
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
              <div className="truncate">
                <strong className="mono truncate">{lease.relativePath}</strong>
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

export type InspectorTab = 'changes' | 'preview' | 'unity' | 'operations' | 'activity' | 'subagents' | 'session' | `ext:${string}`

function formatSessionMarkdown(seat: WorkbenchSeatSession, items: WorkbenchTranscriptItem[]) {
  const lines: string[] = [
    `# ${seat.title || '会话记录'}`,
    '',
    `- 会话 ID: \`${seat.id}\``,
    `- 提供方: ${seat.provider}`,
    `- 模型: ${seat.model || '默认'}`,
    `- 更新时间: ${seat.updatedAt}`,
    '',
    '---',
    '',
  ]
  for (const entry of items) {
    if (entry.kind === 'userMessage') {
      lines.push(`## 用户 (${entry.updatedAt})`, '', entry.text || '', '')
    } else if (entry.kind === 'assistantMessage') {
      lines.push(`## 助手 (${entry.updatedAt})`, '', entry.text || '', '')
    } else if (entry.kind === 'toolCall') {
      const name = entry.tool?.name || entry.text || '工具调用'
      lines.push(`### 工具: ${name}`)
      if (entry.tool?.inputJson) lines.push('', '```json', entry.tool.inputJson, '```')
      if (entry.tool?.outputText) lines.push('', '```text', entry.tool.outputText, '```')
      lines.push('')
    } else if (entry.kind === 'reasoning' && entry.text) {
      lines.push(`> 思考: ${entry.text.replace(/\n/g, '\n> ')}`, '')
    } else if (entry.kind === 'systemNotice' && entry.text) {
      lines.push(`> 系统提示: ${entry.text}`, '')
    }
  }
  return lines.join('\n')
}

function SessionInfo({ workbench, seat, target }: { workbench: Workbench; seat: WorkbenchSeatSession; target?: WorkbenchAgentTarget }) {
  const items = useStore(workbench.store, (state) => state.transcripts[seat.id]?.items)
  const turns = new Set(items?.flatMap((item) => item.turnId ? [item.turnId] : [])).size

  function exportMarkdown() {
    const content = formatSessionMarkdown(seat, items ?? [])
    const blob = new Blob([content], { type: 'text/markdown;charset=utf-8' })
    if (typeof URL.createObjectURL !== 'function') return
    const url = URL.createObjectURL(blob)
    const safeTitle = (seat.title || 'session').replace(/[\\/:*?"<>|]/g, '_').trim() || 'session'
    const anchor = document.createElement('a')
    anchor.href = url
    anchor.download = `${safeTitle}.md`
    document.body.appendChild(anchor)
    anchor.click()
    anchor.remove()
    setTimeout(() => URL.revokeObjectURL?.(url), 1_000)
  }

  return <section className="inspector-card" aria-label="会话信息">
    <header className="inspector-section-header"><h3>会话信息</h3>
      <span className={`session-state ${seat.running ? 'running' : ''}`}>{seat.running ? '运行中' : '空闲'}</span></header>
    <dl className="inspector-source">
      <div><dt>模型</dt><dd className="mono">{seat.model || target?.defaultModel || '默认'}</dd></div>
      {seat.thinking && <div><dt>思考</dt><dd className="mono">{seat.thinking}</dd></div>}
      {seat.permissionMode && <div><dt>权限</dt><dd>{permissionLabels[seat.permissionMode]}</dd></div>}
      <div><dt>轮次</dt><dd>{turns}</dd></div>
      <div><dt>消息</dt><dd>{items?.length ?? 0}</dd></div>
      <div><dt>更新</dt><dd><time dateTime={seat.updatedAt}>{relativeTime(seat.updatedAt)}</time></dd></div>
    </dl>
    <div className="session-info-actions">
      <button type="button" className="secondary-button session-export-button" onClick={exportMarkdown}>
        <Download size={13} />导出 Markdown
      </button>
    </div>
  </section>
}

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

export default function Inspector({ workbench, workspace, seat, target, visible, online, revision, width, close, tabRequest, previewRequest, onUnityStatus }: {
  workbench: Workbench; workspace?: WorkbenchWorkspace; seat?: WorkbenchSeatSession; target?: WorkbenchAgentTarget;
  visible: boolean; online: boolean; revision: number; width: number; close: () => void
  tabRequest?: { tab: InspectorTab; activityId?: string; nonce: number }
  previewRequest?: PreviewTarget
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
  const attentionTotal = useStore(workbench.store, (state) => totalBadgeCounts(state).attentionTotal)
  const gitRevision = useStore(workbench.store, (state) => state.gitRevision ?? 0)
  const showSubagentsTab = formationEnabled || attentionTotal > 0

  const visibleTabs: Array<{ id: InspectorTab; label: string }> = [
    ...(gitEnabled ? [{ id: 'changes' as const, label: '变更' }] : []),
    { id: 'preview', label: '预览' },
    ...(unityEnabled ? [
      { id: 'unity' as const, label: 'Unity' },
      { id: 'operations' as const, label: '操作' },
      { id: 'activity' as const, label: '活动' },
    ] : []),
    ...externalInspectorTabs.map((ext) => ({ id: `ext:${ext.pluginId}:${ext.id}` as InspectorTab, label: ext.title })),
    ...(showSubagentsTab ? [{ id: 'subagents' as const, label: '子智能体' }] : []),
    { id: 'session', label: '会话' },
  ]
  const currentTab: InspectorTab = visibleTabs.some((t) => t.id === tab) ? tab : (visibleTabs[0]?.id ?? 'session')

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
    <ContextMeter key={JSON.stringify([seat?.id, seat?.externalSessionId])} workbench={workbench} seat={seat} active={active} />
    {gitEnabled && <div className="inspector-scroll" role="tabpanel" id={`${id}-changes`} aria-labelledby={`${id}-changes-tab`} hidden={currentTab !== 'changes'}>
      <GitPanel workbench={workbench} workspaceId={workspace?.id ?? ''} active={active} revision={revision + gitRevision} />
      <ShadowPatchesPanel workbench={workbench} workspaceId={workspace?.id ?? ''} active={active && currentTab === 'changes'} revision={revision} />
    </div>}
    <div className="inspector-scroll" role="tabpanel" id={`${id}-preview`} aria-labelledby={`${id}-preview-tab`} hidden={currentTab !== 'preview'}>
      <PreviewPanel seatId={seat?.id} target={previewRequest} api={workbench.api} />
    </div>
    {unityEnabled && <div className="inspector-scroll" role="tabpanel" id={`${id}-unity`} aria-labelledby={`${id}-unity-tab`} hidden={currentTab !== 'unity'}>
      <UnityPanel workspaceId={workspace?.id} active={active && currentTab === 'unity'} onStatusLoaded={onUnityStatus} />
    </div>}
    {unityEnabled && <div className="inspector-scroll" role="tabpanel" id={`${id}-operations`} aria-labelledby={`${id}-operations-tab`} hidden={currentTab !== 'operations'}>
      <OperationsPanel workspaceId={workspace?.id} active={active && currentTab === 'operations'} onJumpActivity={(actId) => {
        setFocusedActivityId(actId)
        setTab('activity')
      }} />
    </div>}
    {unityEnabled && <div className="inspector-scroll" role="tabpanel" id={`${id}-activity`} aria-labelledby={`${id}-activity-tab`} hidden={currentTab !== 'activity'}>
      <ActivityArtifactsPanel workspaceId={workspace?.id} active={active && currentTab === 'activity'} focusedActivityId={focusedActivityId} />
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
      <SeatSubagents key={seat?.id} workbench={workbench} seatId={seat?.id ?? ''} active={active} revision={revision} onJumpActivity={(actId) => {
        setFocusedActivityId(actId)
        setTab('activity')
      }} />
    </div>}
    <div className="inspector-scroll" role="tabpanel" id={`${id}-session`} aria-labelledby={`${id}-session-tab`} hidden={currentTab !== 'session'}>
      {seat && <SessionInfo workbench={workbench} seat={seat} target={target} />}
      <section className="inspector-card" aria-label="来源">
        <header className="inspector-section-header"><h3>来源</h3></header>
        {workspace ? <dl className="inspector-source">
          <div><dt>工作区</dt><dd>{workspace.name}</dd></div>
          <div><dt>目录</dt><dd className="mono" title={workspace.rootPath}>{workspace.rootPath}</dd></div>
          {seat && <div><dt>Agent</dt><dd><AgentMark target={target} provider={seat.provider} />{target?.displayName ?? seat.provider}</dd></div>}
        </dl> : <p className="panel-empty">选择工作区后查看来源</p>}
      </section>
    </div>
  </aside>
}
