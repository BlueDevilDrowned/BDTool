// @vitest-environment jsdom

import { afterAll, afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { Chat } from './components/Chat'
import { ContextMenuProvider } from './components/ContextMenu'
import Inspector from './components/Inspector'
import SettingsView from './components/SettingsView'
import { createApi } from './lib/api'
import { PluginHostProvider } from './plugins/pluginRegistry'
import { emptyTranscript } from './store/transcript'
import { createWorkbench } from './store/workbenchStore'
import { bootstrap, group, item, seat, target, timestamp, workspace } from './test/fixtures'
import type { WorkbenchApi } from './lib/api'
import type {
  WorkbenchSessionInboxItem,
  WorkbenchShadowPatch,
  WorkbenchToolPermissionRule,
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
      return new Response(JSON.stringify({ activeProfileId: '', groups: [], totalModels: 0 }), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }
    return new Response(JSON.stringify({}), { status: 200, headers: { 'Content-Type': 'application/json' } })
  }))
}

function makeWorkbench(overrides: Partial<WorkbenchApi> = {}) {
  const workbench = createWorkbench({ ...createApi('test'), bootstrap: async () => bootstrap, ...overrides }, () => 'ws://127.0.0.1')
  vi.spyOn(workbench, 'start').mockImplementation(() => {})
  workbench.store.setState({
    ...bootstrap,
    workspaceId: workspace.id,
    seatId: seat.id,
    bootstrapReady: true,
    connection: 'online',
  })
  return workbench
}

describe('Stage 30 OpenCode-inspired Workbench Features', () => {
  it('submits acceptForSession decision from Approval card via resolveApproval', async () => {
    stubPluginsFetch()
    const decide = vi.fn<WorkbenchApi['decide']>(async () => {})
    const workbench = makeWorkbench({ decide })
    const resolveSpy = vi.spyOn(workbench, 'resolveApproval')
    const approvalItem = item('请求写入文件', {
      itemId: 'appr-item-1',
      kind: 'approval',
      status: 'pending',
      turnId: 'turn-1',
      seq: 1,
      approval: {
        approvalId: 'appr-1',
        kind: 'file.write',
        title: '写入 PlayerController.cs',
        description: '允许修改脚本文件',
        commandText: '',
        pathText: 'Assets/Scripts/PlayerController.cs',
        resolved: false,
      },
    })

    render(
      <ContextMenuProvider>
        <PluginHostProvider online workspaceId={workspace.id}>
          <Chat
            workbench={workbench}
            seat={seat}
            title={seat.title}
            target={target}
            transcript={{ ...emptyTranscript, ready: true, items: [approvalItem] }}
            online
            collapseSteps={false}
            typewriter={false}
            defaultPermissionMode="ask"
          />
        </PluginHostProvider>
      </ContextMenuProvider>,
    )

    expect(screen.getByRole('button', { name: '拒绝' })).toBeTruthy()
    expect(screen.getByRole('button', { name: '批准' })).toBeTruthy()
    const sessionAllowBtn = screen.getByRole('button', { name: '本会话始终允许' })
    fireEvent.click(sessionAllowBtn)

    await waitFor(() => expect(resolveSpy).toHaveBeenCalledExactlyOnceWith(seat.id, 'appr-1', 'acceptForSession'))
    expect(decide).toHaveBeenCalledExactlyOnceWith(seat.id, 'appr-1', 'acceptForSession')
  })

  it('triggers forkSeat and confirmed revertSeat actions on completed turns in Chat', async () => {
    stubPluginsFetch()
    const forkedSeat = { ...seat, id: 'seat-forked', title: 'First seat (分支)' }
    const forkedGroup = { ...group, id: 'group-forked', kind: 'single' as const, title: forkedSeat.title }
    const forkSeat = vi.fn<WorkbenchApi['forkSeat']>(async () => ({ group: forkedGroup, seat: forkedSeat }))
    const revertSeat = vi.fn<WorkbenchApi['revertSeat']>(async () => ({ seat, revertedCount: 1 }))
    const workbench = makeWorkbench({ forkSeat, revertSeat })

    const transcript = {
      ...emptyTranscript,
      ready: true,
      items: [
        item('请帮我重构移动逻辑', { itemId: 'u-1', kind: 'userMessage', turnId: 'turn-1', seq: 1 }),
        item('已完成重构。', { itemId: 'a-1', kind: 'assistantMessage', turnId: 'turn-1', seq: 2 }),
        item('再加一个跳跃功能', { itemId: 'u-2', kind: 'userMessage', turnId: 'turn-2', seq: 3 }),
        item('已添加跳跃功能。', { itemId: 'a-2', kind: 'assistantMessage', turnId: 'turn-2', seq: 4 }),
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

    // Fork from turn-1
    const forkButtons = screen.getAllByRole('button', { name: '分支新会话' })
    expect(forkButtons).toHaveLength(2)
    fireEvent.click(forkButtons[0])
    await waitFor(() => expect(forkSeat).toHaveBeenCalledExactlyOnceWith(seat.id, { upToTurnId: 'turn-1' }))
    expect(workbench.store.getState().seatId).toBe(forkedSeat.id)

    // Revert turn-2 requires inline confirmation first
    const revertButtons = screen.getAllByRole('button', { name: '回退到此轮前' })
    fireEvent.click(revertButtons[1])
    expect(screen.getByText('确认回退到此轮前？')).toBeTruthy()
    expect(revertSeat).not.toHaveBeenCalled()

    // Cancel first
    fireEvent.click(screen.getByRole('button', { name: '取消' }))
    expect(screen.queryByText('确认回退到此轮前？')).toBeNull()

    // Confirm revert
    fireEvent.click(screen.getAllByRole('button', { name: '回退到此轮前' })[1])
    fireEvent.click(screen.getByRole('button', { name: '确认回退' }))
    await waitFor(() => expect(revertSeat).toHaveBeenCalledExactlyOnceWith(seat.id, { turnId: 'turn-2', restoreGitCheckpoint: true }))
    expect(workbench.store.getState().transcripts[seat.id].items.map((entry) => entry.turnId)).toEqual(['turn-1', 'turn-1'])
  })

  it('falls back to createGroup when forkSeat is undefined on partial mock api', async () => {
    const forkedSeat = { ...seat, id: 'seat-fallback', title: 'First seat (分支)' }
    const forkedGroup = { ...group, id: 'group-fallback', kind: 'single' as const, title: forkedSeat.title }
    const createGroup = vi.fn<WorkbenchApi['createGroup']>(async () => ({ group: forkedGroup, seat: forkedSeat }))
    const partialApi = { ...createApi('test'), createGroup, forkSeat: undefined } as unknown as WorkbenchApi
    const workbench = createWorkbench(partialApi, () => 'ws://127.0.0.1')
    workbench.store.setState({ ...bootstrap, workspaceId: workspace.id, seatId: seat.id, bootstrapReady: true, connection: 'online' })

    const res = await workbench.forkSeat(seat.id, { upToTurnId: 'turn-1' })
    expect(createGroup).toHaveBeenCalledTimes(1)
    expect(res.seat.id).toBe(forkedSeat.id)
    expect(workbench.store.getState().seatId).toBe(forkedSeat.id)
  })

  it('renders Shadow Patches panel in Inspector changes tab with diff preview, apply, and discard', async () => {
    stubPluginsFetch()
    const patches: WorkbenchShadowPatch[] = [
      {
        patchId: 'patch-1',
        workspaceId: workspace.id,
        seatId: seat.id,
        title: '优化角色移动阻尼',
        unifiedDiff: '--- a/Move.cs\n+++ b/Move.cs\n@@ -1,2 +1,2 @@\n-speed = 5;\n+speed = 8;',
        targetFiles: ['Assets/Scripts/Move.cs'],
        status: 'pending',
        createdAtUtc: timestamp,
      },
      {
        patchId: 'patch-2',
        workspaceId: workspace.id,
        seatId: seat.id,
        title: '清理临时日志',
        unifiedDiff: '--- a/Log.cs\n+++ b/Log.cs\n-Debug.Log("x");',
        targetFiles: ['Assets/Scripts/Log.cs'],
        status: 'pending',
        createdAtUtc: timestamp,
      },
    ]

    const listShadowPatches = vi.fn<WorkbenchApi['listShadowPatches']>(async () => ({ patches }))
    const applyShadowPatch = vi.fn<WorkbenchApi['applyShadowPatch']>(async (_wsId, patchId) => ({
      patch: { ...patches[0], patchId, status: 'applied', appliedAtUtc: timestamp },
    }))
    const deleteShadowPatch = vi.fn<WorkbenchApi['deleteShadowPatch']>(async () => {})
    const gitStatus = vi.fn<WorkbenchApi['gitStatus']>(async () => ({
      workspaceId: workspace.id,
      rootPath: workspace.rootPath,
      isGitRepository: true,
      branch: 'main',
      headSha: 'abc12345',
      isEmptyRepo: false,
      fileList: [],
    }))

    const workbench = makeWorkbench({ listShadowPatches, applyShadowPatch, deleteShadowPatch, gitStatus })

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

    const region = await screen.findByRole('region', { name: '暂存补丁 (Shadow Patches)' })
    expect(within(region).getByText(/无需创建或维护分散的 Git Worktree/)).toBeTruthy()
    await waitFor(() => expect(within(region).getByText('优化角色移动阻尼')).toBeTruthy())

    // Expand diff preview
    const previewBtns = within(region).getAllByRole('button', { name: '预览 Diff' })
    fireEvent.click(previewBtns[0])
    expect(within(region).getByText(/\+speed = 8;/)).toBeTruthy()

    // Apply first patch
    const applyBtns = within(region).getAllByRole('button', { name: '应用到主工作区' })
    fireEvent.click(applyBtns[0])
    await waitFor(() => expect(applyShadowPatch).toHaveBeenCalledExactlyOnceWith(workspace.id, 'patch-1'))
    await waitFor(() => expect(within(region).queryByText('优化角色移动阻尼')).toBeNull())

    // Discard remaining patch
    fireEvent.click(within(region).getByRole('button', { name: '丢弃' }))
    await waitFor(() => expect(deleteShadowPatch).toHaveBeenCalledExactlyOnceWith(workspace.id, 'patch-2'))
    await waitFor(() => expect(within(region).queryByText('清理临时日志')).toBeNull())
  })

  it('allows adding, removing, and saving tool permission rules in SettingsView', async () => {
    stubPluginsFetch()
    const initialRules: WorkbenchToolPermissionRule[] = [
      {
        ruleId: 'rule-1',
        operationPattern: 'file.read',
        resourcePattern: 'Assets/**',
        decision: 'allow',
        scope: 'global',
      },
    ]
    const listPermissionRules = vi.fn<WorkbenchApi['listPermissionRules']>(async () => ({ rules: initialRules }))
    const savePermissionRules = vi.fn<WorkbenchApi['savePermissionRules']>(async (rules) => ({ rules }))
    const workbench = makeWorkbench({ listPermissionRules, savePermissionRules })

    render(
      <ContextMenuProvider>
        <PluginHostProvider online workspaceId={workspace.id}>
          <SettingsView workbench={workbench} theme="dark" close={() => {}} />
        </PluginHostProvider>
      </ContextMenuProvider>,
    )

    const rulesGroup = await screen.findByRole('group', { name: '工具权限规则' })
    await waitFor(() => expect(within(rulesGroup).getByDisplayValue('file.read')).toBeTruthy())

    // Add a new rule
    fireEvent.change(within(rulesGroup).getByLabelText('操作模式'), { target: { value: 'bash' } })
    fireEvent.change(within(rulesGroup).getByLabelText('资源模式'), { target: { value: 'rm *' } })
    fireEvent.change(within(rulesGroup).getByLabelText('权限决策'), { target: { value: 'deny' } })
    fireEvent.click(within(rulesGroup).getByRole('button', { name: '添加规则' }))

    expect(within(rulesGroup).getByDisplayValue('bash')).toBeTruthy()

    // Remove the initial rule
    fireEvent.click(within(rulesGroup).getByRole('button', { name: '删除规则 file.read' }))
    expect(within(rulesGroup).queryByDisplayValue('file.read')).toBeNull()

    // Save rules
    fireEvent.click(within(rulesGroup).getByRole('button', { name: '保存权限规则' }))
    await waitFor(() => expect(savePermissionRules).toHaveBeenCalledTimes(1))
    expect(savePermissionRules.mock.calls[0][0]).toEqual([
      expect.objectContaining({
        operationPattern: 'bash',
        resourcePattern: 'rm *',
        decision: 'deny',
        scope: 'global',
      }),
    ])
    expect(await within(rulesGroup).findByText('已保存工具权限规则')).toBeTruthy()
  })

  it('renders queued Inbox items when seat is running and supports enqueue & cancel', async () => {
    stubPluginsFetch()
    const runningSeat = { ...seat, running: true, activeTurnId: 'turn-running' }
    const existingItem: WorkbenchSessionInboxItem = {
      inboxId: 'inbox-1',
      seatId: runningSeat.id,
      clientRequestId: 'req-1',
      prompt: '稍后顺便跑一下单元测试',
      mode: 'queue',
      status: 'queued',
      createdAtUtc: timestamp,
    }
    const addedItem: WorkbenchSessionInboxItem = {
      inboxId: 'inbox-2',
      seatId: runningSeat.id,
      clientRequestId: 'req-2',
      prompt: '检查一下编译警告',
      mode: 'steer',
      status: 'queued',
      createdAtUtc: timestamp,
    }

    const listInbox = vi.fn<WorkbenchApi['listInbox']>(async () => ({ items: [existingItem] }))
    const enqueueInbox = vi.fn<WorkbenchApi['enqueueInbox']>(async () => ({
      item: addedItem,
      items: [existingItem, addedItem],
    }))
    const removeInbox = vi.fn<WorkbenchApi['removeInbox']>(async () => {})
    const workbench = makeWorkbench({ listInbox, enqueueInbox, removeInbox })
    workbench.store.setState({ seats: [runningSeat] })

    render(
      <ContextMenuProvider>
        <PluginHostProvider online workspaceId={workspace.id}>
          <Chat
            workbench={workbench}
            seat={runningSeat}
            title={runningSeat.title}
            target={target}
            transcript={{ ...emptyTranscript, ready: true, items: [] }}
            online
            collapseSteps={false}
            typewriter={false}
            defaultPermissionMode="ask"
          />
        </PluginHostProvider>
      </ContextMenuProvider>,
    )

    const inboxRegion = await screen.findByRole('region', { name: '后台 Inbox 队列' })
    expect(within(inboxRegion).getByText('稍后顺便跑一下单元测试')).toBeTruthy()

    // Enqueue a new prompt via 加入后台 Inbox
    const composer = screen.getByRole('textbox', { name: '消息内容' })
    fireEvent.change(composer, { target: { value: '检查一下编译警告' } })
    fireEvent.click(screen.getByRole('button', { name: '加入后台 Inbox' }))

    await waitFor(() => expect(enqueueInbox).toHaveBeenCalledWith(runningSeat.id, expect.objectContaining({
      prompt: '检查一下编译警告',
    })))
    expect(await within(inboxRegion).findByText('检查一下编译警告')).toBeTruthy()

    // Cancel first inbox item
    const cancelButtons = within(inboxRegion).getAllByRole('button', { name: '取消' })
    fireEvent.click(cancelButtons[0])
    await waitFor(() => expect(removeInbox).toHaveBeenCalledExactlyOnceWith(runningSeat.id, 'inbox-1'))
    await waitFor(() => expect(within(inboxRegion).queryByText('稍后顺便跑一下单元测试')).toBeNull())
  })

  it('sends Stage 30 API requests to expected routes and HTTP methods', async () => {
    const fetchMock = vi.fn<typeof fetch>().mockImplementation(async () => Response.json({}))
    vi.stubGlobal('fetch', fetchMock)
    const api = createApi('test')

    await api.listPermissionRules()
    await api.savePermissionRules([])
    await api.listInbox('seat 1')
    await api.enqueueInbox('seat 1', { clientRequestId: 'r1', prompt: 'hi', mode: 'queue' })
    await api.removeInbox('seat 1', 'inb/1')
    await api.forkSeat('seat 1', { upToTurnId: 't1', title: 'forked' })
    await api.revertSeat('seat 1', { turnId: 't1', restoreGitCheckpoint: true })
    await api.listShadowPatches('ws 1')
    await api.createShadowPatch('ws 1', { seatId: 'seat 1', title: 'p1', unifiedDiff: 'diff' })
    await api.applyShadowPatch('ws 1', 'p1')
    await api.deleteShadowPatch('ws 1', 'p1')

    expect(fetchMock.mock.calls.map(([url, init]) => [url, init?.method])).toEqual([
      ['/api/v1/permissions/rules', 'GET'],
      ['/api/v1/permissions/rules', 'PUT'],
      ['/api/v1/seats/seat%201/inbox', 'GET'],
      ['/api/v1/seats/seat%201/inbox', 'POST'],
      ['/api/v1/seats/seat%201/inbox/inb%2F1', 'DELETE'],
      ['/api/v1/seats/seat%201/fork', 'POST'],
      ['/api/v1/seats/seat%201/revert', 'POST'],
      ['/api/v1/workspaces/ws%201/patches', 'GET'],
      ['/api/v1/workspaces/ws%201/patches', 'POST'],
      ['/api/v1/workspaces/ws%201/patches/p1/apply', 'POST'],
      ['/api/v1/workspaces/ws%201/patches/p1', 'DELETE'],
    ])
  })
})
