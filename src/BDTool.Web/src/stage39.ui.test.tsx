// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterAll, afterEach, beforeAll, expect, it, vi } from 'vitest'
import { App } from './App'
import { BatchHandoffs } from './components/BatchHandoffs'
import { ConversationWorkers } from './components/ConversationWorkers'
import { SingleTaskDispatch } from './components/SingleTaskDispatch'
import { TaskInspection } from './components/TaskInspection'
import type { BatchHandoff } from './contracts/batchHandoff'
import { createApi } from './lib/api'
import { createWorkbench } from './store/workbenchStore'
import { emptyTranscript } from './store/transcript'
import { bootstrap, item, seat, timestamp, workspace } from './test/fixtures'
import type { WorkbenchSeatSubagentCard as Card, WorkbenchSeatSubagentsResponse } from './types/workbench'

const dialogPrototype = HTMLDialogElement.prototype
const originalDialogMethods = ['showModal', 'close'].map((name) => [name, Object.getOwnPropertyDescriptor(dialogPrototype, name)] as const)
beforeAll(() => {
  Object.defineProperties(dialogPrototype, {
    showModal: { configurable: true, value(this: HTMLDialogElement) { this.open = true } },
    close: { configurable: true, value(this: HTMLDialogElement) { this.open = false } },
  })
})
afterAll(() => {
  for (const [name, descriptor] of originalDialogMethods) {
    if (descriptor) Object.defineProperty(dialogPrototype, name, descriptor)
    else Reflect.deleteProperty(dialogPrototype, name)
  }
})
afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
})

function makeCard(id: string, patch: Partial<Card> = {}): Card {
  return {
    id,
    title: id,
    agentName: 'Codex Worker',
    provider: 'codex',
    state: 'running',
    source: 'dispatch',
    callerSeatId: seat.id,
    stage: '',
    detail: '',
    startedAt: timestamp,
    updatedAt: timestamp,
    attemptId: `attempt-${id}`,
    ...patch,
  }
}

it('places ConversationWorkers in workspace-tools, stays closed by default, and updates inspector toggle label', async () => {
  vi.stubGlobal('innerWidth', 1440)
  const subagents = vi.fn(async () => ({
    seatId: seat.id,
    runningCount: 1,
    totalCount: 1,
    updatedAt: timestamp,
    cards: [makeCard('active-job', { state: 'running', progressNow: '分析目录' })],
  }))
  const wb = createWorkbench({
    ...createApi('test'),
    subagents,
    batchHandoffs: async () => ({ items: [] }),
    gitStatus: async () => ({
      workspaceId: workspace.id, rootPath: workspace.rootPath, isGitRepository: true,
      branch: 'main', headSha: 'abc1234', isEmptyRepo: false, fileList: [],
    }),
  }, () => 'ws://127.0.0.1')
  vi.spyOn(wb, 'start').mockImplementation(() => {})
  wb.store.setState({ ...bootstrap, workspaceId: workspace.id, seatId: seat.id, bootstrapReady: true, connection: 'online' })

  const { container } = render(<App workbench={wb} />)
  await waitFor(() => expect(subagents).toHaveBeenCalled())

  const tools = container.querySelector('.workspace-tools')!
  const conversationCol = container.querySelector('.conversation-column')!
  expect(tools.querySelector('.conversation-workers')).toBeTruthy()
  expect(conversationCol.querySelector('.conversation-workers')).toBeNull()

  // Does not auto-open and occlude chat body even at 1440px when count > 0
  expect(screen.queryByRole('region', { name: '当前对话工作' })).toBeNull()

  const trigger = within(tools as HTMLElement).getByRole('button', { name: /当前对话工作 · 1/ })
  fireEvent.click(trigger)
  const popover = await screen.findByRole('region', { name: '当前对话工作' })
  expect(popover.classList.contains('worker-popover')).toBe(true)

  // Escape dismisses popover cleanly
  fireEvent.keyDown(document, { key: 'Escape' })
  expect(screen.queryByRole('region', { name: '当前对话工作' })).toBeNull()

  // Inspector toggle has updated accessible semantics and opens changes tab
  const toggle = screen.getByRole('button', { name: '工作视察与变更' })
  expect(toggle.id).toBe('workbench-inspector-toggle')
  fireEvent.click(toggle)
  const inspector = await screen.findByRole('complementary', { name: '会话检视' })
  expect(await within(inspector).findByRole('tab', { name: '变更', selected: true })).toBeTruthy()
})

it('renders Codex/Claude 4-section popover: 2 of 4 progress, pre-registered successors, clickable outputs, 5-item subagent cap, and sources', async () => {
  const wb = createWorkbench()
  wb.store.setState({
    ...bootstrap,
    workspaceId: workspace.id,
    seatId: seat.id,
    seats: [{
      ...seat,
      linkedContexts: [{
        contextId: 'ctx-1', kind: 'file', name: 'spec.md', source: 'linked', path: 'docs/spec.md',
        mimeType: 'text/markdown', sizeBytes: 120, fileCount: 1, lineCount: 10, isText: true, truncated: false, previewText: '', url: '/ctx',
      }],
    }],
    transcripts: {
      [seat.id]: {
        ...emptyTranscript,
        items: [
          item('重构工作台 UI', { seatId: seat.id, kind: 'userMessage' }),
          item('父席位仅做了汇总说明', { seatId: seat.id, kind: 'assistantMessage', phase: 'final' }),
        ],
      },
    },
  })

  const cards: Card[] = [
    makeCard('done-1', { state: 'completed', executionStatus: 'completed', changedPaths: ['src/PlayerJump.cs'] }),
    makeCard('done-2', { state: 'completed', executionStatus: 'completed', changedPaths: ['src/App.tsx'] }),
    makeCard('extra-3', { state: 'idle' }),
    makeCard('extra-4', { state: 'idle' }),
    makeCard('extra-5', { state: 'idle' }),
    makeCard('extra-6', { state: 'idle' }),
    makeCard('extra-7', { state: 'idle' }),
  ]
  const batches: BatchHandoff[] = [{
    handoffId: 'handoff-1',
    reviewerSeatId: seat.id,
    dispatchIds: ['d1', 'd2'],
    state: 'waiting',
    phase: 'parent',
    reason: '等待首批验收通过',
    nextBatch: [
      { requestId: 'next-1', taskCard: { goal: '编写回归验证' }, status: 'pending', dispatchId: null },
      { requestId: 'next-2', taskCard: { goal: '真实浏览器截图核对' }, status: 'pending', dispatchId: null },
    ],
  }]

  vi.spyOn(wb.api, 'subagents').mockResolvedValue({
    seatId: seat.id, runningCount: 0, totalCount: cards.length, updatedAt: timestamp, cards,
  } satisfies WorkbenchSeatSubagentsResponse)
  vi.spyOn(wb.api, 'batchHandoffs').mockResolvedValue({ items: batches })
  vi.spyOn(wb.api, 'subagentContext').mockResolvedValue({
    card: cards[0], items: [], sourceLabel: '托管派发', updatedAt: timestamp,
  })

  const preview = vi.fn()
  const openHistory = vi.fn()
  render(<ConversationWorkers workbench={wb} seatId={seat.id} online openHistory={openHistory} onPreviewOutput={preview} />)

  fireEvent.click(await screen.findByRole('button', { name: /当前对话工作/ }))
  const popover = await screen.findByRole('region', { name: '当前对话工作' })

  // 1. Progress: 2 of 4, completed strikethrough, pre-registered successors
  const progressSection = within(popover).getByRole('region', { name: 'Progress 任务进度' })
  expect(within(popover).getAllByText('2 of 4').length).toBeGreaterThanOrEqual(1)
  const doneTitle = within(progressSection).getByText('done-1')
  expect(doneTitle.classList.contains('is-completed')).toBe(true)
  expect(within(progressSection).getAllByText('后继已登记')).toHaveLength(2)
  expect(within(progressSection).getAllByText('后继未启动（等待首批验收通过）')).toHaveLength(2)

  // 2. Outputs: file icon + filename + extension tag, clickable preview, parent reply kept distinct
  const fileBtn = within(popover).getByRole('button', { name: /PlayerJump\.cs/ })
  expect(within(fileBtn).getByText('.cs')).toBeTruthy()
  fireEvent.click(fileBtn)
  expect(preview).toHaveBeenCalledWith({ path: 'src/PlayerJump.cs', label: 'PlayerJump.cs' })
  expect(within(popover).getByText(/父席位独立成果/)).toBeTruthy()

  // 3. Subagents: 5 visible by default, overflow collapsed as "再显示 2 个", clickable to open drawer
  const subSection = within(popover).getByRole('region', { name: 'Subagents 子智能体' })
  expect(within(subSection).getAllByRole('button', { name: /done-|extra-/ })).toHaveLength(5)
  fireEvent.click(within(subSection).getByRole('button', { name: '再显示 2 个' }))
  expect(within(subSection).getAllByRole('button', { name: /done-|extra-/ })).toHaveLength(7)

  fireEvent.click(within(subSection).getByRole('button', { name: /done-1/ }))
  expect(await screen.findByRole('dialog', { name: 'done-1' })).toBeTruthy()
  fireEvent.click(screen.getByRole('button', { name: '关闭子代理上下文' }))

  // Collapsible section toggle
  fireEvent.click(within(popover).getByRole('button', { name: /Progress · 任务进度/ }))
  expect(within(popover).getByRole('button', { name: /Progress · 任务进度/ }).getAttribute('aria-expanded')).toBe('false')

  // 4. Sources & Context: workspace dir, mounted context, history navigation
  const srcSection = within(popover).getByRole('region', { name: 'Sources & Context 来源与上下文' })
  expect(within(srcSection).getByText(workspace.rootPath)).toBeTruthy()
  expect(within(srcSection).getByText('spec.md')).toBeTruthy()
  fireEvent.click(within(srcSection).getByRole('button', { name: '历史审核与追溯（工作视察）→' }))
  expect(openHistory).toHaveBeenCalledOnce()
})

it('marks parent-only output explicitly when there are no subagent outputs', async () => {
  const wb = createWorkbench()
  wb.store.setState({
    ...bootstrap,
    transcripts: {
      [seat.id]: {
        ...emptyTranscript,
        items: [item('这是父席位自己的总结', { seatId: seat.id, kind: 'assistantMessage', phase: 'final' })],
      },
    },
  })
  vi.spyOn(wb.api, 'subagents').mockResolvedValue({ seatId: seat.id, runningCount: 0, totalCount: 0, updatedAt: timestamp, cards: [] })
  vi.spyOn(wb.api, 'batchHandoffs').mockResolvedValue({ items: [] })

  render(<ConversationWorkers workbench={wb} seatId={seat.id} online openHistory={vi.fn()} />)
  fireEvent.click(screen.getByRole('button', { name: '当前对话工作' }))
  const outputs = await screen.findByRole('region', { name: 'Outputs 输出内容' })
  expect(within(outputs).getByText('父席位独立成果')).toBeTruthy()
  expect(within(outputs).getByText(/不混充子产出/)).toBeTruthy()
  expect(within(outputs).getByText('这是父席位自己的总结')).toBeTruthy()
})

it('renders 64-char IDs as expandable short badges, 3-layer fault card, blocks completed on empty content, and performs confirmed idempotent manual retry', async () => {
  const longHandoffId = 'a1b2c3d4e5f60718293a4b5c6d7e8f9011223344556677889900aabbccddeeff'
  const longAttemptId = 'ffeeddccbbaa009988776655443322110f9e8d7c6b5a4938271605f4e3d2c1b0'
  const wb = createWorkbench()
  const batch: BatchHandoff = {
    handoffId: longHandoffId,
    reviewerSeatId: seat.id,
    dispatchIds: ['d-empty'],
    state: 'paused',
    phase: 'first',
    reason: '上游返回空内容',
    nextBatch: [],
    firstBatch: [{
      dispatchId: 'd-empty',
      attemptId: longAttemptId,
      failedAttemptId: longAttemptId,
      retryStage: 'none',
      retryable: false,
      responsibleSeatId: seat.id,
      httpLayer: { status: 'ok', httpStatus: 200, detail: 'HTTP 200 OK' },
      streamLayer: { status: 'ok', eventCount: 3, detail: '流正常结束' },
      contentLayer: { status: 'empty', hasOutput: false, detail: '未收到有效文本或工具输出' },
      manualRetryEligible: true,
    }],
  }
  vi.spyOn(wb.api, 'batchHandoffs').mockResolvedValue({ items: [batch] })
  vi.spyOn(wb.api, 'subagents').mockResolvedValue({ seatId: seat.id, runningCount: 0, totalCount: 0, updatedAt: timestamp, cards: [] })
  const manualRetry = vi.spyOn(wb.api, 'manualRetryHandoff')
    .mockRejectedValueOnce(new Error('临时网关超时'))
    .mockResolvedValueOnce(batch)

  render(
    <>
      <BatchHandoffs workbench={wb} seatId={seat.id} />
      <TaskInspection card={makeCard('empty-card', {
        state: 'completed',
        executionStatus: 'completed',
        contentLayer: { status: 'empty', hasOutput: false },
      })} />
    </>,
  )

  // Three-layer fault card & non-retryable human recovery message
  expect(await screen.findByText('HTTP 层')).toBeTruthy()
  expect(screen.getByText('流式层')).toBeTruthy()
  expect(screen.getAllByText('内容层无产出').length).toBeGreaterThanOrEqual(1)
  expect(screen.getByText('本次尝试不可自动重试，任务仍可人工恢复')).toBeTruthy()

  // Never says "执行完成" or "执行结束" when content layer has no output
  expect(screen.queryByText(/执行完成|执行结束/)).toBeNull()
  expect(screen.getByText(/内容层无产出，未完成交付/)).toBeTruthy()

  // 64-char ID is collapsed into short-code badge and expands on click
  expect(screen.queryByText(longAttemptId)).toBeNull()
  const shortBadge = screen.getByRole('button', { name: /故障尝试 短码 ffeeddcc…c1b0/ })
  fireEvent.click(shortBadge)
  expect(screen.getByText(longAttemptId)).toBeTruthy()

  // Two-step confirmation + stable requestId reuse across retry
  fireEvent.click(screen.getByRole('button', { name: '单次人工恢复重试' }))
  fireEvent.click(screen.getByRole('button', { name: '确认人工重试' }))
  expect(await screen.findByRole('alert')).toBeTruthy()
  expect(manualRetry).toHaveBeenCalledTimes(1)

  fireEvent.click(screen.getByRole('button', { name: '确认人工重试' }))
  await waitFor(() => expect(manualRetry).toHaveBeenCalledTimes(2))
  const firstReqId = manualRetry.mock.calls[0][2].requestId
  const secondReqId = manualRetry.mock.calls[1][2].requestId
  expect(firstReqId).toBeTruthy()
  expect(secondReqId).toBe(firstReqId)
  expect(manualRetry.mock.calls[1][0]).toBe(seat.id)
  expect(manualRetry.mock.calls[1][1]).toBe(longHandoffId)
  expect(manualRetry.mock.calls[1][2].confirmed).toBe(true)
  expect(await screen.findByText(/已提交单次人工恢复重试/)).toBeTruthy()
})

it('renders backend 3-layer shapes (numeric status, stageLabel, hasPreOutput/hasDraft) and backend preflight payload', async () => {
  const wb = createWorkbench()
  wb.store.setState({ ...bootstrap, workspaceId: workspace.id, seatId: seat.id, bootstrapReady: true, connection: 'online' })
  const batch: BatchHandoff = {
    handoffId: 'handoff-backend',
    reviewerSeatId: seat.id,
    dispatchIds: ['d-stream'],
    state: 'paused',
    phase: 'first',
    reason: '流式中断',
    nextBatch: [],
    firstBatch: [{
      dispatchId: 'd-stream',
      attemptId: 'att-stream',
      failedAttemptId: 'att-stream',
      retryStage: 'none',
      retryable: false,
      upstreamHttpStatus: 200,
      upstreamStage: 'stream_error',
      noRetryReason: 'stream_error_without_overload',
      responsibleSeatId: seat.id,
      httpLayer: { status: 200, statusLabel: 'HTTP 200 已建连' },
      streamLayer: { stage: 'stream_error_before_output', stageLabel: '无输出前断流' },
      contentLayer: { hasPreOutput: false, hasDraft: false, statusLabel: '无前置输出，未生成草稿' },
      manualRetryEligible: true,
    }],
  }
  vi.spyOn(wb.api, 'batchHandoffs').mockResolvedValue({ items: [batch] })
  vi.spyOn(wb.api, 'subagentPreflight').mockResolvedValue({
    supported: false,
    selectedBackend: 'direct-model',
    missingCapability: 'workspace.apply',
    reason: '缺失定向写能力',
    pathDiagnostics: [
      { path: 'Assets/Missing.md', mode: 'read', status: 'missing_input', message: '读取输入缺失' },
      { path: 'Assets/NewNote.md', mode: 'write', status: 'creatable_write_target', message: '可创建写目标' },
    ],
  })

  render(
    <>
      <BatchHandoffs workbench={wb} seatId={seat.id} />
      <SingleTaskDispatch workbench={wb} seatId={seat.id} defaultOpen updated={vi.fn()} />
    </>,
  )
  expect(await screen.findByText('HTTP 200 已建连')).toBeTruthy()
  expect(screen.getByText('无输出前断流')).toBeTruthy()
  expect(screen.getByText(/无前置输出，未生成草稿/)).toBeTruthy()

  fireEvent.change(screen.getByLabelText('可读范围'), { target: { value: 'Assets/Missing.md' } })
  fireEvent.change(screen.getByLabelText('可写范围'), { target: { value: 'Assets/NewNote.md' } })
  fireEvent.click(screen.getByRole('button', { name: '派发前预检' }))
  const report = await screen.findByRole('region', { name: '派发前预检诊断' })
  expect(within(report).getByText('预检存在阻断')).toBeTruthy()
  expect(within(report).getByText('direct-model')).toBeTruthy()
  expect(within(report).getByText('workspace.apply')).toBeTruthy()
  expect(within(report).getByText(/读取输入缺失/)).toBeTruthy()
  expect(within(report).getByText(/可创建写目标/)).toBeTruthy()
})

it('does not reuse auto-retry retryRequestId on manual retry, supports read_write tag, and detects real parent reply without phase', async () => {
  const wb = createWorkbench()
  wb.store.setState({
    ...bootstrap,
    workspaceId: workspace.id,
    seatId: seat.id,
    bootstrapReady: true,
    connection: 'online',
    transcripts: {
      [seat.id]: {
        ...emptyTranscript,
        items: [item('真实后端父席位回复', { seatId: seat.id, kind: 'assistantMessage', phase: undefined, status: 'completed' })],
      },
    },
  })
  const autoRetryFailedBatch: BatchHandoff = {
    handoffId: 'handoff-auto-exhausted',
    reviewerSeatId: seat.id,
    dispatchIds: ['d-auto'],
    state: 'paused',
    phase: 'first',
    reason: '自动重试再次过载',
    nextBatch: [],
    firstBatch: [{
      dispatchId: 'd-auto',
      attemptId: 'att-1',
      failedAttemptId: 'att-2',
      retryRequestId: 'retry-d-auto',
      retryStage: 'paused',
      retryable: false,
      responsibleSeatId: seat.id,
      manualRetryEligible: true,
      manualRetryRequestId: null,
    }],
  }
  vi.spyOn(wb.api, 'subagents').mockResolvedValue({ seatId: seat.id, runningCount: 0, totalCount: 0, updatedAt: timestamp, cards: [] })
  vi.spyOn(wb.api, 'batchHandoffs').mockResolvedValue({ items: [autoRetryFailedBatch] })
  const manualRetry = vi.spyOn(wb.api, 'manualRetryHandoff').mockResolvedValue(autoRetryFailedBatch)
  vi.spyOn(wb.api, 'subagentPreflight').mockResolvedValue({
    supported: false,
    pathDiagnostics: [{ path: 'Assets/Conflict.md', mode: 'read_write', status: 'read_write_conflict', message: '同路径读写冲突' }],
  })

  render(
    <>
      <ConversationWorkers workbench={wb} seatId={seat.id} online openHistory={vi.fn()} />
      <BatchHandoffs workbench={wb} seatId={seat.id} />
      <SingleTaskDispatch workbench={wb} seatId={seat.id} defaultOpen updated={vi.fn()} />
    </>,
  )

  // Parent output renders even when backend omits item.phase
  fireEvent.click(screen.getByRole('button', { name: '当前对话工作' }))
  expect(await screen.findByText('真实后端父席位回复')).toBeTruthy()

  // Manual retry after exhausted auto-retry generates fresh requestId (never reuses retryRequestId)
  fireEvent.click(await screen.findByRole('button', { name: '单次人工恢复重试' }))
  fireEvent.click(screen.getByRole('button', { name: '确认人工重试' }))
  await waitFor(() => expect(manualRetry).toHaveBeenCalledTimes(1))
  expect(manualRetry.mock.calls[0][2].requestId).not.toBe('retry-d-auto')

  // read_write conflict shows 读写 tag
  fireEvent.change(screen.getByLabelText('可读范围'), { target: { value: 'Assets/Conflict.md' } })
  fireEvent.click(screen.getByRole('button', { name: '派发前预检' }))
  const report = await screen.findByRole('region', { name: '派发前预检诊断' })
  expect(within(report).getByText('读写')).toBeTruthy()
})

it('puts SingleTaskDispatch inside fallback details in Inspector and renders preflight capability and per-path diagnostics', async () => {
  const wb = createWorkbench()
  wb.store.setState({ ...bootstrap, workspaceId: workspace.id, seatId: seat.id, bootstrapReady: true, connection: 'online' })
  const preflight = vi.spyOn(wb.api, 'subagentPreflight').mockResolvedValue({
    ok: false,
    capabilityOk: true,
    capabilityReason: '具备只读检查能力',
    readPaths: [{ path: 'src/App.tsx', allowed: true, reason: '工作区内可读' }],
    writePaths: [{ path: 'etc/passwd', allowed: false, reason: '超出可写范围' }],
    summary: '发现 1 条路径被拒',
  })

  render(<SingleTaskDispatch workbench={wb} seatId={seat.id} defaultOpen updated={vi.fn()} />)
  fireEvent.change(screen.getByLabelText('可读范围'), { target: { value: 'src/App.tsx' } })
  fireEvent.change(screen.getByLabelText('可写范围'), { target: { value: 'etc/passwd' } })
  fireEvent.click(screen.getByRole('button', { name: '派发前预检' }))

  await waitFor(() => expect(preflight).toHaveBeenCalledWith(seat.id, expect.objectContaining({
    taskCard: expect.objectContaining({ readScope: 'src/App.tsx', writeScope: 'etc/passwd' }),
  })))
  const report = await screen.findByRole('region', { name: '派发前预检诊断' })
  expect(within(report).getByText('预检存在阻断')).toBeTruthy()
  expect(within(report).getByText(/具备只读检查能力/)).toBeTruthy()
  expect(within(report).getByText('src/App.tsx')).toBeTruthy()
  expect(within(report).getByText('etc/passwd')).toBeTruthy()
  expect(within(report).getByText(/超出可写范围/)).toBeTruthy()
})

it('uses encoded handoffId for manualRetryHandoff and subagentPreflight routes in api.ts', async () => {
  const fetchMock = vi.fn().mockImplementation(async () => Response.json({}))
  vi.stubGlobal('fetch', fetchMock)
  const api = createApi('token')
  await api.subagentPreflight('seat/1', { taskCard: { goal: 'g' } })
  await api.manualRetryHandoff('seat/1', 'handoff/1', { requestId: 'req-1', dispatchId: 'd-1' })
  expect(fetchMock.mock.calls.map(([path, options]) => [path, (options as RequestInit).method])).toEqual([
    ['/api/v1/seats/seat%2F1/subagents/preflight', 'POST'],
    ['/api/v1/seats/seat%2F1/handoffs/handoff%2F1/manual-retry', 'POST'],
  ])
})

it('folds SingleTaskDispatch under 高级 / 手动兜底派发 in Inspector', async () => {
  const wb = createWorkbench({
    ...createApi('test'),
    subagents: async () => ({ seatId: seat.id, canDispatch: true, runningCount: 0, totalCount: 0, updatedAt: timestamp, cards: [] }),
    batchHandoffs: async () => ({ items: [] }),
    gitStatus: async () => ({
      workspaceId: workspace.id, rootPath: workspace.rootPath, isGitRepository: false,
      branch: '', headSha: '', isEmptyRepo: false, fileList: [],
    }),
  }, () => 'ws://127.0.0.1')
  vi.spyOn(wb, 'start').mockImplementation(() => {})
  wb.store.setState({ ...bootstrap, workspaceId: workspace.id, seatId: seat.id, bootstrapReady: true, connection: 'online' })

  render(<App workbench={wb} />)
  fireEvent.click(screen.getByRole('button', { name: '工作视察与变更' }))
  const inspector = await screen.findByRole('complementary', { name: '会话检视' })
  fireEvent.click(await within(inspector).findByRole('tab', { name: '工作视察' }))

  const fallbackSummary = await within(inspector).findByText('高级 / 手动兜底派发')
  const details = fallbackSummary.closest('details')!
  expect(details.open).toBe(false)
  fireEvent.click(fallbackSummary)
  expect(details.open).toBe(true)
  expect(within(details).getByRole('button', { name: '派发前预检' })).toBeTruthy()
})
