// @vitest-environment jsdom

import { afterAll, afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { Chat } from './components/Chat'
import { ContextMenuProvider } from './components/ContextMenu'
import { FormationDialog } from './components/FormationDialog'
import { NotificationBell, NotificationToasts } from './components/NotificationCenter'
import { OperationsPanel } from './components/OperationsPanel'
import SettingsView from './components/SettingsView'
import { SubagentContextDrawer } from './components/SubagentContextDrawer'
import { createApi } from './lib/api'
import { extractImageArtifactsFromToolOutput } from './lib/bdtoolApi'
import { createWorkbench } from './store/workbenchStore'
import { emptyTranscript } from './store/transcript'
import { bootstrap, group, otherSeat, seat, target, timestamp, workspace } from './test/fixtures'
import { TestSocket } from './test/TestSocket'
import type { WorkbenchSeatSubagentCard } from './types/workbench'

const dialogPrototype = HTMLDialogElement.prototype
const originalShowModal = Object.getOwnPropertyDescriptor(dialogPrototype, 'showModal')
const originalClose = Object.getOwnPropertyDescriptor(dialogPrototype, 'close')

beforeAll(() => {
  Object.defineProperties(dialogPrototype, {
    showModal: { configurable: true, value(this: HTMLDialogElement) { this.open = true } },
    close: { configurable: true, value(this: HTMLDialogElement) { this.open = false } },
  })
})

afterAll(() => {
  if (originalShowModal) Object.defineProperty(dialogPrototype, 'showModal', originalShowModal)
  if (originalClose) Object.defineProperty(dialogPrototype, 'close', originalClose)
})

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
  TestSocket.connections = []
})

describe('Stage 27 Notifications, Subagent Editing & Screenshot Preview', () => {
  it('tracks background seat.notice events with red-dot numeric badges and notification bell popover', async () => {
    vi.stubGlobal('WebSocket', TestSocket)
    const api = {
      ...createApi('test-tok'),
      bootstrap: vi.fn(async () => bootstrap),
      seatHistory: vi.fn(async () => ({ items: [], hasMore: false, snapshotWatermark: 0 })),
    }

    const workbench = createWorkbench(api, () => 'ws://127.0.0.1/ws/v1?token=test')
    workbench.start()
    const socket = TestSocket.connections[0]
    socket.open()
    await waitFor(() => expect(workbench.store.getState().bootstrapReady).toBe(true))

    const { container } = render(
      <ContextMenuProvider>
        <NotificationBell workbench={workbench} />
        <NotificationToasts workbench={workbench} />
      </ContextMenuProvider>,
    )

    act(() => {
      socket.receive({
        type: 'seat.notice',
        seatId: otherSeat.id,
        seatTitle: otherSeat.title,
        eventType: 'turn.completed',
        running: false,
        attentionCount: 0,
        summary: '编译通过',
        timestamp,
      })
      socket.receive({
        type: 'seat.notice',
        seatId: otherSeat.id,
        seatTitle: otherSeat.title,
        eventType: 'approval.requested',
        running: true,
        attentionCount: 1,
        summary: '请确认写入操作',
        timestamp,
      })
    })

    const state = workbench.store.getState()
    expect(state.unreadCompletedSeats[otherSeat.id]).toBe(1)
    expect(state.backgroundAttentionSeats[otherSeat.id]).toBe(1)
    expect(state.notifications.length).toBe(2)

    const bell = screen.getByRole('button', { name: /通知中心/ })
    expect(within(bell).getByText('2')).toBeTruthy()
    expect(container.querySelector('.notification-toasts')).toBeTruthy()

    act(() => workbench.selectSeat(otherSeat.id))
    expect(workbench.store.getState().unreadCompletedSeats[otherSeat.id]).toBeUndefined()
    workbench.stop()
  })

  it('persists sound and notification settings in SettingsView', async () => {
    vi.stubGlobal('WebSocket', TestSocket)
    const savePreferences = vi.fn(async (patch) => ({ ...bootstrap.preferences, ...patch }))
    const api = {
      ...createApi('test-tok'),
      bootstrap: vi.fn(async () => bootstrap),
      savePreferences,
    }
    const workbench = createWorkbench(api, () => 'ws://127.0.0.1/ws/v1?token=test')
    workbench.start()
    await waitFor(() => expect(workbench.store.getState().bootstrapReady).toBe(true))

    render(
      <ContextMenuProvider>
        <SettingsView
          workbench={workbench}
          theme={bootstrap.preferences.theme}
          close={() => {}}
          workspaceId={workspace.id}
          workspaceName={workspace.name}
        />
      </ContextMenuProvider>,
    )

    expect(screen.getByText('提示与音效')).toBeTruthy()
    const soundToggle = screen.getByRole('switch', { name: '启用提示音效' })
    fireEvent.click(soundToggle)
    await waitFor(() => expect(savePreferences).toHaveBeenCalledWith({ soundEnabled: false }))
    workbench.stop()
  })

  it('edits existing formation theme and members via FormationDialog', async () => {
    vi.stubGlobal('WebSocket', TestSocket)
    const grp = { ...group, id: 'grp-f', title: '初始编队', formationRunId: 'fmt-run-1' }
    const seatCoord = { ...seat, id: 'seat-c', groupId: grp.id, title: '统筹', formationMemberId: 'coordinator:1' }
    const seatExec = { ...otherSeat, id: 'seat-e', groupId: grp.id, title: '执行', formationMemberId: 'executor:1' }

    const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString()
      if (url.includes('/api/v1/formations/fmt-run-1') && init?.method === 'PATCH') {
        const body = JSON.parse(String(init.body || '{}'))
        return new Response(JSON.stringify({
          formation: {
            runId: 'fmt-run-1',
            theme: body.theme,
            state: 'active',
            status: 'inProgress',
            setupOnly: false,
            archived: false,
            maxParallel: 4,
            memberCount: body.members.length,
            runningCount: 0,
            groupId: grp.id,
            workspaceId: workspace.id,
            createdAt: timestamp,
            members: body.members.map((m: Record<string, unknown>, i: number) => ({
              id: m.id ?? `m-${i}`,
              sessionId: m.sessionId ?? `seat-new-${i}`,
              role: m.role,
              displayName: m.displayName,
              provider: m.provider ?? 'codex',
              instanceId: m.instanceId ?? 'local-codex',
              model: m.model ?? '',
              permissionMode: m.permissionMode ?? 'ask',
              running: false,
            })),
          },
          group: { ...grp, title: body.theme },
          seats: [seatCoord, seatExec],
        }), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      if (url.includes('/api/v1/formations')) {
        return new Response(JSON.stringify({
          presets: [{ id: 'standard', title: '标准三人编队', maxParallel: 4, seats: [] }],
          templates: [],
          runs: [{
            runId: 'fmt-run-1',
            theme: '初始编队',
            state: 'active',
            status: 'inProgress',
            setupOnly: false,
            archived: false,
            maxParallel: 4,
            memberCount: 2,
            runningCount: 0,
            groupId: grp.id,
            workspaceId: workspace.id,
            createdAt: timestamp,
            members: [
              { id: 'coordinator:1', sessionId: seatCoord.id, role: 'coordinator', displayName: '统筹', provider: 'codex', instanceId: 'local-codex', model: 'm1', permissionMode: 'ask', running: false },
              { id: 'executor:1', sessionId: seatExec.id, role: 'executor', displayName: '执行', provider: 'codex', instanceId: 'local-codex', model: 'm2', permissionMode: 'auto', running: false },
            ],
          }],
        }), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      if (url.includes('/api/v1/bdtool/models/aggregated')) {
        return new Response(JSON.stringify({ activeProfileId: '', groups: [], totalModels: 0 }), { status: 200 })
      }
      return new Response('{}', { status: 200 })
    })
    vi.stubGlobal('fetch', fetchMock)

    const api = {
      ...createApi('test-tok'),
      bootstrap: vi.fn(async () => ({
        ...bootstrap,
        groups: [grp],
        seats: [seatCoord, seatExec],
      })),
    }
    const workbench = createWorkbench(api, () => 'ws://127.0.0.1/ws/v1?token=test')
    workbench.start()
    await waitFor(() => expect(workbench.store.getState().bootstrapReady).toBe(true))

    render(
      <ContextMenuProvider>
        <FormationDialog
          workbench={workbench}
          workspaceId={workspace.id}
          workspaces={[workspace]}
          targets={[target]}
          initialEditRunId="fmt-run-1"
          close={() => {}}
        />
      </ContextMenuProvider>,
    )

    const themeInput = await screen.findByLabelText('编队主题')
    fireEvent.change(themeInput, { target: { value: '升级后编队' } })
    fireEvent.click(screen.getByRole('button', { name: '保存编队配置' }))

    await waitFor(() => {
      const patchCall = fetchMock.mock.calls.find(([u, init]) =>
        String(u).includes('/api/v1/formations/fmt-run-1') && init?.method === 'PATCH')
      expect(patchCall).toBeTruthy()
      const parsed = JSON.parse(String(patchCall![1]!.body))
      expect(parsed.theme).toBe('升级后编队')
      expect(parsed.members.length).toBe(2)
    })
    workbench.stop()
  })

  it('edits subagent configuration and sends direct message from SubagentContextDrawer', async () => {
    vi.stubGlobal('WebSocket', TestSocket)
    const hostSeat = { ...seat, id: 'seat-host', title: '统筹席位' }
    const childSeat = { ...otherSeat, id: 'seat-child', title: '子执行官', model: 'model-a', permissionMode: 'ask' as const }

    const card: WorkbenchSeatSubagentCard = {
      id: 'formation:exec-1',
      seatId: childSeat.id,
      title: '子执行官',
      agentName: 'executor-1',
      stage: 'ready',
      detail: '准备就绪',
      role: 'executor',
      source: 'formation',
      state: 'idle',
      model: 'model-a',
      thinking: 'medium',
      permissionMode: 'ask',
      provider: 'codex',
      instanceId: 'local-codex',
      startedAt: timestamp,
      updatedAt: timestamp,
      attentionCount: 0,
      messageCount: 1,
      taskDescription: 'Assets/Scripts',
    }

    const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString()
      if (url.includes(`/api/v1/seats/${hostSeat.id}/subagents/`) && url.includes('/messages') && init?.method === 'POST') {
        return new Response(JSON.stringify({ accepted: true, seatId: childSeat.id }), { status: 200 })
      }
      if (url.includes(`/api/v1/seats/${hostSeat.id}/subagents/`)) {
        return new Response(JSON.stringify({ card, items: [] }), { status: 200 })
      }
      if (url.includes('/api/v1/bdtool/models/aggregated')) {
        return new Response(JSON.stringify({ activeProfileId: '', groups: [], totalModels: 0 }), { status: 200 })
      }
      return new Response('{}', { status: 200 })
    })
    vi.stubGlobal('fetch', fetchMock)

    const updateSeat = vi.fn(async (_id, patch) => ({ ...childSeat, ...patch }))
    const send = vi.fn(async () => ({
      receipt: {
        clientRequestId: 'c1',
        seatId: childSeat.id,
        state: 'accepted' as const,
        errorMessage: '',
        seq: 1,
        updatedAt: timestamp,
      },
      seat: childSeat,
    }))
    const api = {
      ...createApi('test-tok'),
      bootstrap: vi.fn(async () => ({
        ...bootstrap,
        seats: [hostSeat, childSeat],
      })),
      updateSeat,
      send,
    }
    const workbench = createWorkbench(api, () => 'ws://127.0.0.1/ws/v1?token=test')
    workbench.start()
    const socket = TestSocket.connections[0]
    socket.open()
    await waitFor(() => expect(workbench.store.getState().bootstrapReady).toBe(true))

    render(
      <ContextMenuProvider>
        <SubagentContextDrawer workbench={workbench} seatId={hostSeat.id} card={card} close={() => {}} />
      </ContextMenuProvider>,
    )

    expect(await screen.findByText('Assets/Scripts')).toBeTruthy()

    fireEvent.click(screen.getByRole('button', { name: '编辑子智能体配置' }))
    const nameInput = screen.getByLabelText('席位名称')
    fireEvent.change(nameInput, { target: { value: '子执行官-新' } })
    fireEvent.click(screen.getByRole('button', { name: '保存配置' }))

    await waitFor(() => expect(updateSeat).toHaveBeenCalledWith(childSeat.id, expect.objectContaining({
      title: '子执行官-新',
    })))

    const msgInput = screen.getByRole('textbox', { name: /发送消息/ })
    fireEvent.change(msgInput, { target: { value: '请检查场景光源' } })
    fireEvent.click(screen.getByRole('button', { name: '发送' }))

    await waitFor(() => expect(send).toHaveBeenCalledWith(childSeat.id, expect.objectContaining({
      prompt: '请检查场景光源',
    })))
    workbench.stop()
  })

  it('extracts and renders screenshot image previews in Chat toolCall and OperationsPanel', async () => {
    vi.stubGlobal('WebSocket', TestSocket)
    const rawToolOut = `[ActivityId: 12345678-abcd-ef00-1111-222233334444]\n${JSON.stringify({
      status: 'completed',
      data: {
        view: 'game',
        width: 1280,
        height: 720,
        artifactId: 'art-shot-1',
        artifactPath: '.bdtool/artifacts/screenshot-game-001.png',
      },
      artifacts: [
        {
          artifactId: 'art-shot-1',
          fileName: 'screenshot-game-001.png',
          relativePath: '.bdtool/artifacts/screenshot-game-001.png',
          contentType: 'image/png',
          sizeBytes: 24576,
        },
      ],
    })}`

    const extracted = extractImageArtifactsFromToolOutput(rawToolOut, workspace.id)
    expect(extracted).toHaveLength(1)
    expect(extracted[0].src).toContain('/api/v1/bdtool/artifacts/art-shot-1/content')
    expect(extracted[0].src).toContain(`workspaceId=${workspace.id}`)

    const api = {
      ...createApi('test-tok'),
      bootstrap: vi.fn(async () => bootstrap),
    }
    const workbench = createWorkbench(api, () => 'ws://127.0.0.1/ws/v1?token=test')
    workbench.start()
    await waitFor(() => expect(workbench.store.getState().bootstrapReady).toBe(true))

    const { rerender } = render(
      <ContextMenuProvider>
        <Chat
          workbench={workbench}
          seat={seat}
          title={seat.title}
          transcript={{
            ...emptyTranscript,
            ready: true,
            snapshotWatermark: 2,
            items: [
              {
                itemId: 'tool-shot-1',
                seatId: seat.id,
                turnId: 'turn-1',
                kind: 'toolCall',
                status: 'completed',
                text: 'unity.screenshot.capture',
                updatedAt: timestamp,
                seq: 1,
                tool: {
                  callId: 'c1',
                  name: 'unity.screenshot.capture',
                  isError: false,
                  inputJson: '{"view":"game"}',
                  outputText: rawToolOut,
                },
              },
              {
                itemId: 'ans-1',
                seatId: seat.id,
                turnId: 'turn-1',
                kind: 'assistantMessage',
                phase: 'final',
                status: 'completed',
                text: '已完成截图采集。',
                updatedAt: timestamp,
                seq: 2,
              },
            ],
          }}
          online
          collapseSteps
          typewriter={false}
          defaultPermissionMode="ask"
        />
      </ContextMenuProvider>,
    )

    const chatImgs = screen.getAllByRole('img', { name: 'screenshot-game-001.png' })
    expect(chatImgs.length).toBeGreaterThanOrEqual(1)
    expect(chatImgs[0].getAttribute('src')).toContain(`/api/v1/bdtool/artifacts/art-shot-1/content?workspaceId=${workspace.id}`)

    const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString()
      if (url.includes('/api/v1/bdtool/operations/execute') && init?.method === 'POST') {
        return new Response(JSON.stringify({
          activityId: 'act-shot-1',
          result: {
            status: 'completed',
            data: { view: 'game', width: 1280, height: 720, artifactId: 'art-op-1', artifactPath: '.bdtool/artifacts/op-shot.png' },
            artifacts: [{ artifactId: 'art-op-1', fileName: 'op-shot.png', relativePath: '.bdtool/artifacts/op-shot.png', contentType: 'image/png' }],
          },
        }), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      if (url.includes('/api/v1/bdtool/operations')) {
        return new Response(JSON.stringify({
          activeProviderId: 'akio',
          operations: [{
            id: 'unity.screenshot.capture',
            displayName: 'Capture Screenshot',
            domain: 'unity',
            description: '截图',
            effect: 'read',
            risk: 'R0',
            requiresEditor: true,
            supportsDryRun: false,
            inputSchemaJson: '{"properties":{"view":{"type":"string","default":"game"}}}',
            resultSchemaJson: '{}',
            availability: 'available',
            availabilityNote: '',
          }],
        }), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      return new Response('{}', { status: 200 })
    })
    vi.stubGlobal('fetch', fetchMock)

    rerender(
      <ContextMenuProvider>
        <OperationsPanel workspaceId={workspace.id} active onJumpActivity={() => {}} />
      </ContextMenuProvider>,
    )

    await screen.findByRole('heading', { name: 'unity.screenshot.capture' })
    fireEvent.click(screen.getByRole('button', { name: '执行操作' }))
    const opImg = await screen.findByRole('img', { name: 'op-shot.png' })
    expect(opImg.getAttribute('src')).toContain(`/api/v1/bdtool/artifacts/art-op-1/content?workspaceId=${workspace.id}`)
    workbench.stop()
  })
})
