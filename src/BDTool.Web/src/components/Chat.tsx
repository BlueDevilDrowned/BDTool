import { memo, useCallback, useContext, useEffect, useId, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { useStore } from 'zustand'
import { Activity, ArrowDown, ArrowUp, Brain, Check, ChevronDown, CircleAlert, CircleCheck, ClipboardPaste, Copy, Eraser, FilePlus2, FolderPlus, GitBranch, GitFork, Inbox, KeyRound, LoaderCircle, Monitor, Paperclip, PauseCircle, Pencil, Play, Quote, RotateCcw, Sparkles, Square, TerminalSquare, Undo2, Wrench, X } from 'lucide-react'
import type { WorkbenchAgentTarget, WorkbenchApprovalDecision, WorkbenchCommandReceipt, WorkbenchPermissionMode, WorkbenchSeatSession, WorkbenchSendMessageRequest, WorkbenchSessionInboxItem, WorkbenchTranscriptItem } from '../types/workbench'
import type { WorkflowRun } from '../contracts/workflow'
import type { ComposerDraft, Workbench } from '../store/workbenchStore'
import { formationMemberForSeat } from '../store/workbenchStore'
import { isWorkflowRunActive, normalizeWorkflowRun, orderedWorkflowSteps, workflowRunStatusLabel } from './WorkflowPipeline'
import type { Transcript } from '../store/transcript'
import { ApiError, errorText } from '../lib/api'
import { bdtoolApi, extractImageArtifactsFromToolOutput, formatModelSelectionLabel } from '../lib/bdtoolApi'
import type { BdtoolAggregatedModelGroup } from '../lib/bdtoolApi'
import { allowedThinking, baseModelSelection, defaultThinkingForModel } from '../lib/modelThinking'
import { groupDirectoryInputFiles, imageMimeTypes, isImageFile } from '../lib/attachment'
import { isFileDrag, useGlobalDragReset } from '../lib/useGlobalDragReset'
import { ArtifactImagePreview } from './ArtifactImagePreview'
import { DraftImages, MessageImages } from './ChatImages'
import { DraftContextChips, MessageContextChips, SeatLinkedContextBar } from './ContextAttachments'
import { ChatOutputContext, OutputMedia } from './ChatOutput'
import type { OpenOutputTarget } from './ChatOutput'
import { Markdown } from './Markdown'
import { useContextMenu } from './ContextMenu'
import { StyledSelect } from './StyledSelect'
import { AgentMark, ErrorLine, IconButton } from './ui'
import { usePluginHost } from '../plugins/pluginRegistry'
import { PLUGIN_IDS } from '../plugins/types'
import { TypewriterMarkdown } from './TypewriterMarkdown'
import { UserInputCard } from './UserInputCard'
import { FormationProposalCard } from './FormationProposalCard'
import { PlanCard } from './PlanCard'
import { permissionLabels, PermissionPicker } from './PermissionPicker'
import { SlashTemplateMenu, useSlashTemplates } from './SlashTemplateMenu'
import { copyText } from '../lib/clipboard'
import { deliveryIsLocked, editableStoppedMessage, emptyOutgoing, pendingFollowUpQuestion, pendingReceipt } from '../store/outgoing'

const itemLabels = { streaming: '生成中', running: '运行中', pending: '待处理', completed: '已完成', failed: '失败', cancelled: '已停止' }
const receiptLabels = { queued: '已排队', accepted: '已受理', active: '运行中', completed: '已完成', failed: '失败', cancelled: '已停止', deliveryUnknown: '送达状态待确认' }
const clock = new Intl.DateTimeFormat('zh-CN', { hour: '2-digit', minute: '2-digit' })

function formattedTime(value: string) {
  const date = new Date(value)
  return Number.isNaN(date.getTime()) ? '' : clock.format(date)
}

function Approval({ item, workbench, target, online }: {
  item: WorkbenchTranscriptItem; workbench: Workbench; target?: WorkbenchAgentTarget; online: boolean
}) {
  const [waiting, setWaiting] = useState(false)
  const [error, setError] = useState('')
  const approval = item.approval
  if (!approval) return null
  const desktopHint = [approval.title, approval.description, item.text].find((value) => value?.includes('前往桌面处理'))
  const desktopOnly = target?.capabilities.supportsApprovals === false || !!desktopHint
  const pending = !approval.resolved && item.status === 'pending'

  async function decide(decision: WorkbenchApprovalDecision) {
    if (!approval || desktopOnly || waiting || !online) return
    setWaiting(true)
    setError('')
    try {
      if (typeof workbench.resolveApproval === 'function') {
        await workbench.resolveApproval(item.seatId, approval.approvalId, decision)
      } else {
        await workbench.api.decide(item.seatId, approval.approvalId, decision)
      }
    } catch (failure) {
      setError(errorText(failure))
      setWaiting(false)
    }
  }

  return <article className={`approval-card ${desktopOnly ? 'approval-readonly' : ''} ${pending && !desktopOnly ? 'approval-pending' : ''}`}>
    <div className="approval-title">{desktopOnly ? <Monitor size={17} /> : <CircleAlert size={17} />}<strong>{approval.title || '请求审批'}</strong><span>{approval.resolved ?
      approval.decision === 'approve' ? '已批准' : approval.decision === 'acceptForSession' ? '本会话已允许' : approval.decision === 'reject' ? '已拒绝' : '已处理' : desktopOnly && pending ? '桌面审批' : itemLabels[item.status]}</span></div>
    {approval.description && <p>{approval.description}</p>}
    {approval.commandText && <pre>{approval.commandText}</pre>}
    {approval.pathText && <p className="mono">{approval.pathText}</p>}
    <ErrorLine>{error}</ErrorLine>
    {pending && desktopOnly && desktopHint !== approval.title && desktopHint !== approval.description &&
      <p className="approval-guidance">{desktopHint || (target ? `前往 ${target.displayName} 桌面端处理此审批` : '前往桌面处理此审批')}</p>}
    {pending && !desktopOnly && <div className="approval-actions">
      <button className="secondary-button" disabled={waiting || !online} onClick={() => void decide('reject')}>拒绝</button>
      <button className="secondary-button" disabled={waiting || !online} onClick={() => void decide('acceptForSession')}>本会话始终允许</button>
      <button className="primary-button" disabled={waiting || !online} onClick={() => void decide('approve')}>{waiting ? '正在提交…' : '批准'}</button>
    </div>}
  </article>
}

function MessageCopy({ text, label }: { text: string; label: string }) {
  const [feedback, setFeedback] = useState('')
  const timer = useRef<ReturnType<typeof setTimeout> | undefined>(undefined)
  const copied = `已复制${label}`
  useEffect(() => () => clearTimeout(timer.current), [])
  async function copy() {
    try { await copyText(text); setFeedback(copied) }
    catch (error) { setFeedback(`复制失败 · ${errorText(error)}`) }
    clearTimeout(timer.current)
    timer.current = setTimeout(() => setFeedback(''), 1_500)
  }
  return <div className="answer-copy">
    <IconButton label={feedback === copied ? feedback : `复制${label}`} onClick={() => void copy()}>
      {feedback === copied ? <Check size={14} /> : <Copy size={14} />}
    </IconButton>
    {feedback && <span className={feedback === copied ? 'sr-only' : 'copy-error'} role="status">{feedback}</span>}
  </div>
}

function UserMessage({ item, workbench, actions, resend }: {
  item: WorkbenchTranscriptItem; workbench?: Workbench; actions: boolean; resend?: (text: string) => boolean
}) {
  const [draft, setDraft] = useState<string>()
  const [error, setError] = useState('')
  const editButton = useRef<HTMLButtonElement>(null)
  const restoreFocus = useRef(false)
  const { openContextMenu } = useContextMenu()
  const images = item.attachments
  const contexts = item.contextAttachments
  useLayoutEffect(() => {
    if (draft === undefined && restoreFocus.current) {
      restoreFocus.current = false
      editButton.current?.focus()
    }
  }, [draft])
  function close(focus = false) { restoreFocus.current = focus; setDraft(undefined); setError('') }
  return <article className="message-user"
    onContextMenu={(event) => {
      if (draft !== undefined) return
      openContextMenu(event, [
        { id: 'copy-user', label: '复制消息内容', icon: <Copy size={13} />, disabled: !item.text, onSelect: () => { void copyText(item.text).catch(() => {}) } },
        { id: 'quote-user', label: '填入输入框重发', icon: <Quote size={13} />, disabled: !item.text, onSelect: () => window.dispatchEvent(new CustomEvent('bdtool:quote-to-composer', { detail: item.text })) },
        ...(resend ? [{ id: 'edit-user', label: '修改并重新发送', icon: <Pencil size={13} />, onSelect: () => setDraft(item.text) }] : []),
      ])
    }}>
    {draft === undefined ? <>
      <div className="user-bubble">
        {!!images?.length && <MessageImages images={images} />}
        {!!contexts?.length && <MessageContextChips items={contexts} seatId={item.seatId} workbench={workbench} />}
        {item.text && <p>{item.text}</p>}
      </div>
      {actions && <div className="user-message-actions">
        <time dateTime={item.updatedAt}>{formattedTime(item.updatedAt)}</time>
        {item.text && <MessageCopy text={item.text} label="消息" />}
        {resend && <IconButton ref={editButton} label="修改已停止的消息" onClick={() => setDraft(item.text)}><Pencil size={14} /></IconButton>}
      </div>}
    </> : <form className="user-inline-edit" onSubmit={(event) => {
      event.preventDefault()
      if (resend?.(draft)) close()
      else setError('会话状态已变化，请在轮次结束后重试')
    }}>
      {!!images?.length && <MessageImages images={images} />}
      <textarea autoFocus rows={3} value={draft} aria-label="修改已停止的消息" onChange={(event) => setDraft(event.target.value)}
        onKeyDown={(event) => {
          if (event.key !== 'Escape' || event.nativeEvent.isComposing) return
          event.preventDefault()
          event.stopPropagation()
          close(true)
        }} />
      <ErrorLine>{error}</ErrorLine>
      <div className="user-edit-actions">
        <button type="button" className="secondary-button" onClick={() => close(true)}>取消</button>
        <button type="submit" className="primary-button" aria-label="发送修改" title="作为新一轮发送"
          disabled={!resend || (!draft.trim() && !images?.length)}>发送</button>
      </div>
    </form>}
  </article>
}

export const TranscriptRow = memo(function TranscriptRow({ item, workbench, target, speaker, online = false, typewriter, reveal, copyReply, onRegenerate, onFork, onRevert, defaultRestoreGitCheckpoint = false, userActions, resend }: {
  item: WorkbenchTranscriptItem; workbench?: Workbench; target?: WorkbenchAgentTarget; speaker?: string; online?: boolean; typewriter?: boolean; reveal?: boolean;
  copyReply?: boolean; onRegenerate?: () => void; onFork?: () => Promise<void> | void; onRevert?: (restoreGitCheckpoint: boolean) => Promise<void> | void; defaultRestoreGitCheckpoint?: boolean; userActions?: boolean; resend?: (text: string) => boolean
}) {
  const { openContextMenu } = useContextMenu()
  const outputContext = useContext(ChatOutputContext)
  const [forking, setForking] = useState(false)
  const [confirmRevert, setConfirmRevert] = useState(false)
  const [restoreGitCheckpoint, setRestoreGitCheckpoint] = useState(defaultRestoreGitCheckpoint)
  const [reverting, setReverting] = useState(false)
  const [actionError, setActionError] = useState('')
  const status = itemLabels[item.status]

  async function handleFork() {
    if (!onFork || forking) return
    setForking(true)
    setActionError('')
    try {
      await onFork()
    } catch (failure) {
      setActionError(errorText(failure))
    } finally {
      setForking(false)
    }
  }

  async function handleRevert() {
    if (!onRevert || reverting) return
    setReverting(true)
    setActionError('')
    try {
      await onRevert(restoreGitCheckpoint)
      setConfirmRevert(false)
    } catch (failure) {
      setActionError(errorText(failure))
    } finally {
      setReverting(false)
    }
  }

  switch (item.kind) {
    case 'userMessage':
      return <UserMessage item={item} workbench={workbench} actions={!!userActions} resend={resend} />
    case 'assistantMessage': {
      const text = item.text
      const aborted = item.status === 'cancelled' || item.status === 'failed'
      return <article className={`message-assistant ${item.status === 'streaming' ? 'streaming' : ''} ${aborted ? `message-assistant-${item.status}` : ''}`}
        onContextMenu={(event) => openContextMenu(event, [
          { id: 'copy-reply', label: '复制回复原文', icon: <Copy size={13} />, disabled: !text, onSelect: () => { void copyText(text).catch(() => {}) } },
          {
            id: 'quote-reply', label: '引用此回复继续追问', icon: <Quote size={13} />, disabled: !text,
            onSelect: () => {
              const snippet = text.split('\n').slice(0, 6).map((line) => `> ${line}`).join('\n')
              window.dispatchEvent(new CustomEvent('bdtool:quote-to-composer', { detail: `${snippet}\n\n` }))
            },
          },
        ])}><header className="message-meta">
        <AgentMark target={target} /><strong>{target?.displayName ?? speaker ?? 'Agent'}</strong><time dateTime={item.updatedAt}>{formattedTime(item.updatedAt)}</time>
        {item.status === 'streaming' && <span className="activity-dot" aria-label={status} />}
        {item.status === 'cancelled' && <span className="assistant-status-badge event-cancelled">已停止</span>}
        {item.status === 'failed' && <span className="assistant-status-badge event-error">已中断</span>}
      </header><TypewriterMarkdown text={text} streaming={item.status === 'streaming'} enabled={!!typewriter} reveal={!!reveal} />
        {copyReply && (
          <div className="assistant-message-actions">
            <MessageCopy text={text} label="回复" />
            {onRegenerate && <IconButton label="重新生成" title="重新生成" onClick={onRegenerate}><RotateCcw size={14} /></IconButton>}
            {onFork && (
              <IconButton label="分支新会话" title="分支新会话" disabled={forking} onClick={() => void handleFork()}>
                <GitFork size={14} />
              </IconButton>
            )}
            {onRevert && !confirmRevert && (
              <IconButton label="回退到此轮前" title="回退到此轮前" disabled={reverting} onClick={() => { setActionError(''); setRestoreGitCheckpoint(defaultRestoreGitCheckpoint); setConfirmRevert(true) }}>
                <Undo2 size={14} />
              </IconButton>
            )}
            {onRevert && confirmRevert && (
              <span className="turn-revert-confirm" role="group" aria-label="确认回退到此轮前">
                <span>确认回退到此轮前？</span>
                <label className="turn-revert-checkbox">
                  <input
                    type="checkbox"
                    checked={restoreGitCheckpoint}
                    disabled={reverting}
                    onChange={(event) => setRestoreGitCheckpoint(event.currentTarget.checked)}
                  />
                  同时恢复该轮前文件检查点
                </label>
                <button type="button" className="secondary-button" disabled={reverting} onClick={() => setConfirmRevert(false)}>取消</button>
                <button type="button" className="primary-button" disabled={reverting} onClick={() => void handleRevert()}>
                  {reverting ? '正在回退…' : '确认回退'}
                </button>
              </span>
            )}
          </div>
        )}
        {copyReply && actionError && <ErrorLine>{actionError}</ErrorLine>}
      </article>
    }
    case 'reasoning':
      return <details className={`event-card event-${item.status}`}><summary><Brain size={15} /><strong>思考过程</strong><span className="event-status">{status}</span><ChevronDown size={14} /></summary>
        <div className="event-content"><Markdown text={item.text} /></div>
      </details>
    case 'toolCall': {
      const output = item.tool?.outputText ?? ''
      const activityMatch = /^\[ActivityId:\s*([a-f0-9-]+)\]/i.exec(output)
      const activityId = activityMatch?.[1]
      const imageArtifacts = !item.tool?.isError
        ? extractImageArtifactsFromToolOutput(output, outputContext?.workspaceId)
        : []
      return <details className={`event-card event-${item.status} ${item.tool?.isError || item.status === 'failed' ? 'event-error' : ''}`}>
        <summary><Wrench size={15} /><strong className="truncate">{item.tool?.name || item.text || '工具调用'}</strong><span className="event-status">{status}</span><ChevronDown size={14} /></summary>
        <div className="event-content">
          {imageArtifacts.map((img) => (
            <ArtifactImagePreview
              key={img.key}
              src={img.src}
              label={img.label}
              subtitle={img.width && img.height ? `${img.width}×${img.height}` : undefined}
            />
          ))}
          {item.tool?.inputJson && <><h3>入参</h3><pre>{item.tool.inputJson}</pre></>}
          {output && <><h3>{item.tool?.isError ? '错误输出' : '输出'}</h3><pre>{output}</pre></>}
          {activityId && (
            <div className="bdtool-row-between bdtool-mt">
              <small className="mono">Activity: {activityId}</small>
              <button type="button" className="text-button" onClick={() => window.dispatchEvent(new CustomEvent('bdtool:inspect-activity', { detail: activityId }))}>
                在检视栏查看审计
              </button>
            </div>
          )}
          {item.text && item.text !== item.tool?.name && <p>{item.text}</p>}
        </div>
      </details>
    }
    case 'approval':
      return workbench ? <Approval item={item} workbench={workbench} target={target} online={online} /> :
        <div className="system-notice"><CircleAlert size={14} /><span>{item.approval?.title || item.text || '工具审批'}</span></div>
    case 'formationProposal':
      return item.formationProposal
        ? <FormationProposalCard proposal={item.formationProposal} item={item} workbench={workbench} online={online} />
        : <div className="system-notice"><CircleAlert size={14} /><span>{item.text || 'AI 编队提议'}</span></div>
    case 'userInput': {
      const proposal = item.formationProposal ?? item.userInput?.formationProposal
      if (proposal) {
        return <FormationProposalCard proposal={proposal} item={item} workbench={workbench} online={online} />
      }
      return item.userInput && <UserInputCard item={item} input={item.userInput} workbench={workbench} online={online} />
    }
    case 'systemNotice':
      return <div className={`system-notice ${item.status === 'failed' ? 'event-error' : ''}`}><CircleAlert size={14} /><span>{item.text}</span></div>
  }
})

function isFailedReceipt(receipt: WorkbenchCommandReceipt) {
  return receipt.state === 'failed' || receipt.state === 'deliveryUnknown'
}

async function executeResumeTurn(
  workbench: Workbench,
  seat: WorkbenchSeatSession,
  target: WorkbenchAgentTarget | undefined,
  options: { turnId?: string; model?: string; thinking?: string; permissionMode?: WorkbenchPermissionMode },
) {
  const payload = {
    ...(options.turnId ? { turnId: options.turnId } : {}),
    ...(target?.capabilities.supportsModelSelection && options.model ? { model: options.model } : {}),
    ...(target && (target.capabilities.supportsThinking || seat.thinking) && options.thinking ? { thinking: options.thinking } : {}),
    ...(target?.capabilities.supportsPermissionMode && options.permissionMode ? { permissionMode: options.permissionMode } : {}),
  }
  if (typeof workbench.resumeTurn === 'function' && (!workbench.api || typeof workbench.api.resume === 'function')) {
    await workbench.resumeTurn(seat.id, payload)
  } else if (typeof workbench.api?.resume === 'function') {
    const res = await workbench.api.resume(seat.id, { clientRequestId: crypto.randomUUID(), ...payload })
    if (res?.seat && res?.receipt && typeof workbench.reconcileSend === 'function') {
      workbench.reconcileSend(res.seat, res.receipt)
    }
  } else {
    workbench.outgoing.submit(seat.id, {
      clientRequestId: crypto.randomUUID(),
      prompt: '请从上次中断处继续完成剩余任务。',
      ...payload,
    }, target?.capabilities.supportsSteer === true && target?.capabilities.steerMode !== 'interrupt')
  }
}

function Receipt({ receipt, routeSeatId, workbench, online, canResume, resuming, onResume }: {
  receipt: WorkbenchCommandReceipt; routeSeatId: string; workbench: Workbench; online: boolean
  canResume?: boolean; resuming?: boolean; onResume?: () => void
}) {
  const [waiting, setWaiting] = useState(false)
  const [error, setError] = useState('')
  const errorState = isFailedReceipt(receipt)
  const needsResolve = receipt.state === 'deliveryUnknown'
  const showResume = (receipt.state === 'cancelled' || receipt.state === 'failed') && !!canResume && !!onResume && !receipt.errorMessage?.includes('已按引导请求中断')
  const foreignOrigin = receipt.seatId && receipt.seatId !== routeSeatId

  async function resolve(state: 'completed' | 'failed' | 'cancelled') {
    if (!needsResolve || waiting || !online) return
    setWaiting(true)
    setError('')
    try {
      const updated = await workbench.api.resolveReceipt(routeSeatId, receipt.clientRequestId, state, receipt.seatId || routeSeatId)
      workbench.reconcileReceipt(routeSeatId, updated)
    } catch (failure) {
      if (failure instanceof ApiError && failure.status === 404) await workbench.outgoing.refreshDelivery(routeSeatId, true)
      else setError(errorText(failure))
    } finally {
      setWaiting(false)
    }
  }

  async function refreshStatus() {
    setWaiting(true)
    setError('')
    try {
      await workbench.outgoing.refreshDelivery(routeSeatId)
    } finally {
      setWaiting(false)
    }
  }

  return <div className={`receipt ${errorState ? 'event-error' : ''} ${receipt.state === 'cancelled' ? 'receipt-cancelled' : ''} ${needsResolve ? 'receipt-resolve' : ''}`} role={errorState ? 'status' : undefined}>
    <div className="receipt-line">
      {errorState ? <CircleAlert size={13} /> : receipt.state === 'completed' ? <CircleCheck size={13} /> : <TerminalSquare size={13} />}
      <span className={errorState ? 'receipt-badge' : undefined}>命令{receiptLabels[receipt.state]}</span>
      {needsResolve && <code className="receipt-id">{receipt.clientRequestId}</code>}
      {needsResolve && foreignOrigin && <code className="receipt-id">来源席 {receipt.seatId}</code>}
      {receipt.errorMessage && <span>{receipt.errorMessage}</span>}
    </div>
    {(needsResolve || showResume) && <div className="receipt-actions">
      {needsResolve && <>
        <button type="button" className="secondary-button receipt-action-button" disabled={waiting || !online}
          onClick={() => void resolve('completed')}>核对已完成</button>
        <button type="button" className="secondary-button receipt-action-button" disabled={waiting || !online}
          onClick={() => void resolve('failed')}>核对失败</button>
        <button type="button" className="secondary-button receipt-action-button" disabled={waiting || !online}
          onClick={() => void resolve('cancelled')}>核对已取消</button>
        <button type="button" className="secondary-button receipt-action-button" disabled={waiting || !online}
          onClick={() => void refreshStatus()}>刷新送达状态</button>
      </>}
      {showResume && (
        <button type="button" className="secondary-button receipt-action-button resume-button" disabled={waiting || !!resuming || !online}
          onClick={onResume}>
          <Play size={12} /> {resuming ? '正在恢复…' : '恢复继续'}
        </button>
      )}
    </div>}
    {error && <ErrorLine>{error}</ErrorLine>}
  </div>
}

function placeReceipts({ items, receipts }: Pick<Transcript, 'items' | 'receipts'>, answeredTurns: Set<string>) {
  const lastItemByTurn = new Map<string, number>()
  const userItemById = new Map<string, number>()
  const userItemByRequestTurn = new Map<string, number>()
  items.forEach((item, index) => {
    if (item.turnId) lastItemByTurn.set(item.turnId, index)
    if (item.kind === 'userMessage') {
      userItemById.set(item.itemId, index)
      if (item.turnId?.startsWith('req:')) userItemByRequestTurn.set(item.turnId, index)
    }
  })

  const byItem = new Map<number, WorkbenchCommandReceipt[]>()
  const unboundFailures: WorkbenchCommandReceipt[] = []
  for (const receipt of receipts) {
    if (receipt.state === 'completed' && receipt.turnId && answeredTurns.has(receipt.turnId)) continue
    const failed = isFailedReceipt(receipt)
    const requestTurn = `req:${receipt.clientRequestId}`
    const turnItem = receipt.turnId ? lastItemByTurn.get(receipt.turnId) : undefined
    const requestItem = failed || receipt.state === 'cancelled' ? userItemById.get(`user:${receipt.clientRequestId}`) ?? userItemByRequestTurn.get(requestTurn) : undefined
    const index = receipt.turnId === requestTurn ? requestItem ?? turnItem : turnItem ?? requestItem
    if (index === undefined) {
      if (failed) unboundFailures.push(receipt)
      continue
    }
    const attached = byItem.get(index)
    if (attached) attached.push(receipt)
    else byItem.set(index, [receipt])
  }
  return { byItem, unboundFailures }
}

type TimelineEntry = { item: WorkbenchTranscriptItem; receipts: WorkbenchCommandReceipt[] }
const emptyReceipts: WorkbenchCommandReceipt[] = []

function groupTimeline(transcript: Pick<Transcript, 'items' | 'receipts'>) {
  const turns: TimelineEntry[][] = []
  let entries: TimelineEntry[] = []
  transcript.items.forEach((item) => {
    const previous = entries.at(-1)?.item
    if (!previous || !item.turnId || item.turnId !== previous.turnId || item.kind === 'userMessage') {
      entries = []
      turns.push(entries)
    }
    entries.push({ item, receipts: emptyReceipts })
  })
  const answeredTurns = new Set<string>()
  for (const turn of turns) {
    const answer = finalResponse(turn)
    if (answer?.item.status === 'completed' && answer.item.turnId) answeredTurns.add(answer.item.turnId)
  }
  const { byItem, unboundFailures } = placeReceipts(transcript, answeredTurns)
  let index = 0
  for (const turn of turns) for (const entry of turn) entry.receipts = byItem.get(index++) ?? emptyReceipts
  return { turns, unboundFailures }
}

const isProcess = (item: WorkbenchTranscriptItem) => item.kind === 'reasoning' || item.kind === 'toolCall' ||
  (item.kind === 'systemNotice' && !!item.turnId && item.status !== 'failed' && item.status !== 'cancelled')
const inProgress = (item: WorkbenchTranscriptItem) => item.status === 'running' || item.status === 'streaming' || item.status === 'pending'

function finalResponse(entries: TimelineEntry[]) {
  let candidate: TimelineEntry | undefined
  let foundTrailingContent = false
  for (let index = entries.length - 1; index >= 0; index--) {
    const entry = entries[index]
    const { item } = entry
    if (item.kind === 'userMessage') break
    if (item.kind === 'assistantMessage' && item.phase === 'final' && item.text.trim()) return entry
    if (foundTrailingContent) continue
    if (item.kind === 'assistantMessage' && item.text.trim()) {
      foundTrailingContent = true
      if (item.phase !== 'commentary') candidate = entry
    } else if (item.kind === 'reasoning' || item.kind === 'toolCall') foundTrailingContent = true
  }
  return candidate
}

function ProcessSteps({ entries, collapse, active, startedAt, workbench, target, online, typewriter, revealThrough }: {
  entries: TimelineEntry[]; collapse: boolean; active: boolean; startedAt: string; workbench: Workbench; target?: WorkbenchAgentTarget; online: boolean
  typewriter: boolean; revealThrough: number
}) {
  const [selection, setSelection] = useState<{ active: boolean; open: boolean }>()
  const [visited, setVisited] = useState(false)
  const id = useId()
  const delegated = entries.some(({ item }) => item.kind === 'toolCall' && /^subagent__(dispatch|status|wait|cancel)$/i.test(item.tool?.name ?? ''))
  const open = selection?.active === active ? selection.open : !active && !collapse && !delegated
  const latest = entries.reduce<WorkbenchTranscriptItem | undefined>((current, { item }) => inProgress(item) ? item : current, undefined)
    ?? entries.at(-1)?.item
  const started = Date.parse(startedAt)
  const finished = Date.parse(entries.at(-1)!.item.updatedAt)
  const duration = Math.round((finished - started) / 1_000)
  const label = active ? latest?.kind === 'toolCall' && latest.tool?.name ? `正在调用 · ${latest.tool.name}` : '正在思考'
    : delegated ? `委派执行记录 · ${entries.length} 步` : `已思考并执行 ${entries.length} 步`
  return <section className={`process-steps ${active ? 'process-active' : ''}`} aria-label="过程步骤">
    <button type="button" className="process-toggle" aria-controls={id} aria-expanded={open} onClick={() => {
      setVisited(true)
      setSelection({ active, open: !open })
    }}>
      {active ? <LoaderCircle size={14} className="spin" /> : <ChevronDown size={14} className="process-chevron" />}
      <span className="truncate">{label}</span>
      {active ? <small>{entries.length} 步</small> : duration > 0 && <small>用时 {duration}s</small>}
    </button>
    <div className={`process-reveal ${open ? 'expanded' : ''}`} id={id} inert={!open} aria-hidden={!open}>
      <div className="process-clip">{(open || visited) && <div className="process-body">
        {entries.map(({ item }) => <TranscriptRow key={item.itemId} item={item} workbench={workbench} target={target} online={online}
          typewriter={typewriter} reveal={item.seq <= revealThrough} />)}
      </div>}</div>
    </div>
  </section>
}

type TurnProps = { entries: TimelineEntry[]; seatId: string; workbench: Workbench; target?: WorkbenchAgentTarget; online: boolean
  collapse: boolean; typewriter: boolean; active: boolean; revealThrough: number; historical: boolean; editableItemId?: string; detachProcess?: boolean; defaultRestoreGitCheckpoint?: boolean; canResume?: boolean; resuming?: boolean; onResume?: (turnId?: string) => Promise<void> | void; onRegenerate?: (prompt: string) => void; onFork?: (turnId: string) => Promise<void> | void; onRevert?: (turnId: string, restoreGitCheckpoint: boolean) => Promise<void> | void }

function turnProcess(entries: TimelineEntry[]) {
  const answer = finalResponse(entries)
  const process = entries.filter((entry) => isProcess(entry.item) ||
    entry !== answer && entry.item.kind === 'assistantMessage' && !!entry.item.text.trim())
  return { answer, process }
}

const TimelineTurn = memo(function TimelineTurn({ entries, seatId, workbench, target, online, collapse, typewriter, active, revealThrough, historical, editableItemId, detachProcess, defaultRestoreGitCheckpoint = false, canResume, resuming, onResume, onRegenerate, onFork, onRevert }: TurnProps) {
  const outputContext = useContext(ChatOutputContext)
  const { answer, process } = turnProcess(entries)
  const processEntries = new Set(process)
  const processAnchor = answer ?? process[0]
  const generated = target?.provider && target.provider !== 'codex' ? [] : process.filter(({ item }) =>
    item.kind === 'toolCall' && item.status === 'completed' && item.tool?.name === 'imageGeneration' && !item.tool.isError &&
    !answer?.item.text.includes(item.itemId))
  const capturedImages = process.flatMap(({ item }) =>
    item.kind === 'toolCall' && item.status === 'completed' && !item.tool?.isError && item.tool?.outputText
      ? extractImageArtifactsFromToolOutput(item.tool.outputText, outputContext?.workspaceId)
      : [])
  return <div className={`timeline-turn ${historical ? 'timeline-history' : ''}`}>
    {entries.flatMap((entry, entryIndex) => {
      const { item, receipts } = entry
      const showEntry = !processEntries.has(entry) && (item.kind !== 'assistantMessage' || entry === answer)
      const isFinalAnswer = entry === answer && item.status === 'completed' && (item.phase === 'final' || !active)
      let regenerate: (() => void) | undefined
      if (onRegenerate && isFinalAnswer) {
        for (let i = entryIndex - 1; i >= 0; i--) {
          const prev = entries[i].item
          if (prev.kind === 'userMessage' && prev.text.trim()) {
            const promptText = prev.text.trim()
            regenerate = () => onRegenerate(promptText)
            break
          }
        }
      }
      const rows = []
      if (entry === processAnchor && process.length && !detachProcess) rows.push(<div className="timeline-entry" key="process">
          <ProcessSteps entries={process} collapse={collapse} active={active && !answer || process.some(({ item }) => inProgress(item))}
            startedAt={entries[0].item.updatedAt} workbench={workbench} target={target} online={online} typewriter={typewriter} revealThrough={revealThrough} />
        </div>)
      if (showEntry || receipts.length) rows.push(<div className="timeline-entry" key={`item:${item.itemId}`}>
          {showEntry && <TranscriptRow item={item} workbench={workbench} target={target} online={online} typewriter={typewriter} reveal={item.seq <= revealThrough}
            copyReply={isFinalAnswer}
            onRegenerate={regenerate}
            onFork={onFork && isFinalAnswer && item.turnId ? () => onFork(item.turnId) : undefined}
            onRevert={onRevert && isFinalAnswer && item.turnId ? (restoreGitCheckpoint) => onRevert(item.turnId, restoreGitCheckpoint) : undefined}
            defaultRestoreGitCheckpoint={defaultRestoreGitCheckpoint}
            userActions resend={item.itemId === editableItemId ? (text) => workbench.outgoing.resendStoppedMessage(seatId, item.itemId, text) : undefined} />}
          {receipts.map((receipt) => <Receipt key={`${receipt.seatId}:${receipt.clientRequestId}`}
            receipt={receipt} routeSeatId={seatId} workbench={workbench} online={online}
            canResume={canResume} resuming={resuming}
            onResume={onResume ? () => void onResume(receipt.turnId || item.turnId || undefined) : undefined} />)}
        </div>)
      if (entry === processAnchor && (generated.length || capturedImages.length)) rows.push(<div className="timeline-entry generated-outputs" key="generated">
        {generated.map(({ item }) => <OutputMedia key={item.itemId} kind="image" itemId={item.itemId} label="生成的图片" />)}
        {capturedImages.map((img) => (
          <ArtifactImagePreview
            key={img.key}
            src={img.src}
            label={img.label}
            subtitle={img.width && img.height ? `${img.width}×${img.height}` : undefined}
          />
        ))}
      </div>)
      return rows
    })}
  </div>
}, (left, right) =>
  left.workbench === right.workbench && left.seatId === right.seatId && left.target === right.target && left.online === right.online &&
  left.collapse === right.collapse && left.typewriter === right.typewriter && left.active === right.active && left.historical === right.historical &&
  left.editableItemId === right.editableItemId && left.detachProcess === right.detachProcess && left.defaultRestoreGitCheckpoint === right.defaultRestoreGitCheckpoint && left.canResume === right.canResume && left.resuming === right.resuming && left.onResume === right.onResume && left.onRegenerate === right.onRegenerate &&
  left.onFork === right.onFork && left.onRevert === right.onRevert &&
  left.entries.length === right.entries.length && left.entries.every(({ item, receipts }, index) => {
    const next = right.entries[index]
    return item === next.item && receipts.length === next.receipts.length && receipts.every((receipt, i) => receipt === next.receipts[i]) &&
      (item.status !== 'streaming' || (item.seq <= left.revealThrough) === (item.seq <= right.revealThrough))
  }))

function chatWorkflowStatusLabel(status: string) {
  switch (status) {
    case 'running': return '运行中'
    case 'paused': return '已暂停交回'
    case 'waiting_gate': return '等待门禁'
    case 'pending': return '等待中'
    default: return workflowRunStatusLabel(status)
  }
}

function workflowRunTimestampMs(run: WorkflowRun) {
  const raw = run.updatedAtUtc ?? run.updatedAt ?? run.createdAtUtc ?? run.createdAt
  if (!raw) return 0
  const parsed = Date.parse(raw)
  return Number.isFinite(parsed) ? parsed : 0
}

export const Chat = memo(function Chat({ workbench, seat, title, target, transcript, online, collapseSteps, typewriter, defaultPermissionMode, onOpenOutput, onOpenWorkflows }: {
  workbench: Workbench; seat: WorkbenchSeatSession; title: string; target?: WorkbenchAgentTarget; transcript: Transcript; online: boolean
  collapseSteps: boolean; typewriter: boolean; defaultPermissionMode: WorkbenchPermissionMode
  onOpenOutput?: (target: OpenOutputTarget) => void
  onOpenWorkflows?: () => void
}) {
  const scroller = useRef<HTMLDivElement>(null)
  const content = useRef<HTMLDivElement>(null)
  const follow = useRef(true)
  const returning = useRef(false)
  const initialWatermark = useRef(transcript.lastSeq)
  const previousOptimistic = useRef('')
  const [away, setAway] = useState(false)
  const outgoing = useStore(workbench.store, (state) => state.outgoing[seat.id] ?? emptyOutgoing)
  const workflowRunsById = useStore(workbench.store, (state) => state.workflowRunsById)
  const storeWorkspaceId = useStore(workbench.store, (state) => state.workspaceId)
  const activeWorkspaceId = seat.workspaceId || storeWorkspaceId
  const [workflowBusyKey, setWorkflowBusyKey] = useState('')
  const activeWorkflowRuns = useMemo(() => {
    const runs = Object.values(workflowRunsById ?? {})
    const scoped = runs.filter((run) => {
      if (!run?.runId) return false
      if (!isWorkflowRunActive(run.status)) return false
      if (run.seatId === seat.id) return true
      if (activeWorkspaceId && run.workspaceId && run.workspaceId === activeWorkspaceId) return true
      return false
    })
    return scoped.sort((a, b) => {
      const aOwned = a.seatId === seat.id ? 1 : 0
      const bOwned = b.seatId === seat.id ? 1 : 0
      if (bOwned !== aOwned) return bOwned - aOwned
      return workflowRunTimestampMs(b) - workflowRunTimestampMs(a)
    })
  }, [workflowRunsById, seat.id, activeWorkspaceId])
  const handleWorkflowHandoff = useCallback(async (runId: string) => {
    if (workflowBusyKey) return
    setWorkflowBusyKey(`handoff:${runId}`)
    try {
      if (typeof workbench.handoffWorkflow === 'function') {
        await workbench.handoffWorkflow(runId)
      } else if (typeof workbench.api?.handoffWorkflow === 'function') {
        const updated = await workbench.api.handoffWorkflow(runId)
        if (updated) {
          const normalized = normalizeWorkflowRun(updated)
          if (normalized.runId) {
            workbench.store.setState((current) => ({
              workflowRunsById: { ...current.workflowRunsById, [normalized.runId]: normalized },
              workflowRevision: (current.workflowRevision ?? 0) + 1,
            }))
          }
        }
      }
    } catch (failure) {
      workbench.reportError?.(failure)
    } finally {
      setWorkflowBusyKey('')
    }
  }, [workbench, workflowBusyKey])
  const handleWorkflowCancel = useCallback(async (runId: string) => {
    if (workflowBusyKey) return
    setWorkflowBusyKey(`cancel:${runId}`)
    try {
      if (typeof workbench.cancelWorkflow === 'function') {
        await workbench.cancelWorkflow(runId)
      } else if (typeof workbench.api?.cancelWorkflow === 'function') {
        const updated = await workbench.api.cancelWorkflow(runId)
        if (updated) {
          const normalized = normalizeWorkflowRun(updated)
          if (normalized.runId) {
            workbench.store.setState((current) => ({
              workflowRunsById: { ...current.workflowRunsById, [normalized.runId]: normalized },
              workflowRevision: (current.workflowRevision ?? 0) + 1,
            }))
          }
        }
      }
    } catch (failure) {
      workbench.reportError?.(failure)
    } finally {
      setWorkflowBusyKey('')
    }
  }, [workbench, workflowBusyKey])
  const { items, receipts } = transcript
  const observedRunning = useStore(workbench.store, (state) => seat.owner === 'formation' && !!formationMemberForSeat(state, seat)?.running)
  const requirement = useStore(workbench.store, (state) => {
    if (seat.owner !== 'workbench' || !seat.formationMemberId) return undefined
    const group = state.groups.find((entry) => entry.id === seat.groupId)
    return state.formations?.runs.find((run) => run.runId === group?.formationRunId)?.requirement
  })
  const startupFailed = receipts.some((receipt) => receipt.clientRequestId.startsWith('formation-start:') &&
    (receipt.state === 'failed' || receipt.state === 'cancelled'))
  const showRequirement = !!requirement && transcript.ready && (startupFailed ||
    !items.some((item) => item.kind === 'userMessage' && item.text === requirement))
  const { optimistic } = outgoing
  const editableItemId = online ? editableStoppedMessage(seat, transcript, outgoing)?.item.itemId : undefined
  const { turns, unboundFailures } = useMemo(() => groupTimeline({
    items: optimistic.length ? [...items, ...optimistic.filter((item) => !items.some((entry) => entry.itemId === item.itemId))] : items,
    receipts,
  }), [items, receipts, optimistic])
  const revealThrough = Math.max(initialWatermark.current, transcript.snapshotWatermark ?? 0)
  const latest = turns.at(-1)?.[0].item
  const latestReceipt = transcript.receipts.at(-1)
  const activeTurn = latestReceipt?.state === 'active' ? latestReceipt.turnId || latest?.turnId : seat.running && latest?.turnId
  const plan = transcript.plan
  const lastTurn = turns.at(-1)
  const lastProcess = lastTurn && turnProcess(lastTurn)
  // 有计划且本轮仍在执行工具时 过程步骤移到计划卡片下方 轮次出现最终回复后归位
  const detachProcess = !!plan?.steps.length && !!activeTurn && lastTurn?.[0].item.turnId === activeTurn && !lastProcess?.answer && !!lastProcess?.process.length
  const hasContent = turns.length > 0 || unboundFailures.length > 0 || !!plan?.steps.length
  const outputContext = useMemo(
    () => ({ seatId: seat.id, workspaceId: seat.workspaceId, api: workbench.api, openOutput: onOpenOutput }),
    [seat.id, seat.workspaceId, workbench.api, onOpenOutput],
  )
  const seatRunning = seat.running || observedRunning || !!activeTurn || !!pendingReceipt(receipts)
  const readOnlySeat = seat.archived || seat.nativeFormationSeat || seat.owner === 'relay' ||
    (seat.owner === 'formation' && !seat.formationMemberId) || observedRunning
  const canRegenerate = !seatRunning && online && !seat.archived && !seat.nativeFormationSeat && seat.owner !== 'relay'
  const canFork = online && !seat.archived && !seat.nativeFormationSeat && seat.owner !== 'relay'
  const canRevert = canRegenerate
  const canResume = !seatRunning && online && !readOnlySeat && !deliveryIsLocked(transcript) && !pendingFollowUpQuestion(transcript)
  const [resuming, setResuming] = useState(false)
  useEffect(() => { setResuming(false) }, [seat.id])
  const handleResume = useCallback(async (turnId?: string) => {
    if (!canResume || resuming) return
    setResuming(true)
    workbench.editDraft(seat.id, (d) => ({ ...d, error: '' }))
    try {
      const state = workbench.store.getState()
      const currentDraft = state.drafts[seat.id] ?? emptyDraft
      const savedModel = baseModelSelection(target, seat.model || '')
      const resolvedModel = currentDraft.model ?? savedModel.model
      const thinkingList = allowedThinking(target, resolvedModel)
      const selectedThinking = currentDraft.thinking ?? (thinkingList.includes(seat.thinking) ? seat.thinking : savedModel.thinking)
      const resolvedThinking = thinkingList.includes(selectedThinking) ? selectedThinking : ''
      const resolvedPermission = currentDraft.permissionMode ?? seat.permissionMode ?? state.legacyPermissions[seat.id] ?? defaultPermissionMode
      await executeResumeTurn(workbench, seat, target, {
        turnId,
        model: resolvedModel,
        thinking: resolvedThinking,
        permissionMode: resolvedPermission,
      })
    } catch (failure) {
      workbench.editDraft(seat.id, (d) => ({ ...d, error: errorText(failure) }))
    } finally {
      setResuming(false)
    }
  }, [canResume, resuming, workbench, seat, target, defaultPermissionMode])
  const handleFork = useCallback(async (turnId: string) => {
    if (!online || seat.archived) return
    if (typeof workbench.forkSeat === 'function') {
      await workbench.forkSeat(seat.id, { upToTurnId: turnId })
    } else if (typeof workbench.api?.forkSeat === 'function') {
      const created = await workbench.api.forkSeat(seat.id, { upToTurnId: turnId })
      workbench.saveSession(created.group, created.seat, true, created.workspace)
    } else {
      const created = await workbench.api.createGroup({
        workspaceId: seat.workspaceId,
        kind: 'single',
        title: `${seat.title} (分支)`,
        provider: seat.provider,
        instanceId: seat.instanceId,
        model: seat.model,
        thinking: seat.thinking,
      })
      workbench.saveSession(created.group, created.seat, true, created.workspace)
    }
  }, [workbench, seat.id, seat.workspaceId, seat.title, seat.provider, seat.instanceId, seat.model, seat.thinking, seat.archived, online])
  const isGitRepository = useStore(workbench.store, (state) => {
    const ws = state.workspaces.find((w) => w.id === seat.workspaceId)
      ?? state.workspaces.find((w) => w.id === state.workspaceId)
    return ws?.isGitRepository === true
  })
  const handleRevert = useCallback(async (turnId: string, restoreGitCheckpoint: boolean) => {
    if (seat.running || observedRunning || !!activeTurn || !online) return
    if (typeof workbench.revertSeat === 'function') {
      await workbench.revertSeat(seat.id, { turnId, restoreGitCheckpoint })
    } else if (typeof workbench.api?.revertSeat === 'function') {
      await workbench.api.revertSeat(seat.id, { turnId, restoreGitCheckpoint })
    }
  }, [workbench, seat.id, seat.running, observedRunning, activeTurn, online])
  const handleRegenerate = useCallback((promptText: string) => {
    if (seat.running || observedRunning || !!activeTurn || !online) return
    const previousDraft = workbench.store.getState().drafts[seat.id]
    workbench.editDraft(seat.id, (d) => ({ ...d, prompt: promptText }))
    workbench.outgoing.submit(seat.id, {
      clientRequestId: crypto.randomUUID(),
      prompt: promptText,
      ...(target?.capabilities.supportsModelSelection && seat.model ? { model: seat.model } : {}),
      ...(target?.capabilities.supportsThinking && seat.thinking ? { thinking: seat.thinking } : {}),
      ...(target?.capabilities.supportsPermissionMode && seat.permissionMode ? { permissionMode: seat.permissionMode } : {}),
    }, target?.capabilities.supportsSteer === true && target?.capabilities.steerMode !== 'interrupt')
    if (previousDraft && (previousDraft.prompt || previousDraft.images?.length || previousDraft.contexts?.length)) {
      workbench.editDraft(seat.id, () => previousDraft)
    }
  }, [workbench, seat.id, seat.running, seat.model, seat.thinking, seat.permissionMode, observedRunning, activeTurn, online, target])

  useLayoutEffect(() => {
    const list = scroller.current
    const current = optimistic.at(-1)?.itemId ?? ''
    if (list && current && current !== previousOptimistic.current) {
      returning.current = false
      follow.current = true
      setAway(false)
    }
    previousOptimistic.current = current
    if (list && follow.current && !returning.current) list.scrollTop = list.scrollHeight
  }, [turns, unboundFailures, collapseSteps, optimistic, plan])

  useLayoutEffect(() => {
    const element = content.current
    if (!element || typeof ResizeObserver === 'undefined') return
    const observer = new ResizeObserver(() => {
      const list = scroller.current
      if (list && follow.current && !returning.current) list.scrollTop = list.scrollHeight
    })
    observer.observe(element)
    return () => observer.disconnect()
  }, [hasContent])

  useLayoutEffect(() => {
    const list = scroller.current
    if (!list) return
    function finishReturning() {
      if (!list || !returning.current) return
      returning.current = false
      if (follow.current) list.scrollTop = list.scrollHeight
    }
    list.addEventListener('scrollend', finishReturning)
    return () => list.removeEventListener('scrollend', finishReturning)
  }, [])

  function returnToBottom() {
    const list = scroller.current
    if (!list) return
    follow.current = true
    setAway(false)
    const smooth = typeof list.scrollTo === 'function' && !window.matchMedia?.('(prefers-reduced-motion: reduce)').matches
    if (smooth && list.scrollHeight - list.scrollTop - list.clientHeight > 1) {
      returning.current = true
      list.scrollTo({ top: list.scrollHeight, behavior: 'smooth' })
    } else list.scrollTop = list.scrollHeight
  }

  const [chatDragging, setChatDragging] = useState(false)
  const clearChatDrag = useCallback(() => setChatDragging(false), [])
  useEffect(() => { setChatDragging(false) }, [seat.id])
  useGlobalDragReset(clearChatDrag)

  function handleChatDrop(dataTransfer: DataTransfer) {
    if (seat.archived || !online) return
    const target = workbench.store.getState().targets.find((entry) => entry.provider === seat.provider && entry.instanceId === seat.instanceId)
    const canImages = target?.capabilities.supportsImages === true
    const items = Array.from(dataTransfer.items ?? [])
    const hasEntryApi = items.some((item) => typeof (item as DataTransferItem & { webkitGetAsEntry?: unknown }).webkitGetAsEntry === 'function')
    if (hasEntryApi) {
      void workbench.addDroppedEntries(seat.id, dataTransfer)
      return
    }
    const files = Array.from(dataTransfer.files ?? [])
    if (!files.length) return
    const imgs = files.filter(isImageFile)
    const others = files.filter((file) => !isImageFile(file))
    if (imgs.length && canImages) void workbench.addImages(seat.id, imgs)
    if (others.length) void workbench.addContextFiles(seat.id, others)
  }

  return <div className={`chat-main ${chatDragging ? 'chat-main-dragging' : ''}`}
    onDragOver={(event) => {
      if (!isFileDrag(event.dataTransfer)) return
      event.preventDefault()
      if (online && !seat.archived) setChatDragging(true)
    }}
    onDragLeave={(event) => {
      if (!(event.relatedTarget instanceof Node) || !event.currentTarget.contains(event.relatedTarget)) setChatDragging(false)
    }}
    onDrop={(event) => {
      setChatDragging(false)
      if (!isFileDrag(event.dataTransfer)) return
      event.preventDefault()
      handleChatDrop(event.dataTransfer)
    }}>
    {chatDragging && (
      <div className="chat-drop-overlay" aria-hidden="true">
        <div>
          <strong>松开即可连接到当前对话</strong>
          <span>支持图片、代码/文档文件、以及整个文件夹</span>
        </div>
      </div>
    )}
    {activeWorkflowRuns.length > 0 && (() => {
      const primaryRun = activeWorkflowRuns[0]
      const extraCount = activeWorkflowRuns.length - 1
      const steps = orderedWorkflowSteps(primaryRun.steps)
      const completedCount = steps.filter((s) => s.status === 'completed').length
      const currentStep = steps.find((s) => s.stepId === primaryRun.currentStepId)
        ?? steps.find((s) => ['running', 'waiting_gate', 'blocked', 'pending'].includes(s.status))
        ?? steps[0]
      const stepLabel = currentStep?.title || currentStep?.name || currentStep?.stepId || ''
      const telemetryAction = currentStep?.currentAction
        || (currentStep?.lastToolCall ? `最近工具: ${currentStep.lastToolCall}` : '')
      const toolCallText = (currentStep?.toolCallCount ?? 0) > 0
        ? `${currentStep!.toolCallCount} 次调用`
        : ''
      const modifiedFiles = currentStep?.modifiedFiles?.length
        ? currentStep.modifiedFiles
        : (currentStep?.changedFiles ?? [])
      const modifiedFilesText = modifiedFiles.length > 0 ? `已改 ${modifiedFiles.length} 个文件` : ''
      const isOwnedBySeat = primaryRun.seatId === seat.id
      const scopeTag = isOwnedBySeat ? '本对话' : '同工作区后台'
      return (
        <section className="chat-workflow-banner" role="region" aria-label="活动工作流进度" data-run-id={primaryRun.runId}>
          <div className="chat-workflow-banner-main">
            <div className="chat-workflow-banner-head">
              <span className={`chat-workflow-status-pill state-${primaryRun.status}`}>
                <GitBranch size={12} aria-hidden="true" />
                {chatWorkflowStatusLabel(primaryRun.status)}
              </span>
              <strong className="chat-workflow-name truncate" title={primaryRun.workflowName || primaryRun.workflowId}>
                {primaryRun.workflowName || primaryRun.workflowId}
              </strong>
              <span className={`chat-workflow-scope-tag ${isOwnedBySeat ? 'is-local' : 'is-workspace'}`}>
                {scopeTag}
              </span>
              {stepLabel && (
                <span className="chat-workflow-step truncate" title={stepLabel}>
                  步骤：{stepLabel}
                </span>
              )}
              {steps.length > 0 && (
                <span className="chat-workflow-progress">{completedCount}/{steps.length}</span>
              )}
              {extraCount > 0 && (
                <span className="chat-workflow-extra-pill">+{extraCount} 个工作流</span>
              )}
            </div>
            {(telemetryAction || toolCallText || modifiedFilesText) && (
              <div className="chat-workflow-telemetry">
                {telemetryAction && (
                  <span className="chat-workflow-telemetry-action truncate" title={telemetryAction}>
                    <Activity size={12} aria-hidden="true" />
                    {telemetryAction}
                  </span>
                )}
                {toolCallText && (
                  <span className="chat-workflow-telemetry-chip">
                    <Wrench size={11} aria-hidden="true" />
                    {toolCallText}
                  </span>
                )}
                {modifiedFilesText && (
                  <span className="chat-workflow-telemetry-chip" title={modifiedFiles.join('\n')}>
                    {modifiedFilesText}
                  </span>
                )}
              </div>
            )}
          </div>
          <div className="chat-workflow-banner-actions">
            <button
              type="button"
              className="secondary-button chat-workflow-action-btn"
              onClick={() => onOpenWorkflows?.()}
            >
              查看流水线
            </button>
            {primaryRun.status === 'running' && (
              <button
                type="button"
                className="secondary-button chat-workflow-action-btn"
                disabled={!!workflowBusyKey}
                onClick={() => void handleWorkflowHandoff(primaryRun.runId)}
              >
                <PauseCircle size={12} aria-hidden="true" />
                {workflowBusyKey === `handoff:${primaryRun.runId}` ? '交回中…' : '暂停交回'}
              </button>
            )}
            <button
              type="button"
              className="secondary-button chat-workflow-action-btn is-stop"
              disabled={!!workflowBusyKey}
              onClick={() => void handleWorkflowCancel(primaryRun.runId)}
            >
              <Square size={11} aria-hidden="true" />
              {workflowBusyKey === `cancel:${primaryRun.runId}` ? '停止中…' : '停止工作流'}
            </button>
          </div>
        </section>
      )
    })()}
    <div className="timeline" ref={scroller} onWheel={(event) => {
      if (event.deltaY < 0 && event.currentTarget.scrollHeight > event.currentTarget.clientHeight) {
        returning.current = false
        follow.current = false
        setAway(true)
      }
    }} onScroll={(event) => {
      const list = event.currentTarget
      const remaining = list.scrollHeight - list.scrollTop - list.clientHeight
      if (returning.current) {
        if (remaining <= 1) returning.current = false
        else return
      }
      follow.current = remaining <= (follow.current ? 48 : 2)
      setAway(!follow.current)
    }}>
      {showRequirement && <details className="formation-requirement" open={!hasContent}>
        <summary>编队需求</summary>
        <Markdown text={requirement} />
        <button type="button" className="secondary-button" onClick={() => workbench.editDraft(seat.id, (draft) => ({ ...draft, prompt: requirement }))}>填入输入框</button>
      </details>}
      {!hasContent && !showRequirement ? <div className="chat-empty">
        <div className="empty-icon"><Inbox size={26} strokeWidth={1.5} /></div>
        <h2>{!transcript.ready && online ? '正在同步会话' : title}</h2>
        <p>{observedRunning ? '席位正在原生 Agent 中执行，正在同步会话…' :
          !transcript.ready ? online ? '正在读取消息历史…' : '连接网关后载入消息历史' : '发送第一条消息以开始工作'}</p>
      </div> : <ChatOutputContext.Provider value={outputContext}><div className="timeline-content" ref={content}>
        {turns.map((entries, index) => <TimelineTurn key={entries[0].item.itemId} entries={entries} seatId={seat.id}
          workbench={workbench} target={target} online={online} collapse={collapseSteps} typewriter={typewriter}
          active={!!activeTurn && entries[0].item.turnId === activeTurn && index === turns.length - 1} revealThrough={revealThrough}
          editableItemId={entries.some(({ item }) => item.itemId === editableItemId) ? editableItemId : undefined}
          historical={index < turns.length - 1 && !entries.some(({ item }) => inProgress(item))} detachProcess={detachProcess && index === turns.length - 1}
          defaultRestoreGitCheckpoint={isGitRepository}
          canResume={canResume}
          resuming={resuming}
          onResume={canResume ? handleResume : undefined}
          onRegenerate={canRegenerate ? handleRegenerate : undefined}
          onFork={canFork ? handleFork : undefined}
          onRevert={canRevert ? handleRevert : undefined} />)}
        {unboundFailures.map((receipt) => <Receipt key={`${receipt.seatId}:${receipt.clientRequestId}`} receipt={receipt} routeSeatId={seat.id} workbench={workbench} online={online}
          canResume={canResume} resuming={resuming}
          onResume={canResume ? () => void handleResume(receipt.turnId || undefined) : undefined} />)}
        {!!plan?.steps.length && <PlanCard key={plan.turnId} steps={plan.steps} title="计划" live={!!activeTurn} />}
        {detachProcess && lastTurn && lastProcess && <div className="plan-activity">
          <ProcessSteps key={`activity:${activeTurn}`} entries={lastProcess.process} collapse={collapseSteps} active startedAt={lastTurn[0].item.updatedAt}
            workbench={workbench} target={target} online={online} typewriter={typewriter} revealThrough={revealThrough} />
        </div>}
      </div></ChatOutputContext.Provider>}
    </div>
    {away && hasContent && <div className="timeline-return"><button type="button" onClick={returnToBottom}>回到底部<ArrowDown size={14} /></button></div>}
    <Composer workbench={workbench} seat={seat} target={target} transcript={transcript} online={online} defaultPermissionMode={defaultPermissionMode} onDropDone={clearChatDrag} />
  </div>
})

const emptyDraft: ComposerDraft = { prompt: '' }
const emptyInbox: WorkbenchSessionInboxItem[] = []

const Composer = memo(function Composer({ workbench, seat, target, transcript, online, defaultPermissionMode, onDropDone }: {
  workbench: Workbench; seat: WorkbenchSeatSession; target?: WorkbenchAgentTarget; transcript: Transcript; online: boolean; defaultPermissionMode: WorkbenchPermissionMode; onDropDone: () => void
}) {
  const draft = useStore(workbench.store, (state) => state.drafts[seat.id] ?? emptyDraft)
  const outgoing = useStore(workbench.store, (state) => state.outgoing[seat.id] ?? emptyOutgoing)
  const inboxItems = useStore(workbench.store, (state) => state.inboxBySeat?.[seat.id] ?? emptyInbox)
  const legacyPermission = useStore(workbench.store, (state) => state.legacyPermissions[seat.id])
  const followUpMode = useStore(workbench.store, (state) => state.preferences.followUpMode)
  const formationMember = useStore(workbench.store, (state) => formationMemberForSeat(state, seat))
  const targets = useStore(workbench.store, (state) => state.targets)
  const cancelling = !!draft.busy
  const [inboxBusy, setInboxBusy] = useState(false)
  const input = useRef<HTMLTextAreaElement>(null)
  const filePicker = useRef<HTMLInputElement>(null)
  const contextFilePicker = useRef<HTMLInputElement>(null)
  const contextFolderPicker = useRef<HTMLInputElement>(null)
  const [dragging, setDragging] = useState(false)
  const clearComposerDrag = useCallback(() => {
    setDragging(false)
    onDropDone()
  }, [onDropDone])
  useEffect(() => { setDragging(false) }, [seat.id])
  useGlobalDragReset(clearComposerDrag)
  const [dirInputOpen, setDirInputOpen] = useState(false)
  const [dirInputValue, setDirInputValue] = useState('')
  const [dirBusy, setDirBusy] = useState(false)
  const [aggregatedGroups, setAggregatedGroups] = useState<BdtoolAggregatedModelGroup[]>([])
  const seatWorkspace = useStore(workbench.store, (state) => state.workspaces.find((w) => w.id === seat.workspaceId))
  const { openContextMenu } = useContextMenu()
  const { isEnabled, externalQuickPrompts } = usePluginHost()
  const modelHubEnabled = isEnabled(PLUGIN_IDS.modelHub)

  useEffect(() => {
    if (!online || (target?.instanceId !== 'direct-model' && target?.provider !== 'opencode') || !modelHubEnabled) {
      if (!modelHubEnabled) setAggregatedGroups([])
      return
    }
    let active = true
    void bdtoolApi.aggregatedModels().then((res) => {
      if (active && Array.isArray(res?.groups)) setAggregatedGroups(res.groups)
    }, () => {})
    return () => { active = false }
  }, [online, target?.instanceId, target?.provider, targets, modelHubEnabled])
  const receipt = transcript.receipts.at(-1)
  const current = pendingReceipt(transcript.receipts)
  const active = seat.running || !!current
  const observing = seat.owner === 'formation' && !!formationMember?.running && !seat.running
  const readOnly = seat.archived || seat.nativeFormationSeat || formationMember?.dispatchMode === 'native' || observing ||
    seat.owner === 'relay' || (seat.owner === 'formation' && !seat.formationMemberId)

  useEffect(() => {
    function onQuote(event: Event) {
      const text = (event as CustomEvent<string>).detail
      if (!text || readOnly) return
      workbench.editDraft(seat.id, (current) => ({ ...current, prompt: current.prompt ? `${current.prompt}\n${text}` : text }))
      input.current?.focus()
    }
    window.addEventListener('bdtool:quote-to-composer', onQuote)
    return () => window.removeEventListener('bdtool:quote-to-composer', onQuote)
  }, [workbench, seat.id, readOnly])
  const permissionMode = draft.permissionMode ?? seat.permissionMode ?? legacyPermission ?? defaultPermissionMode
  const savedModel = baseModelSelection(target, seat.model || '')
  const model = draft.model ?? savedModel.model
  const thinkingList = allowedThinking(target, model)
  const selectedThinking = draft.thinking ?? (thinkingList.includes(seat.thinking) ? seat.thinking : savedModel.thinking)
  const thinking = thinkingList.includes(selectedThinking) ? selectedThinking : ''
  const defaultThinking = defaultThinkingForModel(target, model)
  const savedThinking = draft.thinking === undefined && (seat.model || '') === model ? seat.thinking : ''
  const managedThinking = savedThinking || (target?.provider === 'cursor' ? undefined : defaultThinking)
  const managedModel = seat.model || (seat.externalSessionId && target?.defaultModel ? `默认 · ${target.defaultModel}` : target?.defaultModel)
  const images = draft.images ?? []
  const contexts = draft.contexts ?? []
  const supportsImages = target?.capabilities.supportsImages === true
  const supportsNativeSteer = target?.capabilities.supportsSteer === true && target?.capabilities.steerMode !== 'interrupt'
  const supportsInterruptSteer = target?.capabilities.steerMode === 'interrupt'
  const canAddImages = supportsImages && !readOnly && online
  const canAddContexts = !readOnly && online
  const imagesPending = images.some((image) => !image.attachment)
  const contextsPending = contexts.some((ctx) => !ctx.context && !ctx.error)
  const deliveryLocked = !!outgoing.delivery || deliveryIsLocked(transcript)
  const questionPending = pendingFollowUpQuestion(transcript)
  const canSend = !readOnly && online && !deliveryLocked && !questionPending && !imagesPending && !contextsPending && (!images.length || supportsImages) && (!!draft.prompt.trim() || !!images.length || !!contexts.length)
  const waitingJobs = outgoing.queue.filter((job) =>
    job.key !== outgoing.sending && job.key !== outgoing.awaiting?.jobKey && job.key !== outgoing.steerAwaiting?.jobKey)
  const failedJob = waitingJobs.find((job) => job.failure)
  const failure = failedJob?.failure
  const delivery = outgoing.delivery
  const hasUnknownReceipts = transcript.receipts.some((receipt) => receipt.state === 'deliveryUnknown')
  const showDeliveryNotice = !!delivery || (transcript.deliveryUnknownPending && !hasUnknownReceipts)

  useLayoutEffect(() => {
    if (!seat.permissionMode) workbench.pinLegacyPermission(seat.id)
  }, [workbench, seat.id, seat.permissionMode])

  function edit(patch: Partial<ComposerDraft>) {
    workbench.editDraft(seat.id, (draft) => ({ ...draft, ...patch }))
  }

  const slash = useSlashTemplates(draft.prompt, readOnly || !online, (text) => {
    edit({ prompt: text })
    input.current?.focus()
  })

  function changeModel(next: string) {
    edit({ model: next, thinking: allowedThinking(target, next).includes(thinking) ? thinking : '' })
  }

  useLayoutEffect(() => {
    const field = input.current
    if (field) {
      field.style.height = 'auto'
      field.style.height = `${Math.min(field.scrollHeight, 190)}px`
    }
  }, [draft.prompt])

  function submit() {
    if (!canSend) return
    const attachmentIds = images.flatMap((image) => image.attachment ? [image.attachment.attachmentId] : [])
    const contextIds = contexts.flatMap((ctx) => ctx.context ? [ctx.context.contextId] : [])
    const data = { prompt: draft.prompt.trim() || undefined, model: target?.capabilities.supportsModelSelection ? model : undefined,
      thinking: target && (target.capabilities.supportsThinking || seat.thinking) ? thinking : undefined,
      ...(target?.capabilities.supportsPermissionMode ? { permissionMode } : {}),
      attachmentIds: attachmentIds.length ? attachmentIds : undefined,
      contextIds: contextIds.length ? contextIds : undefined }
    const previous = draft.request
    const request: WorkbenchSendMessageRequest = previous && previous.prompt === data.prompt && previous.model === data.model && previous.thinking === data.thinking &&
      previous.permissionMode === data.permissionMode &&
      JSON.stringify(previous.attachmentIds ?? []) === JSON.stringify(attachmentIds) &&
      JSON.stringify(previous.contextIds ?? []) === JSON.stringify(contextIds)
      ? previous : { ...data, clientRequestId: crypto.randomUUID() }
    workbench.outgoing.submit(seat.id, request, supportsNativeSteer)
  }

  async function pickContextFiles() {
    if (!canAddContexts) return
    try {
      const picked = await workbench.api.pickFiles()
      if (!picked.supported) {
        contextFilePicker.current?.click()
        return
      }
      if (!picked.cancelled && picked.paths.length) {
        await workbench.linkSeatPaths(seat.id, picked.paths, false)
      }
    } catch (failure) {
      edit({ contextError: errorText(failure) })
    }
  }

  async function pickContextFolder(bindAsWorkingDir = false) {
    if (!canAddContexts || dirBusy) return
    setDirBusy(true)
    try {
      const picked = await workbench.api.pickFolder()
      if (!picked.supported) {
        if (bindAsWorkingDir) {
          setDirInputValue(seat.workingDirectory || '')
          setDirInputOpen(true)
        } else {
          contextFolderPicker.current?.click()
        }
        return
      }
      if (!picked.cancelled && picked.path) {
        if (bindAsWorkingDir) {
          await workbench.updateSeat(seat.id, { workingDirectory: picked.path })
        } else {
          await workbench.linkSeatPaths(seat.id, [picked.path], true)
        }
      }
    } catch (failure) {
      edit({ contextError: errorText(failure) })
    } finally {
      setDirBusy(false)
    }
  }

  async function applyWorkingDirectory(path: string) {
    const trimmed = path.trim()
    setDirBusy(true)
    try {
      await workbench.updateSeat(seat.id, { workingDirectory: trimmed || null })
      setDirInputOpen(false)
    } catch (failure) {
      edit({ contextError: errorText(failure) })
    } finally {
      setDirBusy(false)
    }
  }

  const [stopping, setStopping] = useState(false)
  const [forceReady, setForceReady] = useState(false)
  const forceStopTimer = useRef<ReturnType<typeof setTimeout> | undefined>(undefined)
  const [resuming, setResuming] = useState(false)
  const [dismissedResumeKey, setDismissedResumeKey] = useState('')

  useEffect(() => {
    if (!active) {
      setStopping(false)
      setForceReady(false)
      if (forceStopTimer.current) {
        clearTimeout(forceStopTimer.current)
        forceStopTimer.current = undefined
      }
    }
  }, [active, seat.id])

  useEffect(() => {
    setStopping(false)
    setForceReady(false)
    setResuming(false)
    setDismissedResumeKey('')
    if (forceStopTimer.current) {
      clearTimeout(forceStopTimer.current)
      forceStopTimer.current = undefined
    }
  }, [seat.id])

  useEffect(() => () => {
    if (forceStopTimer.current) clearTimeout(forceStopTimer.current)
  }, [])

  useEffect(() => {
    if (!seat.running || !online || typeof workbench.api?.listInbox !== 'function') return
    void workbench.listInbox?.(seat.id).catch(() => {})
  }, [workbench, seat.id, seat.running, online])

  async function cancel(force = false) {
    if (!online || readOnly || !target?.capabilities.supportsCancel) return
    if (!force && (stopping || workbench.store.getState().drafts[seat.id]?.busy)) return
    setStopping(true)
    if (force) {
      if (forceStopTimer.current) {
        clearTimeout(forceStopTimer.current)
        forceStopTimer.current = undefined
      }
    } else {
      setForceReady(false)
      if (forceStopTimer.current) clearTimeout(forceStopTimer.current)
      forceStopTimer.current = setTimeout(() => {
        forceStopTimer.current = undefined
        setForceReady(true)
      }, 1_500)
    }
    edit({ busy: true, error: '' })
    try {
      if (typeof workbench.cancelTurn === 'function') {
        await workbench.cancelTurn(seat.id, { force })
      } else if (force) {
        await workbench.api.cancel(seat.id, { force: true })
      } else {
        await workbench.api.cancel(seat.id)
      }
    } catch (failure) {
      edit({ error: errorText(failure) })
      if (!force) {
        setForceReady(true)
        if (forceStopTimer.current) {
          clearTimeout(forceStopTimer.current)
          forceStopTimer.current = undefined
        }
      }
    } finally {
      edit({ busy: false })
    }
  }

  const latestTerminalReceipt = useMemo(() => {
    for (let i = transcript.receipts.length - 1; i >= 0; i--) {
      const entry = transcript.receipts[i]
      if (entry.state === 'completed' || entry.state === 'failed' || entry.state === 'cancelled') return entry
    }
    return undefined
  }, [transcript.receipts])

  const latestTurnCancelled = useMemo(() => {
    if (latestTerminalReceipt) {
      if (latestTerminalReceipt.state !== 'cancelled') return undefined
      if (latestTerminalReceipt.errorMessage?.includes('已按引导请求中断')) return undefined
      const lastItem = transcript.items.at(-1)
      if (lastItem && lastItem.kind === 'assistantMessage' && lastItem.status === 'completed' &&
          latestTerminalReceipt.turnId && lastItem.turnId && lastItem.turnId !== latestTerminalReceipt.turnId) {
        return undefined
      }
      const key = latestTerminalReceipt.turnId || latestTerminalReceipt.clientRequestId
      return { key, turnId: latestTerminalReceipt.turnId || undefined }
    }
    const lastItem = transcript.items.at(-1)
    if (!lastItem) return undefined
    if (lastItem.turnId && transcript.receipts.some((entry) =>
      entry.turnId === lastItem.turnId && entry.state === 'cancelled' && entry.errorMessage?.includes('已按引导请求中断'))) {
      return undefined
    }
    const lastTurnItems = lastItem.turnId
      ? transcript.items.filter((entry) => entry.turnId === lastItem.turnId)
      : [lastItem]
    if (lastTurnItems.some((entry) => entry.status === 'cancelled')) {
      const key = lastItem.turnId || lastItem.itemId
      return { key, turnId: lastItem.turnId || undefined }
    }
    return undefined
  }, [latestTerminalReceipt, transcript.items, transcript.receipts])

  const canResume = !active && !readOnly && online && !deliveryLocked && !questionPending
  const showResumeBanner = canResume && !seat.running && !!latestTurnCancelled && dismissedResumeKey !== latestTurnCancelled.key
  const steerActive = active && followUpMode === 'steer' && supportsNativeSteer
  const canUpdateFollowUpMode = typeof workbench.updatePreferences === 'function'
  const sendTitle = steerActive ? '发送引导' : active ? '加入待发送队列' : '发送'
  const [interruptSteering, setInterruptSteering] = useState(false)
  useEffect(() => { setInterruptSteering(false) }, [seat.id])
  const canInterruptSteer = active && supportsInterruptSteer && !!draft.prompt.trim() && online && !readOnly && !cancelling && !interruptSteering && !deliveryLocked && !questionPending && !imagesPending && !contextsPending

  async function handleInterruptSteer() {
    const promptText = draft.prompt.trim()
    if (!canInterruptSteer || !promptText) return
    setInterruptSteering(true)
    edit({ error: '' })
    const attachmentIds = images.flatMap((image) => image.attachment ? [image.attachment.attachmentId] : [])
    const contextIds = contexts.flatMap((ctx) => ctx.context ? [ctx.context.contextId] : [])
    try {
      const response = await workbench.api.steer(seat.id, {
        clientRequestId: crypto.randomUUID(),
        prompt: promptText,
        ...(attachmentIds.length ? { attachmentIds } : {}),
        ...(contextIds.length ? { contextIds } : {}),
        expectedTurnId: seat.activeTurnId ?? undefined,
        forceInterrupt: true,
      })
      if (response?.seat && response?.receipt && typeof workbench.reconcileSend === 'function') {
        workbench.reconcileSend(response.seat, response.receipt)
      }
      edit({ prompt: '', request: undefined, images: [], imageError: '', contexts: [], contextError: '', error: '' })
      if (typeof workbench.api?.history === 'function' && workbench.store.getState().connection === 'online') {
        void workbench.api.history(seat.id)
          .then((snapshot) => {
            if (snapshot?.seat?.id && typeof workbench.reconcileHistory === 'function') {
              workbench.reconcileHistory(snapshot)
            }
          })
          .catch(() => {})
      }
    } catch (failure) {
      edit({ error: errorText(failure) })
    } finally {
      setInterruptSteering(false)
    }
  }

  async function handleResume(turnId?: string) {
    if (!canResume || resuming) return
    setResuming(true)
    edit({ error: '' })
    try {
      await executeResumeTurn(workbench, seat, target, {
        turnId,
        model,
        thinking,
        permissionMode,
      })
    } catch (failure) {
      edit({ error: errorText(failure) })
    } finally {
      setResuming(false)
    }
  }

  const canEnqueueInbox = seat.running && !readOnly && online && !!draft.prompt.trim() && !inboxBusy && typeof workbench.api?.enqueueInbox === 'function'

  async function handleEnqueueInbox() {
    const promptText = draft.prompt.trim()
    if (!promptText || !seat.running || !online || inboxBusy || typeof workbench.api?.enqueueInbox !== 'function') return
    setInboxBusy(true)
    edit({ error: '' })
    try {
      if (typeof workbench.enqueueInbox === 'function') {
        await workbench.enqueueInbox(seat.id, {
          clientRequestId: crypto.randomUUID(),
          prompt: promptText,
          mode: followUpMode,
        })
      } else {
        await workbench.api.enqueueInbox(seat.id, {
          clientRequestId: crypto.randomUUID(),
          prompt: promptText,
          mode: followUpMode,
        })
      }
      edit({ prompt: '' })
    } catch (failure) {
      edit({ error: errorText(failure) })
    } finally {
      setInboxBusy(false)
    }
  }

  async function handleRemoveInbox(inboxId: string) {
    if (!online || inboxBusy) return
    setInboxBusy(true)
    try {
      if (typeof workbench.removeInbox === 'function') {
        await workbench.removeInbox(seat.id, inboxId)
      } else if (typeof workbench.api?.removeInbox === 'function') {
        await workbench.api.removeInbox(seat.id, inboxId)
      }
    } catch (failure) {
      edit({ error: errorText(failure) })
    } finally {
      setInboxBusy(false)
    }
  }

  return <div className="composer-region">
    {outgoing.sending && <p className="composer-sending" role="status"><LoaderCircle className="spin" size={13} />正在发送…</p>}
    {receipt && !isFailedReceipt(receipt) &&
      !transcript.items.some((item) => item.turnId && item.turnId === receipt.turnId) &&
      <Receipt receipt={receipt} routeSeatId={seat.id} workbench={workbench} online={online}
        canResume={canResume} resuming={resuming}
        onResume={canResume ? () => void handleResume(receipt.turnId || undefined) : undefined} />}
    {showResumeBanner && latestTurnCancelled && (
      <div className="resume-stopped-banner" role="status">
        <span className="resume-stopped-text">
          <CircleAlert size={13} />
          <span>上次执行已中止</span>
        </span>
        <div className="resume-stopped-actions">
          <button
            type="button"
            className="secondary-button receipt-action-button resume-button"
            disabled={resuming}
            onClick={() => void handleResume(latestTurnCancelled.turnId)}
          >
            <Play size={12} /> {resuming ? '正在恢复…' : '恢复继续'}
          </button>
          <button
            type="button"
            className="text-button resume-dismiss-button"
            disabled={resuming}
            onClick={() => setDismissedResumeKey(latestTurnCancelled.key)}
          >
            忽略
          </button>
        </div>
      </div>
    )}
    {active && supportsNativeSteer && followUpMode === 'steer' && !readOnly &&
      <p className="queue-info">本轮权限 · {seat.permissionMode ? permissionLabels[seat.permissionMode] : '等待席位确认'}
        {permissionMode !== seat.permissionMode && ' · 所选权限将在下一轮生效'}</p>}
    {outgoing.info && <p className="queue-info" role="status">{outgoing.info}</p>}
    {showDeliveryNotice && <div className="receipt event-error" role="alert">
      <span>{delivery?.message ?? '服务端仍有待核对的送达记录，发送已暂停'}{delivery?.error && ` · ${delivery.error}`}</span>
      {!hasUnknownReceipts && <button type="button" className="secondary-button receipt-action-button" disabled={!online || delivery?.checking}
        onClick={() => void workbench.outgoing.refreshDelivery(seat.id)}>{delivery?.checking ? '正在刷新…' : '刷新送达状态'}</button>}
    </div>}
    {!!waitingJobs.length && <section className="message-queue" aria-label="待发送队列">
      <header><strong>待发送队列 ({waitingJobs.length})</strong>
        {failedJob && failure && <div className="settings-actions">
          {failure.nextTurn && <button type="button" className="text-button" onClick={() => workbench.outgoing.discard(seat.id, failedJob.key)}>取消</button>}
          <button type="button" className="text-button" disabled={!online || failure.blocked || deliveryLocked}
            onClick={() => workbench.outgoing.retry(seat.id, failedJob.key)}>{failure.nextTurn ? '作为新轮发送' : '重发'}</button>
        </div>}
      </header>
      {failure && <p className="queue-failure" role="alert">{failure.message}</p>}
      <ol>{waitingJobs.map((job, index) => <li key={job.key}>
        <span className="truncate" title={job.prompt}>{job.prompt || `${job.images.length} 张图片`}</span>
        <IconButton label={`移除排队消息 ${index + 1}`} disabled={delivery?.jobKeys.includes(job.key)}
          onClick={() => workbench.outgoing.discard(seat.id, job.key)}><X size={13} /></IconButton>
      </li>)}</ol>
    </section>}
    {seat.running && !!inboxItems.length && <section className="message-queue session-inbox" aria-label="后台 Inbox 队列">
      <header><strong>后台 Inbox ({inboxItems.length})</strong></header>
      <ol>{inboxItems.map((entry) => <li key={entry.inboxId}>
        <span className="truncate" title={entry.prompt}>{entry.prompt}</span>
        <button type="button" className="text-button" disabled={!online || inboxBusy}
          onClick={() => void handleRemoveInbox(entry.inboxId)}>取消</button>
      </li>)}</ol>
    </section>}
    <ErrorLine>{draft.error}</ErrorLine>
    <SeatLinkedContextBar
      seatId={seat.id}
      workingDirectory={seat.workingDirectory}
      isGeneralWorkspace={!!seatWorkspace?.isGeneral && seat.workingDirectory === seatWorkspace.rootPath}
      linkedContexts={seat.linkedContexts}
      disabled={!canAddContexts || dirBusy}
      workbench={workbench}
      onPickDirectory={() => void pickContextFolder(true)}
    />
    {dirInputOpen && (
      <div className="seat-dir-editor">
        <input
          type="text"
          aria-label="输入工作目录路径"
          placeholder="输入本地目录路径（留空恢复默认）"
          value={dirInputValue}
          onChange={(e) => setDirInputValue(e.target.value)}
        />
        <button type="button" className="primary-button" disabled={dirBusy} onClick={() => void applyWorkingDirectory(dirInputValue)}>确定</button>
        <button type="button" className="secondary-button" disabled={dirBusy} onClick={() => setDirInputOpen(false)}>取消</button>
      </div>
    )}
    <form className={`composer ${dragging ? 'composer-dragging' : ''} ${active ? 'composer-active' : ''}`} onSubmit={(event) => { event.preventDefault(); submit() }}
      onDragOver={(event) => {
        if (!isFileDrag(event.dataTransfer)) return
        event.preventDefault()
        if (canAddContexts) setDragging(true)
      }} onDragLeave={(event) => {
        if (!(event.relatedTarget instanceof Node) || !event.currentTarget.contains(event.relatedTarget)) setDragging(false)
      }} onDrop={(event) => {
        clearComposerDrag()
        if (!canAddContexts) return
        const items = Array.from(event.dataTransfer.items ?? [])
        const hasEntryApi = items.some((item) => typeof (item as DataTransferItem & { webkitGetAsEntry?: unknown }).webkitGetAsEntry === 'function')
        if (hasEntryApi) {
          event.preventDefault()
          event.stopPropagation()
          void workbench.addDroppedEntries(seat.id, event.dataTransfer)
          return
        }
        const files = Array.from(event.dataTransfer.files ?? [])
        if (!files.length) return
        event.preventDefault()
        event.stopPropagation()
        const imgs = files.filter(isImageFile)
        const others = files.filter((file) => !isImageFile(file))
        if (imgs.length && canAddImages) void workbench.addImages(seat.id, imgs)
        if (others.length) void workbench.addContextFiles(seat.id, others)
      }}>
      {!!images.length && <DraftImages images={images} disabled={readOnly} remove={(id) => workbench.editDraft(seat.id, (draft) => ({
        ...draft, imageError: '', images: draft.images?.filter((image) => image.id !== id),
      }))} />}
      <DraftContextChips
        items={contexts}
        disabled={readOnly}
        seatId={seat.id}
        workbench={workbench}
        remove={(id) => workbench.editDraft(seat.id, (draft) => ({
          ...draft, contextError: '', contexts: draft.contexts?.filter((entry) => entry.id !== id),
        }))}
      />
      <ErrorLine>{draft.imageError}</ErrorLine>
      <ErrorLine>{draft.contextError}</ErrorLine>
      <SlashTemplateMenu open={slash.open} matches={slash.matches} activeIndex={slash.activeIndex} onSelect={slash.select} />
      {active && !readOnly && (
        <div className="composer-running-bar">
          <span className="composer-running-status">
            <span className="activity-dot" aria-hidden="true" />
            <span>
              {supportsNativeSteer
                ? (steerActive ? '运行中 · 引导模式' : '运行中 · 排队模式')
                : supportsInterruptSteer
                  ? '运行中 · 发送将排入下一轮（不打断当前任务）'
                  : '运行中 · 排队模式'}
            </span>
          </span>
          {supportsNativeSteer ? (
            canUpdateFollowUpMode ? (
              <div className="composer-mode-switch" role="group" aria-label="运行中消息模式">
                <button
                  type="button"
                  className={`composer-mode-pill ${followUpMode === 'steer' ? 'active' : ''}`}
                  aria-pressed={followUpMode === 'steer'}
                  onClick={() => workbench.updatePreferences({ followUpMode: 'steer' })}
                  title="发送消息将直接引导当前运行中的任务"
                >
                  引导当前任务
                </button>
                <button
                  type="button"
                  className={`composer-mode-pill ${followUpMode === 'queue' ? 'active' : ''}`}
                  aria-pressed={followUpMode === 'queue'}
                  onClick={() => workbench.updatePreferences({ followUpMode: 'queue' })}
                  title="发送消息将排入队列，等待本轮结束后自动发送"
                >
                  排入下一轮
                </button>
              </div>
            ) : (
              <span className="composer-mode-pill readonly">
                {steerActive ? '引导当前任务' : '排入下一轮'}
              </span>
            )
          ) : supportsInterruptSteer ? (
            <div className="composer-running-actions">
              <span className="composer-mode-pill readonly">排入下一轮</span>
              <button
                type="button"
                className="secondary-button composer-interrupt-steer-button"
                disabled={!canInterruptSteer}
                title="中断当前运行步骤，并立即以输入内容引导下一轮"
                onClick={() => void handleInterruptSteer()}
              >
                {interruptSteering ? '正在中断引导…' : '中断并引导'}
              </button>
            </div>
          ) : (
            <span className="composer-mode-pill readonly">排入下一轮</span>
          )}
        </div>
      )}
      <textarea ref={input} rows={1} value={draft.prompt} readOnly={readOnly} aria-label="消息内容"
        placeholder={observing ? '此席位正在原生 Agent 中执行' : readOnly ? '此席位由编队或联调控制' :
          !online ? '等待网关连接…' : questionPending ? '请先回答或跳过 Agent 的提问' :
            active ? (steerActive ? '运行中 · 输入引导消息，直接注入或引导当前执行…' : '运行中 · 输入后续消息，本轮结束后自动发送…') :
              '给 Agent 发消息…'} onChange={(event) => edit({ prompt: event.target.value })}
        onContextMenu={(event) => openContextMenu(event, [
          {
            id: 'chat-paste', label: '从剪贴板粘贴', icon: <ClipboardPaste size={13} />, disabled: readOnly,
            onSelect: () => {
              void navigator.clipboard?.readText().then((clip) => {
                if (clip) edit({ prompt: draft.prompt ? `${draft.prompt}${clip}` : clip })
              }, () => {})
            },
          },
          { id: 'chat-clear', label: '清空输入框', icon: <Eraser size={13} />, disabled: readOnly || !draft.prompt, onSelect: () => edit({ prompt: '' }) },
          { id: 'sep-c1', separator: true },
          { id: 'chat-tpl-1', label: '插入：检查当前 Unity 场景与报错', icon: <Sparkles size={13} />, disabled: readOnly, onSelect: () => { edit({ prompt: '检查当前 Unity 场景结构与 Console 报错' }); input.current?.focus() } },
          { id: 'chat-tpl-2', label: '插入：检查最近修改的脚本与 Prefab', icon: <Sparkles size={13} />, disabled: readOnly, onSelect: () => { edit({ prompt: '审查最近修改的脚本与 Prefab 是否有潜在问题' }); input.current?.focus() } },
          ...externalQuickPrompts.map((qp) => ({
            id: `chat-ext-${qp.pluginId}-${qp.id}`, label: `[${qp.pluginName}] ${qp.label}`, icon: <Sparkles size={13} />, disabled: readOnly,
            onSelect: () => { edit({ prompt: qp.prompt }); input.current?.focus() },
          })),
        ])}
        onPaste={(event) => {
          if (!canAddContexts) return
          const files = Array.from(event.clipboardData.files ?? [])
          const pasted = files.length ? files : Array.from(event.clipboardData.items ?? []).flatMap((item) => item.getAsFile() ?? [])
          if (!pasted.length) return
          event.preventDefault()
          const imgs = pasted.filter(isImageFile)
          const others = pasted.filter((file) => !isImageFile(file))
          if (imgs.length && canAddImages) void workbench.addImages(seat.id, imgs)
          if (others.length) void workbench.addContextFiles(seat.id, others)
        }}
        onKeyDown={(event) => {
          if (slash.handleKeyDown(event)) return
          if (event.key === 'Enter' && !event.shiftKey && !event.nativeEvent.isComposing && event.keyCode !== 229) {
            event.preventDefault()
            submit()
          }
        }} />
      <div className="composer-controls">
        <div className="composer-options">
          {target && <AgentMark target={target} />}
          <input ref={filePicker} hidden type="file" accept={imageMimeTypes.join(',')} multiple onChange={(event) => {
            const files = Array.from(event.currentTarget.files ?? [])
            event.currentTarget.value = ''
            if (canAddImages && files.length) void workbench.addImages(seat.id, files)
          }} />
          <input ref={contextFilePicker} hidden type="file" multiple onChange={(event) => {
            const files = Array.from(event.currentTarget.files ?? [])
            event.currentTarget.value = ''
            if (!canAddContexts || !files.length) return
            const imgs = files.filter(isImageFile)
            const others = files.filter((file) => !isImageFile(file))
            if (imgs.length && canAddImages) void workbench.addImages(seat.id, imgs)
            if (others.length) void workbench.addContextFiles(seat.id, others)
          }} />
          <input ref={contextFolderPicker} hidden type="file" {...({ webkitdirectory: '', directory: '' } as Record<string, string>)} multiple onChange={(event) => {
            const files = Array.from(event.currentTarget.files ?? [])
            event.currentTarget.value = ''
            if (!canAddContexts || !files.length) return
            const folders = groupDirectoryInputFiles(files)
            if (folders.length) void workbench.addContextFolders(seat.id, folders)
          }} />
          <span title={supportsImages ? undefined : '此 Agent 暂不支持图片'}><IconButton label="添加图片" disabled={!canAddImages} onClick={() => filePicker.current?.click()}><Paperclip size={15} /></IconButton></span>
          <IconButton label="连接文件" title="选择或拖拽文件到对话" disabled={!canAddContexts} onClick={() => void pickContextFiles()}><FilePlus2 size={15} /></IconButton>
          <IconButton label="连接文件夹" title="选择或拖拽文件夹到对话" disabled={!canAddContexts} onClick={() => void pickContextFolder(false)}><FolderPlus size={15} /></IconButton>
          {target?.capabilities.supportsModelSelection && (target.modelList.length > 0 || aggregatedGroups.some((g) => g.models.length > 0)) ? (
            <StyledSelect variant="chip" aria-label="模型" value={model} disabled={readOnly} onChange={changeModel}>
              <option value="">{target.defaultModel ? `默认模型 · ${formatModelSelectionLabel(target.defaultModel, aggregatedGroups)}` : '默认模型'}</option>
              {target.instanceId === 'direct-model' && aggregatedGroups.some((g) => g.models.length > 0)
                ? aggregatedGroups.map((group) => (
                    <optgroup key={group.profileId} label={group.displayName}>
                      {group.models.map((m) => (
                        <option key={m.selectionKey} value={m.selectionKey}>{m.modelId}</option>
                      ))}
                    </optgroup>
                  ))
                : [...new Set([model, ...target.modelList].filter(Boolean))].map((value) => (
                    <option key={value} value={value}>{formatModelSelectionLabel(value, aggregatedGroups)}</option>
                  ))}
            </StyledSelect>
          ) : target?.instanceId === 'direct-model' && (
            <button type="button" className="home-chip home-more" title="前往模型与密钥添加 API Key 并启用模型"
              onClick={() => window.dispatchEvent(new CustomEvent('bdtool:open-models'))}>
              <KeyRound size={12} />配置模型
            </button>
          )}
          {target?.provider === 'opencode' && target.modelList.length === 0 ? (
            <span className="composer-meta-pill" title="未读取到 OpenCode 模型列表，请在当前工程运行 opencode models 检查可用模型。">
              {seat.model || 'OpenCode 默认模型'} · 无可选模型
            </span>
          ) : !target?.capabilities.supportsModelSelection && managedModel &&
            <span className="composer-meta-pill" title="模型由原生端控制">{managedModel}</span>}
          {!!thinkingList.length && <StyledSelect variant="chip" aria-label="思考档位" value={thinking} disabled={readOnly} onChange={(val) => edit({ thinking: val })}>
            <option value="">{defaultThinking && thinkingList.includes(defaultThinking) ? `默认思考档位 · ${defaultThinking}` : '默认思考档位'}</option>
            {thinkingList.map((value) => <option key={value}>{value}</option>)}
          </StyledSelect>}
          {!target?.capabilities.supportsThinking && managedThinking &&
            <span className="composer-meta-pill" title="思考档位由原生端控制">{managedThinking}</span>}
          {target && <PermissionPicker value={permissionMode} change={(permissionMode) => edit({ permissionMode })}
            supported={target.capabilities.supportsPermissionMode} disabled={readOnly} descriptions={target.capabilities.permissionModeDescriptions} />}
        </div>
        <div className="composer-buttons">
          {seat.running && !readOnly && typeof workbench.api?.enqueueInbox === 'function' && (
            <button type="button" className="secondary-button composer-inbox-button" disabled={!canEnqueueInbox}
              onClick={() => void handleEnqueueInbox()}>加入后台 Inbox</button>
          )}
          {active && (forceReady ? (
            <button
              type="button"
              className="stop-pill-button stop-button-force"
              aria-label="强制停止"
              title="再次点击强制终止当前轮次并恢复席位空闲"
              disabled={!online || readOnly || !target?.capabilities.supportsCancel}
              onClick={() => void cancel(true)}
            >
              <Square size={12} fill="currentColor" />
              <span>强制停止</span>
            </button>
          ) : stopping ? (
            <button
              type="button"
              className="stop-pill-button stop-button-stopping"
              aria-label="正在停止…"
              title="正在停止当前轮次…"
              disabled
            >
              <LoaderCircle size={13} className="spin" />
              <span>正在停止…</span>
            </button>
          ) : (
            <IconButton className="send-button stop-button" label="停止" disabled={cancelling || !online || readOnly || !target?.capabilities.supportsCancel}
              onClick={() => void cancel(false)}><Square size={14} fill="currentColor" /></IconButton>
          ))}
          <button type="submit" className="icon-button send-button" aria-label="发送" title={sendTitle} disabled={!canSend}><ArrowUp size={18} /></button>
        </div>
      </div>
    </form>
    <div className="composer-hint"><kbd>Enter</kbd> 发送 <span>·</span> <kbd>Shift + Enter</kbd> 换行</div>
  </div>
})
