// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen, within } from '@testing-library/react'
import { afterEach, expect, it, vi } from 'vitest'
import { ConversationWorkers } from './components/ConversationWorkers'
import { BatchHandoffs } from './components/BatchHandoffs'
import { createWorkbench } from './store/workbenchStore'
import { emptyTranscript } from './store/transcript'
import { item, seat, timestamp } from './test/fixtures'
import type { WorkbenchSeatSubagentCard as Card, WorkbenchSeatSubagentsResponse } from './types/workbench'

afterEach(cleanup)

it('shows the recorded upstream failure, retry eligibility, recovery instruction and owning handoff', async () => {
  const wb = createWorkbench()
  vi.spyOn(wb.api, 'batchHandoffs').mockResolvedValue({ items: [{ handoffId: 'duplicate', recoveryOwnerHandoffId: 'original',
    reviewerSeatId: 'A', dispatchIds: ['d'], state: 'paused', phase: 'first', reason: '待处理', nextBatch: [],
    firstBatch: [{ dispatchId: 'd', responsibleSeatId: 'A', retryStage: 'none', retryable: false, upstreamHttpStatus: 503,
      upstreamStage: 'overload_output_possible', noRetryReason: 'output_or_usage_possible', recoveryAction: '核对已有产出' }] }] })
  render(<BatchHandoffs workbench={wb} seatId="A" />)
  expect(await screen.findByText(/HTTP 503 · overload_output_possible/)).toBeTruthy()
  expect(screen.getByText(/output_or_usage_possible/)).toBeTruthy()
  expect(screen.getByText(/恢复动作：核对已有产出/)).toBeTruthy()
  expect(screen.getByText(/恢复交接：original/)).toBeTruthy()
})

function card(id: string, patch: Partial<Card> = {}): Card {
  return { id, title: id, agentName: '同名执行者', state: 'running', source: 'dispatch', callerSeatId: 'A',
    stage: '', detail: '', startedAt: timestamp, updatedAt: timestamp, attemptId: id, ...patch }
}
function result(seatId: string, cards: Card[]): WorkbenchSeatSubagentsResponse {
  return { seatId, cards, runningCount: 0, totalCount: cards.length, updatedAt: timestamp }
}

it('keeps review, retry and wake obligations distinct from historical attempts and parent results', async () => {
  const wb = createWorkbench()
  wb.store.setState({ seats: [{ ...seat, id: 'hidden', ownerSeatId: 'A', collapsed: true }], transcripts: { A: { ...emptyTranscript, items: [
    item('写任务说明', { seatId: 'A', kind: 'userMessage' }), item('父席位自己的检查', { seatId: 'A', phase: 'final' }),
  ] } } })
  vi.spyOn(wb.api, 'subagents').mockResolvedValue(result('A', [card('old', { state: 'failed', nextAttemptId: 'new' }),
    card('new', { state: 'completed', previousAttemptId: 'old', currentAcceptanceStatus: 'pending', nextResponsibleSeatId: 'A', seatId: 'hidden' }),
    card('failed without draft', { state: 'attention', executionStatus: 'failed', currentAcceptanceStatus: 'pending', nextResponsibleSeatId: 'A' }),
    card('foreign', { callerSeatId: 'B' }), card('group peer', { source: 'formation' })]))
  const batch = { handoffId: 'retry', reviewerSeatId: 'A', dispatchIds: ['old'], state: 'waiting', phase: 'first', reason: '', nextBatch: [] }
  vi.spyOn(wb.api, 'batchHandoffs').mockResolvedValue({ items: [{ ...batch, firstBatch: [{ dispatchId: 'old', retryRequestId: 'request', retryStage: 'backoff', nextRetryAt: timestamp, responsibleSeatId: 'A', retryable: true }] },
    { ...batch, handoffId: 'wake', phase: 'parent' }] })
  const history = vi.fn()
  render(<ConversationWorkers workbench={wb} seatId="A" online openHistory={history} />)
  fireEvent.click(screen.getByRole('button', { name: /当前对话工作/ }))
  expect((await screen.findAllByText('new')).length).toBeGreaterThanOrEqual(1)
  expect(screen.getByText(/已登记重试/)).toBeTruthy()
  expect(screen.getByText(/等待父轮唤醒回执/)).toBeTruthy()
  const progressSection = screen.getByRole('region', { name: 'Progress 任务进度' })
  expect(within(progressSection).getByText('failed without draft')).toBeTruthy()
  expect(within(progressSection).getByText('执行失败，未完成交付')).toBeTruthy()
  expect(screen.getByText('父席位独立成果')).toBeTruthy()
  expect(screen.getByText('父席位自己的检查').closest('details')).toBeTruthy()
  expect(screen.queryByText(/^(old|foreign|group peer)$/)).toBeNull()
  fireEvent.click(screen.getByRole('button', { name: /历史审核与追溯/ }))
  expect(history).toHaveBeenCalledOnce()
  expect(screen.queryByRole('region', { name: '当前对话工作' })).toBeNull()
})

it('drops late A responses after switching to B even when child titles and models match', async () => {
  const wb = createWorkbench()
  let resolveA!: (value: WorkbenchSeatSubagentsResponse) => void
  vi.spyOn(wb.api, 'subagents').mockImplementation(id => id === 'A' ? new Promise(resolve => { resolveA = resolve }) :
    Promise.resolve(result('B', [card('B 的任务', { callerSeatId: 'B' })])))
  vi.spyOn(wb.api, 'batchHandoffs').mockResolvedValue({ items: [] })
  const props = { workbench: wb, online: true, openHistory: vi.fn() }
  const view = render(<ConversationWorkers {...props} seatId="A" />)
  await act(async () => {})
  view.rerender(<ConversationWorkers {...props} seatId="B" />)
  fireEvent.click(screen.getByRole('button', { name: /当前对话工作/ }))
  expect((await screen.findAllByText('B 的任务')).length).toBeGreaterThanOrEqual(1)
  await act(async () => resolveA(result('A', [card('A 的任务')])))
  expect(screen.queryByText('A 的任务')).toBeNull()
  expect(screen.getAllByText('B 的任务').length).toBeGreaterThanOrEqual(1)
})

it('keeps failed disposition, cancelled continuation and ordinary wake receipts after the executor is collapsed', async () => {
  const wb = createWorkbench()
  wb.store.setState({ seats: [{ ...seat, id: 'worker', ownerSeatId: 'A', collapsed: true }] })
  const wait = { waitId: 'wait', callerSeatId: 'A', dispatchIds: ['failed'], state: 'waiting' }
  vi.spyOn(wb.api, 'subagents').mockResolvedValue({ ...result('A', [
    card('失败尝试', { seatId: 'worker', state: 'attention', executionStatus: 'failed', nextResponsibleSeatId: 'A', nextAction: '核对失败回执' }),
    card('取消尝试', { seatId: 'worker', state: 'cancelled', canResume: true, nextResponsibleSeatId: 'A', nextStep: '启动续办' }),
  ]), backgroundWaits: [wait, { ...wait, waitId: 'done', state: 'delivered', parentReceiptState: 'completed' },
    { ...wait, waitId: 'foreign', callerSeatId: 'B' }] })
  vi.spyOn(wb.api, 'batchHandoffs').mockResolvedValue({ items: [] })
  render(<ConversationWorkers workbench={wb} seatId="A" online openHistory={vi.fn()} />)
  fireEvent.click(await screen.findByRole('button', { name: '当前对话工作 · 3' }))
  expect(screen.getByText(/执行失败，未完成交付 · 待处置/)).toBeTruthy()
  expect(screen.getByText(/已登记续办/)).toBeTruthy()
  expect(screen.getByText(/再唤醒父席位/)).toBeTruthy()
  expect(screen.queryByText(/暂无进行中|待验收/)).toBeNull()
})
