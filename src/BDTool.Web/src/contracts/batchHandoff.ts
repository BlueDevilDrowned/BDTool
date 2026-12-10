import type { WorkbenchCommandReceipt } from './workbench.v1'

export interface BatchHandoff {
  handoffId: string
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
    responsibleSeatId: string
    nextRetryAt?: string | null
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

export function validBatch(batch: BatchHandoff | null | undefined): boolean {
  return !!batch && typeof batch.handoffId === 'string' && typeof batch.reviewerSeatId === 'string' &&
    typeof batch.state === 'string' && typeof batch.phase === 'string' && typeof batch.reason === 'string' && optionalText(batch.parentTurnId) &&
    Array.isArray(batch.dispatchIds) && batch.dispatchIds.every(id => typeof id === 'string') &&
    (batch.firstBatch == null || Array.isArray(batch.firstBatch) && batch.firstBatch.every(item => item && typeof item.dispatchId === 'string' &&
      typeof item.retryStage === 'string' && typeof item.retryable === 'boolean' && typeof item.responsibleSeatId === 'string' &&
      [item.attemptId, item.effectiveDispatchId, item.effectiveAttemptId, item.failedAttemptId, item.retryRequestId, item.nextRetryAt].every(optionalText))) &&
    (!batch.parentReceipt || (typeof batch.parentReceipt.seatId === 'string' && typeof batch.parentReceipt.state === 'string' && optionalText(batch.parentReceipt.turnId))) &&
    Array.isArray(batch.nextBatch) && batch.nextBatch.every(item => item && typeof item.requestId === 'string' &&
      typeof item.taskCard?.goal === 'string' && typeof item.status === 'string' && [item.dispatchId, item.seatId, item.reason, item.taskId, item.attemptId,
        item.executionStatus, item.recordedAcceptanceStatus, item.currentAcceptanceStatus, item.acceptanceBasis, item.reviewedAt, item.checkedAt, item.acceptanceReason, item.reviewRevision].every(optionalText) &&
      (item.finalAcceptanceCurrent == null || typeof item.finalAcceptanceCurrent === 'boolean') &&
      (item.reviewTarget == null || [item.reviewTarget.reviewerSeatId, item.reviewTarget.dispatchId, item.reviewTarget.taskId, item.reviewTarget.attemptId].every(id => typeof id === 'string' && id.length > 0)))
}
