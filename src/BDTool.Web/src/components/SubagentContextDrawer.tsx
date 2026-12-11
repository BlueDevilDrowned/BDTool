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
import { TaskInspection } from './TaskInspection'
import { ShortIdBadge } from './HandoffDiagnostics'
import { DispatchActions } from './DispatchActions'
import { ReviewEvidence } from './ReviewEvidence'
import { permissionLabels } from './PermissionPicker'
import { StyledSelect } from './StyledSelect'
import { AgentMark, ErrorLine, IconButton } from './ui'

const states = { running: '运行中', completed: '执行结束', failed: '失败', attention: '待核对', idle: '空闲', cancelled: '已取消', unknown: '结果未知' }
const sources = { native: '原生', relay: 'Relay', formation: '编队', dispatch: '托管派发' }
const editableRoles: WorkbenchFormationRole[] = ['coordinator', 'executor', 'reviewer', 'outsider', 'learner']

export function SubagentContextDrawer({ workbench, seatId, card, initialContext, formationRunId, onUpdated, findAttempt, onOpenAttempt, close }: {
  workbench: Workbench
  seatId: string
  card: WorkbenchSeatSubagentCard
  initialContext?: WorkbenchSubagentContextResponse
  formationRunId?: string | null
  onUpdated?: () => void
  findAttempt?: (attemptId: string) => WorkbenchSeatSubagentCard | undefined
  onOpenAttempt?: (card: WorkbenchSeatSubagentCard) => void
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

  const [context, setContext] = useState(initialContext)
  const [error, setError] = useState('')
  const [revision, setRevision] = useState(0)
  const [editing, setEditing] = useState(false)
  const [savingEdit, setSavingEdit] = useState(false)
  const [editError, setEditError] = useState('')
  const [prompt, setPrompt] = useState('')
  const [sending, setSending] = useState(false)
  const [sendError, setSendError] = useState('')
  const [nextModel, setNextModel] = useState('')

  const current = context && (!card.nextAttemptId || context.card.nextAttemptId === card.nextAttemptId) && Date.parse(context.card.updatedAt) >= Date.parse(card.updatedAt) ? context.card : card
  const nextAttempt = current.nextAttemptId ? findAttempt?.(current.nextAttemptId) : undefined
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

  const storeTranscript = current.seatId && !current.dispatchId ? transcripts[current.seatId] : undefined
  const items = storeTranscript?.ready && storeTranscript.items.length >= (context?.items.length ?? 0)
    ? storeTranscript.items
    : (context?.items ?? [])
  const fallback = context?.summary || current.outputPreview || current.detail
  const isRunning = current.state === 'running' || (!current.dispatchId && linkedSeat?.running)
  const canEdit = !current.dispatchId && (current.source === 'formation' || !!current.seatId)
  const canChat = canEdit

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
    async function load(first?: WorkbenchSubagentContextResponse) {
      try {
        const next = first ?? await workbench.api.subagentContext(seatId, card.id)
        if (!live) return
        if (next.card.id !== card.id || next.card.source !== card.source || (next.card.callerSeatId && next.card.callerSeatId !== seatId)) throw new Error('详情与当前对话的子任务不一致')
        if (card.dispatchId && (next.card.dispatchId !== card.dispatchId || next.card.attemptId !== card.attemptId || next.card.taskId !== card.taskId)) throw new Error('审核记录与所选派发或尝试不一致')
        setContext(next)
        setError('')
        if (next.card.state === 'running' || (next.card.dispatchId && next.card.constraintReceipt === 'pending')) {
          timer = setTimeout(() => void load(), next.card.source === 'relay' ? 4_000 : 2_500)
        }
      } catch (failure) {
        if (live) setError(errorText(failure))
      }
    }
    void load(revision === 0 && initialContext?.card === card ? initialContext : undefined)
    return () => { live = false; clearTimeout(timer) }
  }, [workbench, seatId, card.id, card.state, card.updatedAt, card.dispatchId, card.attemptId, card.taskId, initialContext, revision])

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

      if (formationRunId && current.source === 'formation') {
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
    if (!isRunning && nextModel && !effectiveTarget?.modelList.includes(nextModel)) {
      setSendError('所选模型当前不可用，请重新选择')
      return
    }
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
            ...(!isRunning && nextModel && { model: nextModel }),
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
  const displayModel = current.requestedModel || (current.source === 'native' ? current.model : undefined)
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
        <section className="subagent-stage18-meta" aria-label="任务进展与验收">
          <TaskInspection card={current} />
          {nextAttempt && onOpenAttempt && <button type="button" className="secondary-button" onClick={() => onOpenAttempt(nextAttempt)}>查看后续尝试</button>}
          {current.dispatchId && <DispatchActions key={current.id} workbench={workbench} seatId={seatId} card={current} online={online} updated={() => { setRevision(value => value + 1); onUpdated?.() }} />}
          {current.dispatchId && <ReviewEvidence card={current} />}
          <details><summary>执行报告与检查明细</summary>
            {current.source !== 'dispatch' && <p>执行进展：{current.progressNow || '未上报'}</p>}
            <p>证据位置：{current.evidenceRefs?.join('；') || '未上报'}</p>
            <p>任务进度检查点：{current.checkpointRef || '未上报'}</p>
            <p>检查结果：{current.checkResults?.join('；') || '未上报'}</p>
          </details>
          {current.latestConstraint && <p>当前约束：{current.latestConstraint}</p>}
          {(current.taskCard || current.taskTitle) && <details><summary>原始任务卡</summary>
            <p>目标：{current.taskCard?.objective || current.taskTitle || '未上报'}</p>
            <p>背景：{current.taskCard?.background || '未上报'}</p>
            <p>可读范围：{current.taskCard?.readScope?.join('；') || '未上报'}</p>
            <p>可写范围：{current.taskCard?.writeScope?.join('；') || '未上报'}</p>
            <p>验收标准：{current.taskCard?.acceptanceCriteria?.join('；') || '未上报'}</p>
            <p>停止条件：{current.taskCard?.stopConditions?.join('；') || '未上报'}</p>
          </details>}
          {canChat && <p>可在下方发送补充约束；发送回执不代表执行者已采用。</p>}
        </section>
        <section className="subagent-info-grid" aria-label="子智能体详细信息">
          <div><span>角色</span><strong>{current.role ? (formationRoles[current.role as WorkbenchFormationRole] ?? current.role) : current.agentName}</strong></div>
          <div><span>实例</span><strong className="mono truncate">{effectiveTarget?.displayName || current.instanceId || current.provider || '默认'}</strong></div>
          <div><span>建议模型</span><strong>{current.suggestedModel || '未上报'}</strong></div>
          <div><span>请求模型</span><strong className="mono truncate">{displayModel ? formatModelSelectionLabel(displayModel) : '未知'}</strong></div>
          {current.model && current.source !== 'native' && !current.dispatchId && <div><span>席位配置模型</span><strong>{formatModelSelectionLabel(current.model)}</strong></div>}
          <div><span>思考档位</span><strong className="mono">{displayThinking || '默认'}</strong></div>
          {displayPermission && <div><span>权限模式</span><strong>{permissionLabels[displayPermission]}</strong></div>}
          <div><span>对话统计</span><strong>{current.messageCount ?? '未知'} 消息 · {current.toolCallCount ?? '未知'} 工具</strong></div>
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
                  <StyledSelect aria-label="子智能体模型" value={editModel} disabled={!!isRunning || !editTarget?.capabilities.supportsModelSelection} onChange={setEditModel}>
                    {editModel && !editModelOptions.includes(editModel) && <option value={editModel}>{editModel}</option>}
                    <option value="">{editTarget?.defaultModel ? formatModelSelectionLabel(editTarget.defaultModel) : '实例默认'}</option>
                    {editModelOptions.map((model) => <option key={model} value={model}>{formatModelSelectionLabel(model)}</option>)}
                  </StyledSelect>
                </label>
                {isRunning && <small>当前轮次运行中，不能改选模型。</small>}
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
            {current.taskDescription && !current.taskCard && <p className="subagent-task-desc"><strong>任务说明：</strong>{current.taskDescription}</p>}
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

        <details className="subagent-transcript"><summary>会话与原始执行记录</summary>
          {current.taskId && <p>任务 ID：<ShortIdBadge value={current.taskId} asCode label="任务 ID" /></p>}
          {current.nextResponsibleSeatId && <p>下一责任席位：<ShortIdBadge value={current.nextResponsibleSeatId} asCode label="下一责任席位" /></p>}
          {current.attemptId && <p>尝试 ID：<ShortIdBadge value={current.attemptId} asCode label="尝试 ID" /></p>}
          {current.previousAttemptId && <p>原尝试：<ShortIdBadge value={current.previousAttemptId} asCode label="原尝试" /></p>}
          {current.childSessionId && <p>子会话 ID：<ShortIdBadge value={current.childSessionId} asCode label="子会话 ID" /></p>}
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
        </details>
      </div>

      <footer className="subagent-drawer-footer">
        {canChat && (
          <form className="subagent-composer" onSubmit={(e) => void sendMessage(e)}>
            <ErrorLine>{sendError}</ErrorLine>
            {current.seatId && !isRunning && effectiveTarget?.capabilities.supportsModelSelection && <label>下一轮请求模型 <StyledSelect aria-label="下一轮请求模型" value={nextModel} onChange={setNextModel} disabled={!online || sending}>
              <option value="">沿用席位配置</option>
              {effectiveTarget.modelList.map(model => <option key={model} value={model}>{formatModelSelectionLabel(model)}</option>)}
             </StyledSelect></label>}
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
