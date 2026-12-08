// @vitest-environment jsdom

import { afterAll, afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { Chat } from './components/Chat'
import { ContextMenuProvider } from './components/ContextMenu'
import { ContextMeter } from './components/ContextMeter'
import { HomeComposer } from './components/HomeComposer'
import Inspector from './components/Inspector'
import { createApi } from './lib/api'
import { PluginHostProvider } from './plugins/pluginRegistry'
import { emptyTranscript } from './store/transcript'
import { createWorkbench } from './store/workbenchStore'
import { bootstrap, event, group, item, seat, target, timestamp, workspace } from './test/fixtures'
import { TestSocket } from './test/TestSocket'
import type { WorkbenchApi } from './lib/api'
import type {
  WorkbenchAgentTarget,
  WorkbenchContextUsage,
  WorkbenchShadowPatch,
} from './types/workbench'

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
  vi.useRealTimers()
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
  TestSocket.connections = []
})

function stubPluginsFetch() {
  const plugins = [
    {
      manifest: {
        id: 'bdtool.git',
        name: 'Git 变更与差异检视',
        version: '1.0.0',
        description: 'Git Diff',
        author: 'BDTool',
        category: 'tools',
        coreRequired: false,
        defaultEnabled: true,
        icon: 'git-branch',
        permissions: ['workspace.read', 'ui.slot'],
        slots: ['inspector.tabs'],
        sourceKind: 'builtin',
      },
      enabled: true,
      globalEnabled: true,
      workspaceOverrides: {},
      settings: {},
      health: { healthy: true, message: '已就绪', checkedAtUtc: timestamp },
    },
  ]

  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    const url = typeof input === 'string' ? input : input.toString()
    if (url.includes('/api/v1/plugins')) {
      return new Response(JSON.stringify({ plugins }), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }
    if (url.includes('/api/v1/bdtool/models/aggregated')) {
      return new Response(JSON.stringify({ activeProfileId: '', groups: [], totalModels: 0 }), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      })
    }
    return new Response(JSON.stringify({}), { status: 200, headers: { 'Content-Type': 'application/json' } })
  }))
}

const directTarget: WorkbenchAgentTarget = {
  ...target,
  key: 'dsh:direct-model',
  provider: 'dsh',
  instanceId: 'direct-model',
  displayName: 'Direct Model API',
  capabilities: {
    ...target.capabilities,
    supportsSteer: false,
  },
}

function makeWorkbench(overrides: Partial<WorkbenchApi> = {}, useSocket = false) {
  const workbench = createWorkbench(
    { ...createApi('test'), bootstrap: async () => bootstrap, ...overrides },
    () => 'ws://127.0.0.1/ws/v1',
  )
  if (!useSocket) {
    vi.spyOn(workbench, 'start').mockImplementation(() => {})
  }
  workbench.store.setState({
    ...bootstrap,
    workspaceId: workspace.id,
    seatId: seat.id,
    bootstrapReady: true,
    connection: 'online',
  })
  return workbench
}

describe('Stage 31 E2E Closure & Context Details', () => {
  it('renders 占用分类 and 本轮用量 in ContextMeter from both context.updated WS events and /context-usage API', async () => {
    vi.stubGlobal('WebSocket', TestSocket)
    const dshSeat = { ...seat, provider: 'dsh' as const, instanceId: 'direct-model' }
    const apiUsage: WorkbenchContextUsage = {
      totalTokens: 12000,
      contextWindow: 128000,
      details: [
        { group: '占用分类', name: 'System prompt', tokens: 2000 },
        { group: '占用分类', name: 'System tools', tokens: 3000 },
        { group: '占用分类', name: 'Messages', tokens: 5000 },
        { group: '占用分类', name: 'Autocompact buffer', tokens: 2000 },
        { group: '占用分类', name: 'Free space', tokens: 116000 },
      ],
    }
    const wsUsage: WorkbenchContextUsage = {
      usedTokens: 18500,
      windowTokens: 128000,
      usedPercentage: 14.5,
      details: [
        { group: '占用分类', name: 'System prompt', tokens: 2000 },
        { group: '占用分类', name: 'System tools', tokens: 3000 },
        { group: '占用分类', name: 'Messages', tokens: 11500 },
        { group: '占用分类', name: 'Autocompact buffer', tokens: 2000 },
        { group: '占用分类', name: 'Free space', tokens: 109500 },
        { group: '本轮用量', name: '输入 Tokens', tokens: 4500 },
        { group: '本轮用量', name: '输出 Tokens', tokens: 2000 },
      ],
    }
    const contextUsage = vi.fn<WorkbenchApi['contextUsage']>(async () => ({ usage: apiUsage }))
    const compactSeat = vi.fn<WorkbenchApi['compactSeat']>(async (id) => ({
      seatId: id,
      compactedCount: 2,
      summary: '已精简历史',
    }))
    const workbench = createWorkbench(
      { ...createApi('test'), bootstrap: async () => ({ ...bootstrap, seats: [dshSeat], targets: [directTarget] }), contextUsage, compactSeat },
      () => 'ws://127.0.0.1/ws/v1',
    )
    workbench.start()
    await waitFor(() => expect(workbench.store.getState().bootstrapReady).toBe(true))
    const socket = TestSocket.connections[0]
    await act(async () => socket.open())

    render(<ContextMeter workbench={workbench} seat={dshSeat} active />)
    const meter = within(screen.getByRole('region', { name: '上下文' }))

    // Expand before WS event: loads via /context-usage API (including totalTokens/contextWindow fallback) and shows compact button
    fireEvent.click(meter.getByRole('button', { name: '上下文明细' }))
    await waitFor(() => expect(contextUsage).toHaveBeenCalledWith(dshSeat.id))
    expect(await meter.findByText('占用分类')).toBeTruthy()
    expect(meter.getByText('系统提示')).toBeTruthy()
    expect(meter.getByText('系统工具')).toBeTruthy()
    expect(meter.getByText('消息')).toBeTruthy()
    expect(meter.getByText('自动压缩预留')).toBeTruthy()
    expect(meter.getByText('剩余空间')).toBeTruthy()
    expect(meter.getByRole('button', { name: '压缩上下文' })).toBeTruthy()

    // Collapse & push context.updated WS event with 本轮用量; WS details merge with API details
    act(() => {
      socket.receive({
        type: 'seat.event',
        event: event(1, 'context.updated', wsUsage as unknown as Record<string, unknown>, '', dshSeat.id),
      })
    })
    expect(await meter.findByText('本轮用量')).toBeTruthy()
    expect(meter.getByText('输入 Tokens')).toBeTruthy()
    expect(meter.getByText('输出 Tokens')).toBeTruthy()

    workbench.stop()
  })

  it('allows selecting Direct Model role preset in HomeComposer and Chat', async () => {
    stubPluginsFetch()
    const createdSeat = {
      ...seat,
      id: 'seat-dsh-1',
      provider: 'dsh' as const,
      instanceId: 'direct-model',
      rolePresetId: 'unity-architect',
    }
    const createdGroup = { ...group, id: 'group-dsh-1', kind: 'single' as const, title: '架构咨询' }
    const createGroup = vi.fn<WorkbenchApi['createGroup']>(async () => ({ group: createdGroup, seat: createdSeat }))
    const send = vi.fn<WorkbenchApi['send']>(async (_seatId, req) => ({
      receipt: {
        clientRequestId: req.clientRequestId,
        seatId: createdSeat.id,
        turnId: 'turn-1',
        state: 'accepted',
        errorMessage: '',
        seq: 1,
        updatedAt: timestamp,
      },
      seat: createdSeat,
    }))
    const updateSeat = vi.fn<WorkbenchApi['updateSeat']>(async (_seatId, patch) => ({
      ...createdSeat,
      rolePresetId: patch.rolePresetId ?? null,
    }))
    const rolePresets = vi.fn<WorkbenchApi['rolePresets']>(async () => ({
      presets: [
        { id: 'general-assistant', label: '通用助手', description: '日常研发' },
        { id: 'code-reviewer', label: '代码审查', description: '缺陷排查' },
        { id: 'unity-architect', label: 'Unity 架构师', description: 'Unity 架构' },
      ],
    }))

    const workbench = makeWorkbench({ createGroup, send, updateSeat, rolePresets })
    workbench.store.setState({ targets: [directTarget], seats: [], groups: [], seatId: '' })

    const { unmount } = render(
      <ContextMenuProvider>
        <PluginHostProvider online workspaceId={workspace.id}>
          <HomeComposer
            workbench={workbench}
            workspace={workspace}
            workspaces={[workspace]}
            targets={[directTarget]}
            permissionMode="auto"
            online
            more={() => {}}
          />
        </PluginHostProvider>
      </ContextMenuProvider>,
    )

    await waitFor(() => expect(rolePresets).toHaveBeenCalledTimes(1))
    const homePresetSelect = screen.getByLabelText('角色预设') as HTMLSelectElement
    fireEvent.change(homePresetSelect, { target: { value: 'unity-architect' } })
    fireEvent.change(screen.getByLabelText('新会话首条消息'), { target: { value: '检查战斗系统模块划分' } })
    fireEvent.click(screen.getByRole('button', { name: '开始会话' }))

    await waitFor(() => expect(createGroup).toHaveBeenCalledWith(expect.objectContaining({
      provider: 'dsh',
      instanceId: 'direct-model',
      rolePresetId: 'unity-architect',
    })))
    await waitFor(() => expect(send).toHaveBeenCalledWith(createdSeat.id, expect.objectContaining({
      rolePresetId: 'unity-architect',
    })))

    unmount()

    // Now test Chat composer switching role preset to code-reviewer on an idle seat
    const chatWorkbench = makeWorkbench({ send, updateSeat, rolePresets })
    chatWorkbench.store.setState({ targets: [directTarget], seats: [createdSeat], groups: [createdGroup], seatId: createdSeat.id })
    render(
      <ContextMenuProvider>
        <PluginHostProvider online workspaceId={workspace.id}>
          <Chat
            workbench={chatWorkbench}
            seat={createdSeat}
            title={createdSeat.title}
            target={directTarget}
            transcript={{ ...emptyTranscript, ready: true, items: [] }}
            online
            collapseSteps={false}
            typewriter={false}
            defaultPermissionMode="ask"
          />
        </PluginHostProvider>
      </ContextMenuProvider>,
    )

    const chatPresetSelect = screen.getByLabelText('角色预设') as HTMLSelectElement
    expect(chatPresetSelect.value).toBe('unity-architect')
    fireEvent.change(chatPresetSelect, { target: { value: 'code-reviewer' } })
    await waitFor(() => expect(updateSeat).toHaveBeenCalledWith(createdSeat.id, { rolePresetId: 'code-reviewer' }))

    fireEvent.change(screen.getByRole('textbox', { name: '消息内容' }), { target: { value: '审查这段代码' } })
    fireEvent.click(screen.getByRole('button', { name: '发送' }))
    await waitFor(() => expect(send).toHaveBeenLastCalledWith(createdSeat.id, expect.objectContaining({
      prompt: '审查这段代码',
      rolePresetId: 'code-reviewer',
    })))
  })

  it('defaults restoreGitCheckpoint to true on Git workspaces when reverting a turn and increments gitRevision', async () => {
    stubPluginsFetch()
    const revertSeat = vi.fn<WorkbenchApi['revertSeat']>(async () => ({
      seat,
      revertedCount: 1,
      gitRestored: true,
      checkpointRef: 'refs/bdtool/checkpoints/turn-2',
    }))
    const workbench = makeWorkbench({ revertSeat })
    const transcript = {
      ...emptyTranscript,
      ready: true,
      items: [
        item('修改角色脚本', { itemId: 'u-1', kind: 'userMessage', turnId: 'turn-1', seq: 1 }),
        item('已修改。', { itemId: 'a-1', kind: 'assistantMessage', turnId: 'turn-1', seq: 2 }),
        item('再改一下移动速度', { itemId: 'u-2', kind: 'userMessage', turnId: 'turn-2', seq: 3 }),
        item('已调整速度。', { itemId: 'a-2', kind: 'assistantMessage', turnId: 'turn-2', seq: 4 }),
      ],
    }
    workbench.store.setState({ transcripts: { [seat.id]: transcript } })

    render(
      <ContextMenuProvider>
        <PluginHostProvider online workspaceId={workspace.id}>
          <Chat
            workbench={workbench}
            seat={seat}
            title={seat.title}
            target={target}
            transcript={transcript}
            online
            collapseSteps={false}
            typewriter={false}
            defaultPermissionMode="ask"
          />
        </PluginHostProvider>
      </ContextMenuProvider>,
    )

    fireEvent.click(screen.getAllByRole('button', { name: '回退到此轮前' })[1])
    const checkbox = screen.getByRole('checkbox', { name: '同时恢复该轮前文件检查点' }) as HTMLInputElement
    expect(checkbox.checked).toBe(true)

    fireEvent.click(screen.getByRole('button', { name: '确认回退' }))
    await waitFor(() => expect(revertSeat).toHaveBeenCalledExactlyOnceWith(seat.id, {
      turnId: 'turn-2',
      restoreGitCheckpoint: true,
    }))
    expect(workbench.store.getState().gitRevision).toBe(1)
  })

  it('reloads ShadowPatchesPanel automatically when WS receives patch.updated event', async () => {
    stubPluginsFetch()
    vi.stubGlobal('WebSocket', TestSocket)
    let currentPatches: WorkbenchShadowPatch[] = []
    const nextPatch: WorkbenchShadowPatch = {
      patchId: 'patch-ws-1',
      workspaceId: workspace.id,
      seatId: seat.id,
      title: 'AI 暂存优化补丁',
      unifiedDiff: '--- a/Test.cs\n+++ b/Test.cs\n@@ -1 +1 @@\n-a\n+b',
      targetFiles: ['Assets/Test.cs'],
      status: 'pending',
      createdAtUtc: timestamp,
    }
    const listShadowPatches = vi.fn<WorkbenchApi['listShadowPatches']>(async () => ({ patches: currentPatches }))
    const gitStatus = vi.fn<WorkbenchApi['gitStatus']>(async () => ({
      workspaceId: workspace.id,
      rootPath: workspace.rootPath,
      isGitRepository: true,
      branch: 'main',
      headSha: 'abc12345',
      isEmptyRepo: false,
      fileList: [],
    }))
    const workbench = createWorkbench(
      { ...createApi('test'), bootstrap: async () => bootstrap, listShadowPatches, gitStatus },
      () => 'ws://127.0.0.1/ws/v1',
    )
    workbench.start()
    await waitFor(() => expect(workbench.store.getState().bootstrapReady).toBe(true))
    const socket = TestSocket.connections[0]
    await act(async () => socket.open())

    render(
      <ContextMenuProvider>
        <PluginHostProvider online workspaceId={workspace.id}>
          <Inspector
            workbench={workbench}
            workspace={workspace}
            seat={seat}
            target={target}
            visible
            online
            revision={0}
            width={340}
            close={() => {}}
          />
        </PluginHostProvider>
      </ContextMenuProvider>,
    )

    await waitFor(() => expect(listShadowPatches).toHaveBeenCalledTimes(1))
    expect(await screen.findByText('暂无待审阅的暂存补丁')).toBeTruthy()

    currentPatches = [nextPatch]
    act(() => {
      socket.receive({
        type: 'seat.event',
        event: event(1, 'patch.updated', { workspaceId: workspace.id, patchId: nextPatch.patchId }, ''),
      })
    })

    await waitFor(() => expect(listShadowPatches).toHaveBeenCalledTimes(2))
    expect(await screen.findByText('AI 暂存优化补丁')).toBeTruthy()

    workbench.stop()
  })

  it('calls rolePresets API endpoint with expected path and method', async () => {
    const fetchMock = vi.fn<typeof fetch>().mockImplementation(async () => Response.json({ presets: [] }))
    vi.stubGlobal('fetch', fetchMock)
    const api = createApi('test')

    await api.rolePresets()
    expect(fetchMock.mock.calls.map(([url, init]) => [url, init?.method])).toEqual([
      ['/api/v1/workbench/role-presets', 'GET'],
    ])
  })
})
