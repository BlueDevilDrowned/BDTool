// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, it, vi } from 'vitest'
import { Chat } from './components/Chat'
import { ContextMenuProvider } from './components/ContextMenu'
import { createApi } from './lib/api'
import type { WorkbenchApi } from './lib/api'
import { mergePreferencePatch } from './lib/preferences'
import { emptyTranscript } from './store/transcript'
import { createWorkbench } from './store/workbenchStore'
import { bootstrap, item, seat, target, timestamp, workspace } from './test/fixtures'
import type { WorkbenchBootstrapResponse, WorkbenchSeatSession } from './types/workbench'
import { useStore } from 'zustand'

afterEach(() => {
  cleanup()
  vi.useRealTimers()
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
})

function openWorkbench(data: WorkbenchBootstrapResponse = bootstrap, api: Partial<WorkbenchApi> = {}) {
  let preferences = data.preferences
  const workbench = createWorkbench({
    ...createApi('test'),
    bootstrap: async () => data,
    savePreferences: async (patch) => (preferences = mergePreferencePatch(preferences, patch)),
    history: async (seatId) => ({
      seat: workbench.store.getState().seats.find((s) => s.id === seatId) ?? data.seats[0],
      items: workbench.store.getState().transcripts[seatId]?.items ?? [],
      receipts: workbench.store.getState().transcripts[seatId]?.receipts ?? [],
      watermarkSeq: workbench.store.getState().transcripts[seatId]?.lastSeq ?? 0,
      deliveryUnknownPending: false,
    }),
    ...api,
  }, () => 'ws://127.0.0.1')
  vi.spyOn(workbench, 'start').mockImplementation(() => {})
  workbench.store.setState({
    ...data,
    workspaceId: workspace.id,
    seatId: data.seats[0]?.id ?? seat.id,
    bootstrapReady: true,
    connection: 'online',
  })
  return workbench
}

function Harness({ workbench, seatId = seat.id }: { workbench: ReturnType<typeof createWorkbench>; seatId?: string }) {
  const currentSeat = useStore(workbench.store, (state) => state.seats.find((s) => s.id === seatId)!)
  const transcript = useStore(workbench.store, (state) => state.transcripts[seatId] ?? emptyTranscript)
  const defaultPermissionMode = useStore(workbench.store, (state) => state.preferences.defaultPermissionMode)
  return (
    <ContextMenuProvider>
      <Chat
        workbench={workbench}
        seat={currentSeat}
        title={currentSeat.title}
        target={target}
        transcript={transcript}
        online
        collapseSteps={false}
        typewriter={false}
        defaultPermissionMode={defaultPermissionMode}
      />
    </ContextMenuProvider>
  )
}

it('reconciles seat running=false on Stop and escalates to 强制停止 after 1.5s when still active', async () => {
  // Part A: clean stop reconciles seat.running -> false immediately
  const runningSeat: WorkbenchSeatSession = { ...seat, running: true, activeTurnId: 'turn-stop-1', lastSeq: 2 }
  const idleSeat: WorkbenchSeatSession = { ...runningSeat, running: false, activeTurnId: null, lastSeq: 3 }
  const cancelClean = vi.fn<WorkbenchApi['cancel']>(async () => ({ cancelled: true, forced: false, seat: idleSeat }))
  const wbClean = openWorkbench({ ...bootstrap, seats: [runningSeat] }, { cancel: cancelClean })

  const view = render(<Harness workbench={wbClean} />)
  fireEvent.click(screen.getByRole('button', { name: '停止' }))
  expect(cancelClean).toHaveBeenCalledExactlyOnceWith(seat.id)
  await waitFor(() => expect(wbClean.store.getState().seats[0].running).toBe(false))
  await waitFor(() => expect(screen.queryByRole('button', { name: '停止' })).toBeNull())
  view.unmount()

  // Part B: stuck turn escalates to 强制停止 after 1.5s even if initial cancel is still pending
  vi.useFakeTimers()
  const stuckSeat: WorkbenchSeatSession = { ...seat, running: true, activeTurnId: 'turn-stuck', lastSeq: 4 }
  const forcedIdleSeat: WorkbenchSeatSession = { ...stuckSeat, running: false, activeTurnId: null, lastSeq: 5 }
  const cancelStuck = vi.fn<WorkbenchApi['cancel']>()
    .mockImplementationOnce(() => new Promise(() => {}))
    .mockImplementationOnce(async () => ({ cancelled: true, forced: true, seat: forcedIdleSeat }))
  const wbStuck = openWorkbench({ ...bootstrap, seats: [stuckSeat] }, { cancel: cancelStuck })

  render(<Harness workbench={wbStuck} />)
  fireEvent.click(screen.getByRole('button', { name: '停止' }))
  expect(cancelStuck).toHaveBeenCalledTimes(1)
  expect(cancelStuck).toHaveBeenNthCalledWith(1, seat.id)
  expect(screen.getByRole('button', { name: '正在停止…' })).toHaveProperty('disabled', true)

  await act(async () => {
    await vi.advanceTimersByTimeAsync(1_500)
  })

  const forceBtn = screen.getByRole('button', { name: '强制停止' })
  expect(forceBtn).toHaveProperty('disabled', false)
  expect(forceBtn.getAttribute('title')).toBe('再次点击强制终止当前轮次并恢复席位空闲')

  await act(async () => {
    fireEvent.click(forceBtn)
    await Promise.resolve()
    await Promise.resolve()
  })

  expect(cancelStuck).toHaveBeenCalledTimes(2)
  expect(cancelStuck).toHaveBeenNthCalledWith(2, seat.id, { force: true })
  expect(wbStuck.store.getState().seats[0].running).toBe(false)
})

it('shows running-turn guidance mode toggle and submits steer with expectedTurnId without blocking', async () => {
  const runningSeat: WorkbenchSeatSession = {
    ...seat,
    running: true,
    activeTurnId: 'native-turn-43',
    permissionMode: 'auto',
    lastSeq: 2,
  }
  const steer = vi.fn<WorkbenchApi['steer']>(async (_, req) => ({
    seat: runningSeat,
    receipt: {
      clientRequestId: req.clientRequestId,
      seatId: seat.id,
      turnId: 'native-turn-43',
      state: 'accepted',
      errorMessage: '',
      seq: 3,
      updatedAt: timestamp,
    },
  }))
  const wb = openWorkbench({
    ...bootstrap,
    seats: [runningSeat],
    preferences: { ...bootstrap.preferences, followUpMode: 'steer' },
  }, { steer })

  render(<Harness workbench={wb} />)

  const steerToggle = screen.getByRole('button', { name: '引导当前任务' })
  const queueToggle = screen.getByRole('button', { name: '排入下一轮' })
  expect(steerToggle.getAttribute('aria-pressed')).toBe('true')
  expect(queueToggle.getAttribute('aria-pressed')).toBe('false')

  const textarea = screen.getByRole('textbox', { name: '消息内容' })
  expect(textarea.getAttribute('placeholder')).toBe('运行中 · 输入引导消息，直接注入或引导当前执行…')
  expect(screen.getByRole('button', { name: '发送' }).getAttribute('title')).toBe('发送引导')

  // Switching to queue updates placeholder & send button title, then switch back to steer
  fireEvent.click(queueToggle)
  await waitFor(() => expect(wb.store.getState().preferences.followUpMode).toBe('queue'))
  expect(textarea.getAttribute('placeholder')).toBe('运行中 · 输入后续消息，本轮结束后自动发送…')
  expect(screen.getByRole('button', { name: '发送' }).getAttribute('title')).toBe('加入待发送队列')

  fireEvent.click(steerToggle)
  await waitFor(() => expect(wb.store.getState().preferences.followUpMode).toBe('steer'))

  // Submit guidance message while running
  fireEvent.change(textarea, { target: { value: '请优先修复核心测试' } })
  fireEvent.click(screen.getByRole('button', { name: '发送' }))

  await waitFor(() => expect(steer).toHaveBeenCalledTimes(1))
  expect(steer).toHaveBeenCalledWith(seat.id, expect.objectContaining({
    expectedTurnId: 'native-turn-43',
    prompt: '请优先修复核心测试',
  }))
})

it('shows 恢复继续 on cancelled Receipt and Composer recovery banner, marks partial reply 已停止, and calls api.resume', async () => {
  const idleSeat: WorkbenchSeatSession = { ...seat, running: false, activeTurnId: null, lastSeq: 5, permissionMode: 'auto' }
  const resumedSeat: WorkbenchSeatSession = { ...idleSeat, running: true, activeTurnId: 'turn-resumed', lastSeq: 6 }
  const resume = vi.fn<WorkbenchApi['resume']>(async (_, body) => ({
    seat: resumedSeat,
    resumedFromTurnId: body?.turnId ?? 'turn-cancelled-1',
    receipt: {
      clientRequestId: body?.clientRequestId ?? 'resume-req',
      seatId: seat.id,
      turnId: 'turn-resumed',
      state: 'active',
      errorMessage: '',
      seq: 6,
      updatedAt: timestamp,
    },
  }))

  const wb = openWorkbench({ ...bootstrap, seats: [idleSeat] }, { resume })
  wb.store.setState({
    transcripts: {
      [seat.id]: {
        ...emptyTranscript,
        ready: true,
        lastSeq: 5,
        items: [
          item('帮我重构这个模块', {
            itemId: 'user:req-cancel-1',
            turnId: 'turn-cancelled-1',
            kind: 'userMessage',
            status: 'completed',
            seq: 3,
          }),
          item('已经分析了入口文件，接下来准备…', {
            itemId: 'assistant:partial-1',
            turnId: 'turn-cancelled-1',
            kind: 'assistantMessage',
            status: 'cancelled',
            seq: 4,
          }),
        ],
        receipts: [
          {
            clientRequestId: 'req-cancel-1',
            seatId: seat.id,
            turnId: 'turn-cancelled-1',
            state: 'cancelled',
            errorMessage: '',
            seq: 5,
            updatedAt: timestamp,
          },
        ],
      },
    },
  })

  const { container } = render(<Harness workbench={wb} />)

  // Partial assistantMessage displays 已停止 badge
  const statusBadge = container.querySelector('.assistant-status-badge.event-cancelled')
  expect(statusBadge?.textContent).toBe('已停止')

  // Both the cancelled Receipt and the Composer recovery banner render 恢复继续
  const banner = container.querySelector('.resume-stopped-banner')
  expect(banner?.textContent).toContain('上次执行已中止')
  const receiptActions = container.querySelector('.receipt-actions')
  expect(receiptActions?.textContent).toContain('恢复继续')

  const resumeButtons = screen.getAllByRole('button', { name: '恢复继续' })
  expect(resumeButtons.length).toBe(2)

  // Clicking 恢复继续 invokes api.resume with seatId and turnId
  fireEvent.click(resumeButtons[0])
  await waitFor(() => expect(resume).toHaveBeenCalledTimes(1))
  expect(resume).toHaveBeenCalledWith(seat.id, expect.objectContaining({
    clientRequestId: expect.any(String),
    turnId: 'turn-cancelled-1',
  }))
  await waitFor(() => expect(wb.store.getState().seats[0].running).toBe(true))
})
