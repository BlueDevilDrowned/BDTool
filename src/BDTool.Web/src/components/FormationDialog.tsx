import { useEffect, useState } from 'react'
import type { FormEvent } from 'react'
import { useStore } from 'zustand'
import { Archive, ArchiveRestore, ArrowLeft, FolderOpen, Network, Pause, Pencil, Play, Users } from 'lucide-react'
import type {
  WorkbenchAgentTarget, WorkbenchCreateFormationResponse, WorkbenchFormationActionRequest,
  WorkbenchFormationSummary, WorkbenchWorkspace,
} from '../types/workbench'
import { ApiError, errorText } from '../lib/api'
import type { Workbench } from '../store/workbenchStore'
import { AgentMark, Dialog, ErrorLine } from './ui'
import { StyledSelect } from './StyledSelect'
import {
  FormationSeats, formationMembers, formationRoles, formationUpdateMembers, newFormationSeat, seatsFromFormationMembers,
} from './FormationSeats'
import type { FormationSeat } from './FormationSeats'

type FormationAction = WorkbenchFormationActionRequest['action']

function runLabel(run: WorkbenchFormationSummary) {
  if (run.archived) return '已归档'
  if (run.state === 'paused') return '已暂停'
  if (run.state === 'completed') return '已完成'
  if (run.status === 'blocked') return '待处理'
  return run.setupOnly ? '待启动' : '进行中'
}

export function FormationDialog({ workbench, workspaceId, workspaces, targets, close, initialEditRunId }: {
  workbench: Workbench; workspaceId: string; workspaces: WorkbenchWorkspace[]; targets: WorkbenchAgentTarget[]; close: () => void; initialEditRunId?: string
}) {
  const formations = useStore(workbench.store, (state) => state.formations)
  const groups = useStore(workbench.store, (state) => state.groups)
  const [mode, setMode] = useState<'new' | 'existing'>(initialEditRunId ? 'existing' : 'new')
  const [project, setProject] = useState(workspaceId || workspaces[0]?.id || '')
  const pendingKey = `bdtool.formation.pending:${project}`
  const [pending, setPending] = useState(() => localStorage.getItem(pendingKey))
  useEffect(() => setPending(localStorage.getItem(pendingKey)), [pendingKey])
  const [templateId, setTemplateId] = useState('')
  const [presetId, setPresetId] = useState('')
  const [configured, setConfigured] = useState<{ presetId: string; rows: FormationSeat[] }>()
  const [editingRunId, setEditingRunId] = useState(initialEditRunId || '')
  const [editTheme, setEditTheme] = useState('')
  const [editRows, setEditRows] = useState<FormationSeat[]>([])
  const [editLoadedRunId, setEditLoadedRunId] = useState('')
  const [busy, setBusy] = useState(false)
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState('')
  const [confirmArchive, setConfirmArchive] = useState('')
  const [recentArchives, setRecentArchives] = useState<WorkbenchFormationSummary[]>([])
  const presets = formations?.presets ?? []
  const templates = formations?.templates ?? []
  const preset = presets.find((entry) => entry.id === presetId) ?? presets[0]
  const rows = preset ? configured?.presetId === preset.id ? configured.rows
    : (preset.roles ?? []).map((role, index) => newFormationSeat(role, targets, `${preset.id}:${index}`)) : []
  const members = formationMembers(rows, targets)
  const listedRuns = formations?.runs ?? []
  const runs = [...listedRuns, ...recentArchives.filter((run) => !listedRuns.some((entry) => entry.runId === run.runId))]
  const linkedArchives = groups.flatMap((group) => group.archived && group.formationRunId && !runs.some((run) => run.runId === group.formationRunId)
    ? [{ runId: group.formationRunId, title: group.title }] : [])

  useEffect(() => {
    let live = true
    void workbench.refreshFormations().catch((failure: unknown) => { if (live) setError(errorText(failure)) })
      .finally(() => { if (live) setLoading(false) })
    return () => { live = false }
  }, [workbench])

  useEffect(() => {
    if (!editingRunId || editLoadedRunId === editingRunId) return
    const targetRun = runs.find((entry) => entry.runId === editingRunId)
    if (!targetRun) return
    setEditTheme(targetRun.theme || '')
    setEditRows(seatsFromFormationMembers(targetRun.members ?? [], targets))
    setEditLoadedRunId(editingRunId)
  }, [editingRunId, editLoadedRunId, runs, targets])

  function startEditing(run: WorkbenchFormationSummary) {
    setError('')
    setConfirmArchive('')
    setEditingRunId(run.runId)
    setEditTheme(run.theme || '')
    setEditRows(seatsFromFormationMembers(run.members ?? [], targets))
    setEditLoadedRunId(run.runId)
  }

  function saveEdit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (!editingRunId) return
    const updatedMembers = formationUpdateMembers(editRows, targets)
    if (!updatedMembers) {
      setError('请确保每个席位都选择了有效的 Agent')
      return
    }
    void runOperation(async () => {
      await workbench.api.updateFormation(editingRunId, {
        theme: editTheme.trim() || undefined,
        members: updatedMembers,
      })
      await workbench.refresh(undefined, undefined, true)
      setEditingRunId('')
      setEditLoadedRunId('')
    })
  }

  async function runOperation(operation: () => Promise<void>) {
    if (busy) return
    setBusy(true)
    setError('')
    try {
      await operation()
    } catch (failure) {
      setError(errorText(failure))
    } finally {
      setBusy(false)
    }
  }

  async function enter(result: WorkbenchCreateFormationResponse) {
    const memberId = result.formation.members.find((entry) => entry.role === 'coordinator')?.id
    const seat = result.seats.find((entry) => !entry.archived && memberId && entry.formationMemberId === memberId)
      ?? result.seats.find((entry) => !entry.archived && entry.owner === 'workbench')
    await workbench.refresh(result.group.workspaceId, seat?.id, true)
    if (result.startupError) {
      if (seat && result.formation.requirement)
        workbench.editDraft(seat.id, (draft) => ({ ...draft, prompt: draft.prompt || result.formation.requirement! }))
      workbench.reportError(result.startupError)
    }
    close()
  }

  function create(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (!project || (!templateId && !members)) return
    const data = new FormData(event.currentTarget)
    void runOperation(async () => {
      const theme = String(data.get('theme')).trim() || undefined
      const requirement = String(data.get('requirement')).trim() || undefined
      const requestId = crypto.randomUUID()
      const existingRequest = localStorage.getItem(pendingKey)
      if (existingRequest) {
        setPending(existingRequest)
        throw new Error('请先回查上一次创建请求')
      }
      localStorage.setItem(pendingKey, requestId)
      setPending(requestId)
      let result: WorkbenchCreateFormationResponse
      try {
        result = await workbench.api.createFormation({ workspaceId: project, requestId, theme, requirement,
          ...(templateId ? { templateId } : { members }),
        })
      } catch (failure) {
        if (failure instanceof ApiError && failure.status === 400) {
          clearPending(requestId)
          throw failure
        }
        await recover(requestId)
        return
      }
      await enter(result)
      clearPending(requestId)
    })
  }

  function clearPending(requestId: string) {
    if (localStorage.getItem(pendingKey) === requestId) localStorage.removeItem(pendingKey)
    setPending(localStorage.getItem(pendingKey))
  }

  async function recover(requestId: string) {
    let found
    try {
      found = await workbench.api.formationByRequest(project, requestId)
    } catch (failure) {
      if (failure instanceof ApiError && failure.status === 404)
        throw new Error(`尚未找到请求 ${requestId} 的创建回执；可稍后再次回查。`)
      throw failure
    }
    if (!found.result) throw new Error(`编队 ${found.runId} 已落盘，尚未确认全部席位绑定；请稍后回查。`)
    await enter(found.result)
    clearPending(requestId)
    workbench.reportError('已找回编队与席位；如原请求包含需求，请在统筹会话核对启动状态。')
  }

  function changeRun(runId: string, action: FormationAction) {
    void runOperation(async () => {
      const updated = await workbench.api.formationAction(runId, action)
      setRecentArchives((entries) => [...entries.filter((item) => item.runId !== runId), ...(updated.archived ? [updated] : [])])
      setConfirmArchive('')
      await workbench.refresh(undefined, undefined, true)
    })
  }

  return <Dialog title="编队" className="formation-dialog" close={busy ? () => {} : close}>
    <div className="formation-dialog-body">
      <div className="formation-tabs segmented" aria-label="编队操作">
        <button type="button" disabled={busy} aria-pressed={mode === 'new'} onClick={() => setMode('new')}><Network size={15} />新建编队</button>
        <button type="button" disabled={busy} aria-pressed={mode === 'existing'} onClick={() => setMode('existing')}><Users size={15} />已有编队</button>
      </div>
      <div className="dialog-form formation-form">
        <label>工作区<StyledSelect aria-label="工作区" value={project} disabled={busy || !workspaces.length} onChange={setProject}>
          {!workspaces.length && <option value="">请先添加工作区</option>}
          {workspaces.map((workspace) => <option key={workspace.id} value={workspace.id}>{workspace.name}</option>)}
        </StyledSelect></label>
        {loading && !formations && <p className="muted" role="status">正在读取编队…</p>}
        <ErrorLine>{error}</ErrorLine>
        {mode === 'new' && pending && <div>
          <p>上一次创建结果待确认：{pending}</p>
          <button disabled={busy} onClick={() => void runOperation(() => recover(pending))}>回查原请求</button>
          <button disabled={busy} onClick={() => { if (window.confirm('原编队可能仍在创建。放弃跟踪并允许新建其他编队？')) clearPending(pending) }}>放弃跟踪</button>
        </div>}
        {mode === 'new' && !pending && formations && <form onSubmit={create}>
          <fieldset disabled={busy}>
            <label>主题<input name="theme" placeholder="可选" /></label>
            <label>模板<StyledSelect aria-label="模板" value={templateId} onChange={setTemplateId}>
              <option value="">使用预设</option>
              {templates.map((template) => <option key={template.id} value={template.id}>{template.name} · {template.memberCount} 席</option>)}
            </StyledSelect></label>
            {!templateId && <>
              <div className="formation-presets" aria-label="编队预设">
                {presets.map((entry) => <label key={entry.id} className={`preset-card ${preset?.id === entry.id ? 'selected' : ''}`}>
                  <input type="radio" name="preset" value={entry.id} checked={preset?.id === entry.id} onChange={() => { setPresetId(entry.id); setConfigured(undefined) }} />
                  <strong>{entry.name}</strong><span>{entry.description}</span>
                  <span className="preset-roles">{(entry.roles ?? []).map((role, index) => <span key={`${role}:${index}`}>{formationRoles[role]}</span>)}</span>
                </label>)}
              </div>
              {preset && <FormationSeats rows={rows} targets={targets} update={(next) => setConfigured({ presetId: preset.id, rows: next })} />}
            </>}
            {templateId && <p className="muted">统筹实例与模型沿用模板配置</p>}
            <label>需求<textarea name="requirement" rows={3} placeholder="填写后自动发给统筹，留空只创建席位" /></label>
          </fieldset>
          <div className="dialog-footer"><button className="primary-button" disabled={busy || !project || (!templateId && !members)}>{busy ? '创建中…' : '创建编队'}</button></div>
        </form>}
        {mode === 'existing' && (editingRunId ? (
          <form className="formation-edit-form" onSubmit={saveEdit}>
            <div className="formation-edit-bar">
              <button type="button" className="text-button" disabled={busy} onClick={() => { setEditingRunId(''); setEditLoadedRunId(''); setError('') }}>
                <ArrowLeft size={14} />返回编队列表
              </button>
              <span className="muted">编辑编队与成员配置</span>
            </div>
            <fieldset disabled={busy}>
              <label>编队主题<input type="text" aria-label="编队主题" value={editTheme} onChange={(event) => setEditTheme(event.target.value)} required /></label>
              <FormationSeats rows={editRows} targets={targets} update={setEditRows} editableNames />
            </fieldset>
            <div className="dialog-footer">
              <button type="button" className="secondary-button" disabled={busy} onClick={() => { setEditingRunId(''); setEditLoadedRunId('') }}>取消</button>
              <button type="submit" className="primary-button" disabled={busy || !editRows.length}>{busy ? '保存中…' : '保存编队配置'}</button>
            </div>
          </form>
        ) : <div className="formation-runs">
          {formations && !runs.length && !linkedArchives.length && <p className="muted">暂无可挂载编队</p>}
          {runs.map((run) => <article className="formation-run" key={run.runId}>
            <header><span className="formation-run-icon"><Network size={17} /></span><h3>{run.theme || '未命名编队'}</h3>
              <span className={`run-state ${run.status === 'blocked' ? 'attention' : ''}`}>{runLabel(run)}</span></header>
            <div className="formation-members"><div className="formation-avatars">
              {(run.members ?? []).map((member) => <AgentMark key={member.id} provider={member.provider} name={`${formationRoles[member.role]} · ${member.displayName}`}
                target={targets.find((target) => target.instanceId === member.instanceId && target.provider === member.provider)} />)}
            </div><span>{run.memberCount} 位成员 · {run.runningCount} 运行中</span></div>
            {confirmArchive === run.runId ? <div className="formation-run-actions">
              <span>归档编队及关联原生会话</span><button type="button" className="secondary-button" onClick={() => setConfirmArchive('')}>取消</button>
              <button type="button" className="danger-button" disabled={busy} onClick={() => changeRun(run.runId, 'archive')}>确认归档</button>
            </div> : <div className="formation-run-actions">
              <button type="button" className="secondary-button" disabled={busy || run.archived || !project} onClick={() => void runOperation(async () => enter(await workbench.api.attachFormation(run.runId, project)))}>
                <FolderOpen size={14} />{run.groupId ? '打开编队' : '挂载到工作区'}
              </button>
              {!run.archived && <button type="button" className="secondary-button" disabled={busy} onClick={() => startEditing(run)}>
                <Pencil size={14} />编辑
              </button>}
              {run.state !== 'completed' && !run.archived && <button type="button" className="secondary-button" disabled={busy} onClick={() => changeRun(run.runId, run.state === 'paused' ? 'resume' : 'pause')}>
                {run.state === 'paused' ? <><Play size={14} />恢复</> : <><Pause size={14} />暂停</>}
              </button>}
              {!run.archived && <button type="button" className="secondary-button" disabled={busy} onClick={() => setConfirmArchive(run.runId)}><Archive size={14} />归档</button>}
              {run.archived && <button type="button" className="secondary-button" disabled={busy} onClick={() => changeRun(run.runId, 'unarchive')}><ArchiveRestore size={14} />取消归档</button>}
            </div>}
          </article>)}
          {linkedArchives.map((run) => <article className="formation-run" key={run.runId}>
            <header><span className="formation-run-icon"><Archive size={17} /></span><h3>{run.title}</h3><span className="run-state">已归档</span></header>
            <div className="formation-run-actions"><button type="button" className="secondary-button" disabled={busy} onClick={() => changeRun(run.runId, 'unarchive')}>
              <ArchiveRestore size={14} />取消归档
            </button></div>
          </article>)}
        </div>)}
      </div>
    </div>
  </Dialog>
}
