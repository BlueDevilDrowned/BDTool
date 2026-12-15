import type { WorkflowRun } from "./workflow";

export const WORKBENCH_PROTOCOL_VERSION = "1" as const;
export const WORKBENCH_TOKEN_HEADER = "X-Workbench-Token" as const;

export type WorkbenchUpdateRequest = { type: "appUpdate"; action: "check" | "apply" };
export type WorkbenchUpdateState = { type: "appUpdate" } & (
  | { phase: "unavailable" }
  | { phase: "available"; version: string; error?: string }
  | { phase: "downloading"; version: string; progress: number }
  | { phase: "restarting"; version: string }
);
export type WorkbenchUpdateStatusMessage = {
  type: "appUpdateStatus";
  currentVersion: string;
  status: "idle" | "checking" | "upToDate" | "available" | "downloading" | "restarting" | "uninstalled" | "error";
  latestVersion?: string;
  progress?: number;
  releaseNotes?: string;
  message?: string;
  error?: string;
};

export type WorkbenchProviderKind =
  | "codex"
  | "antigravity"
  | "dsh"
  | "claude"
  | "cursor"
  | "opencode";

export type WorkbenchStreamMode = "delta" | "snapshot" | "final";

export type WorkbenchGroupKind = "single" | "formation";

export type WorkbenchSeatOwner = "workbench" | "external" | "relay" | "formation";

export type WorkbenchAvailability = "ready" | "offline" | "needsLogin" | "unavailable";

export type WorkbenchCommandState =
  | "queued"
  | "accepted"
  | "active"
  | "completed"
  | "failed"
  | "cancelled"
  | "deliveryUnknown";

export type WorkbenchItemKind =
  | "userMessage"
  | "assistantMessage"
  | "reasoning"
  | "toolCall"
  | "approval"
  | "userInput"
  | "formationProposal"
  | "systemNotice";

export type WorkbenchItemStatus =
  | "streaming"
  | "running"
  | "pending"
  | "completed"
  | "failed"
  | "cancelled";

export type WorkbenchApprovalDecision = "approve" | "acceptForSession" | "reject";

export type WorkbenchPermissionDecision = "allow" | "ask" | "deny";

export interface WorkbenchToolPermissionRule {
  ruleId: string;
  operationPattern: string;
  resourcePattern: string;
  decision: WorkbenchPermissionDecision;
  scope: string;
  description?: string;
  createdAtUtc?: string;
}

export interface WorkbenchSessionInboxItem {
  inboxId: string;
  seatId: string;
  clientRequestId: string;
  prompt: string;
  mode: string;
  status: string;
  createdAtUtc: string;
}

export interface WorkbenchShadowPatch {
  patchId: string;
  workspaceId: string;
  seatId: string;
  title: string;
  unifiedDiff: string;
  targetFiles: string[];
  status: string;
  createdAtUtc: string;
  appliedAtUtc?: string | null;
}

export type WorkbenchActivitySource = "workbench" | "relay" | "formation";

export type WorkbenchActivityState = "running" | "attention" | "queued";

export type WorkbenchSubagentSource = "native" | "relay" | "formation" | "dispatch";
export type WorkbenchSubagentCardState = "running" | "completed" | "failed" | "attention" | "idle" | "cancelled" | "unknown";

export type DispatchAction = { action: 'resume'; model?: string } | { action: 'cancel' }
  | { action: 'review'; requestId: string; expectedReviewRevision: string; acceptanceStatus: 'passed' | 'partial' | 'rejected'; checkResults: string[]; unverifiedItems: string[] }
  | ({ action: 'reviewEvidence' } & WorkbenchReviewEvidenceInput)
  | { action: 'notificationPreference'; notificationPreference: 'onCompletion' | 'blockedOnly' }
  | { action: 'constraint'; baseVersion: string; prompt: string }
  | { action: 'return'; missingItems: string[] };

export type WorkbenchEventType =
  | "snapshot"
  | "text.delta"
  | "reasoning.delta"
  | "item.delta"
  | "item.upsert"
  | "tool.update"
  | "plan.updated"
  | "context.updated"
  | "approval.requested"
  | "approval.resolved"
  | "turn.started"
  | "turn.completed"
  | "turn.failed"
  | "turn.cancelled"
  | "seat.updated"
  | "receipt.updated"
  | "inbox.updated"
  | "patch.updated"
  | "unity.status.updated"
  | "unity.console.updated"
  | "formation.proposed"
  | "dispatch.updated"
  | "dispatch.instruction"
  | "error";

export interface WorkbenchWorkspace {
  id: string;
  name: string;
  rootPath: string;
  rootPaths?: string[] | null;
  pinned?: boolean;
  isGeneral?: boolean;
  importedPathsOnly?: boolean;
  sourceInstanceId?: string | null;
  sourceProjectId?: string | null;
  isGitRepository: boolean;
  defaultBranch?: string | null;
  createdAt: string;
  updatedAt: string;
}

export interface WorkbenchWorkspaceUpdate {
  name?: string;
  rootPaths?: string[];
  pinned?: boolean;
}

export interface WorkbenchWorkspaceImportResult {
  workspaces: WorkbenchWorkspace[];
  skipped: number;
}

export interface WorkbenchThreadGroup {
  id: string;
  workspaceId: string;
  kind: WorkbenchGroupKind;
  title: string;
  formationRunId?: string | null;
  archived: boolean;
  createdAt: string;
  updatedAt: string;
}

export interface WorkbenchRolePreset {
  id: string;
  label: string;
  description: string;
}

export interface WorkbenchSeatSession {
  id: string;
  groupId: string;
  workspaceId: string;
  provider: WorkbenchProviderKind;
  instanceId: string;
  externalSessionId?: string | null;
  title: string;
  model: string;
  thinking: string;
  rolePresetId?: string | null;
  owner: WorkbenchSeatOwner;
  ownerSeatId?: string | null;
  collapsed?: boolean;
  formationMemberId?: string | null;
  permissionMode?: WorkbenchPermissionMode;
  running: boolean;
  activeTurnId?: string | null;
  workingDirectory?: string | null;
  archived?: boolean;
  nativeFormationSeat?: boolean;
  lastSeq: number;
  createdAt: string;
  updatedAt: string;
  linkedContexts?: WorkbenchContextAttachment[] | null;
}

export type * from "./workbench.ecosystem";

export type WorkbenchPermissionMode = "ask" | "auto" | "full";

export type WorkbenchFollowUpMode = "steer" | "queue";

export interface WorkbenchProviderCapabilities {
  streamMode: WorkbenchStreamMode;
  supportsTools: boolean;
  supportsApprovals: boolean;
  supportsCancel: boolean;
  supportsModelSelection: boolean;
  supportsThinking: boolean;
  supportsExternalHistory: boolean;
  historyScope: string;
  supportsLaunchDesktop: boolean;
  supportsImages: boolean;
  supportsPermissionMode: boolean;
  supportsSteer: boolean;
  steerMode?: "native" | "interrupt" | "none";
  supportsNativeCompaction?: boolean;
  permissionModeDescriptions?: Partial<Record<WorkbenchPermissionMode, string>>;
}

export interface WorkbenchQuotaWindow {
  label: string;
  group?: string;
  remainingPercent: number;
  resetAt?: string;
  resetText?: string;
}

export interface WorkbenchTargetQuota {
  planName: string;
  primaryPercent?: number;
  windows: WorkbenchQuotaWindow[];
  detail?: string;
  updatedAt?: string;
}

export interface WorkbenchAgentTarget {
  key: string;
  quota?: WorkbenchTargetQuota;
  provider: WorkbenchProviderKind;
  instanceId: string;
  displayName: string;
  badge: string;
  colorHex: string;
  availability: WorkbenchAvailability;
  statusDetail: string;
  defaultModel: string;
  modelList: string[];
  thinkingList: string[];
  capabilities: WorkbenchProviderCapabilities;
  avatarUrl?: string;
  defaultThinking?: string;
  modelThinkingDict?: Record<string, string[]>;
}

export interface WorkbenchExternalSession {
  externalSessionId: string;
  title: string;
  cwd: string;
  running: boolean;
  updatedAt: string;
}

export interface WorkbenchToolDetail {
  callId: string;
  name: string;
  inputJson: string;
  outputText: string;
  isError: boolean;
}

export interface WorkbenchApprovalDetail {
  approvalId: string;
  kind: string;
  title: string;
  description: string;
  commandText: string;
  pathText: string;
  resolved: boolean;
  decision?: WorkbenchApprovalDecision | null;
}

export interface WorkbenchImageAttachment {
  attachmentId: string;
  fileName: string;
  mimeType: string;
  sizeBytes: number;
  url: string;
}

export interface WorkbenchUploadAttachmentRequest {
  fileName: string;
  mimeType: string;
  dataBase64: string;
}

export interface WorkbenchContextAttachment {
  contextId: string;
  kind: "file" | "folder";
  name: string;
  source: "upload" | "linked";
  path: string;
  mimeType: string;
  sizeBytes: number;
  fileCount: number;
  lineCount: number;
  isText: boolean;
  truncated: boolean;
  previewText: string;
  url: string;
}

export interface WorkbenchUploadContextFileRequest {
  fileName: string;
  mimeType?: string;
  dataBase64: string;
  bindToSeat?: boolean;
}

export interface WorkbenchUploadContextFolderRequest {
  folderName: string;
  entries: { relativePath: string; mimeType?: string; dataBase64: string }[];
  bindToSeat?: boolean;
}

export interface WorkbenchLinkContextRequest {
  path?: string;
  paths?: string[];
  bindToSeat?: boolean;
}

export interface WorkbenchFilePickResult {
  supported: boolean;
  cancelled: boolean;
  paths: string[];
}

export interface WorkbenchFormationProposalMember {
  role: WorkbenchFormationRole;
  displayName?: string;
  provider?: WorkbenchProviderKind;
  instanceId?: string;
  model?: string;
  task?: string;
}

export interface WorkbenchFormationProposal {
  proposalId: string;
  objective: string;
  rationale?: string;
  preset?: string;
  maxParallel?: number;
  members?: WorkbenchFormationProposalMember[];
  resolved?: boolean;
  decision?: "approve" | "reject" | null;
}

export interface WorkbenchResolveFormationProposalRequest {
  decision: "approve" | "reject";
  objective?: string;
  preset?: string;
  members?: WorkbenchFormationMemberRequest[];
}

export interface WorkbenchTranscriptItem {
  itemId: string;
  seatId: string;
  turnId: string;
  kind: WorkbenchItemKind;
  status: WorkbenchItemStatus;
  text: string;
  tool?: WorkbenchToolDetail | null;
  approval?: WorkbenchApprovalDetail | null;
  seq: number;
  updatedAt: string;
  attachments?: WorkbenchImageAttachment[];
  contextAttachments?: WorkbenchContextAttachment[];
  phase?: "commentary" | "final";
  userInput?: WorkbenchUserInput;
  formationProposal?: WorkbenchFormationProposal | null;
}

export type WorkbenchOutputReference = { path: string } | { itemId: string };

export interface WorkbenchOutputPreview {
  path: string;
  url: string;
  kind?: "text" | "image" | "video" | "audio" | "binary";
  content?: string;
  language?: string;
  lineCount?: number;
  truncated?: boolean;
  sizeBytes?: number;
  mimeType?: string;
}

export interface WorkbenchUserInputQuestion {
  id: string;
  header: string;
  question: string;
  options: { label: string; description: string }[];
  isOther: boolean;
  isSecret: boolean;
}

export interface WorkbenchUserInput {
  questions: WorkbenchUserInputQuestion[];
  /** A non-native question whose answer starts the next turn in this seat. */
  followUp: boolean;
  formationProposal?: WorkbenchFormationProposal | null;
}

/** POST /api/v1/seats/{seatId}/user-inputs/{itemId} answers a pending card or dismisses a follow-up card. */
export type WorkbenchAnswerUserInputRequest = { answers: Record<string, string> } | { dismiss: true };

export interface WorkbenchCommandReceipt {
  clientRequestId: string;
  seatId: string;
  turnId?: string | null;
  state: WorkbenchCommandState;
  errorMessage: string;
  seq: number;
  updatedAt: string;
}

export interface WorkbenchEventEnvelope {
  version: string;
  seatId: string;
  seq: number;
  turnId: string;
  itemId: string;
  eventType: WorkbenchEventType;
  payload: Record<string, unknown>;
  timestamp: string;
}

export interface WorkbenchGitFileStatus {
  path: string;
  indexStatus: string;
  worktreeStatus: string;
  isUntracked: boolean;
  isBinary: boolean;
  additions: number;
  deletions: number;
}

export interface WorkbenchGitSnapshot {
  workspaceId: string;
  rootPath: string;
  isGitRepository: boolean;
  branch: string;
  headSha: string;
  isEmptyRepo: boolean;
  fileList: WorkbenchGitFileStatus[];
}

export interface WorkbenchGitDiffResult {
  path: string;
  staged: boolean;
  isBinary: boolean;
  isUntracked: boolean;
  diffText: string;
}

export interface WorkbenchGitBranch {
  name: string;
  fullName: string;
  tipSha: string;
  isCurrent: boolean;
  isRemote: boolean;
  upstream?: string | null;
  trackSummary?: string | null;
}

export interface WorkbenchGitRefTag {
  name: string;
  kind: "head" | "branch" | "remote" | "tag";
}

export interface WorkbenchGitCommit {
  sha: string;
  shortSha: string;
  parentShas: string[];
  authorName: string;
  authorEmail: string;
  authoredAt: string;
  subject: string;
  refs: WorkbenchGitRefTag[];
}

export interface WorkbenchGitGraph {
  workspaceId: string;
  isGitRepository: boolean;
  currentBranch: string;
  headSha: string;
  unbornHead: boolean;
  branches: WorkbenchGitBranch[];
  commits: WorkbenchGitCommit[];
}

export interface WorkbenchGitCommitFile {
  path: string;
  status: string;
  additions: number;
  deletions: number;
  binary: boolean;
}

export interface WorkbenchGitCommitDetail {
  sha: string;
  shortSha: string;
  parentShas: string[];
  authorName: string;
  authorEmail: string;
  authoredAt: string;
  subject: string;
  body: string;
  files: WorkbenchGitCommitFile[];
  diffText: string;
}

export interface WorkbenchTerminalInfo {
  terminalId: string;
  workspaceId: string;
  cwd: string;
  columns: number;
  rows: number;
  running: boolean;
  exitCode?: number | null;
}

export interface WorkbenchFolderPickResult {
  supported: boolean;
  cancelled: boolean;
  path?: string | null;
}

export interface WorkbenchSubagentActivityItem {
  id: string;
  source: WorkbenchActivitySource;
  state: WorkbenchActivityState;
  title: string;
  agentName: string;
  provider?: WorkbenchProviderKind | null;
  instanceId: string;
  seatId?: string | null;
  workspaceId?: string | null;
  stage: string;
  detail: string;
  startedAt: string;
  updatedAt: string;
}

export interface WorkbenchFormationCollaborationEvent {
  timestamp: string;
  kind: string;
  taskId: string;
  taskTitle: string;
  fromSeatId: string;
  toSeatId: string;
  actorId: string;
  summary: string;
  changedPaths: string[];
}

export interface WorkbenchWorkspaceLeaseEntry {
  leaseId: string;
  relativePath: string;
  holderId: string;
  worktreePath?: string | null;
  reason?: string | null;
  acquiredAtUtc: string;
  expiresAtUtc: string;
}

export interface WorkbenchFormationReviewBundle {
  formationId?: string | null;
  objective: string;
  formationStatus: string;
  generatedAtUtc: string;
  changedFiles: string[];
  diffSummary: string;
  collaborationTrace: WorkbenchFormationCollaborationEvent[];
  activeLeases: WorkbenchWorkspaceLeaseEntry[];
  activityIds: string[];
  artifactPaths: string[];
  unityZeroErrorsVerified: boolean;
  unverifiedItems: string[];
  message: string;
}

export interface WorkbenchReviewEvidenceInput {
  resolvedUnverifiedItemIds?: string[] | null;
  requestId: string;
  method: string;
  files: { path: string; sha256: string }[];
  measuredValues: string[];
  decision: string;
  conclusion?: 'passed' | 'partial' | 'rejected' | null;
}

export interface WorkbenchReviewEvidence extends WorkbenchReviewEvidenceInput {
  taskId: string;
  attemptId: string;
  reviewerSeatId: string;
  createdAt: string;
  files: { path: string; sha256: string; currentSha256?: string | null; fingerprintStatus?: string | null }[];
}

export interface WorkbenchSeatSubagentCard {
  unverifiedHistory?: { id: string; text: string; source: string; status: string; reviewRequestIds: string[] }[] | null;
  formationId?: string | null;
  acceptanceMode?: string | null;
  canResume?: boolean;
  reviewRevision?: string | null;
  finalAcceptanceCurrent?: boolean | null;
  currentAcceptanceStatus?: string | null;
  acceptanceReason?: string | null;
  nextAction?: string | null;
  executorConclusion?: string | null;
  callerSeatId?: string | null;
  reviewEvidence?: WorkbenchReviewEvidence[] | null;
  evidenceStatus?: string | null;
  fingerprintBasis?: string | null;
  reviewStatus?: string | null;
  nextResponsibleSeatId?: string | null;
  dispatchId?: string | null;
  attemptId?: string | null;
  previousAttemptId?: string | null;
  nextAttemptId?: string | null;
  turnId?: string | null;
  latestConstraint?: string | null;
  notificationPreference?: 'onCompletion' | 'blockedOnly' | null;
  taskCard?: { objective?: string; background?: string; readScope?: string[]; writeScope?: string[]; acceptanceCriteria?: string[]; stopConditions?: string[] } | null;
  constraintVersion?: string | null;
  requestedModel?: string | null;
  suggestedModel?: string | null;
  actualModel?: string | null;
  executionStatus?: string | null;
  acceptanceStatus?: string | null;
  needsIntervention?: boolean | null;
  blockerReason?: string | null;
  nextStep?: string | null;
  evidenceRefs?: string[] | null;
  checkpointRef?: string | null;
  checkResults?: string[] | null;
  unverifiedItems?: string[] | null;
  constraintReceipt?: string | null;
  id: string;
  source: WorkbenchSubagentSource;
  state: WorkbenchSubagentCardState;
  title: string;
  agentName: string;
  provider?: WorkbenchProviderKind;
  avatarUrl?: string;
  stage: string;
  detail: string;
  outputPreview?: string;
  childSessionId?: string;
  progressNow?: string;
  seatId?: string;
  startedAt: string;
  updatedAt: string;
  role?: string;
  taskId?: string | null;
  taskTitle?: string | null;
  taskState?: string | null;
  heldLeases?: string[];
  changedPaths?: string[];
  instanceId?: string | null;
  model?: string | null;
  thinking?: string | null;
  permissionMode?: WorkbenchPermissionMode | null;
  workingDirectory?: string | null;
  messageCount?: number;
  toolCallCount?: number;
  attentionCount?: number;
  taskDescription?: string | null;
  lastError?: string | null;
  httpLayer?: WorkbenchLayerDiagnostic | null;
  streamLayer?: WorkbenchLayerDiagnostic | null;
  contentLayer?: WorkbenchLayerDiagnostic | null;
  contentEmpty?: boolean | null;
}

export type WorkbenchLayerDiagnostic = string | {
  status?: string | number | null;
  statusLabel?: string | null;
  ok?: boolean | null;
  httpStatus?: number | null;
  stage?: string | null;
  stageLabel?: string | null;
  code?: string | null;
  detail?: string | null;
  message?: string | null;
  summary?: string | null;
  hasOutput?: boolean | null;
  outputPresent?: boolean | null;
  hasPreOutput?: boolean | null;
  hasDraft?: boolean | null;
  empty?: boolean | null;
  eventCount?: number | null;
  chunkCount?: number | null;
};

export interface WorkbenchPreflightPathDiagnostic {
  path: string;
  scope?: 'read' | 'write' | string;
  mode?: 'read' | 'write' | 'read_write' | string;
  status?: string;
  allowed?: boolean;
  reason?: string | null;
  message?: string | null;
}

export interface WorkbenchSubagentPreflightResult {
  supported?: boolean;
  selectedBackend?: string | null;
  targetSeatId?: string | null;
  missingCapability?: string | null;
  reason?: string | null;
  pathDiagnostics?: WorkbenchPreflightPathDiagnostic[];
  ok?: boolean;
  canDispatch?: boolean;
  capabilityOk?: boolean;
  capabilityReason?: string | null;
  missingCapabilities?: string[];
  availableSeatIds?: string[];
  model?: string | null;
  modelOk?: boolean;
  modelReason?: string | null;
  paths?: WorkbenchPreflightPathDiagnostic[];
  readPaths?: WorkbenchPreflightPathDiagnostic[];
  writePaths?: WorkbenchPreflightPathDiagnostic[];
  warnings?: string[];
  errors?: string[];
  summary?: string | null;
}

export interface WorkbenchSeatSubagentsResponse {
  backgroundWaits?: { waitId: string; callerSeatId: string; dispatchIds: string[]; state: string; parentReceiptState?: string | null }[] | null;
  canDispatch?: boolean;
  seatId: string;
  runningCount: number;
  totalCount: number;
  cards: WorkbenchSeatSubagentCard[];
  updatedAt: string;
  formationRunId?: string | null;
  formationObjective?: string | null;
  formationStatus?: string | null;
  collaborationTrace?: WorkbenchFormationCollaborationEvent[];
  activeLeases?: WorkbenchWorkspaceLeaseEntry[];
  reviewBundle?: WorkbenchFormationReviewBundle | null;
}

export interface WorkbenchSubagentContextResponse {
  card: WorkbenchSeatSubagentCard;
  items: WorkbenchTranscriptItem[];
  summary?: string;
  sourceLabel: string;
  updatedAt: string;
}

export interface WorkbenchActivitySnapshot {
  runningSeatCount: number;
  runningSubagentCount: number;
  attentionCount: number;
  activeFormationCount: number;
  items: WorkbenchSubagentActivityItem[];
  updatedAt: string;
}

export type WorkbenchFormationRole = "coordinator" | "executor" | "reviewer" | "outsider" | "learner";
export type WorkbenchFormationDispatchMode = "session" | "native" | "coordinator";

export interface WorkbenchFormationMemberSummary {
  id: string;
  role: WorkbenchFormationRole;
  displayName: string;
  instanceId: string;
  provider?: WorkbenchProviderKind;
  model: string;
  effort: string;
  permissionMode?: WorkbenchPermissionMode;
  sessionId?: string;
  dispatchMode: WorkbenchFormationDispatchMode;
  running?: boolean;
  lastAttemptId?: string | null;
}

export interface WorkbenchFormationSummary {
  runId: string;
  theme: string;
  state: "active" | "paused" | "completed";
  status: "inProgress" | "blocked" | "archived";
  setupOnly: boolean;
  archived: boolean;
  maxParallel: number;
  memberCount: number;
  runningCount: number;
  groupId?: string;
  workspaceId?: string;
  createdAt: string;
  members: WorkbenchFormationMemberSummary[];
  requirement?: string;
}

export interface WorkbenchFormationTemplateSummary {
  id: string;
  name: string;
  version: number;
  maxParallel: number;
  memberCount: number;
}

export interface WorkbenchFormationPresetSummary {
  id: string;
  name: string;
  description: string;
  roles: WorkbenchFormationRole[];
}

export interface WorkbenchFormationsResponse {
  runs: WorkbenchFormationSummary[];
  templates: WorkbenchFormationTemplateSummary[];
  presets: WorkbenchFormationPresetSummary[];
}

export interface WorkbenchFormationMemberRequest {
  role: WorkbenchFormationRole;
  displayName?: string;
  instanceId?: string;
  model?: string;
  effort?: string;
  sessionId?: string;
  dispatchMode?: WorkbenchFormationDispatchMode;
  followCoordinator?: boolean;
  subagentMax?: number;
}

export interface WorkbenchCreateFormationRequest {
  workspaceId: string;
  theme?: string;
  requirement?: string;
  context?: string;
  preset?: string;
  templateId?: string;
  coordinatorInstanceId?: string;
  model?: string;
  effort?: string;
  maxParallel?: number;
  members?: WorkbenchFormationMemberRequest[];
}

export interface WorkbenchCreateFormationResponse {
  formation: WorkbenchFormationSummary;
  group: WorkbenchThreadGroup;
  seats: WorkbenchSeatSession[];
  startupError?: string | null;
}

export interface WorkbenchAttachFormationRequest {
  workspaceId: string;
}

export interface WorkbenchFormationActionRequest {
  action: "pause" | "resume" | "archive" | "unarchive";
}

export interface WorkbenchFormationUpdateMemberRequest {
  id?: string;
  sessionId?: string;
  role: WorkbenchFormationRole;
  displayName?: string;
  provider?: WorkbenchProviderKind;
  instanceId?: string;
  model?: string;
  effort?: string;
  permissionMode?: WorkbenchPermissionMode;
}

export interface WorkbenchUpdateFormationRequest {
  theme?: string;
  members?: WorkbenchFormationUpdateMemberRequest[];
}

export interface WorkbenchSeatUpdateRequest {
  title?: string;
  archived?: boolean;
  model?: string;
  thinking?: string;
  rolePresetId?: string | null;
  permissionMode?: WorkbenchPermissionMode;
  provider?: WorkbenchProviderKind;
  instanceId?: string;
  workingDirectory?: string | null;
}

export interface WorkbenchPreferences {
  theme: "dark" | "light";
  defaultPermissionMode: WorkbenchPermissionMode;
  collapseStepsByDefault: boolean;
  typewriterStreaming: boolean;
  sidebarWidth: number;
  inspectorWidth: number;
  followUpMode: WorkbenchFollowUpMode;
  fontFamily: string;
  monoFontFamily: string;
  fontSize: number;
  shortcuts: Record<string, string>;
  windowResolution?: string;
  soundEnabled?: boolean;
  completionSound?: boolean;
  attentionSound?: boolean;
  soundVolume?: number;
  desktopNotifications?: boolean;
  formationPolicy?: "ask" | "auto" | "off";
  serverInstructions?: string;
  replyLanguage?: "zh-CN" | "auto" | "en";
}

export type WorkbenchUpdatePreferencesRequest = Partial<WorkbenchPreferences>;

export interface WorkbenchSystemFontsResponse {
  fonts: string[];
}

export interface WorkbenchBootstrapResponse {
  theme?: "dark" | "light";
  protocolVersion: string;
  workspaces: WorkbenchWorkspace[];
  groups: WorkbenchThreadGroup[];
  seats: WorkbenchSeatSession[];
  targets: WorkbenchAgentTarget[];
  preferences: WorkbenchPreferences;
}

export interface WorkbenchCreateGroupRequest {
  workspaceId?: string;
  rootPath?: string;
  kind?: WorkbenchGroupKind;
  title?: string;
  provider: WorkbenchProviderKind;
  instanceId: string;
  externalSessionId?: string | null;
  model?: string;
  thinking?: string;
  rolePresetId?: string | null;
  /** Creates the Workbench seat immediately and opens the native session on its first send. Applies to new sessions. */
  deferNativeSession?: boolean;
}

export interface WorkbenchCreateGroupResponse {
  workspace?: WorkbenchWorkspace;
  group: WorkbenchThreadGroup;
  seat: WorkbenchSeatSession;
}

export interface WorkbenchHistoryResponse {
  seat: WorkbenchSeatSession;
  items: WorkbenchTranscriptItem[];
  receipts: WorkbenchCommandReceipt[];
  watermarkSeq: number;
  deliveryUnknownPending: boolean;
  plan?: WorkbenchPlan;
  contextUsage?: WorkbenchContextUsage | null;
}

export interface WorkbenchContextUsage {
  details?: { group: string; name: string; tokens: number }[] | null;
  usedTokens?: number | null;
  windowTokens?: number | null;
  usedPercentage?: number | null;
  totalTokens?: number | null;
  contextWindow?: number | null;
  costUsd?: number | null;
  contextLimitSource?: string | null;
  supportsNativeCompaction?: boolean;
}

export interface WorkbenchSearchMessageHit {
  ownerSeatId?: string | null;
  workspaceId: string;
  workspaceName: string;
  seatId: string;
  seatTitle: string;
  itemId: string;
  kind: string;
  snippet: string;
  updatedAt: string;
}

export interface WorkbenchSearchMessagesResponse {
  query: string;
  results: WorkbenchSearchMessageHit[];
}

export interface WorkbenchCompactSeatResponse {
  seatId: string;
  compactedCount: number;
  summary: string;
}

export type WorkbenchPlanStepStatus = "pending" | "in_progress" | "completed";

export interface WorkbenchPlanStep {
  id: string;
  text: string;
  status: WorkbenchPlanStepStatus;
}

/** Full replacement payload for plan.updated. Empty steps clear the latest plan for the seat. */
export interface WorkbenchPlan {
  turnId: string;
  steps: WorkbenchPlanStep[];
}

export interface WorkbenchSendMessageRequest {
  clientRequestId: string;
  prompt?: string;
  model?: string;
  thinking?: string;
  rolePresetId?: string | null;
  attachmentIds?: string[];
  contextIds?: string[];
  permissionMode?: WorkbenchPermissionMode;
}

export interface WorkbenchSendMessageResponse {
  receipt: WorkbenchCommandReceipt;
  seat: WorkbenchSeatSession;
  mode?: "mid_turn_steer" | "interrupt_steer";
}

export interface WorkbenchSteerRequest {
  clientRequestId: string;
  expectedTurnId?: string;
  prompt?: string;
  attachmentIds?: string[];
  contextIds?: string[];
  forceInterrupt?: boolean;
}

export type WorkbenchSteerResponse = WorkbenchSendMessageResponse;

export interface WorkbenchCancelResponse {
  cancelled?: boolean;
  forced?: boolean;
  seat?: WorkbenchSeatSession;
}

export interface WorkbenchResumeTurnRequest {
  clientRequestId?: string;
  turnId?: string;
  prompt?: string;
  model?: string;
  thinking?: string;
  permissionMode?: WorkbenchPermissionMode;
}

export type WorkbenchClientWsMessage =
  | { type: "subscribe"; seatId: string; afterSeq: number }
  | { type: "unsubscribe"; seatId: string }
  | { type: "terminal.attach"; terminalId: string }
  | { type: "terminal.input"; terminalId: string; data: string }
  | { type: "terminal.resize"; terminalId: string; columns: number; rows: number }
  | { type: "terminal.detach"; terminalId: string }
  | { type: "ping"; ts: number };

export interface WorkbenchStorageStatus {
  activeDataDirectory: string;
  clientRootDirectory: string;
  clientDataDirectory: string;
  systemDataDirectory: string;
  isUsingClientDataDirectory: boolean;
  canMigrateToClientDirectory: boolean;
  clientDataDirectoryExists: boolean;
}

export interface WorkbenchStorageMigrateResult {
  status: WorkbenchStorageStatus;
  migrated: boolean;
  restartRequired: boolean;
  restarting: boolean;
}

export interface WorkbenchSeatNoticeMessage {
  type: "seat.notice";
  seatId: string;
  seatTitle: string;
  workspaceId?: string;
  groupId?: string;
  eventType: WorkbenchEventType;
  turnId?: string;
  itemId?: string;
  running: boolean;
  attentionCount: number;
  summary: string;
  timestamp: string;
}

export type WorkbenchServerWsMessage =
  | { type: "seat.event"; event: WorkbenchEventEnvelope }
  | ({ type: "seat.snapshot" } & WorkbenchHistoryResponse)
  | WorkbenchSeatNoticeMessage
  | { type: "terminal.output"; terminalId: string; data: string }
  | { type: "terminal.exit"; terminalId: string; exitCode: number }
  | { type: "targets.updated"; targets: WorkbenchAgentTarget[] }
  | { type: "plugins.updated"; payload: unknown }
  | { type: "patch.updated"; workspaceId?: string; seatId?: string; patch?: WorkbenchShadowPatch }
  | { type: "unity.status.updated"; workspaceId?: string; status?: unknown }
  | { type: "unity.console.updated"; workspaceId?: string; console?: unknown }
  | { type: "formation.proposed"; seatId?: string; proposal?: WorkbenchFormationProposal }
  | { type: "workflow.updated"; payload?: { run?: WorkflowRun | unknown }; run?: WorkflowRun | unknown }
  | { type: "pong"; ts: number }
  | { type: "error"; code: string; message: string };
