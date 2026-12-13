// @vitest-environment jsdom

import { afterAll, afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { App } from './App'
import { ActivityArtifactsPanel } from './components/ActivityArtifactsPanel'
import { Chat } from './components/Chat'
import { ContextMenuProvider } from './components/ContextMenu'
import { HomeComposer } from './components/HomeComposer'
import Inspector from './components/Inspector'
import { ModelProfilesSettings } from './components/ModelProfilesSettings'
import SettingsView from './components/SettingsView'
import { Sidebar } from './components/Sidebar'
import { AgentMark } from './components/ui'
import { createApi } from './lib/api'
import { defaultShortcuts } from './lib/preferences'
import { PluginHostProvider } from './plugins/pluginRegistry'
import { emptyTranscript } from './store/transcript'
import { createWorkbench } from './store/workbenchStore'
import { bootstrap, event, item, seat, target, timestamp, workspace } from './test/fixtures'
import { TestSocket } from './test/TestSocket'
import type { WorkbenchApi } from './lib/api'
import type { WorkbenchAgentTarget, WorkbenchFormationProposal } from './types/workbench'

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

function stubPluginsFetch(overrides?: {
  onUpdateModels?: (body: unknown) => void
  unityStatusData?: Record<string, unknown>
  unityConsoleData?: Record<string, unknown>
  activityData?: Record<string, unknown>
}) {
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
    {
      manifest: {
        id: 'bdtool.unity',
        name: 'Unity 工程与操作套件',
        version: '1.0.0',
        description: 'Unity',
        author: 'BDTool',
        category: 'engine',
        coreRequired: false,
        defaultEnabled: true,
        icon: 'cpu',
        permissions: ['workspace.read', 'workspace.write', 'unity.editor', 'operations.execute', 'ui.slot'],
        slots: ['header.pills', 'inspector.tabs'],
        sourceKind: 'builtin',
      },
      enabled: true,
      globalEnabled: true,
      workspaceOverrides: {},
      settings: {},
      health: { healthy: true, message: '已就绪', checkedAtUtc: timestamp },
    },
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
        slots: ['sidebar.nav', 'modals'],
        sourceKind: 'builtin',
      },
      enabled: true,
      globalEnabled: true,
      workspaceOverrides: {},
      settings: {},
      health: { healthy: true, message: '已就绪', checkedAtUtc: timestamp },
    },
  ]

  let currentLimits: Record<string, number> = { 'gpt-5.2': 128000, 'gpt-5-mini': 200000 }

  return vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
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
    if (url.includes('/api/v1/bdtool/profiles/prof-1/models') && init?.method === 'PUT') {
      const payload = JSON.parse(String(init.body ?? '{}')) as {
        enabledModels?: string[]
        discoveredModels?: string[]
        modelContextLimits?: Record<string, number>
      }
      overrides?.onUpdateModels?.(payload)
      if (payload.modelContextLimits) {
        currentLimits = payload.modelContextLimits
      }
      const updated = {
        id: 'prof-1',
        displayName: 'OpenAI Main',
        providerKind: 'openAiCompatible',
        baseUrl: 'https://api.openai.com/v1',
        modelId: 'gpt-5.2',
        reasoningEffort: 'medium',
        customCliCommand: '',
        customCliArgs: '',
        extraHeadersJson: '{}',
        systemPrompt: '',
        hasApiKey: true,
        maskedApiKey: 'sk-ab...yz',
        enabledModels: payload.enabledModels ?? ['gpt-5.2', 'gpt-5-mini'],
        enabledModelsConfigured: true,
        discoveredModels: payload.discoveredModels ?? ['gpt-5.2', 'gpt-5-mini'],
        modelContextLimits: currentLimits,
        isActive: true,
        createdAtUtc: timestamp,
        updatedAtUtc: timestamp,
      }
      return new Response(JSON.stringify({ activeProfileId: 'prof-1', profile: updated, profiles: [updated] }), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      })
    }
    if (url.includes('/api/v1/bdtool/profiles')) {
      return new Response(JSON.stringify({
        activeProfileId: 'prof-1',
        profiles: [
          {
            id: 'prof-1',
            displayName: 'OpenAI Main',
            providerKind: 'openAiCompatible',
            baseUrl: 'https://api.openai.com/v1',
            modelId: 'gpt-5.2',
            reasoningEffort: 'medium',
            customCliCommand: '',
            customCliArgs: '',
            extraHeadersJson: '{}',
            systemPrompt: '',
            hasApiKey: true,
            maskedApiKey: 'sk-ab...yz',
            enabledModels: ['gpt-5.2', 'gpt-5-mini'],
            discoveredModels: ['gpt-5.2', 'gpt-5-mini'],
            modelContextLimits: currentLimits,
            isActive: true,
            createdAtUtc: timestamp,
            updatedAtUtc: timestamp,
          },
        ],
      }), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }
    if (url.includes('/api/v1/bdtool/unity/status')) {
      return new Response(JSON.stringify(overrides?.unityStatusData ?? {
        projectPath: workspace.rootPath,
        activeProviderId: 'akio',
        snapshot: { editor: { connected: true, status: 'connected', unityVersion: '6000.6.0f1', isPlaying: false } },
        consoleStatus: { errors: 0, warnings: 0, logs: 1, compilationFailed: false, compiling: false },
        discover: { currentProjectUnityVersion: '6000.6.0f1', runningEditors: [] },
        packages: { plugins: [{ packageName: 'com.bdtool.ai-core', role: 'core', installed: true, declaredReference: 'file:...', localSourceAvailable: true }] },
        projectSettings: { companyName: 'BD', productName: 'Game', bundleVersion: '1.0', applicationIdentifier: 'com.bd.game', scriptingDefineSymbols: '', runInBackground: true },
      }), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }
    if (url.includes('/api/v1/bdtool/unity/console')) {
      return new Response(JSON.stringify(overrides?.unityConsoleData ?? {
        available: true,
        providerId: 'akio',
        consoleStatus: { errors: 1, warnings: 0, logs: 0, compilationFailed: true, compiling: false },
        compilationFailed: true,
        compiling: false,
        entries: [
          {
            sequence: 1,
            timestampUtc: timestamp,
            level: 'error',
            severity: 'error',
            logType: 'Error',
            message: 'NullReferenceException at Player.cs:42',
            file: 'Assets/Scripts/Player.cs',
            line: 42,
            column: 9,
            errorCode: 'CS0103',
            hasStackTrace: false,
          },
        ],
      }), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }
    if (url.includes('/api/v1/bdtool/activity')) {
      return new Response(JSON.stringify(overrides?.activityData ?? {
        summaries: [
          {
            activityId: 'act-human-1',
            startedAt: timestamp,
            source: 'agent',
            operationId: 'unity.scene.inspect',
            humanSummary: '检查 MainScene 场景层级与灯光配置',
            providerId: 'akio',
            status: 'completed',
            durationMilliseconds: 185,
            errorCode: '',
            hasArtifacts: false,
          },
        ],
        detail: { rawField: 'raw-json-secret', traceCount: 3 },
      }), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }
    if (url.includes('/api/v1/bdtool/artifacts')) {
      return new Response(JSON.stringify({ totalCount: 0, items: [] }), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }
    return new Response(JSON.stringify({}), { status: 200, headers: { 'Content-Type': 'application/json' } })
  }))
}

const opencodeTarget: WorkbenchAgentTarget = {
  ...target,
  key: 'opencode:default',
  provider: 'opencode',
  instanceId: 'default',
  displayName: 'OpenCode CLI',
  badge: 'OC',
  colorHex: '#14b8a6',
  availability: 'ready',
  capabilities: {
    ...target.capabilities,
    supportsNativeCompaction: true,
  },
}

const directTarget: WorkbenchAgentTarget = {
  ...target,
  key: 'dsh:direct-model',
  provider: 'dsh',
  instanceId: 'direct-model',
  displayName: 'Direct Model API',
  availability: 'ready',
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

describe('Stage 32 UI/UX Upgrades', () => {
  it('prioritizes opencode as default target over direct-model and renders OC badge', () => {
    stubPluginsFetch()
    const targets = [target, directTarget, opencodeTarget]
    const workbench = makeWorkbench()
    workbench.store.setState({ targets, seats: [], groups: [], seatId: '' })

    const { container, unmount } = render(
      <ContextMenuProvider>
        <PluginHostProvider online workspaceId={workspace.id}>
          <AgentMark provider="opencode" />
          <HomeComposer
            workbench={workbench}
            workspace={workspace}
            workspaces={[workspace]}
            targets={targets}
            permissionMode="auto"
            online
            more={() => {}}
          />
        </PluginHostProvider>
      </ContextMenuProvider>,
    )

    const mark = container.querySelector('.agent-mark[data-provider="opencode"]')
    expect(mark).toBeTruthy()
    expect(mark?.textContent).toBe('OC')
    expect((screen.getByRole('combobox', { name: '新会话 Agent' }) as HTMLSelectElement).value).toBe('opencode:default')

    unmount()

    // Sidebar NewSession dialog also prioritizes opencode when ready
    render(
      <ContextMenuProvider>
        <PluginHostProvider online workspaceId={workspace.id}>
          <Sidebar
            workbench={workbench}
            visible
            width={260}
            hide={() => {}}
            modal={{ type: 'session' }}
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
    expect(screen.getByRole('dialog', { name: '新建会话' })).toBeTruthy()
    expect((screen.getByRole('combobox', { name: 'Agent' }) as HTMLSelectElement).value).toBe('opencode:default')

    cleanup()
    const fallbackTargets = [target, directTarget, { ...opencodeTarget, availability: 'offline' as const }]
    workbench.store.setState({ targets: fallbackTargets })
    render(
      <ContextMenuProvider>
        <PluginHostProvider online workspaceId={workspace.id}>
          <HomeComposer
            workbench={workbench}
            workspace={workspace}
            workspaces={[workspace]}
            targets={fallbackTargets}
            permissionMode="auto"
            online
            more={() => {}}
          />
        </PluginHostProvider>
      </ContextMenuProvider>,
    )
    expect((screen.getByRole('combobox', { name: '新会话 Agent' }) as HTMLSelectElement).value).toBe('dsh:direct-model')
  })

  it('sends the model selected in an existing OpenCode chat with the next prompt', () => {
    stubPluginsFetch()
    const models = ['provider/first', 'provider/second']
    const ocTarget = { ...opencodeTarget, defaultModel: models[0], modelList: models }
    const ocSeat = { ...seat, provider: ocTarget.provider, instanceId: ocTarget.instanceId, model: models[0] }
    const workbench = makeWorkbench()
    workbench.store.setState({ targets: [ocTarget], seats: [ocSeat] })
    const submit = vi.spyOn(workbench.outgoing, 'submit').mockImplementation(() => {})
    render(<App workbench={workbench} />)

    fireEvent.change(screen.getByRole('combobox', { name: '模型' }), { target: { value: models[1] } })
    fireEvent.change(screen.getByRole('textbox', { name: '消息内容' }), { target: { value: '继续' } })
    fireEvent.click(screen.getByRole('button', { name: '发送' }))
    expect(submit).toHaveBeenCalledWith(ocSeat.id, expect.objectContaining({ prompt: '继续', model: models[1] }), expect.any(Boolean))

    act(() => workbench.store.setState({ targets: [{ ...ocTarget, modelList: [], capabilities: { ...ocTarget.capabilities, supportsModelSelection: false } }] }))
    expect(screen.queryByRole('combobox', { name: '模型' })).toBeNull()
    expect(screen.getByText(/无可选模型/).title).toContain('opencode models')
  })

  it('renders top-right floating popover with ContextMeter (costUsd, contextLimitSource) and SessionInfo', async () => {
    stubPluginsFetch()
    const ocSeat = { ...seat, provider: 'opencode' as const, instanceId: 'default', model: 'claude-sonnet-4-5' }
    const workbench = makeWorkbench()
    workbench.store.setState({
      seats: [ocSeat],
      targets: [opencodeTarget],
      seatId: ocSeat.id,
      transcripts: {
        [ocSeat.id]: {
          ...emptyTranscript,
          ready: true,
          contextUsage: {
            usedTokens: 64000,
            windowTokens: 200000,
            usedPercentage: 32,
            costUsd: 0.0425,
            contextLimitSource: 'opencode',
            supportsNativeCompaction: true,
          },
          items: [
            item('你好', { itemId: 'u1', kind: 'userMessage', turnId: 't1', seq: 1 }),
            item('已收到。', { itemId: 'a1', kind: 'assistantMessage', turnId: 't1', seq: 2 }),
          ],
        },
      },
    })

    render(<App workbench={workbench} />)

    const pill = screen.getByRole('button', { name: '会话与上下文' })
    const toolsBar = pill.closest('.workspace-tools')
    expect(toolsBar).toBeTruthy()
    expect(toolsBar?.lastElementChild?.classList.contains('conversation-workers')).toBe(true)
    expect(pill.textContent).toContain('32%')
    expect(pill.textContent).toContain('$0.04')
    expect(pill.textContent).toContain('claude-sonnet-4-5')

    // Popover is closed initially
    expect(screen.queryByRole('region', { name: '会话上下文浮层' })).toBeNull()

    fireEvent.click(pill)
    const popover = within(screen.getByRole('region', { name: '会话上下文浮层' }))
    expect(popover.getByText('64K / 200K tokens')).toBeTruthy()
    expect(popover.getByText('$0.04')).toBeTruthy()
    expect(popover.getByText('OpenCode')).toBeTruthy()
    expect(popover.getByRole('region', { name: '会话信息' })).toBeTruthy()
    expect(popover.getByText(workspace.rootPath)).toBeTruthy()
    expect(popover.getByRole('button', { name: '导出 Markdown' })).toBeTruthy()

    fireEvent.keyDown(window, { key: 'Escape' })
    expect(screen.queryByRole('region', { name: '会话上下文浮层' })).toBeNull()
  })

  it('slims Inspector to 3 core tabs and opens PreviewPanel passively only when previewRequest is set', async () => {
    stubPluginsFetch()
    const previewOutput = vi.fn<WorkbenchApi['previewOutput']>(async () => ({
      path: 'C:/Projects/Fox/Assets/Scripts/Hero.cs',
      url: '',
      kind: 'text',
      content: 'public class Hero {}',
      language: 'cs',
      lineCount: 1,
      sizeBytes: 20,
    }))
    const gitStatus = vi.fn<WorkbenchApi['gitStatus']>(async () => ({
      workspaceId: workspace.id,
      rootPath: workspace.rootPath,
      isGitRepository: true,
      branch: 'main',
      headSha: 'abc1234',
      isEmptyRepo: false,
      fileList: [],
    }))
    const workbench = makeWorkbench({ previewOutput, gitStatus })

    render(<App workbench={workbench} />)

    // Passive PreviewPanel is completely hidden when nothing is being previewed
    expect(screen.queryByRole('complementary', { name: '文件预览抽屉' })).toBeNull()

    // Open Inspector and verify strictly 3 core tabs
    fireEvent.click(screen.getByRole('button', { name: '工作视察与变更' }))
    const inspector = within(await screen.findByRole('complementary', { name: '会话检视' }))
    const tablist = within(inspector.getByRole('tablist', { name: '检视分类' }))
    const tabs = tablist.getAllByRole('tab').map((el) => el.textContent?.replace(/\d+$/, '').trim())
    expect(tabs).toEqual(['变更', 'Unity', '工作视察'])
    expect(inspector.queryByRole('tab', { name: '预览' })).toBeNull()
    expect(inspector.queryByRole('tab', { name: '操作' })).toBeNull()
    expect(inspector.queryByRole('tab', { name: '活动' })).toBeNull()
    expect(inspector.queryByRole('tab', { name: '会话' })).toBeNull()

    // Trigger passive preview via event
    act(() => {
      window.dispatchEvent(new CustomEvent('bdtool:preview-output', {
        detail: { path: 'Assets/Scripts/Hero.cs', line: 1 },
      }))
    })

    const drawer = await screen.findByRole('complementary', { name: '文件预览抽屉' })
    expect(await within(drawer).findByText('Hero.cs')).toBeTruthy()
    expect(previewOutput).toHaveBeenCalledWith(seat.id, { path: 'Assets/Scripts/Hero.cs' })

    // Close preview cleanly via X button
    fireEvent.click(within(drawer).getByRole('button', { name: '关闭预览' }))
    expect(screen.queryByRole('complementary', { name: '文件预览抽屉' })).toBeNull()
  })

  it('auto-refreshes UnityPanel on unityRevision WS event, opens console file preview, sends AI fix, and hides raw activity JSON', async () => {
    vi.stubGlobal('WebSocket', TestSocket)
    let statusCalls = 0
    let consoleCalls = 0
    const fetchMock = vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString()
      if (url.includes('/api/v1/plugins')) {
        return new Response(JSON.stringify({ plugins: [] }), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      if (url.includes('/api/v1/bdtool/unity/status')) {
        statusCalls++
        return new Response(JSON.stringify({
          projectPath: workspace.rootPath,
          activeProviderId: 'akio',
          snapshot: { editor: { connected: true, status: 'connected', unityVersion: '6000.6.0f1', isPlaying: true } },
          consoleStatus: { errors: statusCalls > 1 ? 0 : 1, warnings: 0, logs: 2, compilationFailed: statusCalls === 1, compiling: false },
          discover: { currentProjectUnityVersion: '6000.6.0f1', runningEditors: [] },
          packages: { plugins: [{ packageName: 'com.bdtool.ai-core', role: 'core', installed: true, declaredReference: 'file:...', localSourceAvailable: true }] },
          projectSettings: { companyName: 'BD', productName: 'Game', bundleVersion: '1.0', applicationIdentifier: 'com.bd.game', scriptingDefineSymbols: '', runInBackground: true },
        }), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      if (url.includes('/api/v1/bdtool/unity/console')) {
        consoleCalls++
        return new Response(JSON.stringify({
          available: true,
          providerId: 'akio',
          consoleStatus: { errors: 1, warnings: 0, logs: 0, compilationFailed: true, compiling: false },
          compilationFailed: true,
          compiling: false,
          entries: [
            {
              sequence: 10,
              timestampUtc: timestamp,
              level: 'error',
              severity: 'error',
              logType: 'Error',
              message: 'Assets/Scripts/Player.cs(42,9): error CS0103',
              file: 'Assets/Scripts/Player.cs',
              line: 42,
              column: 9,
              errorCode: 'CS0103',
              hasStackTrace: false,
            },
          ],
        }), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      if (url.includes('/api/v1/bdtool/activity')) {
        return new Response(JSON.stringify({
          summaries: [
            {
              activityId: 'act-human-1',
              startedAt: timestamp,
              source: 'agent',
              operationId: 'unity.scene.inspect',
              humanSummary: '检查 MainScene 场景层级与灯光配置',
              providerId: 'akio',
              status: 'completed',
              durationMilliseconds: 185,
              errorCode: '',
              hasArtifacts: false,
            },
          ],
          detail: { rawField: 'raw-json-secret', traceCount: 3 },
        }), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      if (url.includes('/api/v1/bdtool/artifacts')) {
        return new Response(JSON.stringify({ totalCount: 0, items: [] }), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      return new Response(JSON.stringify({}), { status: 200, headers: { 'Content-Type': 'application/json' } })
    })
    vi.stubGlobal('fetch', fetchMock)

    const send = vi.fn<WorkbenchApi['send']>(async (_seatId, req) => ({
      receipt: {
        clientRequestId: req.clientRequestId,
        seatId: seat.id,
        turnId: 'turn-fix',
        state: 'accepted',
        errorMessage: '',
        seq: 1,
        updatedAt: timestamp,
      },
      seat,
    }))
    const workbench = createWorkbench(
      { ...createApi('test'), bootstrap: async () => bootstrap, send },
      () => 'ws://127.0.0.1/ws/v1',
    )
    workbench.start()
    await waitFor(() => expect(workbench.store.getState().bootstrapReady).toBe(true))
    const socket = TestSocket.connections[0]
    await act(async () => socket.open())

    const previewEvents: Array<{ path?: string; line?: number }> = []
    const onPreview = (e: Event) => previewEvents.push((e as CustomEvent<{ path?: string; line?: number }>).detail)
    window.addEventListener('bdtool:preview-output', onPreview)

    const { rerender } = render(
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

    fireEvent.click(screen.getByRole('tab', { name: 'Unity' }))
    await waitFor(() => expect(screen.getByText(/PlayMode 运行中/)).toBeTruthy())
    await waitFor(() => expect(consoleCalls).toBeGreaterThanOrEqual(1))

    // ProjectSettings & UPM details collapsed by default
    const advancedDetails = screen.getByText('工程设置与包管理').closest('details')
    expect(advancedDetails?.open).toBe(false)

    // Trigger unity.console.updated WS event and verify auto-refresh
    const beforeStatus = statusCalls
    const beforeConsole = consoleCalls
    act(() => {
      socket.receive({ type: 'unity.console.updated', workspaceId: workspace.id })
    })
    await waitFor(() => expect(statusCalls).toBeGreaterThan(beforeStatus))
    await waitFor(() => expect(consoleCalls).toBeGreaterThan(beforeConsole))

    // Click file link in Console to trigger passive Preview
    const fileBtn = await screen.findByRole('button', { name: /Assets\/Scripts\/Player\.cs:42:9/ })
    fireEvent.click(fileBtn)
    expect(previewEvents).toEqual([expect.objectContaining({ path: 'Assets/Scripts/Player.cs', line: 42 })])

    // Click "让 AI 修复" to send to chat
    fireEvent.click(screen.getByRole('button', { name: '让 AI 修复' }))
    await waitFor(() => expect(send).toHaveBeenCalledWith(seat.id, expect.objectContaining({
      prompt: expect.stringContaining('Assets/Scripts/Player.cs:42:9'),
    })))
    window.removeEventListener('bdtool:preview-output', onPreview)

    // Verify human-readable activity summary & collapsed raw JSON
    rerender(
      <ContextMenuProvider>
        <PluginHostProvider online workspaceId={workspace.id}>
          <ActivityArtifactsPanel workspaceId={workspace.id} active />
        </PluginHostProvider>
      </ContextMenuProvider>,
    )
    expect(await screen.findByText('检查 MainScene 场景层级与灯光配置')).toBeTruthy()
    const techDetails = screen.getByText('技术详情 (JSON)').closest('details')
    expect(techDetails?.open).toBe(false)

    workbench.stop()
  })

  it('displays and edits modelContextLimits in ModelProfilesSettings and updates 编队自主决策 in SettingsView', async () => {
    const updateCalls: unknown[] = []
    stubPluginsFetch({
      onUpdateModels: (body) => updateCalls.push(body),
    })
    const savePreferences = vi.fn<WorkbenchApi['savePreferences']>(async (patch) => ({
      ...bootstrap.preferences,
      ...patch,
    }))
    const workbench = makeWorkbench({ savePreferences })

    const { unmount } = render(
      <ContextMenuProvider>
        <PluginHostProvider online workspaceId={workspace.id}>
          <ModelProfilesSettings workspaceId={workspace.id} />
        </PluginHostProvider>
      </ContextMenuProvider>,
    )

    expect(await screen.findByText('gpt-5.2 · OpenAI Main · 128k')).toBeTruthy()
    expect(screen.getByText('gpt-5-mini · OpenAI Main · 200k')).toBeTruthy()

    const limitInput = await screen.findByLabelText('gpt-5.2 上下文上限') as HTMLInputElement
    expect(limitInput.value).toBe('128000')
    fireEvent.change(limitInput, { target: { value: '256000' } })
    fireEvent.click(screen.getByRole('button', { name: '保存 gpt-5.2 上下文上限' }))

    await waitFor(() => expect(updateCalls).toHaveLength(1))
    expect(updateCalls[0]).toEqual(expect.objectContaining({
      modelContextLimits: { 'gpt-5.2': 256000, 'gpt-5-mini': 200000 },
    }))
    expect(await screen.findByText('gpt-5.2 · OpenAI Main · 256k')).toBeTruthy()

    unmount()

    render(
      <ContextMenuProvider>
        <PluginHostProvider online workspaceId={workspace.id}>
          <SettingsView workbench={workbench} theme="dark" close={() => {}} />
        </PluginHostProvider>
      </ContextMenuProvider>,
    )

    expect(screen.queryByRole('group', { name: '工具权限规则' })).toBeNull()
    const policy = screen.getByRole('combobox', { name: '编队自主决策' }) as HTMLSelectElement
    expect(policy.value).toBe('ask')
    fireEvent.change(policy, { target: { value: 'off' } })
    await waitFor(() => expect(savePreferences).toHaveBeenCalledWith({ formationPolicy: 'off' }))
  })

  it('renders AI formationProposal confirmation card in Chat and calls resolveFormationProposal', async () => {
    stubPluginsFetch()
    const proposal: WorkbenchFormationProposal = {
      proposalId: 'prop-1',
      objective: '重构角色状态机并补充单元测试',
      rationale: '涉及多模块改动，建议拆分为执行与审核席位并行推进',
      preset: 'solo-review',
      maxParallel: 2,
      members: [
        { role: 'executor', displayName: '主程执行', provider: 'opencode', model: 'claude-sonnet-4-5', task: '重构 PlayerStateMachine.cs' },
        { role: 'reviewer', displayName: '质量审核', provider: 'codex', model: 'gpt-5.2', task: '核对边界与回归测试' },
      ],
    }
    const resolveFormationProposal = vi.fn<WorkbenchApi['resolveFormationProposal']>(async () => ({
      accepted: true,
      status: 'approved',
    }))
    const workbench = makeWorkbench({ resolveFormationProposal })

    const proposalItem = item('AI 建议组建协作编队', {
      itemId: 'prop-item-1',
      kind: 'formationProposal',
      status: 'pending',
      turnId: 'turn-1',
      seq: 1,
      formationProposal: proposal,
    })

    const { rerender } = render(
      <ContextMenuProvider>
        <PluginHostProvider online workspaceId={workspace.id}>
          <Chat
            workbench={workbench}
            seat={seat}
            title={seat.title}
            target={target}
            transcript={{ ...emptyTranscript, ready: true, items: [proposalItem] }}
            online
            collapseSteps={false}
            typewriter={false}
            defaultPermissionMode="ask"
          />
        </PluginHostProvider>
      </ContextMenuProvider>,
    )

    const card = within(screen.getByRole('article', { name: 'AI 编队提议' }))
    expect(card.getByText('AI 建议组建协作编队')).toBeTruthy()
    expect(card.getByText(/重构角色状态机并补充单元测试/)).toBeTruthy()
    expect(card.getByText('主程执行')).toBeTruthy()
    expect(card.getByText('OC')).toBeTruthy()

    fireEvent.click(card.getByRole('button', { name: '批准并启动编队' }))
    await waitFor(() => expect(resolveFormationProposal).toHaveBeenCalledExactlyOnceWith(seat.id, 'prop-1', { decision: 'approve' }))
    expect(await card.findByText('已批准启动')).toBeTruthy()

    // Also test userInput-wrapped formationProposal rejection path
    const wrappedProposal: WorkbenchFormationProposal = {
      proposalId: 'prop-2',
      objective: '快速修复编译报错',
    }
    const wrappedItem = item('', {
      itemId: 'prop-item-2',
      kind: 'userInput',
      status: 'pending',
      turnId: 'turn-2',
      seq: 2,
      userInput: {
        questions: [],
        followUp: true,
        formationProposal: wrappedProposal,
      },
    })
    rerender(
      <ContextMenuProvider>
        <PluginHostProvider online workspaceId={workspace.id}>
          <Chat
            workbench={workbench}
            seat={seat}
            title={seat.title}
            target={target}
            transcript={{ ...emptyTranscript, ready: true, items: [wrappedItem] }}
            online
            collapseSteps={false}
            typewriter={false}
            defaultPermissionMode="ask"
          />
        </PluginHostProvider>
      </ContextMenuProvider>,
    )

    const secondCard = within(screen.getByRole('article', { name: 'AI 编队提议' }))
    fireEvent.click(secondCard.getByRole('button', { name: '拒绝，单兵继续' }))
    await waitFor(() => expect(resolveFormationProposal).toHaveBeenLastCalledWith(seat.id, 'prop-2', { decision: 'reject' }))
    expect(await secondCard.findByText('已拒绝，单兵继续')).toBeTruthy()
  })

  it('routes resolveFormationProposal API and maps contextLimitSource labels and unity.status.updated WS events', async () => {
    vi.stubGlobal('WebSocket', TestSocket)
    const fetchMock = vi.fn<typeof fetch>().mockImplementation(async () => Response.json({ accepted: true }))
    vi.stubGlobal('fetch', fetchMock)

    const api = createApi('test')
    await api.resolveFormationProposal('seat 1', 'prop/1', { decision: 'approve' })
    expect(fetchMock.mock.calls.map(([url, init]) => [url, init?.method])).toEqual([
      ['/api/v1/seats/seat%201/formation-proposals/prop%2F1', 'POST'],
    ])

    const workbench = createWorkbench({ ...createApi('test'), bootstrap: async () => bootstrap }, () => 'ws://127.0.0.1/ws/v1')
    workbench.start()
    await waitFor(() => expect(workbench.store.getState().bootstrapReady).toBe(true))
    const socket = TestSocket.connections[0]
    await act(async () => socket.open())

    expect(workbench.store.getState().unityRevision).toBe(0)
    act(() => {
      socket.receive({ type: 'unity.status.updated', workspaceId: workspace.id })
    })
    expect(workbench.store.getState().unityRevision).toBe(1)

    act(() => {
      socket.receive({
        type: 'seat.event',
        event: event(1, 'context.updated', { usedTokens: 1000, windowTokens: 10000, usedPercentage: 10, contextLimitSource: 'configured' }, ''),
      })
    })
    expect(workbench.store.getState().transcripts[seat.id]?.contextUsage?.contextLimitSource).toBe('configured')

    workbench.stop()
  })
})
