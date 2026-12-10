// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react'
import { afterEach, expect, it, vi } from 'vitest'
import { BatchHandoffs } from './components/BatchHandoffs'
import { TaskInspection } from './components/TaskInspection'
import type { BatchHandoff } from './contracts/batchHandoff'
import { createWorkbench } from './store/workbenchStore'
import { timestamp } from './test/fixtures'
import type { WorkbenchSubagentContextResponse } from './types/workbench'

afterEach(() => { cleanup(); vi.useRealTimers(); vi.unstubAllGlobals() })

const target = { reviewerSeatId: 'parent', dispatchId: 'successor', taskId: 'task', attemptId: 'attempt' }
const item = { ...target, seatId: 'worker', requestId: 'intent', taskCard: { goal: '核对单位' }, status: 'completed',
  executionStatus: 'completed', acceptanceBasis: 'recorded', recordedAcceptanceStatus: 'passed', reviewTarget: target }
const batch: BatchHandoff = { handoffId: 'handoff', reviewerSeatId: 'parent', dispatchIds: ['first'], phase: 'next', state: 'completed', reason: '回执齐全', nextBatch: [item] }
const context: WorkbenchSubagentContextResponse = { items: [], sourceLabel: '托管派发', updatedAt: timestamp, card: {
  ...target, seatId: 'worker', callerSeatId: 'parent', id: 'dispatch:successor', source: 'dispatch', title: '后继尝试详情', agentName: '执行者',
  state: 'completed', stage: '', detail: '', startedAt: timestamp, updatedAt: timestamp,
} }

function setup() {
  const wb = createWorkbench()
  const list = vi.spyOn(wb.api, 'batchHandoffs').mockResolvedValue({ items: [batch] })
  const detail = vi.spyOn(wb.api, 'batchHandoff').mockResolvedValue({ ...batch, nextBatch: [{ ...item, acceptanceBasis: 'current', currentAcceptanceStatus: 'pending', finalAcceptanceCurrent: false }] })
  vi.spyOn(wb.api, 'subagents').mockResolvedValue({ seatId: 'parent', cards: [], runningCount: 0, totalCount: 0, updatedAt: timestamp })
  return { wb, list, detail }
}

it('shows failed delivery before acceptance and directs attention to its replacement', () => {
  const failed = { ...context.card, executionStatus: 'failed', currentAcceptanceStatus: 'pending', needsIntervention: true }
  const { rerender } = render(<TaskInspection compact card={failed} />)
  expect(screen.getByText('结论：执行失败，未完成交付；等待处理')).toBeTruthy()
  expect(screen.queryByText(/当前最终验收待定/)).toBeNull()
  rerender(<TaskInspection compact card={{ ...failed, currentAcceptanceStatus: 'passed', nextAttemptId: 'replacement' }} />)
  expect(screen.getByText('结论：执行失败，未完成交付；已由新尝试接手')).toBeTruthy()
  expect(screen.queryByText(/待介入|通过/)).toBeNull()
})

it('retains the execution receipt and other successors when one review cannot be read', async () => {
  const { wb, detail } = setup()
  detail.mockResolvedValue({ ...batch, nextBatch: [{ ...item, acceptanceBasis: 'unavailable', recordedAcceptanceStatus: null, reviewTarget: null },
    { ...item, requestId: 'intent-B', dispatchId: 'other', reviewTarget: null, acceptanceBasis: 'current', currentAcceptanceStatus: 'passed', finalAcceptanceCurrent: true }] })
  render(<BatchHandoffs workbench={wb} seatId="parent" />)
  fireEvent.click(await screen.findByText('查看详情'))
  expect(await screen.findByText('dispatchId：successor')).toBeTruthy()
  expect(screen.getAllByText('后继执行：执行结束')).toHaveLength(2)
  expect(screen.getByText('后继当前最终验收：未取得')).toBeTruthy()
  expect(screen.getByText('后继当前最终验收：通过')).toBeTruthy()
  expect(screen.queryByRole('alert')).toBeNull()
})

it('polls only snapshots and explicitly rechecks the same successor after its final review', async () => {
  vi.useFakeTimers()
  const { wb, list, detail } = setup()
  await act(async () => { render(<BatchHandoffs workbench={wb} seatId="parent" />) })
  expect(screen.getByText('后继当前最终验收：未取得')).toBeTruthy()
  expect(screen.getByText('后继最终验收记录快照：通过')).toBeTruthy()
  await act(async () => { fireEvent.click(screen.getByText('查看详情')) })
  expect(screen.getByText('后继当前最终验收：待验收')).toBeTruthy()
  await act(async () => { await vi.advanceTimersByTimeAsync(8_001) })
  expect(list).toHaveBeenCalledTimes(3)
  expect(detail).toHaveBeenCalledTimes(1)
  detail.mockResolvedValue({ ...batch, nextBatch: [{ ...item, acceptanceBasis: 'current', currentAcceptanceStatus: 'passed', finalAcceptanceCurrent: true }] })
  await act(async () => { fireEvent.click(screen.getByText('刷新审核详情')) })
  expect(screen.getByText('后继当前最终验收：通过')).toBeTruthy()
})

it('opens the review target even without a list card, rejecting a different attempt first', async () => {
  const proto = HTMLDialogElement.prototype
  const methods = ['showModal', 'close'].map(key => [key, Object.getOwnPropertyDescriptor(proto, key)] as const)
  Object.defineProperties(proto, { showModal: { configurable: true, value(this: HTMLDialogElement) { this.open = true } }, close: { configurable: true, value(this: HTMLDialogElement) { this.open = false } } })
  try {
    const { wb } = setup()
    const read = vi.spyOn(wb.api, 'subagentContext').mockResolvedValueOnce({ ...context, card: { ...context.card, attemptId: 'other' } }).mockResolvedValue(context)
    render(<BatchHandoffs workbench={wb} seatId="parent" />)
    fireEvent.click(await screen.findByText('查看详情'))
    const open = await screen.findByRole('button', { name: '打开后继审核详情' })
    fireEvent.click(open)
    expect(await screen.findByText('审核记录与所选派发或尝试不一致')).toBeTruthy()
    expect(screen.queryByRole('dialog')).toBeNull()
    fireEvent.click(open)
    expect(await screen.findByRole('dialog', { name: '后继尝试详情' })).toBeTruthy()
    expect(read.mock.calls).toEqual([['parent', 'dispatch:successor'], ['parent', 'dispatch:successor']])
  } finally {
    cleanup()
    for (const [key, descriptor] of methods) { if (descriptor) Object.defineProperty(proto, key, descriptor); else Reflect.deleteProperty(proto, key) }
  }
})

it('shows retry eligibility, owner and only a durably registered retry time', async () => {
  const { wb, list } = setup()
  const failure = { dispatchId: 'first', failedAttemptId: 'failed', retryable: false, retryStage: 'none', responsibleSeatId: 'parent', nextRetryAt: timestamp }
  list.mockResolvedValue({ items: [{ ...batch, phase: 'first', state: 'paused', firstBatch: [failure] },
    { ...batch, handoffId: 'registered', phase: 'first', state: 'waiting', firstBatch: [{ ...failure, retryable: true, retryRequestId: 'retry-key', retryStage: 'backoff' }] }] })
  render(<BatchHandoffs workbench={wb} seatId="parent" />)
  expect(await screen.findByText('交接暂停阶段：第一批执行')).toBeTruthy()
  expect(screen.getByText('可自动重试：否 · 重试责任人：parent')).toBeTruthy()
  expect(screen.getByText('可自动重试：是 · 重试责任人：parent')).toBeTruthy()
  expect(screen.getAllByText(timestamp)).toHaveLength(1)
})
