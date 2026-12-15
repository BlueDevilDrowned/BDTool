export type WorkflowStepStatus =
  | 'pending'
  | 'running'
  | 'completed'
  | 'failed'
  | 'waiting_gate'
  | 'blocked'
  | 'cancelled'
  | 'skipped'
  | string

export interface WorkflowCatalogStepTemplate {
  id: string
  name: string
  kind?: string
  role?: string
  description?: string
  gateRequired?: boolean
}

export interface WorkflowCatalogItem {
  id: string
  name: string
  description?: string
  category?: string
  requiresWorkspace?: boolean
  defaultMode?: string
  tags?: string[]
  steps?: WorkflowCatalogStepTemplate[]
}

export interface WorkflowGateCheck {
  name: string
  passed?: boolean
  status?: string
  detail?: string
}

export interface WorkflowGateSummary {
  gateId?: string
  status?: 'pending' | 'passed' | 'failed' | 'waiting' | 'rejected' | string
  summary?: string
  checks?: WorkflowGateCheck[]
  requiresApproval?: boolean
  decidedBy?: string | null
  decidedAt?: string | null
  comment?: string | null
}

export interface WorkflowRecentOperation {
  toolName: string
  status: string
  timestampUtc: string
  durationMs?: number | null
}

export interface WorkflowStepNode {
  stepId: string
  name: string
  title?: string
  kind?: 'plan' | 'execute' | 'gate' | 'review' | 'merge' | string
  order?: number
  status: WorkflowStepStatus
  role?: string
  seatId?: string | null
  dispatchId?: string | null
  attemptId?: string | null
  worktreePath?: string | null
  branchName?: string | null
  summary?: string | null
  error?: string | null
  gate?: WorkflowGateSummary | null
  gateSummary?: string | null
  changedFiles?: string[] | null
  diff?: string | null
  canRetry?: boolean
  canApprove?: boolean
  canMerge?: boolean
  startedAt?: string | null
  completedAt?: string | null
  updatedAt?: string | null
  lastActivityAtUtc?: string | null
  currentAction?: string | null
  lastToolCall?: string | null
  toolCallCount?: number
  recentOperations?: WorkflowRecentOperation[]
  modifiedFiles?: string[]
}

export interface WorkflowRun {
  runId: string
  workflowId: string
  workflowName?: string
  workspaceId?: string | null
  seatId?: string | null
  groupId?: string | null
  objective?: string
  status: 'pending' | 'running' | 'waiting_gate' | 'paused' | 'completed' | 'failed' | 'cancelled' | string
  currentStepId?: string | null
  worktreePath?: string | null
  steps: WorkflowStepNode[]
  createdAt?: string
  updatedAt?: string
  createdAtUtc?: string
  updatedAtUtc?: string
}

export interface WorkflowCatalogResponse {
  items: WorkflowCatalogItem[]
}

export interface WorkflowListResponse {
  items: WorkflowRun[]
}

export interface CreateWorkflowRequest {
  workflowId: string
  workspaceId?: string
  seatId?: string
  groupId?: string
  objective?: string
  requestId?: string
  model?: string
}

export interface RetryWorkflowStepRequest {
  requestId: string
  confirmed?: boolean
  reason?: string
  model?: string
}

export interface ApproveWorkflowStepRequest {
  decision: 'approve' | 'reject'
  approved?: boolean
  requestId?: string
  comment?: string
  reason?: string
}

export interface MergeWorkflowStepRequest {
  requestId?: string
  strategy?: string
  targetBranch?: string
  confirmed?: boolean
}

export interface WorkflowStepDiffFile {
  path: string
  status?: string
  additions?: number
  deletions?: number
  diff?: string
}

export interface WorkflowStepDiffResponse {
  runId?: string
  stepId?: string
  worktreePath?: string | null
  unifiedDiff?: string
  diff?: string
  diffText?: string
  files?: WorkflowStepDiffFile[]
  changedFiles?: Array<string | WorkflowStepDiffFile>
  isGitRepository?: boolean
  degradedMessage?: string | null
}

export interface ServerInstructionsResponse {
  workspaceId?: string
  path?: string
  relativePath?: string
  exists?: boolean
  content?: string
  teamInstructions?: string
  personalInstructions?: string
  mergedInstructions?: string
  sha256?: string
  updatedAt?: string | null
}
