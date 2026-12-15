import { WORKBENCH_TOKEN_HEADER } from '../types/workbench'
import type { BatchHandoff } from '../contracts/batchHandoff'
import type {
  ApproveWorkflowStepRequest, CreateWorkflowRequest, MergeWorkflowStepRequest,
  RetryWorkflowStepRequest, ServerInstructionsResponse, WorkflowCatalogItem,
  WorkflowCatalogResponse, WorkflowListResponse, WorkflowRun, WorkflowStepDiffResponse,
} from '../contracts/workflow'
import type {
  WorkbenchAgentTarget, WorkbenchAnswerUserInputRequest, WorkbenchApprovalDecision, WorkbenchBootstrapResponse, WorkbenchCommandReceipt,
  WorkbenchCreateGroupRequest, WorkbenchCreateGroupResponse, WorkbenchExternalSession,
  WorkbenchGitCommitDetail, WorkbenchGitDiffResult, WorkbenchGitGraph, WorkbenchGitSnapshot, WorkbenchHistoryResponse, WorkbenchSeatSession,
  WorkbenchContextUsage,
  WorkbenchSendMessageRequest, WorkbenchSendMessageResponse, WorkbenchTerminalInfo,
  WorkbenchThreadGroup, WorkbenchWorkspace, WorkbenchFolderPickResult, WorkbenchWorkspaceUpdate, WorkbenchWorkspaceImportResult,
  WorkbenchCreateFormationRequest, WorkbenchCreateFormationResponse, WorkbenchFormationActionRequest,
  WorkbenchFormationSummary, WorkbenchFormationsResponse, WorkbenchUpdateFormationRequest, WorkbenchFormationUpdateMemberRequest,
  WorkbenchSeatUpdateRequest,
  WorkbenchImageAttachment, WorkbenchUploadAttachmentRequest,
  WorkbenchContextAttachment, WorkbenchUploadContextFileRequest, WorkbenchUploadContextFolderRequest,
  WorkbenchLinkContextRequest, WorkbenchFilePickResult,
  WorkbenchSeatSubagentsResponse, WorkbenchPreferences,
  WorkbenchEcosystemResponse, WorkbenchEcosystemSection, WorkbenchEcosystemOpenDataResult, WorkbenchSkillSyncRequest, WorkbenchSkillSyncResult,
  WorkbenchEcosystemRules, WorkbenchRuleOpenRequest, WorkbenchRuleOpenResult, WorkbenchRuleSyncRequest, WorkbenchRuleSyncResult,
  WorkbenchSubagentContextResponse, WorkbenchSteerRequest, WorkbenchSteerResponse, WorkbenchSystemFontsResponse,
  WorkbenchStorageStatus, WorkbenchStorageMigrateResult,
  WorkbenchOutputReference, WorkbenchOutputPreview,
  WorkbenchSearchMessagesResponse, WorkbenchCompactSeatResponse,
  WorkbenchToolPermissionRule, WorkbenchSessionInboxItem, WorkbenchShadowPatch,
  WorkbenchRolePreset, WorkbenchFormationProposal, WorkbenchResolveFormationProposalRequest,
  WorkbenchSubagentPreflightResult, WorkbenchCancelResponse, WorkbenchResumeTurnRequest,
} from '../types/workbench'

export const DEFAULT_ROLE_PRESETS: WorkbenchRolePreset[] = [
  { id: 'general-assistant', label: '通用助手', description: '均衡处理日常开发、分析与问答' },
  { id: 'code-reviewer', label: '代码审查', description: '聚焦缺陷、边界条件、性能与可维护性审查' },
  { id: 'unity-architect', label: 'Unity 架构师', description: '专精 Unity 生命周期、架构设计与性能剖析' },
]

declare global {
  interface Window {
    __WORKBENCH_CONFIG__?: { token?: string; theme?: WorkbenchBootstrapResponse['theme']; titleBar?: 'custom'; appAvatarUrl?: string; appVersion?: string }
  }
}

const tokenKey = 'workbench.token'

export function readToken() {
  const url = new URL(window.location.href)
  const queryToken = url.searchParams.get('token')
  const injectedToken = window.__WORKBENCH_CONFIG__?.token
  const cachedToken = window.sessionStorage.getItem(tokenKey)
  const token = injectedToken || queryToken || cachedToken || ''
  if ((!injectedToken && queryToken) || (injectedToken && !cachedToken)) window.sessionStorage.setItem(tokenKey, token)
  if (url.searchParams.has('token')) {
    url.searchParams.delete('token')
    window.history.replaceState(window.history.state, '', url)
  }
  return token
}

export function createAuthenticationBootstrap(exchangeCode: WorkbenchApi['exchangeCode']) {
  let code: string | null | undefined
  let exchange: Promise<void> | undefined

  return function prepare() {
    if (code === undefined) {
      const url = new URL(window.location.href)
      code = url.searchParams.get('code')
      if (code !== null) {
        url.searchParams.delete('code')
        url.searchParams.delete('token')
        window.history.replaceState(window.history.state, '', url)
      }
    }
    if (code === null) return
    exchange ??= exchangeCode(code).then((result) => {
      if (typeof result?.token !== 'string' || !result.token.trim()) throw new Error('网关未返回工作台令牌')
      window.sessionStorage.setItem(tokenKey, result.token)
      code = null
    }).finally(() => { exchange = undefined })
    return exchange
  }
}

export class ApiError extends Error {
  constructor(public readonly status: number, message: string, public readonly code?: string) {
    super(message)
  }
}

export function errorText(error: unknown) {
  return error instanceof Error ? error.message : String(error)
}

export function webSocketUrl(token: string) {
  const url = new URL('/ws/v1', window.location.href)
  url.protocol = url.protocol === 'https:' ? 'wss:' : 'ws:'
  if (token) url.searchParams.set('token', token)
  return url.toString()
}

export function createApi(token: string | (() => string)) {
  async function request<T>(path: string, method = 'GET', body?: object, authenticated = true, signal?: AbortSignal): Promise<T> {
    const headers = new Headers({ Accept: 'application/json' })
    if (authenticated) {
      const sessionToken = typeof token === 'function' ? token() : token
      if (sessionToken) headers.set(WORKBENCH_TOKEN_HEADER, sessionToken)
    }
    if (body) headers.set('Content-Type', 'application/json')
    const response = await fetch(`/api/v1${path}`, {
      method, headers, body: body ? JSON.stringify(body) : undefined, cache: 'no-store', signal,
    })
    if (!response.ok) {
      const detail = response.headers.get('content-type')?.includes('json')
        ? await response.json().catch(() => undefined) as { message?: string; error?: string; code?: string } | undefined
        : undefined
      throw new ApiError(response.status, detail?.message || detail?.error || `HTTP ${response.status} · ${path.split('?')[0]}`, detail?.code)
    }
    if (response.status === 204) return undefined as T
    if (!response.headers.get('content-type')?.includes('json')) {
      throw new ApiError(response.status, '网关未返回 JSON，请检查回环服务或开发代理地址')
    }
    return response.json() as Promise<T>
  }

  const id = encodeURIComponent
  const workspace = (value: string) => `/workspaces/${id(value)}`
  const group = (value: string) => `/groups/${id(value)}`
  const seat = (value: string) => `/seats/${id(value)}`
  const query = (data: Record<string, string>) => new URLSearchParams(data).toString()

  return {
    exchangeCode: (code: string) => request<{ token: string }>('/auth/exchange', 'POST', { code }, false),
    bootstrap: () => request<WorkbenchBootstrapResponse>('/bootstrap'),
    saveTheme: (theme: NonNullable<WorkbenchBootstrapResponse['theme']>) =>
      request<{ theme: typeof theme }>('/preferences/theme', 'PUT', { theme }),
    preferences: () => request<WorkbenchPreferences>('/preferences'),
    savePreferences: (preferences: Partial<WorkbenchPreferences>) => request<WorkbenchPreferences>('/preferences', 'PUT', preferences),
    ecosystem: () => request<WorkbenchEcosystemResponse>('/settings/ecosystem'),
    settingsSection: <K extends WorkbenchEcosystemSection>(section: K) => request<WorkbenchEcosystemResponse[K]>(`/settings/ecosystem/${section}`),
    fonts: () => request<WorkbenchSystemFontsResponse>('/settings/fonts'),
    storageStatus: () => request<WorkbenchStorageStatus>('/settings/storage'),
    openStorageDirectory: () => request<{ opened: boolean; path: string }>('/settings/storage/open', 'POST'),
    migrateStorageToClientDirectory: () => request<WorkbenchStorageMigrateResult>('/settings/storage/migrate', 'POST'),
    saveRuleSource: (content: string) => request<WorkbenchEcosystemRules>('/settings/rules/source', 'PUT', { content }),
    syncRules: (body: WorkbenchRuleSyncRequest) => request<WorkbenchRuleSyncResult>('/settings/rules/sync', 'POST', body),
    openRule: (kind: WorkbenchRuleOpenRequest['kind']) => request<WorkbenchRuleOpenResult>('/settings/rules/open', 'POST', { kind }),
    openAgentData: (agentId: string) => request<WorkbenchEcosystemOpenDataResult>(`/settings/agents/${id(agentId)}/open-data`, 'POST'),
    syncSkills: (settings: WorkbenchSkillSyncRequest) => request<WorkbenchSkillSyncResult>('/settings/skills/sync', 'POST', settings),
    formations: () => request<WorkbenchFormationsResponse>('/formations'),
    createFormation: (body: WorkbenchCreateFormationRequest & { requestId: string }) =>
      request<WorkbenchCreateFormationResponse>('/formations', 'POST', body, true, AbortSignal.timeout(30_000)),
    formationByRequest: (workspaceId: string, requestId: string) =>
      request<{ runId: string; result?: WorkbenchCreateFormationResponse }>(`/formations?${query({ workspaceId, requestId })}`, 'GET', undefined, true, AbortSignal.timeout(30_000)),
    updateFormation: (runId: string, body: WorkbenchUpdateFormationRequest) =>
      request<WorkbenchCreateFormationResponse>(`/formations/${id(runId)}`, 'PATCH', body),
    addFormationMember: (runId: string, body: WorkbenchFormationUpdateMemberRequest) =>
      request<WorkbenchCreateFormationResponse>(`/formations/${id(runId)}/seats`, 'POST', body),
    updateFormationMember: (runId: string, memberId: string, body: Partial<WorkbenchFormationUpdateMemberRequest>) =>
      request<WorkbenchCreateFormationResponse>(`/formations/${id(runId)}/seats/${id(memberId)}`, 'PATCH', body),
    removeFormationMember: (runId: string, memberId: string) =>
      request<WorkbenchCreateFormationResponse>(`/formations/${id(runId)}/seats/${id(memberId)}`, 'DELETE'),
    attachFormation: (runId: string, workspaceId: string) =>
      request<WorkbenchCreateFormationResponse>(`/formations/${id(runId)}/attach`, 'POST', { workspaceId }),
    formationAction: (runId: string, action: WorkbenchFormationActionRequest['action']) =>
      request<WorkbenchFormationSummary>(`/formations/${id(runId)}/action`, 'POST', { action }),
    workflowCatalog: () => request<WorkflowCatalogResponse | WorkflowCatalogItem[]>('/workflows/catalog'),
    listWorkflows: (seatId?: string, workspaceId?: string) => {
      const params: Record<string, string> = {}
      if (seatId) params.seatId = seatId
      if (workspaceId) params.workspaceId = workspaceId
      const qs = query(params)
      return request<WorkflowListResponse | WorkflowRun[]>(qs ? `/workflows?${qs}` : '/workflows')
    },
    createWorkflow: async (body: CreateWorkflowRequest) => {
      const res = await request<WorkflowRun & { run?: WorkflowRun }>('/workflows', 'POST', body)
      return (res?.run ?? res) as WorkflowRun & { run?: WorkflowRun }
    },
    retryWorkflowStep: async (runId: string, stepId: string, body: RetryWorkflowStepRequest) => {
      const res = await request<WorkflowRun & { run?: WorkflowRun }>(`/workflows/${id(runId)}/steps/${id(stepId)}/retry`, 'POST', body)
      return (res?.run ?? res) as WorkflowRun
    },
    approveWorkflowStep: async (runId: string, stepId: string, body: ApproveWorkflowStepRequest) => {
      const res = await request<WorkflowRun & { run?: WorkflowRun }>(`/workflows/${id(runId)}/steps/${id(stepId)}/approve`, 'POST', body)
      return (res?.run ?? res) as WorkflowRun
    },
    mergeWorkflowStep: async (runId: string, stepId: string, body: MergeWorkflowStepRequest = {}) => {
      const res = await request<WorkflowRun & { run?: WorkflowRun }>(`/workflows/${id(runId)}/steps/${id(stepId)}/merge`, 'POST', body)
      return (res?.run ?? res) as WorkflowRun
    },
    cancelWorkflow: async (runId: string, reason?: string) => {
      const res = await request<WorkflowRun & { run?: WorkflowRun }>(`/workflows/${id(runId)}/cancel`, 'POST', reason ? { reason } : {})
      return (res?.run ?? res) as WorkflowRun
    },
    handoffWorkflow: async (runId: string, reason?: string) => {
      const res = await request<WorkflowRun & { run?: WorkflowRun }>(`/workflows/${id(runId)}/handoff`, 'POST', reason ? { reason } : {})
      return (res?.run ?? res) as WorkflowRun
    },
    workflowStepDiff: (runId: string, stepId: string) =>
      request<WorkflowStepDiffResponse>(`/workflows/${id(runId)}/steps/${id(stepId)}/diff`),
    getServerInstructions: (workspaceId: string) =>
      request<ServerInstructionsResponse>(`${workspace(workspaceId)}/server-instructions`),
    saveServerInstructions: (workspaceId: string, content: string) =>
      request<ServerInstructionsResponse>(`${workspace(workspaceId)}/server-instructions`, 'PUT', { content }),
    targets: () => request<WorkbenchAgentTarget[]>('/targets'),
    addWorkspace: (rootPath: string, name?: string) => request<WorkbenchWorkspace>('/workspaces', 'POST', { rootPath, name }),
    importWorkspacePaths: (instanceId: string) => request<WorkbenchWorkspaceImportResult>('/workspaces/import', 'POST', { instanceId }),
    updateWorkspace: (value: string, patch: WorkbenchWorkspaceUpdate) => request<WorkbenchWorkspace>(workspace(value), 'PATCH', patch),
    pickFolder: () => request<WorkbenchFolderPickResult>('/workspaces/pick-folder', 'POST'),
    pickFiles: () => request<WorkbenchFilePickResult>('/workbench/pick-files', 'POST'),
    removeWorkspace: (value: string) => request<void>(workspace(value), 'DELETE'),
    createGroup: (body: WorkbenchCreateGroupRequest) => request<WorkbenchCreateGroupResponse>('/groups', 'POST', body),
    renameGroup: (value: string, title: string) => request<WorkbenchThreadGroup>(group(value), 'PATCH', { title }),
    archiveGroup: (value: string, archived: boolean) => request<WorkbenchThreadGroup>(group(value), 'PATCH', { archived }),
    archiveSeat: (value: string, archived: boolean) => request<WorkbenchSeatSession>(seat(value), 'PATCH', { archived }),
    deleteGroup: (value: string) => request<void>(group(value), 'DELETE'),
    renameSeat: (value: string, title: string) => request<WorkbenchSeatSession>(seat(value), 'PATCH', { title }),
    updateSeat: (value: string, patch: WorkbenchSeatUpdateRequest) => request<WorkbenchSeatSession>(seat(value), 'PATCH', patch),
    deleteSeat: (value: string) => request<void>(seat(value), 'DELETE'),
    history: (value: string) => request<WorkbenchHistoryResponse>(`${seat(value)}/history`),
    contextUsage: (value: string) => request<{ usage?: WorkbenchContextUsage | null }>(`${seat(value)}/context-usage`),
    compactSeat: (value: string) => request<WorkbenchCompactSeatResponse>(`${seat(value)}/compact`, 'POST'),
    searchMessages: (q: string, limit?: number, activeSeatId?: string) =>
      request<WorkbenchSearchMessagesResponse>(`/search?${query({ q, ...(limit !== undefined ? { limit: String(limit) } : {}), ...(activeSeatId ? { activeSeatId } : {}) })}`),
    uploadAttachment: (value: string, body: WorkbenchUploadAttachmentRequest) =>
      request<WorkbenchImageAttachment>(`${seat(value)}/attachments`, 'POST', body),
    uploadContextFile: (value: string, body: WorkbenchUploadContextFileRequest) =>
      request<WorkbenchContextAttachment>(`${seat(value)}/contexts/upload-file`, 'POST', body),
    uploadContextFolder: (value: string, body: WorkbenchUploadContextFolderRequest) =>
      request<WorkbenchContextAttachment>(`${seat(value)}/contexts/upload-folder`, 'POST', body),
    linkSeatContext: (value: string, body: WorkbenchLinkContextRequest) =>
      request<{ items: WorkbenchContextAttachment[]; seat?: WorkbenchSeatSession | null }>(`${seat(value)}/contexts/link`, 'POST', body),
    unlinkSeatContext: (value: string, contextId: string) =>
      request<WorkbenchSeatSession>(`${seat(value)}/contexts/${id(contextId)}`, 'DELETE'),
    readContextContent: (value: string, contextId: string) =>
      request<{ context: WorkbenchContextAttachment; content: string }>(`${seat(value)}/contexts/${id(contextId)}/content`),
    previewOutput: (value: string, reference: WorkbenchOutputReference) =>
      request<WorkbenchOutputPreview>(`${seat(value)}/outputs/preview`, 'POST', reference),
    revealOutput: (value: string, reference: WorkbenchOutputReference) =>
      request<void>(`${seat(value)}/outputs/reveal`, 'POST', reference),
    dispatchAction: (value: string, cardId: string, body: import('../types/workbench').DispatchAction & { taskId: string; attemptId: string }) =>
      request<{ status?: string; taskId?: string; attemptId?: string; requestId?: string; reviewEvidence?: import('../types/workbench').WorkbenchReviewEvidence; receipt?: WorkbenchCommandReceipt | null; constraintVersion?: string; constraintReceipt?: string }>(`${seat(value)}/subagents/${id(cardId)}/messages`, 'POST', body),
    subagents: (value: string) => request<WorkbenchSeatSubagentsResponse>(`${seat(value)}/subagents`),
    subagentPreflight: (value: string, body: { taskCard: Record<string, string | string[]>; model?: string }) =>
      request<WorkbenchSubagentPreflightResult>(`${seat(value)}/subagents/preflight`, 'POST', body),
    batchHandoffs: (value: string) => request<{ items: BatchHandoff[] }>(`${seat(value)}/handoffs`),
    batchHandoff: (value: string, handoffId: string) => request<BatchHandoff>(`${seat(value)}/handoffs/${id(handoffId)}`),
    manualRetryHandoff: (
      value: string,
      handoffId: string,
      body: { confirmed?: boolean; requestId: string; dispatchId?: string; failedAttemptId?: string | null; attemptId?: string | null; model?: string },
    ) => request<BatchHandoff & { handoff?: BatchHandoff; status?: string; retryRequestId?: string; message?: string }>(`${seat(value)}/handoffs/${id(handoffId)}/manual-retry`, 'POST', {
      confirmed: body.confirmed ?? true,
      dispatchId: body.dispatchId,
      requestId: body.requestId,
      ...(body.model ? { model: body.model } : {}),
    }),
    dispatchTask: (value: string, body: { requestId: string; prompt: string; model?: string; taskCard: Record<string, string | string[]> }) =>
      request<{ dispatchId?: string; taskId?: string; attemptId?: string; status?: string; error?: string; errorCode?: string; availableSeatIds?: string[] }>(`${seat(value)}/subagents`, 'POST', body),
    subagentContext: (value: string, subagentId: string) => request<WorkbenchSubagentContextResponse>(`${seat(value)}/subagents/${id(subagentId)}`),
    ensureSubagentSession: (value: string, subagentId: string) =>
      request<{ group?: WorkbenchThreadGroup; seat: WorkbenchSeatSession; card: WorkbenchSeatSubagentsResponse['cards'][number] }>(`${seat(value)}/subagents/${id(subagentId)}/session`, 'POST'),
    sendSubagentMessage: (value: string, subagentId: string, body: WorkbenchSendMessageRequest) =>
      request<WorkbenchSendMessageResponse>(`${seat(value)}/subagents/${id(subagentId)}/messages`, 'POST', body),
    send: (value: string, body: WorkbenchSendMessageRequest) => request<WorkbenchSendMessageResponse>(`${seat(value)}/messages`, 'POST', body),
    steer: (value: string, body: WorkbenchSteerRequest & { forceInterrupt?: boolean }) => request<WorkbenchSteerResponse>(`${seat(value)}/steer`, 'POST', body),
    cancel: (value: string, options?: string | { clientRequestId?: string; force?: boolean }) => {
      const body = typeof options === 'string'
        ? { clientRequestId: options }
        : { clientRequestId: options?.clientRequestId, force: options?.force }
      const signal = typeof AbortSignal !== 'undefined' && typeof AbortSignal.timeout === 'function'
        ? AbortSignal.timeout(8_000)
        : undefined
      return request<WorkbenchCancelResponse | void>(`${seat(value)}/cancel`, 'POST', body, true, signal)
    },
    resume: (value: string, body: WorkbenchResumeTurnRequest = {}) =>
      request<WorkbenchSendMessageResponse & { resumedFromTurnId?: string }>(`${seat(value)}/resume`, 'POST', body),
    resolveReceipt: (value: string, clientRequestId: string, state: 'completed' | 'failed' | 'cancelled', originSeatId?: string, errorMessage?: string) =>
      request<WorkbenchCommandReceipt>(`${seat(value)}/receipts/${id(clientRequestId)}/resolve`, 'POST', { state, originSeatId, errorMessage }),
    decide: (value: string, approvalId: string, decision: WorkbenchApprovalDecision) =>
      request<void>(`${seat(value)}/approvals/${id(approvalId)}`, 'POST', { decision }),
    answerUserInput: (value: string, itemId: string, body: WorkbenchAnswerUserInputRequest) =>
      request<void>(`${seat(value)}/user-inputs/${id(itemId)}`, 'POST', body),
    resolveFormationProposal: (
      value: string,
      proposalId: string,
      body: WorkbenchResolveFormationProposalRequest,
    ) => request<{
      accepted?: boolean
      status?: string
      formation?: WorkbenchFormationSummary
      group?: WorkbenchThreadGroup
      seats?: WorkbenchSeatSession[]
      seat?: WorkbenchSeatSession
      proposal?: WorkbenchFormationProposal
    }>(`${seat(value)}/formation-proposals/${id(proposalId)}`, 'POST', body),
    launch: (target: WorkbenchAgentTarget) => request<void>('/targets/launch', 'POST', { provider: target.provider, instanceId: target.instanceId }),
    externalSessions: (target: WorkbenchAgentTarget, cwd: string) =>
      request<WorkbenchExternalSession[]>(`/external-sessions?${query({ provider: target.provider, instanceId: target.instanceId, cwd })}`),
    gitStatus: (value: string) => request<WorkbenchGitSnapshot>(`${workspace(value)}/git/status`),
    gitDiff: (value: string, path: string, staged: boolean) =>
      request<WorkbenchGitDiffResult>(`${workspace(value)}/git/diff?${query({ path, staged: String(staged) })}`),
    gitGraph: (value: string, scope: 'all' | 'current' = 'all', limit = 80) =>
      request<WorkbenchGitGraph>(`${workspace(value)}/git/graph?${query({ scope, limit: String(limit) })}`),
    gitCommit: (value: string, sha: string) =>
      request<WorkbenchGitCommitDetail>(`${workspace(value)}/git/commit?${query({ sha })}`),
    listPermissionRules: () => request<{ rules: WorkbenchToolPermissionRule[] }>('/permissions/rules'),
    savePermissionRules: (rules: WorkbenchToolPermissionRule[]) =>
      request<{ rules: WorkbenchToolPermissionRule[] }>('/permissions/rules', 'PUT', { rules }),
    listInbox: (seatId: string) => request<{ items: WorkbenchSessionInboxItem[] }>(`${seat(seatId)}/inbox`),
    enqueueInbox: (seatId: string, body: { clientRequestId: string; prompt: string; mode?: string }) =>
      request<{ item: WorkbenchSessionInboxItem; items: WorkbenchSessionInboxItem[] }>(`${seat(seatId)}/inbox`, 'POST', body),
    removeInbox: (seatId: string, inboxId: string) =>
      request<void>(`${seat(seatId)}/inbox/${id(inboxId)}`, 'DELETE'),
    forkSeat: (seatId: string, body?: { upToTurnId?: string; title?: string }) =>
      request<WorkbenchCreateGroupResponse>(`${seat(seatId)}/fork`, 'POST', body ?? {}),
    revertSeat: (seatId: string, body: { turnId: string; restoreGitCheckpoint?: boolean }) =>
      request<{ seat: WorkbenchSeatSession; revertedCount: number; gitRestored?: boolean; checkpointRef?: string | null }>(`${seat(seatId)}/revert`, 'POST', body),
    rolePresets: () => request<{ presets: WorkbenchRolePreset[] }>('/workbench/role-presets'),
    listShadowPatches: (workspaceId: string) =>
      request<{ patches: WorkbenchShadowPatch[] }>(`${workspace(workspaceId)}/patches`),
    createShadowPatch: (workspaceId: string, body: { seatId?: string; title: string; unifiedDiff: string; targetFiles?: string[] }) =>
      request<{ patch: WorkbenchShadowPatch }>(`${workspace(workspaceId)}/patches`, 'POST', body),
    applyShadowPatch: (workspaceId: string, patchId: string) =>
      request<{ patch: WorkbenchShadowPatch }>(`${workspace(workspaceId)}/patches/${id(patchId)}/apply`, 'POST', {}),
    deleteShadowPatch: (workspaceId: string, patchId: string) =>
      request<void>(`${workspace(workspaceId)}/patches/${id(patchId)}`, 'DELETE'),
    terminals: (workspaceId: string) => request<WorkbenchTerminalInfo[]>(`/terminals?${query({ workspaceId })}`),
    createTerminal: (workspaceId: string, columns: number, rows: number) =>
      request<WorkbenchTerminalInfo>('/terminals', 'POST', { workspaceId, columns, rows }),
    closeTerminal: (terminalId: string) => request<void>(`/terminals/${id(terminalId)}`, 'DELETE'),
  }
}

export type WorkbenchApi = ReturnType<typeof createApi>
