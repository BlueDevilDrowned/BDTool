// @vitest-environment jsdom

import { afterAll, afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { Chat } from './components/Chat'
import { ContextMenuProvider } from './components/ContextMenu'
import { ContextMeter } from './components/ContextMeter'
import { HomeComposer } from './components/HomeComposer'
import Inspector from './components/Inspector'
import { Sidebar } from './components/Sidebar'
import { createApi } from './lib/api'
import { defaultShortcuts } from './lib/preferences'
import { PluginHostProvider } from './plugins/pluginRegistry'
import { emptyTranscript } from './store/transcript'
import { createWorkbench } from './store/workbenchStore'
import { bootstrap, item, otherSeat, seat, target, timestamp, workspace } from './test/fixtures'
import type { WorkbenchApi } from './lib/api'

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

function stubPluginsFetch(formationEnabled = true) {
  const plugins = [
    {
      manifest: {
        id: 'bdtool.formation',
        name: '多 Agent 协作编队',
        version: '1.0.0',
        description: '编队调度',
        author: 'BDTool',
        category: 'collaboration',
        coreRequired: false,
        defaultEnabled: true,
        icon: 'network',
        permissions: ['workspace.read', 'sessions.orchestrate', 'ui.slot'],
        slots: ['sidebar.nav', 'modals', 'contextMenu.contributions'],
        sourceKind: 'builtin',
      },
      enabled: formationEnabled,
      globalEnabled: formationEnabled,
      workspaceOverrides: {},
      settings: {},
      health: { healthy: true, message: '已就绪', checkedAtUtc: timestamp },
    },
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
        slots: ['inspector.tabs', 'contextMenu.contributions'],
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

describe('Stage 29 Workbench Enhancements', () => {
  it('supports slash prompt templates with keyboard navigation in Chat and HomeComposer', () => {
    stubPluginsFetch(true)
    const send = vi.fn<WorkbenchApi['send']>()
    const workbench = makeWorkbench({ send })

    const view = render(
      <ContextMenuProvider>
        <PluginHostProvider online workspaceId={workspace.id}>
          <Chat
            workbench={workbench}
            seat={seat}
            title={seat.title}
            target={target}
            transcript={{ ...emptyTranscript, ready: true }}
            online
            collapseSteps={false}
            typewriter={false}
            defaultPermissionMode="ask"
          />
        </PluginHostProvider>
      </ContextMenuProvider>,
    )

    const chatInput = screen.getByRole('textbox', { name: '消息内容' }) as HTMLTextAreaElement
    fireEvent.change(chatInput, { target: { value: '/' } })

    const listbox = screen.getByRole('listbox', { name: '快捷指令模板' })
    const options = within(listbox).getAllByRole('option')
    expect(options).toHaveLength(5)
    expect(options.map((o) => o.textContent)).toEqual([
      expect.stringContaining('/review'),
      expect.stringContaining('/explain'),
      expect.stringContaining('/fix'),
      expect.stringContaining('/unity'),
      expect.stringContaining('/summarize'),
    ])

    // ArrowDown moves selection to /explain, Enter fills prompt without sending
    fireEvent.keyDown(chatInput, { key: 'ArrowDown' })
    expect(options[1].getAttribute('aria-selected')).toBe('true')
    fireEvent.keyDown(chatInput, { key: 'Enter' })

    expect(chatInput.value).toContain('核心原理')
    expect(send).not.toHaveBeenCalled()
    expect(screen.queryByRole('listbox', { name: '快捷指令模板' })).toBeNull()

    // Escape dismisses popup, and space prevents popup from opening
    fireEvent.change(chatInput, { target: { value: '/fix' } })
    expect(screen.getByRole('listbox', { name: '快捷指令模板' })).toBeTruthy()
    fireEvent.keyDown(chatInput, { key: 'Escape' })
    expect(screen.queryByRole('listbox', { name: '快捷指令模板' })).toBeNull()

    fireEvent.change(chatInput, { target: { value: '/review code' } })
    expect(screen.queryByRole('listbox', { name: '快捷指令模板' })).toBeNull()

    // Also verify HomeComposer Tab selection
    view.unmount()
    render(
      <ContextMenuProvider>
        <PluginHostProvider online workspaceId={workspace.id}>
          <HomeComposer
            workbench={workbench}
            workspace={workspace}
            workspaces={[workspace]}
            targets={[target]}
            permissionMode="ask"
            online
            more={() => {}}
          />
        </PluginHostProvider>
      </ContextMenuProvider>,
    )

    const homeInput = screen.getByRole('textbox', { name: '新会话首条消息' }) as HTMLTextAreaElement
    fireEvent.change(homeInput, { target: { value: '/un' } })
    const homeOptions = within(screen.getByRole('listbox', { name: '快捷指令模板' })).getAllByRole('option')
    expect(homeOptions).toHaveLength(1)
    expect(homeOptions[0].textContent).toContain('/unity')
    fireEvent.keyDown(homeInput, { key: 'Tab' })
    expect(homeInput.value).toContain('Unity 工程状态')
  })

  it('debounces cross-session message search in Sidebar and jumps to selected seat', async () => {
    stubPluginsFetch(true)
    vi.useFakeTimers()
    const searchMessages = vi.fn<WorkbenchApi['searchMessages']>(async (q) => ({
      query: q,
      results: [
        {
          workspaceId: workspace.id,
          workspaceName: workspace.name,
          seatId: otherSeat.id,
          seatTitle: otherSeat.title,
          itemId: 'msg-99',
          kind: 'assistantMessage',
          snippet: '在 Shader 管线中检测到 ShaderVariant 缓存命中',
          updatedAt: timestamp,
        },
      ],
    }))
    const workbench = makeWorkbench({ searchMessages })

    render(
      <ContextMenuProvider>
        <PluginHostProvider online workspaceId={workspace.id}>
          <Sidebar
            workbench={workbench}
            visible
            width={260}
            hide={() => {}}
            modal={null}
            setModal={() => {}}
            theme="dark"
            toggleTheme={() => {}}
            openSettings={() => {}}
            addWorkspace={() => {}}
            pickingFolder={false}
            shortcuts={defaultShortcuts}
          />
        </PluginHostProvider>
      </ContextMenuProvider>,
    )

    const searchInput = screen.getByRole('searchbox', { name: '搜索项目与会话' })
    fireEvent.change(searchInput, { target: { value: 'Shader' } })

    expect(searchMessages).not.toHaveBeenCalled()
    await act(async () => {
      await vi.advanceTimersByTimeAsync(250)
    })
    expect(searchMessages).toHaveBeenCalledExactlyOnceWith('Shader', 12)

    const matchSection = screen.getByLabelText('对话内容匹配')
    expect(within(matchSection).getByText(otherSeat.title)).toBeTruthy()
    expect(within(matchSection).getByText(/ShaderVariant 缓存命中/)).toBeTruthy()

    fireEvent.click(within(matchSection).getByRole('button'))
    expect(workbench.store.getState().seatId).toBe(otherSeat.id)
  })

  it('exports session transcript as Markdown and triggers ContextMeter compaction', async () => {
    stubPluginsFetch(true)
    const compactSeat = vi.fn<WorkbenchApi['compactSeat']>(async (id) => ({
      seatId: id,
      compactedCount: 6,
      summary: '已保留最近 4 轮',
    }))
    const workbench = makeWorkbench({ compactSeat })
    workbench.store.setState({
      transcripts: {
        [seat.id]: {
          ...emptyTranscript,
          ready: true,
          contextUsage: { usedTokens: 52000, windowTokens: 128000, usedPercentage: 40.6 },
          items: [
            item('请帮我排查编译报错', { itemId: 'u1', kind: 'userMessage' }),
            item('已定位到缺失引用，请检查 Assembly Definition。', { itemId: 'a1', kind: 'assistantMessage' }),
          ],
        },
      },
    })

    let exportedBlob: Blob | undefined
    const createObjectURL = vi.fn((blob: Blob) => {
      exportedBlob = blob
      return 'blob:session-md'
    })
    const revokeObjectURL = vi.fn()
    vi.stubGlobal('URL', Object.assign(URL, { createObjectURL, revokeObjectURL }))
    const anchorClick = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => {})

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
          <ContextMeter workbench={workbench} seat={seat} active />
        </PluginHostProvider>
      </ContextMenuProvider>,
    )

    // Switch to 会话 tab & export Markdown
    fireEvent.click(screen.getByRole('tab', { name: '会话' }))
    fireEvent.click(screen.getByRole('button', { name: '导出 Markdown' }))

    expect(createObjectURL).toHaveBeenCalledTimes(1)
    expect(anchorClick).toHaveBeenCalledTimes(1)
    expect(exportedBlob).toBeInstanceOf(Blob)
    const markdownText = await new Promise<string>((resolve, reject) => {
      const reader = new FileReader()
      reader.onload = () => resolve(String(reader.result ?? ''))
      reader.onerror = () => reject(reader.error)
      reader.readAsText(exportedBlob!)
    })
    expect(markdownText).toContain(`# ${seat.title}`)
    expect(markdownText).toContain('请帮我排查编译报错')
    expect(markdownText).toContain('已定位到缺失引用，请检查 Assembly Definition。')

    // Expand ContextMeter & trigger compaction
    const meterToggle = screen.getAllByRole('button', { name: '上下文明细' })[0]
    fireEvent.click(meterToggle)
    const compactBtn = screen.getByRole('button', { name: '压缩上下文' })
    fireEvent.click(compactBtn)

    await waitFor(() => expect(compactSeat).toHaveBeenCalledExactlyOnceWith(seat.id))
    expect(await screen.findByText(/已压缩 6 条消息/)).toBeTruthy()
  })

  it('hides 子智能体 tab and 拉编队 button when bdtool.formation plugin is disabled', async () => {
    stubPluginsFetch(false)
    const workbench = makeWorkbench()

    render(
      <ContextMenuProvider>
        <PluginHostProvider online workspaceId={workspace.id}>
          <Sidebar
            workbench={workbench}
            visible
            width={260}
            hide={() => {}}
            modal={null}
            setModal={() => {}}
            theme="dark"
            toggleTheme={() => {}}
            openSettings={() => {}}
            addWorkspace={() => {}}
            pickingFolder={false}
            shortcuts={defaultShortcuts}
          />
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

    await waitFor(() => expect(screen.queryByRole('button', { name: '拉编队' })).toBeNull())
    expect(screen.queryByRole('tab', { name: '子智能体' })).toBeNull()

    // When attentionTotal > 0, 子智能体 tab stays visible even if formation is disabled
    act(() => {
      workbench.store.setState({ backgroundAttentionSeats: { [otherSeat.id]: 1 } })
    })
    expect(screen.getByRole('tab', { name: /子智能体/ })).toBeTruthy()
  })

  it('renders 重新生成 on completed assistantMessage when idle & online and resends preceding userMessage', async () => {
    stubPluginsFetch(true)
    const send = vi.fn<WorkbenchApi['send']>(async (_seatId, req) => ({
      receipt: {
        clientRequestId: req.clientRequestId,
        seatId: seat.id,
        turnId: 'turn-2',
        state: 'accepted',
        errorMessage: '',
        seq: 10,
        updatedAt: timestamp,
      },
      seat,
    }))
    const workbench = makeWorkbench({ send })
    const transcript = {
      ...emptyTranscript,
      ready: true,
      items: [
        item('解释一下 GC Alloc 优化技巧', { itemId: 'u-1', kind: 'userMessage', turnId: 'turn-1', seq: 1 }),
        item('可以使用对象池与 Struct 减少堆分配。', { itemId: 'a-1', kind: 'assistantMessage', turnId: 'turn-1', seq: 2 }),
      ],
    }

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

    const regenBtn = screen.getByRole('button', { name: '重新生成' })
    fireEvent.click(regenBtn)

    await waitFor(() => expect(send).toHaveBeenCalledWith(seat.id, expect.objectContaining({
      prompt: '解释一下 GC Alloc 优化技巧',
    })))
  })

  it('calls searchMessages and compactSeat API endpoints with expected paths and methods', async () => {
    const fetchMock = vi.fn<typeof fetch>().mockImplementation(async () => Response.json({}))
    vi.stubGlobal('fetch', fetchMock)
    const api = createApi('test')

    await api.searchMessages('hello world', 12)
    await api.compactSeat('seat one')

    expect(fetchMock.mock.calls.map(([url, init]) => [url, init?.method])).toEqual([
      ['/api/v1/search?q=hello+world&limit=12', 'GET'],
      ['/api/v1/seats/seat%20one/compact', 'POST'],
    ])
  })
})
