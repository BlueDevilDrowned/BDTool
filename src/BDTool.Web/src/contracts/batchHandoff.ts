import type { WorkbenchCommandReceipt, WorkbenchLayerDiagnostic } from './workbench.v1'

export type HandoffLayerDiagnostic = WorkbenchLayerDiagnostic

export interface BatchHandoff {
  handoffId: string
  recoveryOwnerHandoffId?: string | null
  logicalWorkId?: string | null
  reviewerSeatId: string
  dispatchIds: string[]
  state: string
  reason: string
  phase: string
  parentTurnId?: string | null
  parentReceipt?: WorkbenchCommandReceipt | null
  firstBatch?: {
    dispatchId: string
    attemptId?: string | null
    effectiveDispatchId?: string | null
    effectiveAttemptId?: string | null
    failedAttemptId?: string | null
    retryRequestId?: string | null
    retryStage: string
    retryable: boolean
    upstreamHttpStatus?: number | null
    upstreamStage?: string | null
    noRetryReason?: string | null
    recoveryAction?: string | null
    responsibleSeatId: string
    nextRetryAt?: string | null
    httpLayer?: HandoffLayerDiagnostic | null
    streamLayer?: HandoffLayerDiagnostic | null
    contentLayer?: HandoffLayerDiagnostic | null
    manualRetryEligible?: boolean | null
    manualRetryReason?: string | null
    manualRetryBlockedReason?: string | null
    manualRetryRequestId?: string | null
  }[]
  nextBatch: {
    requestId: string
    taskCard: { goal: string }
    dispatchId?: string | null
    taskId?: string | null
    attemptId?: string | null
    executionStatus?: string | null
    recordedAcceptanceStatus?: string | null
    currentAcceptanceStatus?: string | null
    finalAcceptanceCurrent?: boolean | null
    acceptanceBasis?: string | null
    reviewedAt?: string | null
    checkedAt?: string | null
    acceptanceReason?: string | null
    reviewRevision?: string | null
    reviewTarget?: { reviewerSeatId: string; dispatchId: string; taskId: string; attemptId: string } | null
    seatId?: string | null
    status: string
    reason?: string | null
  }[]
}

function optionalText(value: unknown) { return value == null || typeof value === 'string' }
function optionalLayer(value: unknown) { return value == null || typeof value === 'string' || (typeof value === 'object' && !Array.isArray(value)) }

export function validBatch(batch: BatchHandoff | null | undefined): boolean {
  return !!batch && typeof batch.handoffId === 'string' && typeof batch.reviewerSeatId === 'string' &&
    typeof batch.state === 'string' && typeof batch.phase === 'string' && typeof batch.reason === 'string' && [batch.parentTurnId, batch.logicalWorkId, batch.recoveryOwnerHandoffId].every(optionalText) &&
    Array.isArray(batch.dispatchIds) && batch.dispatchIds.every(id => typeof id === 'string') &&
    (batch.firstBatch == null || Array.isArray(batch.firstBatch) && batch.firstBatch.every(item => item && typeof item.dispatchId === 'string' &&
      typeof item.retryStage === 'string' && typeof item.retryable === 'boolean' && typeof item.responsibleSeatId === 'string' &&
      (item.upstreamHttpStatus == null || Number.isInteger(item.upstreamHttpStatus) && item.upstreamHttpStatus >= 100 && item.upstreamHttpStatus <= 599) &&
      (item.manualRetryEligible == null || typeof item.manualRetryEligible === 'boolean') &&
      [item.httpLayer, item.streamLayer, item.contentLayer].every(optionalLayer) &&
      [item.attemptId, item.effectiveDispatchId, item.effectiveAttemptId, item.failedAttemptId, item.retryRequestId, item.nextRetryAt, item.upstreamStage, item.noRetryReason, item.recoveryAction, item.manualRetryReason, item.manualRetryBlockedReason, item.manualRetryRequestId].every(optionalText))) &&
    (!batch.parentReceipt || (typeof batch.parentReceipt.seatId === 'string' && typeof batch.parentReceipt.state === 'string' && optionalText(batch.parentReceipt.turnId))) &&
    Array.isArray(batch.nextBatch) && batch.nextBatch.every(item => item && typeof item.requestId === 'string' &&
      typeof item.taskCard?.goal === 'string' && typeof item.status === 'string' && [item.dispatchId, item.seatId, item.reason, item.taskId, item.attemptId,
        item.executionStatus, item.recordedAcceptanceStatus, item.currentAcceptanceStatus, item.acceptanceBasis, item.reviewedAt, item.checkedAt, item.acceptanceReason, item.reviewRevision].every(optionalText) &&
      (item.finalAcceptanceCurrent == null || typeof item.finalAcceptanceCurrent === 'boolean') &&
      (item.reviewTarget == null || [item.reviewTarget.reviewerSeatId, item.reviewTarget.dispatchId, item.reviewTarget.taskId, item.reviewTarget.attemptId].every(id => typeof id === 'string' && id.length > 0)))
}
