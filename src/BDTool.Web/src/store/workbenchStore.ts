import { createStore } from 'zustand/vanilla'
import { conversationIndex } from './conversations'
import { WORKBENCH_PROTOCOL_VERSION } from '../types/workbench'
import type {
  WorkbenchApprovalDecision, WorkbenchBootstrapResponse, WorkbenchCancelResponse, WorkbenchCommandReceipt, WorkbenchEventEnvelope, WorkbenchFormationsResponse, WorkbenchHistoryResponse,
  WorkbenchImageAttachment, WorkbenchResumeTurnRequest, WorkbenchThreadGroup, WorkbenchWorkspace,
  WorkbenchSeatSession, WorkbenchSendMessageRequest, WorkbenchSendMessageResponse, WorkbenchServerWsMessage,
  WorkbenchSeatNoticeMessage, WorkbenchSeatUpdateRequest,
  WorkbenchPermissionMode, WorkbenchPreferences, WorkbenchContextAttachment,
  WorkbenchSessionInboxItem, WorkbenchToolPermissionRule, WorkbenchFormationProposal, WorkbenchResolveFormationProposalRequest,
} from '../types/workbench'
import { ApiError, createApi, createAuthenticationBootstrap, errorText, readToken, webSocketUrl } from '../lib/api'
import type { WorkbenchApi } from '../lib/api'
import { defaultPreferences, mergePreferencePatch } from '../lib/preferences'
import { isWindowUnfocused, triggerDesktopAlert } from '../lib/notifications'
import { readTaskNotificationMode } from '../lib/taskNotifications'
import { createWsClient } from '../lib/wsClient'
import type { ConnectionState } from '../lib/wsClient'
import { emptyTranscript, mergeEvent, mergeSnapshot, upsertReceipt } from './transcript'
import {
  extractDroppedBatch, imageMimeTypes, maxContextFileBytes, maxContextFiles, maxImageBytes, maxImages, readFileBase64, readImage,
} from '../lib/attachment'
import type { DroppedFolder } from '../lib/attachment'
import type { Transcript } from './transcript'
import { createOutgoing } from './outgoing'
import type { OutgoingSeat } from './outgoing'
import { createSettingsInventory } from './settingsInventory'
import type { WorkflowRun } from '../contracts/workflow'
import { normalizeWorkflowList, normalizeWorkflowRun } from '../components/WorkflowPipeline'

export interface WorkbenchNotificationItem {
  id: string
  kind: 'completed' | 'attention' | 'error'
  seatId: string
  seatTitle: string
  title: string
  summary: string
  timestamp: string
  read: boolean
}

export interface WorkbenchToastItem {
  id: string
  kind: 'completed' | 'attention' | 'error'
  seatId: string
  seatTitle: string
  title: string
  summary: string
  timestamp: string
}

export interface WorkbenchState extends Omit<WorkbenchBootstrapResponse, 'protocolVersion'> {
  workspaceId: string
  seatId: string
  transcripts: Record<string, Transcript>
  drafts: Record<string, ComposerDraft>
  outgoing: Record<string, OutgoingSeat>
  legacyPermissions: Record<string, WorkbenchPermissionMode>
  connection: ConnectionState
  bootstrapReady: boolean
  bootstrapError: string
  notice: string
  formations?: WorkbenchFormationsResponse
  archivingGroupIds: string[]
  preferencesCheck?: { checking: boolean; detail: string }
  notifications: WorkbenchNotificationItem[]
  toasts: WorkbenchToastItem[]
  unreadCompletedSeats: Record<string, number>
  backgroundAttentionSeats: Record<string, number>
  recentCompletedSeats: Record<string, number>
  inboxBySeat: Record<string, WorkbenchSessionInboxItem[]>
  patchRevision: number
  gitRevision: number
  unityRevision: number
  workflowRunsById: Record<string, WorkflowRun>
  workflowRevision: number
}

export interface DraftImage {
  id: string
  fileName: string
  attachment?: WorkbenchImageAttachment
  error?: string
}

export interface DraftContextItem {
  id: string
  kind: 'file' | 'folder'
  name: string
  sizeBytes: number
  fileCount?: number
  context?: WorkbenchContextAttachment
  error?: string
}

export interface ComposerDraft {
  prompt: string
  model?: string
  thinking?: string
  permissionMode?: WorkbenchPermissionMode
  rolePresetId?: string | null
  request?: WorkbenchSendMessageRequest
  busy?: boolean
  error?: string
  images?: DraftImage[]
  imageError?: string
  contexts?: DraftContextItem[]
  contextError?: string
}

type TerminalMessage = Extract<WorkbenchServerWsMessage, { type: 'terminal.output' | 'terminal.exit' }>

type Topology = Pick<WorkbenchState, 'workspaces' | 'groups' | 'seats'>

export function formationMemberForSeat(state: Pick<WorkbenchState, 'groups' | 'formations'>, seat: WorkbenchSeatSession) {
  const runId = state.groups.find((group) => group.id === seat.groupId)?.formationRunId
  return state.formations?.runs?.find((run) => run.runId === runId)?.members?.find((member) => member.id === seat.formationMemberId)
}

export function seatAttentionCount(
  state: Pick<WorkbenchState, 'transcripts' | 'backgroundAttentionSeats'>,
  seatId: string,
): number {
  const transcript = state.transcripts[seatId]
  if (transcript?.ready) {
    const pendingItems = transcript.items.filter((item) =>
      item.status === 'pending' && (item.kind === 'userInput' || item.kind === 'formationProposal' || (item.kind === 'approval' && !item.approval?.resolved)),
    ).length
    const unknownReceipts = transcript.receipts.filter((receipt) => receipt.state === 'deliveryUnknown').length
    return pendingItems + unknownReceipts
  }
  return state.backgroundAttentionSeats[seatId] ?? 0
}

export function seatUnreadCompletedCount(
  state: Pick<WorkbenchState, 'unreadCompletedSeats'>,
  seatId: string,
): number {
  return state.unreadCompletedSeats[seatId] ?? 0
}

export function totalBadgeCounts(
  state: Pick<WorkbenchState, 'seats' | 'groups' | 'transcripts' | 'backgroundAttentionSeats' | 'unreadCompletedSeats'>,
) {
  const { rootBySeat } = conversationIndex(state.seats, state.groups)
  let attentionTotal = 0
  let completedUnreadTotal = 0
  for (const id of rootBySeat.keys()) {
    attentionTotal += seatAttentionCount(state, id)
    completedUnreadTotal += seatUnreadCompletedCount(state, id)
  }
  return { attentionTotal, completedUnreadTotal, total: attentionTotal + completedUnreadTotal }
}

function upsert<T extends { id: string }>(items: T[], next: T) {
  return items.some((item) => item.id === next.id) ? items.map((item) => item.id === next.id ? next : item) : [next, ...items]
}

export function createWorkbench(providedApi?: WorkbenchApi, socketUrl = () => webSocketUrl(readToken())) {
  const api = providedApi ?? createApi(readToken)
  const settings = createSettingsInventory(api)
  const prepareAuthentication = providedApi ? undefined : createAuthenticationBootstrap(api.exchangeCode)
  const store = createStore<WorkbenchState>(() => ({
    workspaces: [], groups: [], seats: [], targets: [], workspaceId: '', seatId: '', transcripts: {}, drafts: {}, outgoing: {}, legacyPermissions: {},
    connection: 'offline', bootstrapReady: false, bootstrapError: '', notice: '', archivingGroupIds: [], preferences: defaultPreferences,
    notifications: [], toasts: [], unreadCompletedSeats: {}, backgroundAttentionSeats: {}, recentCompletedSeats: {}, inboxBySeat: {},
    patchRevision: 0, gitRevision: 0, unityRevision: 0,
    workflowRunsById: {}, workflowRevision: 0,
  }))
  const terminalChannels = new Map<string, { onMessage: (message: TerminalMessage) => void; onAttach: () => void }>()
  const gapTimers = new Map<string, ReturnType<typeof setTimeout>>()
  const handledSignals = new Set<string>()
  const flashTimers = new Map<string, ReturnType<typeof setTimeout>>()
  let bootVersion = 0
  let startupVersion = 0
  let resumeBootstrap = false
  let preloadedSettings = false
  const archiveChanges = new Map<string, boolean>()
  let formationVersion = 0
  let formationTimer: ReturnType<typeof setTimeout> | undefined
  let observedFormationSeat = ''
  let preferencesVersion = 0
  let queuedPreferences: Partial<WorkbenchPreferences> | undefined
  let savingPreferences: Partial<WorkbenchPreferences> | undefined
  let savedPreferences = defaultPreferences
  let savedTheme: WorkbenchState['theme']
  let checkingPreferences: Promise<void> | undefined

  function checkPreferences() {
    const check = store.getState().preferencesCheck
    if (!check || checkingPreferences) return checkingPreferences
    store.setState({ preferencesCheck: { ...check, checking: true } })
    checkingPreferences = api.preferences().then((saved) => {
      checkingPreferences = undefined
      preferencesVersion++
      savedPreferences = saved
      savedTheme = saved.theme
      store.setState({ preferences: saved, theme: saved.theme, preferencesCheck: undefined, notice: '已从服务端核对最新设置' })
      flushPreferences()
    }, (error: unknown) => {
      checkingPreferences = undefined
      store.setState({ preferencesCheck: { checking: false, detail: errorText(error) } })
    })
    return checkingPreferences
  }

  function flushPreferences() {
    if (savingPreferences || !queuedPreferences || store.getState().preferencesCheck) return
    const patch = queuedPreferences
    queuedPreferences = undefined
    savingPreferences = patch
    void api.savePreferences(patch).then((saved) => {
      savingPreferences = undefined
      preferencesVersion++
      savedPreferences = saved
      savedTheme = saved.theme
      const preferences = mergePreferencePatch(saved, queuedPreferences)
      store.setState({ preferences, theme: preferences.theme })
      flushPreferences()
    }, (error: unknown) => {
      savingPreferences = undefined
      preferencesVersion++
      if (!(error instanceof ApiError) || error.status < 400 || error.status >= 600) {
        store.setState({ preferencesCheck: { checking: false, detail: errorText(error) } })
        void checkPreferences()
        return
      }
      store.setState({
        preferences: mergePreferencePatch(savedPreferences, queuedPreferences),
        theme: queuedPreferences?.theme ?? savedTheme,
        notice: `设置保存失败，已恢复原值 · ${errorText(error)}`,
      })
      flushPreferences()
    })
  }

  function setPreferences(patch: Partial<WorkbenchPreferences>) {
    if (store.getState().preferencesCheck) return
    if (!savingPreferences && !queuedPreferences) {
      savedPreferences = store.getState().preferences
      savedTheme = store.getState().theme
    }
    preferencesVersion++
    store.setState((state) => ({ preferences: mergePreferencePatch(state.preferences, patch), theme: patch.theme ?? state.theme }))
    queuedPreferences = mergePreferencePatch(queuedPreferences ?? {}, patch)
    flushPreferences()
  }

  async function refreshFormations() {
    const version = ++formationVersion
    const formations = await api.formations()
    if (version === formationVersion) store.setState({ formations })
    return formations
  }

  async function syncFormationView() {
    const before = store.getState()
    if (before.connection !== 'online' || !before.bootstrapReady || !before.groups.some((group) => group.formationRunId && !group.archived)) return
    const formations = await refreshFormations()
    const current = store.getState()
    if (current.formations !== formations) return
    const seat = current.seats.find((entry) => entry.id === current.seatId)
    const member = seat && formationMemberForSeat(current, seat)
    if (!seat || seat.archived || seat.running || !member?.sessionId || member.role === 'coordinator' || member.dispatchMode !== 'session') {
      observedFormationSeat = ''
      return
    }
    const revision = JSON.stringify([seat.id, member.sessionId, member.lastAttemptId, !!member.running])
    if (revision === observedFormationSeat && !member.running) return
    const observed = await api.history(seat.id)
    if (store.getState().seatId !== seat.id) return
    receiveSnapshot(observed)
    observedFormationSeat = revision
  }

  function scheduleFormationView(version: number) {
    if (version !== startupVersion) return
    formationTimer = setTimeout(() => {
      formationTimer = undefined
      void syncFormationView().catch(reportError).finally(() => scheduleFormationView(version))
    }, 2_500)
  }

  function updateTranscript(seatId: string, update: (transcript: Transcript) => Transcript) {
    store.setState((state) => {
      if (state.bootstrapReady && !state.seats.some((seat) => seat.id === seatId)) return state
      const previous = state.transcripts[seatId] ?? emptyTranscript
      const next = update(previous)
      if (next === previous) return state
      const seats = state.seats.map((seat) => {
        if (seat.id !== seatId) return seat
        const hasUpdate = next.seatUpdate && next.seatUpdate !== previous.seatUpdate && next.seatUpdate.lastSeq >= seat.lastSeq
        const boundary = next.turnBoundarySeq !== previous.turnBoundarySeq && (next.turnBoundarySeq ?? 0) >= seat.lastSeq
        const update = hasUpdate ? next.seatUpdate : undefined
        const boundaryAfterUpdate = boundary && (next.turnBoundarySeq ?? 0) > (update?.lastSeq ?? -1)
        const running = boundaryAfterUpdate && next.running ? true : update?.running ?? seat.running
        const activeTurnId = !running || boundaryAfterUpdate ? null : update ? update.activeTurnId ?? null : seat.activeTurnId
        return { ...seat, ...update, running, activeTurnId, lastSeq: Math.max(seat.lastSeq, next.lastSeq) }
      })
      const outgoing = state.outgoing[seatId]
      const optimistic = outgoing?.optimistic.filter((item) => {
        const reqId = item.itemId.startsWith('user:') ? item.itemId.slice(5) : ''
        if (next.items.some((serverItem) =>
          serverItem.itemId === item.itemId || (!!reqId && serverItem.itemId === `user:steer-cont-${reqId}`))) {
          return false
        }
        const matchedReceipt = next.receipts.find((receipt) => `user:${receipt.clientRequestId}` === item.itemId)
        if (matchedReceipt) {
          if (matchedReceipt.state === 'failed' || matchedReceipt.state === 'deliveryUnknown' || matchedReceipt.state === 'cancelled') {
            return false
          }
          if (matchedReceipt.state === 'completed' && matchedReceipt.turnId &&
            next.items.some((serverItem) => !!serverItem.turnId && serverItem.turnId !== matchedReceipt.turnId && serverItem.seq > matchedReceipt.seq)) {
            return false
          }
        }
        return true
      })
      return { transcripts: { ...state.transcripts, [seatId]: next }, seats,
        ...(outgoing && optimistic && optimistic.length !== outgoing.optimistic.length &&
          { outgoing: { ...state.outgoing, [seatId]: { ...outgoing, optimistic } } }) }
    })
  }

  function receiveSnapshot(snapshot: WorkbenchHistoryResponse) {
    updateTranscript(snapshot.seat.id, (transcript) => mergeSnapshot(transcript, snapshot))
    outgoing.settleDelivery(snapshot.seat.id)
  }

  function recordSignal(
    kind: 'completed' | 'attention' | 'error',
    seatId: string,
    dedupeToken: string,
    summary: string,
    timestamp: string,
    taskNotification = false,
  ) {
    const key = `${seatId}:${kind}:${dedupeToken}`
    if (handledSignals.has(key)) return
    handledSignals.add(key)
    if (handledSignals.size > 400) {
      const oldest = handledSignals.values().next().value
      if (oldest) handledSignals.delete(oldest)
    }

    if (!taskNotification && kind === 'completed' && readTaskNotificationMode() === 'blockedOnly') return
    const state = store.getState()
    const seat = state.seats.find((entry) => entry.id === seatId)
    const seatTitle = seat?.title || seatId
    const root = conversationIndex(state.seats, state.groups).rootBySeat.get(seatId)
    const isActiveFocused = state.seatId === root?.id && !isWindowUnfocused()
    const title = kind === 'completed'
      ? `${seatTitle} · 任务完成`
      : kind === 'attention'
        ? `${seatTitle} · 需要操作`
        : `${seatTitle} · 执行异常`
    const itemId = `ntf-${crypto.randomUUID()}`
    const unreadCompleted = kind === 'completed' && !isActiveFocused

    store.setState((current) => {
      const nextUnread = unreadCompleted
        ? { ...current.unreadCompletedSeats, [seatId]: (current.unreadCompletedSeats[seatId] ?? 0) + 1 }
        : current.unreadCompletedSeats
      const notification: WorkbenchNotificationItem = {
        id: itemId,
        kind,
        seatId,
        seatTitle,
        title,
        summary: summary || (kind === 'completed' ? '已完成本轮处理' : kind === 'attention' ? '等待你的确认或输入' : '执行出现错误'),
        timestamp,
        read: kind === 'completed' && isActiveFocused,
      }
      const toast: WorkbenchToastItem = {
        id: itemId,
        kind,
        seatId,
        seatTitle,
        title,
        summary: notification.summary,
        timestamp,
      }
      const nextCompletedFlash = kind === 'completed'
        ? { ...current.recentCompletedSeats, [seatId]: Date.now() }
        : current.recentCompletedSeats
      return {
        unreadCompletedSeats: nextUnread,
        recentCompletedSeats: nextCompletedFlash,
        notifications: [notification, ...current.notifications].slice(0, 60),
        toasts: [toast, ...current.toasts.filter((entry) => !(entry.seatId === seatId && entry.kind === kind))].slice(0, 4),
      }
    })

    if (kind === 'completed') {
      const existingTimer = flashTimers.get(seatId)
      if (existingTimer) clearTimeout(existingTimer)
      flashTimers.set(seatId, setTimeout(() => {
        flashTimers.delete(seatId)
        store.setState((current) => {
          if (!current.recentCompletedSeats[seatId]) return current
          const rest = { ...current.recentCompletedSeats }
          delete rest[seatId]
          return { recentCompletedSeats: rest }
        })
      }, 3_200))
    }

    const prefs = store.getState().preferences
    triggerDesktopAlert(
      kind,
      title,
      summary || (kind === 'completed' ? '任务已完成' : '需要你的操作'),
      prefs,
      () => selectSeat(seatId),
    )
  }

  function markSeatRead(seatId: string) {
    if (!seatId) return
    store.setState((current) => {
      const family = conversationIndex(current.seats, current.groups).members.get(seatId)
      const ids = new Set(family?.map(seat => seat.id) ?? [seatId])
      const hasUnread = [...ids].some(id => current.unreadCompletedSeats[id] > 0)
      const hasUnreadNotes = current.notifications.some((item) => ids.has(item.seatId) && item.kind === 'completed' && !item.read)
      if (!hasUnread && !hasUnreadNotes) return current
      const nextUnread = { ...current.unreadCompletedSeats }
      for (const id of ids) delete nextUnread[id]
      return {
        unreadCompletedSeats: nextUnread,
        notifications: current.notifications.map((item) =>
          ids.has(item.seatId) && item.kind === 'completed' ? { ...item, read: true } : item),
      }
    })
  }

  function markAllNotificationsRead() {
    store.setState((current) => ({
      unreadCompletedSeats: {},
      notifications: current.notifications.map((item) => ({ ...item, read: true })),
    }))
  }

  function dismissToast(id: string) {
    store.setState((current) => ({ toasts: current.toasts.filter((item) => item.id !== id) }))
  }

  function dismissNotification(id: string) {
    store.setState((current) => ({
      notifications: current.notifications.filter((item) => item.id !== id),
      toasts: current.toasts.filter((item) => item.id !== id),
    }))
  }

  function receiveEvent(event: WorkbenchEventEnvelope) {
    if (event.version !== WORKBENCH_PROTOCOL_VERSION) {
      reportError('收到不兼容的工作台事件')
      return
    }
    const previous = store.getState().transcripts[event.seatId] ?? emptyTranscript
    updateTranscript(event.seatId, (transcript) => mergeEvent(transcript, event))
    const next = store.getState().transcripts[event.seatId]
    if (next && Object.keys(next.pending).length && !gapTimers.has(event.seatId)) {
      gapTimers.set(event.seatId, setTimeout(() => {
        gapTimers.delete(event.seatId)
        if (!Object.keys(store.getState().transcripts[event.seatId]?.pending ?? {}).length) return
        void api.history(event.seatId).then(receiveSnapshot, reportError)
      }, 400))
    }

    if (next && next !== previous) {
      const syncAttention = seatAttentionCount({ transcripts: { [event.seatId]: next }, backgroundAttentionSeats: {} }, event.seatId)
      store.setState((current) => {
        if ((current.backgroundAttentionSeats[event.seatId] ?? 0) === syncAttention) return current
        const nextBg = { ...current.backgroundAttentionSeats }
        if (syncAttention > 0) nextBg[event.seatId] = syncAttention
        else delete nextBg[event.seatId]
        return { backgroundAttentionSeats: nextBg }
      })
    }

    if (event.eventType === 'dispatch.updated') {
      const { notificationId, executionStatus, taskId } = event.payload
      if (typeof notificationId === 'string' && notificationId) {
        const kind = executionStatus === 'completed' ? 'completed' : executionStatus === 'failed' ? 'error' : 'attention'
        const summary = executionStatus === 'running' ? '受阻' : String(executionStatus ?? '未知')
        recordSignal(kind, event.seatId, notificationId, `任务 ${taskId ?? '未知'} · ${summary}`, event.timestamp, true)
      }
    } else if (event.eventType === 'turn.completed') {
      const items = next?.items ?? []
      const lastAssistant = [...items].reverse().find((item) => item.kind === 'assistantMessage' && item.text.trim())
      const summary = lastAssistant ? lastAssistant.text.replace(/\s+/g, ' ').trim().slice(0, 80) : ''
      recordSignal('completed', event.seatId, event.turnId || String(event.seq), summary, event.timestamp)
    } else if (event.eventType === 'turn.failed') {
      const msg = String(event.payload.errorMessage ?? event.payload.message ?? '执行失败')
      recordSignal('error', event.seatId, event.turnId || String(event.seq), msg, event.timestamp)
    } else if (event.eventType === 'approval.requested') {
      const title = String(event.payload.description ?? event.payload.title ?? '请求执行确认')
      recordSignal('attention', event.seatId, event.itemId || String(event.seq), title, event.timestamp)
    } else if (event.eventType === 'item.upsert') {
      const item = (event.payload.item ?? event.payload) as { kind?: string; status?: string; text?: string; formationProposal?: WorkbenchFormationProposal }
      if ((item.kind === 'userInput' || item.kind === 'formationProposal') && item.status === 'pending') {
        recordSignal('attention', event.seatId, event.itemId || String(event.seq), item.formationProposal?.objective || item.text || '等待你的回答', event.timestamp)
      }
    } else if (event.eventType === 'formation.proposed') {
      const proposal = (event.payload.proposal ?? event.payload.formationProposal ?? event.payload) as WorkbenchFormationProposal | undefined
      recordSignal('attention', event.seatId, event.itemId || proposal?.proposalId || String(event.seq), proposal?.objective || 'AI 建议组建协作编队', event.timestamp)
    } else if (event.eventType === 'inbox.updated') {
      const payload = event.payload as { items?: WorkbenchSessionInboxItem[] }
      if (Array.isArray(payload.items)) {
        store.setState((current) => ({
          inboxBySeat: { ...current.inboxBySeat, [event.seatId]: payload.items! },
        }))
      }
    } else if (event.eventType === 'patch.updated') {
      store.setState((current) => ({ patchRevision: current.patchRevision + 1 }))
    } else if (event.eventType === 'unity.status.updated' || event.eventType === 'unity.console.updated') {
      store.setState((current) => ({ unityRevision: current.unityRevision + 1 }))
    }
  }

  function receiveSeatNotice(notice: WorkbenchSeatNoticeMessage) {
    store.setState((current) => {
      const seats = current.seats.map((entry) => entry.id === notice.seatId
        ? { ...entry, running: notice.running }
        : entry)
      const nextBg = { ...current.backgroundAttentionSeats }
      if (notice.attentionCount > 0) nextBg[notice.seatId] = notice.attentionCount
      else delete nextBg[notice.seatId]
      return { seats, backgroundAttentionSeats: nextBg }
    })

    if (notice.eventType === 'turn.completed') {
      recordSignal('completed', notice.seatId, notice.turnId || notice.timestamp, notice.summary, notice.timestamp)
    } else if (notice.eventType === 'turn.failed') {
      recordSignal('error', notice.seatId, notice.turnId || notice.timestamp, notice.summary, notice.timestamp)
    } else if (notice.eventType === 'approval.requested') {
      recordSignal('attention', notice.seatId, notice.itemId || notice.timestamp, notice.summary, notice.timestamp)
    } else if (notice.eventType === 'approval.resolved' && notice.attentionCount === 0) {
      store.setState((current) => ({
        notifications: current.notifications.map((item) =>
          item.seatId === notice.seatId && item.kind === 'attention' ? { ...item, read: true } : item),
      }))
    } else if (notice.eventType === 'patch.updated') {
      store.setState((current) => ({ patchRevision: current.patchRevision + 1 }))
    } else if (notice.eventType === 'unity.status.updated' || notice.eventType === 'unity.console.updated') {
      store.setState((current) => ({ unityRevision: current.unityRevision + 1 }))
    }
  }

  function reportError(error: unknown) {
    store.setState({ notice: errorText(error) })
  }

  function subscribe(seatId: string) {
    if (!seatId) return
    const afterSeq = store.getState().transcripts[seatId]?.lastSeq ?? 0
    ws.send({ type: 'subscribe', seatId, afterSeq })
  }

  function selectSeat(requestedId: string) {
    const state = store.getState()
    const { rootBySeat } = conversationIndex(state.seats, state.groups)
    const seat = rootBySeat.get(requestedId)
    if (requestedId && !seat) return
    const seatId = seat?.id ?? ''
    markSeatRead(seatId)
    if (state.seatId === seatId) return
    observedFormationSeat = ''
    store.setState({ seatId, workspaceId: seat?.workspaceId ?? state.workspaceId })
    syncSubscription(state.seatId, seatId)
  }

  function syncSubscription(previous: string, next: string) {
    if (previous === next) return
    if (previous) ws.send({ type: 'unsubscribe', seatId: previous })
    subscribe(next)
  }

  function patchTopology(patch: Partial<Topology>, project?: string, preferredSeat?: string) {
    bootVersion++
    const state = store.getState()
    const workspaces = patch.workspaces ?? state.workspaces
    const groups = patch.groups ?? state.groups
    const seats = patch.seats ?? state.seats
    const { roots: active, rootBySeat } = conversationIndex(seats, groups)
    const workspaceId = project ?? (workspaces.some((workspace) => workspace.id === state.workspaceId) ? state.workspaceId : workspaces[0]?.id ?? '')
    const selected = rootBySeat.get(preferredSeat ?? '') ?? active.find((seat) => seat.id === rootBySeat.get(state.seatId)?.id && seat.workspaceId === workspaceId)
      ?? active.find((seat) => seat.workspaceId === workspaceId) ?? (state.seatId && !project ? active[0] : undefined)
    const seatId = selected?.id ?? ''
    const seatIds = new Set(seats.map((seat) => seat.id))
    const keepSeats = <T>(entries: Record<string, T>) => Object.fromEntries(Object.entries(entries).filter(([id]) => seatIds.has(id)))
    store.setState({ ...patch, workspaceId: selected?.workspaceId ?? workspaceId, seatId,
      ...(patch.seats ? { transcripts: keepSeats(state.transcripts), drafts: keepSeats(state.drafts), outgoing: keepSeats(state.outgoing),
        legacyPermissions: keepSeats(state.legacyPermissions) } : {}) })
    syncSubscription(state.seatId, seatId)
  }

  function hasSharedSession(selected: WorkbenchSeatSession[], seats: WorkbenchSeatSession[]) {
    return selected.some(item => item.externalSessionId && seats.some(other => other.groupId !== item.groupId &&
      other.externalSessionId === item.externalSessionId && other.instanceId === item.instanceId && other.provider === item.provider))
  }

  async function archiveGroup(groupId: string, archived: boolean) {
    if (archiveChanges.has(groupId)) return
    const previous = store.getState()
    const group = previous.groups.find((entry) => entry.id === groupId)
    if (!group) return
    archiveChanges.set(groupId, archived)
    store.setState({ archivingGroupIds: [...archiveChanges.keys()] })
    patchTopology({ groups: upsert(previous.groups, { ...group, archived }) })
    const fallbackSeat = store.getState().seatId
    try {
      const updated = await api.archiveGroup(groupId, archived)
      const groups = store.getState().groups
      if (groups.some((entry) => entry.id === groupId)) patchTopology({ groups: upsert(groups, updated) })
      if (group.formationRunId) void refreshFormations().catch(reportError)
      if (hasSharedSession(previous.seats.filter(seat => seat.groupId === groupId), previous.seats)) void refresh().catch(reportError)
    } catch (error) {
      const current = store.getState()
      const existing = current.groups.find((entry) => entry.id === groupId)
      if (existing) patchTopology({ groups: upsert(current.groups, { ...existing, archived: group.archived }) }, undefined,
        current.seatId === fallbackSeat && current.seats.some((seat) => seat.id === previous.seatId && seat.groupId === groupId) ? previous.seatId : undefined)
      reportError(error)
    } finally {
      archiveChanges.delete(groupId)
      store.setState({ archivingGroupIds: [...archiveChanges.keys()] })
    }
  }

  function editDraft(seatId: string, update: (draft: ComposerDraft) => ComposerDraft) {
    store.setState((state) => state.seats.some((seat) => seat.id === seatId)
      ? { drafts: { ...state.drafts, [seatId]: update(state.drafts[seatId] ?? { prompt: '' }) } } : state)
  }

  async function addImages(seatId: string, files: File[]) {
    const state = store.getState()
    const seat = state.seats.find((entry) => entry.id === seatId)
    if (!seat || state.drafts[seatId]?.busy) return
    const target = state.targets.find((entry) => entry.provider === seat.provider && entry.instanceId === seat.instanceId)
    if (!target?.capabilities.supportsImages) return
    const queue: { image: DraftImage; file: File }[] = []
    const problems = new Set<string>()
    const existing = state.drafts[seatId]?.images?.length ?? 0
    for (const file of files) {
      if (!imageMimeTypes.includes(file.type)) problems.add('请选择 PNG、JPEG、WebP 或 GIF 图片')
      else if (file.size > maxImageBytes) problems.add('单张图片最多 10 MiB')
      else if (existing + queue.length >= maxImages) problems.add('每条消息最多 8 张图片')
      else queue.push({ image: { id: crypto.randomUUID(), fileName: file.name }, file })
    }
    editDraft(seatId, (draft) => ({ ...draft, imageError: [...problems].join(' · '), images: [...draft.images ?? [], ...queue.map(({ image }) => image)] }))
    for (const { image, file } of queue) {
      if (!store.getState().drafts[seatId]?.images?.some((item) => item.id === image.id)) continue
      let result: Partial<DraftImage>
      try {
        const dataBase64 = await readImage(file)
        if (!store.getState().drafts[seatId]?.images?.some((item) => item.id === image.id)) continue
        result = { attachment: await api.uploadAttachment(seatId, { fileName: file.name, mimeType: file.type, dataBase64 }) }
      } catch (failure) {
        result = { error: errorText(failure) }
      }
      editDraft(seatId, (draft) => ({ ...draft, images: draft.images?.map((item) => item.id === image.id ? { ...item, ...result } : item) }))
    }
  }

  async function addContextFiles(seatId: string, files: File[]) {
    const state = store.getState()
    const seat = state.seats.find((entry) => entry.id === seatId)
    if (!seat || state.drafts[seatId]?.busy || !files.length) return
    const queue: { entry: DraftContextItem; file: File }[] = []
    const problems = new Set<string>()
    const existing = state.drafts[seatId]?.contexts?.length ?? 0
    for (const file of files) {
      if (file.size > maxContextFileBytes) problems.add(`单个文件最多 20 MiB (${file.name})`)
      else if (existing + queue.length >= maxContextFiles) problems.add(`每条消息最多附加 ${maxContextFiles} 个文件/文件夹`)
      else queue.push({ entry: { id: crypto.randomUUID(), kind: 'file', name: file.name, sizeBytes: file.size }, file })
    }
    editDraft(seatId, (draft) => ({
      ...draft,
      contextError: [...problems].join(' · '),
      contexts: [...draft.contexts ?? [], ...queue.map(({ entry }) => entry)],
    }))
    for (const { entry, file } of queue) {
      if (!store.getState().drafts[seatId]?.contexts?.some((item) => item.id === entry.id)) continue
      let result: Partial<DraftContextItem>
      try {
        const dataBase64 = await readFileBase64(file)
        if (!store.getState().drafts[seatId]?.contexts?.some((item) => item.id === entry.id)) continue
        const uploaded = await api.uploadContextFile(seatId, {
          fileName: file.name,
          mimeType: file.type || undefined,
          dataBase64,
        })
        result = { context: uploaded, sizeBytes: uploaded.sizeBytes }
      } catch (failure) {
        result = { error: errorText(failure) }
      }
      editDraft(seatId, (draft) => ({
        ...draft,
        contexts: draft.contexts?.map((item) => item.id === entry.id ? { ...item, ...result } : item),
      }))
    }
  }

  async function addContextFolders(seatId: string, folders: DroppedFolder[]) {
    const state = store.getState()
    const seat = state.seats.find((entry) => entry.id === seatId)
    if (!seat || state.drafts[seatId]?.busy || !folders.length) return
    const queue: { entry: DraftContextItem; folder: DroppedFolder }[] = []
    const problems = new Set<string>()
    const existing = state.drafts[seatId]?.contexts?.length ?? 0
    for (const folder of folders) {
      if (existing + queue.length >= maxContextFiles) {
        problems.add(`每条消息最多附加 ${maxContextFiles} 个文件/文件夹`)
        break
      }
      const totalBytes = folder.entries.reduce((sum, item) => sum + item.file.size, 0)
      queue.push({
        entry: { id: crypto.randomUUID(), kind: 'folder', name: folder.name, sizeBytes: totalBytes, fileCount: folder.entries.length },
        folder,
      })
    }
    editDraft(seatId, (draft) => ({
      ...draft,
      contextError: [...problems].join(' · '),
      contexts: [...draft.contexts ?? [], ...queue.map(({ entry }) => entry)],
    }))
    for (const { entry, folder } of queue) {
      if (!store.getState().drafts[seatId]?.contexts?.some((item) => item.id === entry.id)) continue
      let result: Partial<DraftContextItem>
      try {
        const encoded = await Promise.all(folder.entries.map(async ({ relativePath, file }) => ({
          relativePath,
          mimeType: file.type || undefined,
          dataBase64: await readFileBase64(file),
        })))
        if (!store.getState().drafts[seatId]?.contexts?.some((item) => item.id === entry.id)) continue
        const uploaded = await api.uploadContextFolder(seatId, { folderName: folder.name, entries: encoded })
        result = { context: uploaded, sizeBytes: uploaded.sizeBytes, fileCount: uploaded.fileCount }
      } catch (failure) {
        result = { error: errorText(failure) }
      }
      editDraft(seatId, (draft) => ({
        ...draft,
        contexts: draft.contexts?.map((item) => item.id === entry.id ? { ...item, ...result } : item),
      }))
    }
  }

  async function addDroppedEntries(seatId: string, dataTransfer: DataTransfer) {
    const batch = await extractDroppedBatch(dataTransfer)
    if (batch.images.length) void addImages(seatId, batch.images)
    if (batch.files.length) void addContextFiles(seatId, batch.files)
    if (batch.folders.length) void addContextFolders(seatId, batch.folders)
  }

  async function linkSeatPaths(seatId: string, paths: string[], bindToSeat = false) {
    if (!paths.length) return []
    const res = await api.linkSeatContext(seatId, { paths, bindToSeat })
    if (res.seat) {
      patchTopology({ seats: upsert(store.getState().seats, res.seat) })
    }
    if (!bindToSeat && res.items.length) {
      editDraft(seatId, (draft) => ({
        ...draft,
        contexts: [
          ...(draft.contexts ?? []),
          ...res.items.map((item) => ({
            id: crypto.randomUUID(),
            kind: item.kind,
            name: item.name,
            sizeBytes: item.sizeBytes,
            fileCount: item.fileCount,
            context: item,
          })),
        ],
      }))
    }
    return res.items
  }

  async function unlinkSeatContext(seatId: string, contextId: string) {
    const updated = await api.unlinkSeatContext(seatId, contextId)
    patchTopology({ seats: upsert(store.getState().seats, updated) })
    return updated
  }

  async function renameEntry(entry: { kind: 'group' | 'seat'; id: string }, title: string) {
    if (entry.kind === 'group') {
      const next = await api.renameGroup(entry.id, title)
      const groups = store.getState().groups
      if (groups.some((group) => group.id === next.id)) patchTopology({ groups: upsert(groups, next) })
      return
    }
    const next = await api.renameSeat(entry.id, title)
    const seats = store.getState().seats
    const current = seats.find((seat) => seat.id === next.id)
    if (current) patchTopology({ seats: upsert(seats, current.lastSeq > next.lastSeq ? { ...current, title: next.title } : next) })
  }

  async function deleteEntry(entry: { kind: 'workspace' | 'group' | 'seat'; id: string }) {
    const { kind, id } = entry
    if (kind === 'workspace') await api.removeWorkspace(id)
    else if (kind === 'group') await api.deleteGroup(id)
    else await api.deleteSeat(id)
    const { workspaces, groups, seats } = store.getState()
    const removedSeat = kind === 'seat' ? seats.find((seat) => seat.id === id) : undefined
    const singleGroup = groups.find((group) => group.id === removedSeat?.groupId && group.kind === 'single' && seats.filter((seat) => seat.groupId === group.id).length === 1)
    const remainingGroups = groups.filter((group) => !(kind === 'workspace' && group.workspaceId === id) && !(kind === 'group' && group.id === id) && group.id !== singleGroup?.id)
    const remainingIds = new Set(remainingGroups.map((group) => group.id))
    patchTopology({ workspaces: kind === 'workspace' ? workspaces.filter((workspace) => workspace.id !== id) : workspaces,
      groups: remainingGroups, seats: seats.filter((seat) => remainingIds.has(seat.groupId) && !(kind === 'seat' && seat.id === id)) })
    if (kind !== 'workspace' && hasSharedSession(seats.filter(seat => kind === 'group' ? seat.groupId === id : seat.id === id), seats))
      void refresh().catch(reportError)
    if (kind === 'group' && groups.some(group => group.id === id && group.formationRunId)) void refreshFormations().catch(reportError)
  }

  function upsertWorkflowRun(raw: unknown): WorkflowRun | undefined {
    if (!raw || typeof raw !== 'object') return undefined
    const normalized = normalizeWorkflowRun(raw)
    if (!normalized.runId) return undefined
    store.setState((current) => ({
      workflowRunsById: {
        ...current.workflowRunsById,
        [normalized.runId]: normalized,
      },
      workflowRevision: current.workflowRevision + 1,
    }))
    return normalized
  }

  async function refreshWorkflows(workspaceId?: string) {
    if (typeof api.listWorkflows !== 'function') return []
    try {
      const targetWorkspaceId = workspaceId ?? (store.getState().workspaceId || undefined)
      const res = await api.listWorkflows(undefined, targetWorkspaceId)
      const runs = normalizeWorkflowList(res)
      if (runs.length > 0) {
        store.setState((current) => {
          const next = { ...current.workflowRunsById }
          for (const run of runs) next[run.runId] = run
          return {
            workflowRunsById: next,
            workflowRevision: current.workflowRevision + 1,
          }
        })
      }
      return runs
    } catch {
      return []
    }
  }

  function selectWorkspace(workspaceId: string) {
    const state = store.getState()
    if (state.workspaceId === workspaceId) return
    store.setState({ workspaceId })
    selectSeat(conversationIndex(state.seats, state.groups).roots.find(seat => seat.workspaceId === workspaceId)?.id ?? '')
    if (state.bootstrapReady) void refreshWorkflows(workspaceId)
  }

  async function refresh(preferredWorkspace?: string, preferredSeat?: string, includeFormations = false) {
    const version = ++bootVersion
    const incomingPreferencesVersion = preferencesVersion
    try {
      const data = await api.bootstrap()
      if (version !== bootVersion) return false
      if (data.protocolVersion !== WORKBENCH_PROTOCOL_VERSION) throw new Error(`网关协议 ${data.protocolVersion} 与工作台版本不兼容`)
      const state = store.getState()
      const groups = data.groups.map((group) => ({ ...group, archived: archiveChanges.get(group.id) ?? group.archived }))
      let workspaceId = [preferredWorkspace, state.workspaceId].find((id) => data.workspaces.some((workspace) => workspace.id === id))
        ?? data.workspaces[0]?.id ?? ''
      const seats = data.seats.map((seat) => {
        const existing = state.seats.find((entry) => entry.id === seat.id)
        return existing && existing.lastSeq > seat.lastSeq ? { ...existing, ownerSeatId: seat.ownerSeatId } : seat
      })
      const { roots: active, rootBySeat } = conversationIndex(seats, groups)
      const available = active.filter((seat) => seat.workspaceId === workspaceId)
      const selected = rootBySeat.get(preferredSeat ?? '') ?? available.find((seat) => seat.id === rootBySeat.get(state.seatId)?.id)
        ?? available[0] ?? (state.seatId && !preferredWorkspace ? active[0] : undefined)
      if (selected) workspaceId = selected.workspaceId
      const transcripts = Object.fromEntries(Object.entries(state.transcripts).filter(([id]) => seats.some((seat) => seat.id === id)))
      const drafts = Object.fromEntries(Object.entries(state.drafts).filter(([id]) => seats.some((seat) => seat.id === id)))
      const outgoing = Object.fromEntries(Object.entries(state.outgoing).filter(([id]) => seats.some((seat) => seat.id === id)))
      const useServerPreferences = incomingPreferencesVersion === preferencesVersion && !state.preferencesCheck
      if (useServerPreferences) {
        savedPreferences = data.preferences
        savedTheme = data.preferences.theme
      }
      const preferences = useServerPreferences
        ? mergePreferencePatch(mergePreferencePatch(savedPreferences, savingPreferences), queuedPreferences) : state.preferences
      const theme = useServerPreferences ? preferences.theme : state.theme
      const legacyPermissions = Object.fromEntries(seats.filter((seat) => !seat.permissionMode)
        .map((seat) => [seat.id, state.legacyPermissions[seat.id] ?? preferences.defaultPermissionMode]))
      store.setState({ workspaces: data.workspaces, groups, seats, targets: data.targets,
        workspaceId, transcripts, drafts, outgoing, legacyPermissions, bootstrapReady: true, bootstrapError: '',
        preferences, theme })
      selectSeat(selected?.id ?? '')
      if (!preloadedSettings) {
        preloadedSettings = true
        void settings.preload()
      }
      void refreshWorkflows(workspaceId)
      if (includeFormations || data.groups.some((group) => group.formationRunId)) await refreshFormations().catch(reportError)
      return true
    } catch (error) {
      if (version === bootVersion) store.setState({ bootstrapError: errorText(error) })
      return false
    }
  }

  const ws = createWsClient({
    url: socketUrl,
    onState(connection) {
      if (connection === 'reconnecting') resumeBootstrap = true
      store.setState({ connection })
    },
    onOpen() {
      void checkPreferences()
      flushPreferences()
      const state = store.getState()
      const root = conversationIndex(state.seats, state.groups).rootBySeat.get(state.seatId)
      if (root?.id === state.seatId) subscribe(root.id)
      else if (state.seatId) selectSeat(root?.id ?? '')
      for (const [terminalId, channel] of terminalChannels) {
        ws.send({ type: 'terminal.attach', terminalId })
        channel.onAttach()
      }
      if (resumeBootstrap) void refresh()
      resumeBootstrap = false
    },
    onMessage(message) {
      switch (message.type) {
        case 'seat.event': receiveEvent(message.event); break
        case 'seat.snapshot': receiveSnapshot(message); break
        case 'seat.notice': receiveSeatNotice(message); break
        case 'targets.updated': store.setState({ targets: message.targets }); break
        case 'plugins.updated': window.dispatchEvent(new CustomEvent('bdtool:plugins-updated', { detail: message.payload })); break
        case 'patch.updated': store.setState((current) => ({ patchRevision: current.patchRevision + 1 })); break
        case 'unity.status.updated':
        case 'unity.console.updated':
          store.setState((current) => ({ unityRevision: current.unityRevision + 1 })); break
        case 'formation.proposed': {
          if (message.seatId && message.proposal) {
            const targetSeatId = message.seatId
            const proposal = message.proposal
            const timestamp = new Date().toISOString()
            const itemId = `formation-proposal:${proposal.proposalId}`
            updateTranscript(targetSeatId, (transcript) => {
              const existingIdx = transcript.items.findIndex((entry) =>
                entry.itemId === itemId || entry.formationProposal?.proposalId === proposal.proposalId)
              const nextItem = {
                itemId,
                seatId: targetSeatId,
                turnId: transcript.items.at(-1)?.turnId || '',
                kind: 'formationProposal' as const,
                status: proposal.resolved ? ('completed' as const) : ('pending' as const),
                text: proposal.objective || 'AI 建议组建协作编队',
                seq: transcript.lastSeq,
                updatedAt: timestamp,
                formationProposal: proposal,
              }
              const items = existingIdx >= 0
                ? transcript.items.map((entry, idx) => idx === existingIdx ? nextItem : entry)
                : [...transcript.items, nextItem]
              return { ...transcript, ready: true, items }
            })
            if (!proposal.resolved) {
              recordSignal('attention', targetSeatId, proposal.proposalId, proposal.objective || 'AI 建议组建协作编队', timestamp)
            }
          }
          break
        }
        case 'workflow.updated': {
          const rawRun = (message.payload && typeof message.payload === 'object' && 'run' in message.payload
            ? (message.payload as { run?: unknown }).run
            : undefined) ?? message.run
          upsertWorkflowRun(rawRun)
          break
        }
        case 'terminal.output':
        case 'terminal.exit': terminalChannels.get(message.terminalId)?.onMessage(message); break
        case 'error': reportError(message.message); break
      }
    },
    onError: reportError,
  })

  function reconcileSend(seat: WorkbenchSeatSession, receipt: WorkbenchCommandReceipt) {
    store.setState((state) => ({ seats: state.seats.map((existing) =>
      existing.id === seat.id && existing.lastSeq <= seat.lastSeq ? seat : existing) }))
    updateTranscript(seat.id, (transcript) => ({ ...transcript, receipts: upsertReceipt(transcript.receipts, receipt) }))
  }
  const outgoing = createOutgoing(store, api, ({ seat, receipt }) => reconcileSend(seat, receipt), receiveSnapshot)

  return {
    store, api, settings, outgoing, refresh, refreshFormations, refreshWorkflows, upsertWorkflowRun, syncFormationView, reportError, selectWorkspace, selectSeat, setPreferences, updatePreferences: setPreferences, checkPreferences, editDraft, addImages, addContextFiles, addContextFolders, addDroppedEntries, linkSeatPaths, unlinkSeatContext, archiveGroup, renameEntry, deleteEntry,
    markSeatRead, markAllNotificationsRead, dismissToast, dismissNotification,
    async updateSeat(seatId: string, patch: WorkbenchSeatUpdateRequest) {
      const updated = await api.updateSeat(seatId, patch)
      patchTopology({ seats: upsert(store.getState().seats, updated) })
      return updated
    },
    async archiveSeat(seatId: string, archived: boolean) {
      const updated = await api.archiveSeat(seatId, archived)
      patchTopology({ seats: upsert(store.getState().seats, updated) })
    },
    pinLegacyPermission(seatId: string) {
      store.setState((state) => state.legacyPermissions[seatId] ? state : {
        legacyPermissions: { ...state.legacyPermissions, [seatId]: state.preferences.defaultPermissionMode },
      })
    },
    saveWorkspace(workspace: WorkbenchWorkspace, select = true) {
      patchTopology({ workspaces: upsert(store.getState().workspaces, workspace) }, select ? workspace.id : undefined)
    },
    saveWorkspaces(workspaces: WorkbenchWorkspace[]) {
      patchTopology({ workspaces: workspaces.reduce(upsert, store.getState().workspaces) })
    },
    saveSession(group: WorkbenchThreadGroup, seat: WorkbenchSeatSession, select = true, workspace?: WorkbenchWorkspace) {
      const state = store.getState()
      const patch = {
        ...(workspace ? { workspaces: upsert(state.workspaces, workspace) } : {}),
        groups: upsert(state.groups, group),
        seats: upsert(state.seats, seat),
      }
      if (select) patchTopology(patch, seat.workspaceId, seat.id)
      else {
        bootVersion++
        store.setState(patch)
      }
      if (!seat.permissionMode) store.setState({ legacyPermissions: { ...store.getState().legacyPermissions, [seat.id]: state.preferences.defaultPermissionMode } })
    },
    start() {
      const version = ++startupVersion
      if (formationTimer) clearTimeout(formationTimer)
      const authentication = prepareAuthentication?.()
      function connect() {
        if (version !== startupVersion) return
        resumeBootstrap = false
        void refresh()
        ws.start()
        scheduleFormationView(version)
      }
      if (!authentication) {
        connect()
        return
      }
      ws.stop()
      store.setState({ connection: 'connecting', bootstrapError: '' })
      void authentication.then(connect, (error: unknown) => {
        if (version === startupVersion) store.setState({ connection: 'offline', bootstrapError: errorText(error) })
      })
    },
    stop() {
      startupVersion++
      if (formationTimer) clearTimeout(formationTimer)
      formationTimer = undefined
      observedFormationSeat = ''
      bootVersion++
      formationVersion++
      for (const timer of gapTimers.values()) clearTimeout(timer)
      gapTimers.clear()
      for (const timer of flashTimers.values()) clearTimeout(timer)
      flashTimers.clear()
      outgoing.stop()
      ws.stop()
    },
    reconcileSend,
    reconcileHistory: receiveSnapshot,
    reconcileReceipt(seatId: string, receipt: WorkbenchCommandReceipt) {
      updateTranscript(seatId, (transcript) => ({ ...transcript, receipts: upsertReceipt(transcript.receipts, receipt) }))
      void outgoing.refreshDelivery(seatId, true)
      store.setState((state) => {
        const draft = state.drafts[seatId]
        return draft?.error ? { drafts: { ...state.drafts, [seatId]: { ...draft, error: '' } } } : state
      })
    },
    async cancelTurn(seatId: string, options?: { force?: boolean; clientRequestId?: string }): Promise<WorkbenchCancelResponse | void> {
      const response = options?.force || options?.clientRequestId
        ? await api.cancel(seatId, options)
        : await api.cancel(seatId)
      if (response?.seat) {
        const nextSeat = response.seat
        store.setState((state) => ({
          seats: state.seats.map((existing) => existing.id === nextSeat.id
            ? {
                ...existing,
                ...nextSeat,
                running: nextSeat.running,
                activeTurnId: nextSeat.running ? nextSeat.activeTurnId ?? existing.activeTurnId ?? null : null,
                lastSeq: Math.max(existing.lastSeq, nextSeat.lastSeq ?? 0),
              }
            : existing),
        }))
      }
      if ((response?.cancelled || response?.forced || !response?.seat || response.seat.running) &&
          typeof api.history === 'function' && store.getState().connection === 'online') {
        void api.history(seatId)
          .then((snapshot) => {
            if (snapshot?.seat?.id) receiveSnapshot(snapshot)
          })
          .catch(() => {})
      }
      return response
    },
    async resumeTurn(seatId: string, options?: WorkbenchResumeTurnRequest): Promise<WorkbenchSendMessageResponse | undefined> {
      if (typeof api.resume !== 'function') return undefined
      const response = await api.resume(seatId, {
        ...options,
        clientRequestId: options?.clientRequestId ?? crypto.randomUUID(),
      })
      if (response?.seat) {
        const nextSeat = response.seat
        store.setState((state) => ({
          seats: state.seats.map((existing) => existing.id === nextSeat.id
            ? { ...existing, ...nextSeat, lastSeq: Math.max(existing.lastSeq, nextSeat.lastSeq ?? 0) }
            : existing),
        }))
      }
      if (response?.receipt) {
        updateTranscript(seatId, (transcript) => ({
          ...transcript,
          receipts: upsertReceipt(transcript.receipts, response.receipt),
        }))
      }
      store.setState((state) => {
        const draft = state.drafts[seatId]
        return draft?.error ? { drafts: { ...state.drafts, [seatId]: { ...draft, error: '' } } } : state
      })
      if (typeof api.history === 'function' && store.getState().connection === 'online') {
        void api.history(seatId)
          .then((snapshot) => {
            if (snapshot?.seat?.id) receiveSnapshot(snapshot)
          })
          .catch(() => {})
      }
      return response
    },
    attachTerminal(terminalId: string, onMessage: (message: TerminalMessage) => void, onAttach: () => void) {
      terminalChannels.set(terminalId, { onMessage, onAttach })
      if (ws.send({ type: 'terminal.attach', terminalId })) onAttach()
      return () => {
        terminalChannels.delete(terminalId)
        ws.send({ type: 'terminal.detach', terminalId })
      }
    },
    terminalInput: (terminalId: string, data: string) => ws.send({ type: 'terminal.input', terminalId, data }),
    resizeTerminal: (terminalId: string, columns: number, rows: number) =>
      ws.send({ type: 'terminal.resize', terminalId, columns, rows }),
    resolveApproval(seatId: string, approvalId: string, decision: WorkbenchApprovalDecision) {
      return api.decide?.(seatId, approvalId, decision)
    },
    async forkSeat(seatId: string, body?: { upToTurnId?: string; title?: string }) {
      const state = store.getState()
      let created
      if (typeof api.forkSeat === 'function') {
        created = await api.forkSeat(seatId, body)
      } else if (typeof api.createGroup === 'function') {
        const currentSeat = state.seats.find((entry) => entry.id === seatId)
        if (!currentSeat) throw new Error('未找到会话')
        created = await api.createGroup({
          workspaceId: currentSeat.workspaceId,
          kind: 'single',
          title: body?.title ?? `${currentSeat.title} (分支)`,
          provider: currentSeat.provider,
          instanceId: currentSeat.instanceId,
          model: currentSeat.model,
          thinking: currentSeat.thinking,
        })
      } else {
        throw new Error('当前不支持分支新会话')
      }
      const patch = {
        ...(created.workspace ? { workspaces: upsert(store.getState().workspaces, created.workspace) } : {}),
        groups: upsert(store.getState().groups, created.group),
        seats: upsert(store.getState().seats, created.seat),
      }
      patchTopology(patch, created.seat.workspaceId, created.seat.id)
      if (!created.seat.permissionMode) {
        store.setState({ legacyPermissions: { ...store.getState().legacyPermissions, [created.seat.id]: store.getState().preferences.defaultPermissionMode } })
      }
      return created
    },
    async revertSeat(seatId: string, body: { turnId: string; restoreGitCheckpoint?: boolean }) {
      if (typeof api.revertSeat !== 'function') return undefined
      const result = await api.revertSeat(seatId, body)
      updateTranscript(seatId, (transcript) => {
        const index = transcript.items.findIndex((entry) => entry.turnId === body.turnId)
        if (index < 0) return transcript
        return {
          ...transcript,
          items: transcript.items.slice(0, index),
          plan: transcript.plan?.turnId === body.turnId ? undefined : transcript.plan,
        }
      })
      if (result?.seat) {
        patchTopology({ seats: upsert(store.getState().seats, result.seat) })
      }
      if (result?.gitRestored) {
        store.setState((state) => ({ gitRevision: state.gitRevision + 1 }))
      }
      if (typeof api.history === 'function' && store.getState().connection === 'online') {
        void api.history(seatId)
          .then((snapshot) => {
            if (snapshot?.seat?.id) receiveSnapshot(snapshot)
          })
          .catch(() => {})
      }
      return result
    },
    async listPermissionRules() {
      if (typeof api.listPermissionRules !== 'function') return []
      const res = await api.listPermissionRules()
      return res?.rules ?? []
    },
    async savePermissionRules(rules: WorkbenchToolPermissionRule[]) {
      if (typeof api.savePermissionRules !== 'function') return rules
      const res = await api.savePermissionRules(rules)
      return res?.rules ?? rules
    },
    async listInbox(seatId: string) {
      if (typeof api.listInbox !== 'function') return []
      const res = await api.listInbox(seatId)
      const items = res?.items ?? []
      store.setState((state) => ({ inboxBySeat: { ...state.inboxBySeat, [seatId]: items } }))
      return items
    },
    async enqueueInbox(seatId: string, body: { clientRequestId: string; prompt: string; mode?: string }) {
      if (typeof api.enqueueInbox !== 'function') return undefined
      const res = await api.enqueueInbox(seatId, body)
      store.setState((state) => {
        const nextItems = Array.isArray(res?.items)
          ? res.items
          : res?.item
            ? [...(state.inboxBySeat[seatId] ?? []), res.item]
            : (state.inboxBySeat[seatId] ?? [])
        return { inboxBySeat: { ...state.inboxBySeat, [seatId]: nextItems } }
      })
      return res
    },
    async removeInbox(seatId: string, inboxId: string) {
      if (typeof api.removeInbox !== 'function') return
      await api.removeInbox(seatId, inboxId)
      store.setState((state) => ({
        inboxBySeat: {
          ...state.inboxBySeat,
          [seatId]: (state.inboxBySeat[seatId] ?? []).filter((entry) => entry.inboxId !== inboxId),
        },
      }))
    },
    async listShadowPatches(workspaceId: string) {
      if (typeof api.listShadowPatches !== 'function') return []
      const res = await api.listShadowPatches(workspaceId)
      return res?.patches ?? []
    },
    async applyShadowPatch(workspaceId: string, patchId: string) {
      if (typeof api.applyShadowPatch !== 'function') return undefined
      const res = await api.applyShadowPatch(workspaceId, patchId)
      return res?.patch
    },
    async deleteShadowPatch(workspaceId: string, patchId: string) {
      if (typeof api.deleteShadowPatch !== 'function') return
      await api.deleteShadowPatch(workspaceId, patchId)
    },
    async resolveFormationProposal(seatId: string, proposalId: string, body: WorkbenchResolveFormationProposalRequest) {
      if (typeof api.resolveFormationProposal !== 'function') return undefined
      const res = await api.resolveFormationProposal(seatId, proposalId, body)
      updateTranscript(seatId, (transcript) => {
        const items = transcript.items.map((entry) => {
          const matched = entry.formationProposal?.proposalId === proposalId
            || entry.userInput?.formationProposal?.proposalId === proposalId
            || entry.itemId === proposalId
            || entry.itemId === `formation-proposal:${proposalId}`
          if (!matched) return entry
          return {
            ...entry,
            status: 'completed' as const,
            formationProposal: entry.formationProposal
              ? { ...entry.formationProposal, resolved: true, decision: body.decision }
              : entry.formationProposal,
            userInput: entry.userInput?.formationProposal
              ? {
                  ...entry.userInput,
                  formationProposal: { ...entry.userInput.formationProposal, resolved: true, decision: body.decision },
                }
              : entry.userInput,
          }
        })
        return { ...transcript, items }
      })
      const nextTranscript = store.getState().transcripts[seatId]
      if (nextTranscript) {
        const syncAttention = seatAttentionCount({ transcripts: { [seatId]: nextTranscript }, backgroundAttentionSeats: {} }, seatId)
        store.setState((current) => {
          const nextBg = { ...current.backgroundAttentionSeats }
          if (syncAttention > 0) nextBg[seatId] = syncAttention
          else delete nextBg[seatId]
          return { backgroundAttentionSeats: nextBg }
        })
      }
      if (res?.group && res?.seats?.length) {
        const current = store.getState()
        const groups = upsert(current.groups, res.group)
        const seats = res.seats.reduce(upsert, current.seats)
        patchTopology({ groups, seats }, res.group.workspaceId, res.seat?.id ?? res.seats[0]?.id)
      }
      if (body.decision === 'approve' && typeof api.formations === 'function') {
        void refreshFormations().catch(() => {})
      }
      return res
    },
    async cancelWorkflow(runId: string, reason?: string) {
      if (typeof api.cancelWorkflow !== 'function') return undefined
      const updated = await api.cancelWorkflow(runId, reason)
      const normalized = upsertWorkflowRun(updated) ?? normalizeWorkflowRun(updated)
      store.setState({ notice: '已停止工作流' })
      return normalized
    },
    async handoffWorkflow(runId: string, reason?: string) {
      if (typeof api.handoffWorkflow !== 'function') return undefined
      const updated = await api.handoffWorkflow(runId, reason)
      const normalized = upsertWorkflowRun(updated) ?? normalizeWorkflowRun(updated)
      store.setState({ notice: '已暂停并交回主对话接管' })
      return normalized
    },
  }
}

export type Workbench = ReturnType<typeof createWorkbench>
