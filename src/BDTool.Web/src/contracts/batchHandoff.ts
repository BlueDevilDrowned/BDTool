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
  nextBatch: {
    requestId: string
    taskCard: { goal: string }
    dispatchId?: string | null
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
    (!batch.parentReceipt || (typeof batch.parentReceipt.seatId === 'string' && typeof batch.parentReceipt.state === 'string' && optionalText(batch.parentReceipt.turnId))) &&
    Array.isArray(batch.nextBatch) && batch.nextBatch.every(item => item && typeof item.requestId === 'string' &&
      typeof item.taskCard?.goal === 'string' && typeof item.status === 'string' && optionalText(item.dispatchId) && optionalText(item.seatId) && optionalText(item.reason))
}
