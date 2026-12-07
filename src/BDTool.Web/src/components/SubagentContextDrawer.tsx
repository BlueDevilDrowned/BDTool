import { useEffect, useId, useMemo, useRef, useState } from 'react'
import type { FormEvent } from 'react'
import { useStore } from 'zustand'
import { useShallow } from 'zustand/react/shallow'
import { ArrowUp, ArrowUpRight, Check, Pencil, RefreshCw, Square, X } from 'lucide-react'
import type {
  WorkbenchFormationRole, WorkbenchPermissionMode, WorkbenchSeatSubagentCard, WorkbenchSubagentContextResponse,
} from '../types/workbench'
import { errorText } from '../lib/api'
import { formatModelSelectionLabel } from '../lib/bdtoolApi'
import { allowedThinking, defaultThinkingForModel } from '../lib/modelThinking'
import type { Workbench } from '../store/workbenchStore'
import { TranscriptRow } from './Chat'
import { formationRoles } from './FormationSeats'
import { Markdown } from './Markdown'
import { permissionLabels } from './PermissionPicker'
import { StyledSelect } from './StyledSelect'
import { AgentMark, ErrorLine, IconButton } from './ui'

const states = { running: '运行中', completed: '已完成', failed: '失败', attention: '待核对', idle: '空闲' }
const sources = { native: '原生', relay: 'Relay', formation: '编队' }
const editableRoles: WorkbenchFormationRole[] = ['coordinator', 'executor', 'reviewer', 'outsider', 'learner']

export function SubagentContextDrawer({ workbench, seatId, card, formationRunId, onUpdated, close }: {
  workbench: Workbench
  seatId: string
  card: WorkbenchSeatSubagentCard
  formationRunId?: string | null
  onUpdated?: () => void
  close: () => void
}) {
  const dialog = useRef<HTMLDialogElement>(null)
  const messagesEnd = useRef<HTMLDivElement>(null)
  const heading = useId()
  const { targets, seats, transcripts, connection, bootstrapReady, bootstrapError } = useStore(workbench.store, useShallow((state) => ({
    targets: state.targets,
    seats: state.seats,
    transcripts: state.transcripts,
    connection: state.connection,
    bootstrapReady: state.bootstrapReady,
    bootstrapError: state.bootstrapError,
  })))
  const online = connection === 'online' && bootstrapReady && !bootstrapError

  const [context, setContext] = useState<WorkbenchSubagentContextResponse>()
  const [error, setError] = useState('')
  const [revision, setRevision] = useState(0)
  const [editing, setEditing] = useState(false)
  const [savingEdit, setSavingEdit] = useState(false)
  const [editError, setEditError] = useState('')
  const [prompt, setPrompt] = useState('')
  const [sending, setSending] = useState(false)
  const [sendError, setSendError] = useState('')

  const current = context?.card ?? card
  const linkedSeat = useMemo(
    () => (current.seatId ? seats.find((entry) => entry.id === current.seatId) : undefined),
    [seats, current.seatId],
  )
  const effectiveTarget = useMemo(() => {
    const provider = linkedSeat?.provider ?? current.provider
    const instanceId = linkedSeat?.instanceId ?? current.instanceId
    if (!provider && !instanceId) return undefined
    return targets.find((t) => (!provider || t.provider === provider) && (!instanceId || t.instanceId === instanceId))
      ?? targets.find((t) => t.instanceId === instanceId)
  }, [targets, linkedSeat, current.provider, current.instanceId])

  const storeTranscript = current.seatId ? transcripts[current.seatId] : undefined
  const items = storeTranscript?.ready && storeTranscript.items.length >= (context?.items.length ?? 0)
    ? storeTranscript.items
    : (context?.items ?? [])
  const fallback = context?.summary || current.outputPreview || current.detail
  const isRunning = linkedSeat?.running || current.state === 'running'
  const canEdit = current.source === 'formation' || !!current.seatId
  const canChat = current.source === 'formation' || !!current.seatId

  const [editTitle, setEditTitle] = useState(current.title)
  const [editRole, setEditRole] = useState<WorkbenchFormationRole>((current.role as WorkbenchFormationRole) || 'executor')
  const [editTargetKey, setEditTargetKey] = useState(effectiveTarget?.key ?? '')
  const [editModel, setEditModel] = useState(linkedSeat?.model ?? current.model ?? '')
  const [editThinking, setEditThinking] = useState(linkedSeat?.thinking ?? current.thinking ?? '')
  const [editPermission, setEditPermission] = useState<WorkbenchPermissionMode>(
    (linkedSeat?.permissionMode ?? current.permissionMode ?? 'auto'),
  )

  useEffect(() => {
    const panel = dialog.current
    panel?.showModal()
    return () => panel?.close()
  }, [])

  useEffect(() => {
    let live = true
    let timer: ReturnType<typeof setTimeout>
    async function load() {
      try {
        const next = await workbench.api.subagentContext(seatId, card.id)
        if (!live) return
        setContext(next)
        setError('')
        if (next.card.state === 'running') {
          timer = setTimeout(() => void load(), next.card.source === 'relay' ? 4_000 : 2_500)
        }
      } catch (failure) {
        if (live) setError(errorText(failure))
      }
    }
    void load()
    return () => { live = false; clearTimeout(timer) }
  }, [workbench, seatId, card.id, card.state, revision])

  function openEdit() {
    setEditTitle(linkedSeat?.title ?? current.title)
    setEditRole(((current.role as WorkbenchFormationRole) || 'executor'))
    setEditTargetKey(effectiveTarget?.key ?? targets[0]?.key ?? '')
    setEditModel(linkedSeat?.model ?? current.model ?? '')
    setEditThinking(linkedSeat?.thinking ?? current.thinking ?? '')
    setEditPermission(linkedSeat?.permissionMode ?? current.permissionMode ?? 'auto')
    setEditError('')
    setEditing(true)
  }

  async function saveEdit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (savingEdit) return
    setSavingEdit(true)
    setEditError('')
    try {
      const selectedTarget = targets.find((entry) => entry.key === editTargetKey)
      let targetSeatId = current.seatId
      if (!targetSeatId && current.source === 'formation') {
        const ensured = await workbench.api.ensureSubagentSession(seatId, current.id)
        targetSeatId = ensured.seat.id
      }

      if (formationRunId && (current.id || targetSeatId)) {
        const memberKey = targetSeatId ?? current.id
        await workbench.api.updateFormationMember(formationRunId, memberKey, {
          role: editRole,
          displayName: editTitle.trim() || current.title,
          provider: selectedTarget?.provider,
          instanceId: selectedTarget?.instanceId,
          model: editModel,
          effort: editThinking,
          permissionMode: editPermission,
        })
      } else if (targetSeatId) {
        await workbench.updateSeat(targetSeatId, {
          title: editTitle.trim() || current.title,
          provider: selectedTarget?.provider,
          instanceId: selectedTarget?.instanceId,
          model: editModel,
          thinking: editThinking,
          permissionMode: editPermission,
        })
      }
      await workbench.refresh(undefined, undefined, !!formationRunId)
      setEditing(false)
      setRevision((value) => value + 1)
      onUpdated?.()
    } catch (failure) {
      setEditError(errorText(failure))
    } finally {
      setSavingEdit(false)
    }
  }

  async function sendMessage(event?: FormEvent<HTMLFormElement>) {
    event?.preventDefault()
    const trimmed = prompt.trim()
    if (!trimmed || sending || !online) return
    setSending(true)
    setSendError('')
    try {
      if (current.seatId) {
        if (isRunning && effectiveTarget?.capabilities.supportsSteer) {
          await workbench.api.steer(current.seatId, {
            clientRequestId: crypto.randomUUID(),
            expectedTurnId: linkedSeat?.activeTurnId ?? '',
            prompt: trimmed,
          })
        } else {
          await workbench.api.send(current.seatId, {
            clientRequestId: crypto.randomUUID(),
            prompt: trimmed,
          })
        }
      } else {
        await workbench.api.sendSubagentMessage(seatId, current.id, {
          clientRequestId: crypto.randomUUID(),
          prompt: trimmed,
        })
        await workbench.refresh(undefined, undefined, true)
      }
      setPrompt('')
      setRevision((value) => value + 1)
      onUpdated?.()
      requestAnimationFrame(() => messagesEnd.current?.scrollIntoView?.({ behavior: 'smooth', block: 'end' }))
    } catch (failure) {
      setSendError(errorText(failure))
    } finally {
      setSending(false)
    }
  }

  async function cancelSubagent() {
    if (!current.seatId || !online) return
    try {
      await workbench.api.cancel(current.seatId)
      setRevision((value) => value + 1)
      onUpdated?.()
    } catch (failure) {
      setSendError(errorText(failure))
    }
  }

  async function jump() {
    let destSeatId = current.seatId
    if (!destSeatId && current.source === 'formation') {
      try {
        const ensured = await workbench.api.ensureSubagentSession(seatId, current.id)
        destSeatId = ensured.seat.id
        await workbench.refresh(undefined, destSeatId, true)
      } catch (failure) {
        setError(errorText(failure))
        return
      }
    }
    if (!destSeatId) return
    if (workbench.store.getState().seats.some((seat) => seat.id === destSeatId)) workbench.selectSeat(destSeatId)
    else void workbench.refresh(undefined, destSeatId)
    close()
  }

  const editTarget = targets.find((entry) => entry.key === editTargetKey)
  const editModelOptions = editTarget ? [...new Set(editTarget.modelList.filter((m) => m && m !== editTarget.defaultModel))] : []
  const editThinkingList = allowedThinking(editTarget, editModel)
  const editDefaultThinking = defaultThinkingForModel(editTarget, editModel)
  const displayModel = linkedSeat?.model || current.model || effectiveTarget?.defaultModel || ''
  const displayThinking = linkedSeat?.thinking || current.thinking || ''
  const displayPermission = linkedSeat?.permissionMode || current.permissionMode

  return (
    <dialog
      className="dialog subagent-drawer"
      ref={dialog}
      aria-labelledby={heading}
      onCancel={(event) => { event.preventDefault(); close() }}
      onClick={(event) => { if (event.target === event.currentTarget) close() }}
    >
      <header className="subagent-drawer-header">
        <AgentMark avatarUrl={current.avatarUrl} provider={linkedSeat?.provider ?? current.provider} name={current.agentName} />
        <div>
          <h2 id={heading}>{current.title}</h2>
          <div className="subagent-meta">
            <span>{current.agentName}</span>
            <span>{context?.sourceLabel ?? sources[current.source]}</span>
            <span className={`subagent-state ${isRunning ? 'running' : current.state}`}>
              {states[isRunning ? 'running' : current.state]}
            </span>
            {current.stage && current.stage !== states[current.state] && <span className="bdtool-badge">{current.stage}</span>}
          </div>
        </div>
        <div className="subagent-drawer-head-actions">
          <IconButton label="刷新子智能体信息" onClick={() => setRevision((value) => value + 1)}><RefreshCw size={15} /></IconButton>
          {canEdit && (
            <IconButton label={editing ? '取消编辑子智能体' : '编辑子智能体配置'} aria-pressed={editing} onClick={() => editing ? setEditing(false) : openEdit()}>
              <Pencil size={15} />
            </IconButton>
          )}
          <IconButton label="关闭子代理上下文" onClick={close}><X size={17} /></IconButton>
        </div>
      </header>

      <div className="subagent-drawer-content">
        <section className="subagent-info-grid" aria-label="子智能体详细信息">
          <div><span>角色</span><strong>{current.role ? (formationRoles[current.role as WorkbenchFormationRole] ?? current.role) : current.agentName}</strong></div>
          <div><span>实例</span><strong className="mono truncate">{effectiveTarget?.displayName || current.instanceId || current.provider || '默认'}</strong></div>
          <div><span>模型</span><strong className="mono truncate">{displayModel ? formatModelSelectionLabel(displayModel) : '实例默认'}</strong></div>
          <div><span>思考档位</span><strong className="mono">{displayThinking || '默认'}</strong></div>
          {displayPermission && <div><span>权限模式</span><strong>{permissionLabels[displayPermission]}</strong></div>}
          <div><span>对话统计</span><strong>{current.messageCount ?? items.length} 消息 · {current.toolCallCount ?? 0} 工具</strong></div>
        </section>

        {editing && (
          <form className="subagent-edit-form" onSubmit={(e) => void saveEdit(e)} aria-label="编辑子智能体配置">
            <fieldset disabled={savingEdit}>
              <label>席位名称<input type="text" value={editTitle} onChange={(e) => setEditTitle(e.target.value)} required /></label>
              {current.source === 'formation' && (
                <label>角色
                  <StyledSelect aria-label="子智能体角色" value={editRole} onChange={(val) => setEditRole(val as WorkbenchFormationRole)}>
                    {editableRoles.map((role) => <option key={role} value={role}>{formationRoles[role]}</option>)}
                  </StyledSelect>
                </label>
              )}
              <label>Agent 实例
                <StyledSelect aria-label="子智能体实例" value={editTargetKey} disabled={!!isRunning} onChange={(val) => { setEditTargetKey(val); setEditModel('') }}>
                  {!editTargetKey && <option value="">选择 Agent</option>}
                  {targets.map((entry) => <option key={entry.key} value={entry.key}>{entry.displayName}</option>)}
                </StyledSelect>
              </label>
              <div className="formation-field-grid">
                <label>模型
                  <StyledSelect aria-label="子智能体模型" value={editModel} onChange={setEditModel}>
                    <option value="">{editTarget?.defaultModel ? formatModelSelectionLabel(editTarget.defaultModel) : '实例默认'}</option>
                    {editModelOptions.map((model) => <option key={model} value={model}>{formatModelSelectionLabel(model)}</option>)}
                  </StyledSelect>
                </label>
                {!!editThinkingList.length && (
                  <label>思考档位
                    <StyledSelect aria-label="子智能体思考档位" value={editThinkingList.includes(editThinking) ? editThinking : ''} onChange={setEditThinking}>
                      <option value="">{editDefaultThinking && editThinkingList.includes(editDefaultThinking) ? editDefaultThinking : '默认档位'}</option>
                      {editThinkingList.map((effort) => <option key={effort} value={effort}>{effort}</option>)}
                    </StyledSelect>
                  </label>
                )}
                <label>权限模式
                  <StyledSelect aria-label="子智能体权限模式" value={editPermission} onChange={(val) => setEditPermission(val as WorkbenchPermissionMode)}>
                    {Object.entries(permissionLabels).map(([mode, label]) => <option key={mode} value={mode}>{label}</option>)}
                  </StyledSelect>
                </label>
              </div>
              <ErrorLine>{editError}</ErrorLine>
              <div className="subagent-edit-actions">
                <button type="button" className="secondary-button" onClick={() => setEditing(false)}>取消</button>
                <button type="submit" className="primary-button" disabled={savingEdit}><Check size={14} />{savingEdit ? '保存中…' : '保存配置'}</button>
              </div>
            </fieldset>
          </form>
        )}

        {(current.taskTitle || current.taskDescription || (current.heldLeases?.length ?? 0) > 0 || (current.changedPaths?.length ?? 0) > 0 || current.lastError) && (
          <section className="subagent-stage18-meta">
            {current.taskTitle && <p><strong>关联任务：</strong>{current.taskTitle} {current.taskState && <code>{current.taskState}</code>}</p>}
            {current.taskDescription && <p className="subagent-task-desc"><strong>任务说明：</strong>{current.taskDescription}</p>}
            {!!current.heldLeases?.length && <p><strong>写租约：</strong>{current.heldLeases.map((p) => <code key={p} className="lease-chip">{p}</code>)}</p>}
            {!!current.changedPaths?.length && <p><strong>改动文件：</strong>{current.changedPaths.map((p) => <code key={p} className="lease-chip">{p}</code>)}</p>}
            {current.lastError && <p className="subagent-last-error"><strong>异常：</strong>{current.lastError}</p>}
          </section>
        )}

        {!context && !error && <p role="status" className="muted">正在加载子代理上下文…</p>}
        {error && <>
          <ErrorLine>{error}</ErrorLine>
          <button type="button" className="secondary-button" onClick={() => { setError(''); setRevision((value) => value + 1) }}>重试</button>
        </>}

        <div className="subagent-transcript">
          {items.length ? items.map((item) => (
            <TranscriptRow
              key={item.itemId}
              item={item}
              workbench={workbench}
              target={effectiveTarget}
              speaker={current.agentName}
              online={online}
              copyReply
            />
          )) : (context || error) && (fallback ? <Markdown text={fallback} /> : <p className="muted">暂无可读对话记录，可在下方直接发送指令开始对话</p>)}
          <div ref={messagesEnd} />
        </div>
      </div>

      <footer className="subagent-drawer-footer">
        {canChat && (
          <form className="subagent-composer" onSubmit={(e) => void sendMessage(e)}>
            <ErrorLine>{sendError}</ErrorLine>
            <div className="subagent-composer-row">
              <textarea
                rows={2}
                aria-label={`向 ${linkedSeat?.title ?? current.title} 发送消息`}
                placeholder={online ? `给 ${linkedSeat?.title ?? current.title} 发送消息或追问…` : '等待网关连接…'}
                value={prompt}
                disabled={!online || sending}
                onChange={(e) => setPrompt(e.target.value)}
                onKeyDown={(e) => {
                  if (e.key === 'Enter' && !e.shiftKey && !e.nativeEvent.isComposing) {
                    e.preventDefault()
                    void sendMessage()
                  }
                }}
              />
              {isRunning && current.seatId && (
                <button type="button" className="secondary-button" title="停止当前轮次" disabled={!online} onClick={() => void cancelSubagent()}>
                  <Square size={13} />停止
                </button>
              )}
              <button type="submit" className="primary-button" disabled={!online || sending || !prompt.trim()}>
                <ArrowUp size={14} />{sending ? '发送中…' : '发送'}
              </button>
            </div>
          </form>
        )}
        {(current.seatId || current.source === 'formation') && (
          <div className="subagent-footer-links">
            <button type="button" className="secondary-button" aria-label={`打开会话 ${current.title}`} onClick={() => void jump()}>
              <ArrowUpRight size={14} />打开关联席位
            </button>
          </div>
        )}
      </footer>
    </dialog>
  )
}
