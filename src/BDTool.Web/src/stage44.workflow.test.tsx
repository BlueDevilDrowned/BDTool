// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { useStore } from 'zustand'
import { Chat } from './components/Chat'
import { ContextMenuProvider } from './components/ContextMenu'
import { WorkflowPipeline } from './components/WorkflowPipeline'
import type { WorkflowRun } from './contracts/workflow'
import { createApi } from './lib/api'
import type { WorkbenchApi } from './lib/api'
import { mergePreferencePatch } from './lib/preferences'
import { emptyTranscript } from './store/transcript'
import { createWorkbench } from './store/workbenchStore'
import { TestSocket } from './test/TestSocket'
import { bootstrap, seat, target, workspace } from './test/fixtures'
import type { WorkbenchBootstrapResponse } from './types/workbench'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
  TestSocket.connections = []
})

function openWorkbench(data: WorkbenchBootstrapResponse = bootstrap, api: Partial<WorkbenchApi> = {}) {
  let preferences = data.preferences
  const workbench = createWorkbench({
    ...createApi('tok-44'),
    bootstrap: async () => data,
    listWorkflows: async () => ({ items: [] }),
    savePreferences: async (patch) => (preferences = mergePreferencePatch(preferences, patch)),
    history: async (seatId) => ({
      seat: workbench.store.getState().seats.find((s) => s.id === seatId) ?? data.seats[0],
      items: workbench.store.getState().transcripts[seatId]?.items ?? [],
      receipts: workbench.store.getState().transcripts[seatId]?.receipts ?? [],
      watermarkSeq: workbench.store.getState().transcripts[seatId]?.lastSeq ?? 0,
      deliveryUnknownPending: false,
    }),
    ...api,
  }, () => 'ws://127.0.0.1/ws/v1?token=tok-44')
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

function ChatHarness({
  workbench,
  seatId = seat.id,
  onOpenWorkflows,
}: {
  workbench: ReturnType<typeof createWorkbench>
  seatId?: string
  onOpenWorkflows?: () => void
}) {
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
        onOpenWorkflows={onOpenWorkflows}
      />
    </ContextMenuProvider>
  )
}

function makeRunningWorkflow(override?: Partial<WorkflowRun>): WorkflowRun {
  return {
    runId: 'wf-live-1',
    workflowId: 'std-feature',
    workflowName: '标准工程流水线',
    workspaceId: workspace.id,
    seatId: null,
    objective: '实时跟踪步骤执行与交回控制',
    status: 'running',
    currentStepId: 'step-exec',
    updatedAtUtc: '2026-12-15T10:05:00.000Z',
    steps: [
      {
        stepId: 'step-plan',
        name: 'Plan',
        title: '规划方案',
        kind: 'plan',
        order: 1,
        status: 'completed',
      },
      {
        stepId: 'step-exec',
        name: 'Execute',
        title: '代码实现',
        kind: 'execute',
        order: 2,
        status: 'running',
        currentAction: '正在修改 PlayerJump.cs 并运行测试',
        lastToolCall: 'edit_file',
        toolCallCount: 7,
        lastActivityAtUtc: '2026-12-15T10:05:00.000Z',
        modifiedFiles: ['Assets/Scripts/PlayerJump.cs', 'Assets/Tests/PlayerJumpTests.cs'],
        recentOperations: [
          {
            toolName: 'read_file',
            status: 'completed',
            timestampUtc: '2026-12-15T10:04:40.000Z',
            durationMs: 120,
          },
          {
            toolName: 'edit_file',
            status: 'completed',
            timestampUtc: '2026-12-15T10:04:55.000Z',
            durationMs: 245,
          },
        ],
      },
      {
        stepId: 'step-gate',
        name: 'Gate',
        title: '门禁检查',
        kind: 'gate',
        order: 3,
        status: 'pending',
      },
    ],
    ...override,
  }
}

describe('Stage 44 workflow live telemetry & in-chat progress bar', () => {
  it('updates workbench.store with normalized live telemetry on workflow.updated WS message', async () => {
    vi.stubGlobal('WebSocket', TestSocket)
    const api = {
      ...createApi('tok-44'),
      bootstrap: vi.fn(async () => bootstrap),
      listWorkflows: vi.fn(async () => ({ items: [] })),
    }
    const workbench = createWorkbench(api, () => 'ws://127.0.0.1/ws/v1?token=tok-44')
    try {
      workbench.start()
      const socket = TestSocket.connections[0]
      socket.open()
      await Promise.resolve()

      expect(workbench.store.getState().workflowRevision).toBe(0)
      expect(workbench.store.getState().workflowRunsById).toEqual({})

      socket.receive({
        type: 'workflow.updated',
        payload: {
          run: {
            RunId: 'wf-ws-1',
            WorkflowId: 'std-feature',
            WorkflowName: '标准工程流水线',
            WorkspaceId: workspace.id,
            SeatId: seat.id,
            Status: 'Running',
            CurrentStepId: 'step-exec',
            UpdatedAtUtc: '2026-12-15T10:08:00.000Z',
            Steps: [
              {
                StepId: 'step-exec',
                Title: '执行实现',
                Order: 1,
                Status: 'Running',
                LastActivityAtUtc: '2026-12-15T10:08:00.000Z',
                CurrentAction: '正在执行 dotnet test',
                LastToolCall: 'shell',
                ToolCallCount: 12,
                ModifiedFiles: ['src/App.tsx', 'src/Chat.tsx'],
                RecentOperations: [
                  {
                    ToolName: 'shell',
                    Status: 'running',
                    TimestampUtc: '2026-12-15T10:07:59.000Z',
                    DurationMs: 430,
                  },
                ],
              },
            ],
          },
        },
      })

      const state = workbench.store.getState()
      expect(state.workflowRevision).toBe(1)
      const stored = state.workflowRunsById['wf-ws-1']
      expect(stored).toBeDefined()
      expect(stored.status).toBe('running')
      expect(stored.workflowName).toBe('标准工程流水线')
      expect(stored.steps[0]).toMatchObject({
        stepId: 'step-exec',
        title: '执行实现',
        status: 'running',
        lastActivityAtUtc: '2026-12-15T10:08:00.000Z',
        currentAction: '正在执行 dotnet test',
        lastToolCall: 'shell',
        toolCallCount: 12,
        modifiedFiles: ['src/App.tsx', 'src/Chat.tsx'],
        recentOperations: [
          {
            toolName: 'shell',
            status: 'running',
            timestampUtc: '2026-12-15T10:07:59.000Z',
            durationMs: 430,
          },
        ],
      })
    } finally {
      workbench.stop()
    }
  })

  it('renders .chat-workflow-banner for workspace-scoped running workflow, calls handoff and cancel endpoints, and hides once cancelled', async () => {
    const runningRun = makeRunningWorkflow({ seatId: null, workspaceId: workspace.id })
    const pausedRun = makeRunningWorkflow({ seatId: null, workspaceId: workspace.id, status: 'paused' })
    const cancelledRun = makeRunningWorkflow({ seatId: null, workspaceId: workspace.id, status: 'cancelled' })

    const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
      const url = String(input)
      if (url === `/api/v1/workflows/${runningRun.runId}/handoff` && init?.method === 'POST') {
        return Response.json({ run: pausedRun })
      }
      if (url === `/api/v1/workflows/${runningRun.runId}/cancel` && init?.method === 'POST') {
        return Response.json({ run: cancelledRun })
      }
      return Response.json({})
    })
    vi.stubGlobal('fetch', fetchMock)

    const onOpenWorkflows = vi.fn()
    const workbench = openWorkbench()

    const { container } = render(<ChatHarness workbench={workbench} onOpenWorkflows={onOpenWorkflows} />)
    expect(container.querySelector('.chat-workflow-banner')).toBeNull()

    // Inject workspace-level running workflow (no seatId) via store upsert
    act(() => {
      workbench.upsertWorkflowRun(runningRun)
    })

    const banner = await waitFor(() => {
      const el = container.querySelector('.chat-workflow-banner')
      expect(el).not.toBeNull()
      return el as HTMLElement
    })

    expect(within(banner).getByText('运行中')).toBeTruthy()
    expect(within(banner).getByText('标准工程流水线')).toBeTruthy()
    expect(within(banner).getByText('同工作区后台')).toBeTruthy()
    expect(within(banner).getByText('步骤：代码实现')).toBeTruthy()
    expect(within(banner).getByText('1/3')).toBeTruthy()
    expect(within(banner).getByText('正在修改 PlayerJump.cs 并运行测试')).toBeTruthy()
    expect(within(banner).getByText('7 次调用')).toBeTruthy()
    const modifiedChip = within(banner).getByText('已改 2 个文件')
    expect(modifiedChip.getAttribute('title')).toContain('Assets/Scripts/PlayerJump.cs')

    fireEvent.click(within(banner).getByRole('button', { name: '查看流水线' }))
    expect(onOpenWorkflows).toHaveBeenCalledTimes(1)

    // Click 暂停交回 -> POST /workflows/{runId}/handoff
    fireEvent.click(within(banner).getByRole('button', { name: '暂停交回' }))
    await waitFor(() => {
      expect(fetchMock).toHaveBeenCalledWith(
        `/api/v1/workflows/${runningRun.runId}/handoff`,
        expect.objectContaining({ method: 'POST' }),
      )
    })
    await waitFor(() => expect(within(banner).getByText('已暂停交回')).toBeTruthy())
    expect(within(banner).queryByRole('button', { name: '暂停交回' })).toBeNull()
    expect(workbench.store.getState().notice).toBe('已暂停并交回主对话接管')

    // Click 停止工作流 -> POST /workflows/{runId}/cancel -> hides banner
    fireEvent.click(within(banner).getByRole('button', { name: '停止工作流' }))
    await waitFor(() => {
      expect(fetchMock).toHaveBeenCalledWith(
        `/api/v1/workflows/${runningRun.runId}/cancel`,
        expect.objectContaining({ method: 'POST' }),
      )
    })
    await waitFor(() => expect(container.querySelector('.chat-workflow-banner')).toBeNull())
    expect(workbench.store.getState().notice).toBe('已停止工作流')
  })

  it('also shows .chat-workflow-banner when workflow belongs to another seat in the same workspace', async () => {
    const otherSeatRun = makeRunningWorkflow({
      runId: 'wf-other-seat',
      seatId: 'other-seat-in-ws',
      workspaceId: workspace.id,
    })
    const workbench = openWorkbench()
    const { container } = render(<ChatHarness workbench={workbench} />)

    act(() => {
      workbench.upsertWorkflowRun(otherSeatRun)
    })

    const banner = await waitFor(() => {
      const el = container.querySelector('.chat-workflow-banner')
      expect(el).not.toBeNull()
      return el as HTMLElement
    })
    expect(within(banner).getByText('同工作区后台')).toBeTruthy()
    expect(within(banner).getByText('正在修改 PlayerJump.cs 并运行测试')).toBeTruthy()
  })

  it('renders 暂停交回, 停止工作流, and live telemetry in WorkflowPipeline compact mode', async () => {
    const runningRun = makeRunningWorkflow({ seatId: seat.id })
    const pausedRun = makeRunningWorkflow({ seatId: seat.id, status: 'paused' })
    const cancelledRun = makeRunningWorkflow({ seatId: seat.id, status: 'cancelled' })

    const handoffWorkflow = vi.fn(async () => pausedRun)
    const cancelWorkflow = vi.fn(async () => cancelledRun)
    const onUpdated = vi.fn()
    const workbench = openWorkbench(bootstrap, { handoffWorkflow, cancelWorkflow })

    render(
      <WorkflowPipeline
        workbench={workbench}
        run={runningRun}
        compact
        onUpdated={onUpdated}
      />,
    )

    expect(screen.getByText('正在修改 PlayerJump.cs 并运行测试')).toBeTruthy()
    expect(screen.getByText(/最近工具: edit_file/)).toBeTruthy()
    expect(screen.getByText('7 次调用')).toBeTruthy()
    expect(screen.getByText('Assets/Scripts/PlayerJump.cs')).toBeTruthy()
    expect(screen.getByText('最近操作 (2)')).toBeTruthy()

    const handoffBtn = screen.getByRole('button', { name: '暂停交回' })
    const stopBtn = screen.getByRole('button', { name: '停止工作流' })
    expect(handoffBtn).toBeTruthy()
    expect(stopBtn).toBeTruthy()

    fireEvent.click(handoffBtn)
    await waitFor(() => expect(handoffWorkflow).toHaveBeenCalledWith(runningRun.runId, undefined))
    expect(onUpdated).toHaveBeenCalledWith(expect.objectContaining({ runId: runningRun.runId, status: 'paused' }))

    fireEvent.click(stopBtn)
    await waitFor(() => expect(cancelWorkflow).toHaveBeenCalledWith(runningRun.runId, undefined))
    expect(onUpdated).toHaveBeenCalledWith(expect.objectContaining({ runId: runningRun.runId, status: 'cancelled' }))
  })
})
