// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen } from '@testing-library/react'
import { afterEach, expect, it, vi } from 'vitest'
import { BatchHandoffs } from './components/BatchHandoffs'
import type { BatchHandoff } from './contracts/batchHandoff'
import { createApi } from './lib/api'
import { createWorkbench } from './store/workbenchStore'
import { timestamp } from './test/fixtures'

afterEach(() => { cleanup(); vi.unstubAllGlobals() })

const batch: BatchHandoff = {
  handoffId: 'record-only', reviewerSeatId: 'parent', dispatchIds: ['first-dispatch'], state: 'running',
  phase: 'next', reason: '首项已派发', parentTurnId: 'wake-turn',
  parentReceipt: { clientRequestId: 'wake', seatId: 'parent', state: 'completed', turnId: 'wake-turn', seq: 1, errorMessage: '', updatedAt: timestamp },
  nextBatch: [
    { requestId: 'intent-A', taskCard: { goal: '核对文件大小' }, dispatchId: 'real-A', status: 'running', seatId: 'executor' },
    { requestId: 'intent-B', taskCard: { goal: '核对文件格式' }, dispatchId: null, status: 'pending' },
  ],
}

it('uses read-only seat-scoped routes with encoded identifiers', async () => {
  const fetch = vi.fn().mockImplementation(async () => Response.json({}))
  vi.stubGlobal('fetch', fetch)
  const api = createApi('token')
  await api.batchHandoffs('parent/1')
  await api.batchHandoff('parent/1', 'record/1')
  expect(fetch.mock.calls.map(([path, options]) => [path, options.method])).toEqual([
    ['/api/v1/seats/parent%2F1/handoffs', 'GET'], ['/api/v1/seats/parent%2F1/handoffs/record%2F1', 'GET'],
  ])
})

it('keeps protocol details collapsed and shows only actual dispatch and wake receipts when expanded', async () => {
  const wb = createWorkbench()
  vi.spyOn(wb.api, 'batchHandoffs').mockResolvedValue({ items: [batch] })
  const detail = vi.spyOn(wb.api, 'batchHandoff').mockResolvedValue(batch)
  vi.spyOn(wb.api, 'subagents').mockResolvedValue({ seatId: 'parent', runningCount: 0, totalCount: 1, updatedAt: timestamp, cards: [{
    id: 'card-not-dispatch', source: 'dispatch', state: 'completed', dispatchId: 'first-dispatch', title: '核对输入', agentName: '执行者',
    stage: '', detail: '', startedAt: timestamp, updatedAt: timestamp, acceptanceStatus: 'passed', acceptanceReason: '与清单一致',
  }] })
  render(<BatchHandoffs workbench={wb} seatId="parent" />)
  expect(await screen.findByText('下一责任人：executor')).toBeTruthy()
  expect(screen.queryByText(/record-only|real-A|intent-B/)).toBeNull()
  expect(detail).not.toHaveBeenCalled()
  fireEvent.click(screen.getByRole('button', { name: '查看详情' }))
  expect(await screen.findByText('dispatchId：real-A')).toBeTruthy()
  expect(await screen.findByText('验收依据：与清单一致')).toBeTruthy()
  expect(screen.getByText('登记的最终验收：通过')).toBeTruthy()
  expect(screen.getByText('尚未派发')).toBeTruthy()
  expect(screen.getByText(/唤醒对象：parent.*wake-turn/)).toBeTruthy()
  expect(screen.queryByText(/dispatchId：(record-only|intent-|card-not-dispatch)/)).toBeNull()
  expect(screen.queryByRole('button', { name: '打开后继审核详情' })).toBeNull()
  expect(detail).toHaveBeenCalledWith('parent', 'record-only')
})

it('distinguishes registered waits, intervention and completed handoffs', async () => {
  const wb = createWorkbench()
  vi.spyOn(wb.api, 'batchHandoffs').mockResolvedValue({ items: [
    { ...batch, state: 'waiting', phase: 'first', reason: '等待第一批回执' },
    { ...batch, handoffId: 'paused', state: 'paused', reason: '父轮回执缺失' },
    { ...batch, handoffId: 'done', state: 'completed', reason: '回执齐全' },
  ] })
  render(<BatchHandoffs workbench={wb} seatId="parent" />)
  expect(await screen.findByText(/已登记，等待触发/)).toBeTruthy()
  expect(screen.getByText(/已暂停，需人介入/)).toBeTruthy()
  expect(screen.getByText('异常原因：父轮回执缺失')).toBeTruthy()
  expect(screen.getByText(/交接已完成/)).toBeTruthy()
  expect(screen.getByText(/调度已结束 · 后继验收负责人：parent/)).toBeTruthy()
})

it('distinguishes an empty journal from a failed read', async () => {
  const wb = createWorkbench()
  vi.spyOn(wb.api, 'batchHandoffs').mockResolvedValueOnce({ items: [] }).mockRejectedValueOnce(new Error('连接断开'))
  const { rerender } = render(<BatchHandoffs key="a" workbench={wb} seatId="a" />)
  expect(await screen.findByText('暂无已登记的批次交接')).toBeTruthy()
  rerender(<BatchHandoffs key="b" workbench={wb} seatId="b" />)
  expect((await screen.findByRole('alert')).textContent).toContain('连接断开')
  expect(screen.queryByText('暂无已登记的批次交接')).toBeNull()
})

it.each([{}, [], { items: [null] }, { items: [{ ...batch, nextBatch: [{}] }] }])('reports an incompatible list inside the panel', async payload => {
  vi.stubGlobal('fetch', vi.fn(async () => Response.json(payload)))
  render(<BatchHandoffs workbench={createWorkbench()} seatId="parent" />)
  expect((await screen.findByRole('alert')).textContent).toContain('列表格式不兼容')
  expect(screen.getByRole('heading', { name: '批次交接' })).toBeTruthy()
})

it('keeps the summary accessible after an incompatible detail response', async () => {
  const wb = createWorkbench()
  vi.spyOn(wb.api, 'batchHandoffs').mockResolvedValue({ items: [batch] })
  vi.stubGlobal('fetch', vi.fn(async () => Response.json({})))
  render(<BatchHandoffs workbench={wb} seatId="parent" />)
  fireEvent.click(await screen.findByRole('button', { name: '查看详情' }))
  expect((await screen.findByRole('alert')).textContent).toContain('详情格式不兼容')
  fireEvent.click(screen.getByRole('button', { name: '收起详情' }))
  expect(screen.queryByRole('alert')).toBeNull()
})
