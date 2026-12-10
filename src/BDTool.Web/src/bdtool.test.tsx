// @vitest-environment jsdom

import { afterAll, afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { App } from './App'
import { buildGitGraphLayout } from './components/GitGraphView'
import { createApi } from './lib/api'
import { createWorkbench } from './store/workbenchStore'
import { bootstrap } from './test/fixtures'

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
})

function stubFetchForBdtool() {
  const pluginState = [
    {
      manifest: {
        id: 'bdtool.model-hub', name: '多 Key 模型与嵌合池', version: '1.0.0',
        description: '管理多组 API Key 并聚合为嵌合模型池。', author: 'BDTool', category: 'models',
        coreRequired: false, defaultEnabled: true, icon: 'key-round',
        permissions: ['secrets.access', 'network.outbound', 'cli.sync', 'ui.slot'],
        slots: ['header.pills', 'settings.pages', 'composer.modelSources'], settingsPageId: 'models', sourceKind: 'builtin',
      },
      enabled: true, globalEnabled: true, workspaceOverrides: {}, settings: {},
      health: { healthy: true, message: '已就绪', checkedAtUtc: '2026-12-05T00:00:00Z' },
    },
    {
      manifest: {
        id: 'bdtool.unity', name: 'Unity 工程与操作套件', version: '1.0.0',
        description: 'Unity 编辑器关联、UPM 包管理、71 项操作与活动产物审计。', author: 'BDTool', category: 'engine',
        coreRequired: false, defaultEnabled: true, icon: 'cpu',
        permissions: ['workspace.read', 'workspace.write', 'unity.editor', 'operations.execute', 'ui.slot'],
        slots: ['header.pills', 'inspector.tabs', 'contextMenu.contributions', 'composer.quickActions'], sourceKind: 'builtin',
      },
      enabled: true, globalEnabled: true, workspaceOverrides: {}, settings: {},
      health: { healthy: true, message: '已就绪', checkedAtUtc: '2026-12-05T00:00:00Z' },
    },
    {
      manifest: {
        id: 'bdtool.formation', name: '多 Agent 协作编队', version: '1.0.0',
        description: '统筹 + 执行 + 审核多席位协同调度。', author: 'BDTool', category: 'collaboration',
        coreRequired: false, defaultEnabled: true, icon: 'network',
        permissions: ['workspace.read', 'sessions.orchestrate', 'ui.slot'],
        slots: ['sidebar.nav', 'modals', 'contextMenu.contributions'], sourceKind: 'builtin',
      },
      enabled: true, globalEnabled: true, workspaceOverrides: {}, settings: {},
      health: { healthy: true, message: '已就绪', checkedAtUtc: '2026-12-05T00:00:00Z' },
    },
    {
      manifest: {
        id: 'bdtool.git', name: 'Git 变更与差异检视', version: '1.0.0',
        description: '工作区文件变动与统一 Diff 查看。', author: 'BDTool', category: 'tools',
        coreRequired: false, defaultEnabled: true, icon: 'git-branch',
        permissions: ['workspace.read', 'ui.slot'],
        slots: ['inspector.tabs', 'contextMenu.contributions'], sourceKind: 'builtin',
      },
      enabled: true, globalEnabled: true, workspaceOverrides: {}, settings: {},
      health: { healthy: true, message: '已就绪', checkedAtUtc: '2026-12-05T00:00:00Z' },
    },
    {
      manifest: {
        id: 'bdtool.terminal', name: 'ConPTY 内置终端', version: '1.0.0',
        description: '多标签本机交互式终端抽屉。', author: 'BDTool', category: 'tools',
        coreRequired: false, defaultEnabled: true, icon: 'terminal-square',
        permissions: ['process.spawn', 'workspace.read', 'workspace.write', 'ui.slot'],
        slots: ['header.actions', 'drawers', 'contextMenu.contributions'], sourceKind: 'builtin',
      },
      enabled: true, globalEnabled: true, workspaceOverrides: {}, settings: {},
      health: { healthy: true, message: '已就绪', checkedAtUtc: '2026-12-05T00:00:00Z' },
    },
    {
      manifest: {
        id: 'bdtool.ecosystem', name: 'Skill / Rule / MCP 生态中心', version: '1.0.0',
        description: '跨宿主 Rule、Skill 与 MCP 状态管理。', author: 'BDTool', category: 'ecosystem',
        coreRequired: false, defaultEnabled: true, icon: 'sparkles',
        permissions: ['workspace.read', 'workspace.write', 'ui.slot'],
        slots: ['sidebar.nav', 'settings.pages'], settingsPageId: 'skills', sourceKind: 'builtin',
      },
      enabled: true, globalEnabled: true, workspaceOverrides: {}, settings: {},
      health: { healthy: true, message: '已就绪', checkedAtUtc: '2026-12-05T00:00:00Z' },
    },
  ] as Array<Record<string, unknown>>

  const snapshotBody = () => ({ generatedAtUtc: '2026-12-05T00:00:00Z', plugins: pluginState })

  return vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
    const url = typeof input === 'string' ? input : input instanceof Request ? input.url : String(input)
    if (url.includes('/api/v1/plugins/external/import') && init?.method === 'POST') {
      const ext = {
        manifest: {
          id: 'custom.shader-inspector', name: 'Shader 辅助检查器', version: '1.2.0',
          description: '检查 URP Shader 变体与关键字', author: 'Community', category: 'external',
          coreRequired: false, defaultEnabled: true, icon: 'puzzle',
          permissions: ['workspace.read'], slots: ['inspector.tabs', 'composer.quickPrompts'], sourceKind: 'external',
        },
        enabled: true, globalEnabled: true, workspaceOverrides: {}, settings: { pipeline: 'URP' },
        health: { healthy: true, message: '已加载', checkedAtUtc: '2026-12-05T00:00:00Z' },
        externalContributions: {
          quickPrompts: [{ id: 'scan', label: '扫描 URP Shader', prompt: '检查 Assets 下的 Shader 变体' }],
          inspectorTabs: [{ id: 'shader', title: 'Shader', entryHtml: 'ui/index.html' }],
          mcpServers: [],
          settingsSchema: [{ key: 'pipeline', label: '渲染管线', type: 'select', options: ['URP', 'HDRP'], default: 'URP' }],
        },
      }
      pluginState.push(ext)
      return new Response(JSON.stringify({ plugin: ext, snapshot: snapshotBody() }), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }
    if (url.includes('/api/v1/plugins/updates/check') && init?.method === 'POST') {
      const updates = pluginState
        .filter((p) => (p.manifest as { sourceKind: string }).sourceKind === 'external')
        .map((p) => ({
          pluginId: (p.manifest as { id: string }).id,
          sourceKind: 'external',
          currentVersion: (p.manifest as { version: string }).version,
          latestVersion: '2.0.0',
          hasUpdate: (p.manifest as { version: string }).version !== '2.0.0',
          status: (p.manifest as { version: string }).version !== '2.0.0' ? 'updateAvailable' : 'upToDate',
        }))
      return new Response(JSON.stringify({ updates, checkedAtUtc: '2026-12-06T00:00:00Z' }), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }
    const pluginUpdateMatch = url.match(/\/api\/v1\/plugins\/([^/]+)\/update/)
    if (pluginUpdateMatch && init?.method === 'POST') {
      const id = decodeURIComponent(pluginUpdateMatch[1]!)
      const entry = pluginState.find((p) => (p.manifest as { id: string }).id === id)
      if (entry) {
        (entry.manifest as { version: string }).version = '2.0.0'
      }
      return new Response(JSON.stringify({
        plugin: entry,
        updateResult: { pluginId: id, sourceKind: 'external', currentVersion: '2.0.0', latestVersion: '2.0.0', hasUpdate: false, status: 'updated' },
        snapshot: snapshotBody(),
      }), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }
    if (url.includes('/api/v1/plugins/external/') && init?.method === 'DELETE') {
      const id = decodeURIComponent(url.split('/api/v1/plugins/external/')[1]?.split('?')[0] ?? '')
      const idx = pluginState.findIndex((p) => (p.manifest as { id: string }).id === id)
      if (idx >= 0) pluginState.splice(idx, 1)
      return new Response(JSON.stringify({ removed: true, snapshot: snapshotBody() }), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }
    const enabledMatch = url.match(/\/api\/v1\/plugins\/([^/]+)\/enabled/)
    if (enabledMatch && init?.method === 'PUT') {
      const id = decodeURIComponent(enabledMatch[1]!)
      const payload = JSON.parse(String(init.body ?? '{}')) as { enabled: boolean; workspaceId?: string }
      const entry = pluginState.find((p) => (p.manifest as { id: string }).id === id)
      if (entry) {
        if (payload.workspaceId) {
          (entry.workspaceOverrides as Record<string, boolean>)[payload.workspaceId] = payload.enabled
          entry.enabled = payload.enabled
        } else {
          entry.globalEnabled = payload.enabled
          entry.enabled = payload.enabled
        }
      }
      return new Response(JSON.stringify({ plugin: entry, snapshot: snapshotBody() }), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }
    if (url.includes('/api/v1/plugins')) {
      return new Response(JSON.stringify(snapshotBody()), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }
    if (url.includes('/api/v1/bdtool/profiles/prof-1/models') && init?.method === 'PUT') {
      const payload = JSON.parse(String(init.body ?? '{}')) as { enabledModels?: string[]; discoveredModels?: string[] }
      const updated = {
        id: 'prof-1',
        displayName: 'OpenAI Main',
        providerKind: 'openAiCompatible',
        baseUrl: 'https://api.openai.com/v1',
        modelId: payload.enabledModels?.[0] ?? 'gpt-5.2',
        reasoningEffort: 'medium',
        customCliCommand: '',
        customCliArgs: '',
        extraHeadersJson: '{}',
        systemPrompt: '',
        hasApiKey: true,
        maskedApiKey: 'sk-ab...yz',
        enabledModels: payload.enabledModels ?? [],
        enabledModelsConfigured: true,
        discoveredModels: payload.discoveredModels ?? ['gpt-5.2', 'gpt-5-mini', 'o3'],
        isActive: true,
        createdAtUtc: '2026-12-05T00:00:00Z',
        updatedAtUtc: '2026-12-05T00:00:00Z',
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
            discoveredModels: ['gpt-5.2', 'gpt-5-mini', 'o3'],
            isActive: true,
            createdAtUtc: '2026-12-05T00:00:00Z',
            updatedAtUtc: '2026-12-05T00:00:00Z',
          },
          {
            id: 'prof-2',
            displayName: 'DeepSeek Key',
            providerKind: 'openAiCompatible',
            baseUrl: 'https://api.deepseek.com/v1',
            modelId: 'deepseek-chat',
            reasoningEffort: 'medium',
            customCliCommand: '',
            customCliArgs: '',
            extraHeadersJson: '{}',
            systemPrompt: '',
            hasApiKey: true,
            maskedApiKey: 'sk-ds...99',
            enabledModels: ['deepseek-chat'],
            discoveredModels: ['deepseek-chat', 'deepseek-reasoner'],
            isActive: false,
            createdAtUtc: '2026-12-05T00:00:00Z',
            updatedAtUtc: '2026-12-05T00:00:00Z',
          },
        ],
      }), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }
    if (url.includes('/api/v1/bdtool/models/aggregated')) {
      return new Response(JSON.stringify({
        activeProfileId: 'prof-1',
        totalModels: 3,
        groups: [
          {
            profileId: 'prof-1',
            displayName: 'OpenAI Main',
            providerKind: 'openAiCompatible',
            hasApiKey: true,
            isActive: true,
            models: [
              { selectionKey: 'agg::prof-1::gpt-5.2', profileId: 'prof-1', profileName: 'OpenAI Main', modelId: 'gpt-5.2' },
              { selectionKey: 'agg::prof-1::gpt-5-mini', profileId: 'prof-1', profileName: 'OpenAI Main', modelId: 'gpt-5-mini' },
            ],
          },
          {
            profileId: 'prof-2',
            displayName: 'DeepSeek Key',
            providerKind: 'openAiCompatible',
            hasApiKey: true,
            isActive: false,
            models: [
              { selectionKey: 'agg::prof-2::deepseek-chat', profileId: 'prof-2', profileName: 'DeepSeek Key', modelId: 'deepseek-chat' },
            ],
          },
        ],
      }), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }
    if (url.includes('/api/v1/bdtool/unity/console')) {
      return new Response(JSON.stringify({
        available: true,
        providerId: 'akio',
        consoleStatus: { errors: 1, warnings: 0, logs: 2, compilationFailed: true, compiling: false },
        compilationFailed: true,
        compiling: false,
        entries: [
          {
            sequence: 10,
            timestampUtc: '2026-12-05T09:00:00Z',
            level: 'error',
            severity: 'error',
            logType: 'Error',
            message: 'Assets/Scripts/Test.cs(12,5): error CS0103: missing symbol',
            file: 'Assets/Scripts/Test.cs',
            line: 12,
            column: 5,
            errorCode: 'CS0103',
            hasStackTrace: false,
          },
        ],
      }), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }
    if (url.includes('/api/v1/bdtool/unity/status')) {
      return new Response(JSON.stringify({
        projectPath: 'E:/Unity/Sample',
        activeProviderId: 'akio',
        snapshot: { editor: { connected: true, status: 'connected', unityVersion: '6000.6.0f1', processId: 4321 } },
        consoleStatus: { errors: 0, warnings: 0, logs: 1, compilationFailed: false, compiling: false },
        discover: { currentProjectUnityVersion: '6000.6.0f1', runningEditors: [] },
        packages: { plugins: [{ packageName: 'com.bdtool.ai-core', role: 'core', installed: true, declaredReference: 'file:...', localSourceAvailable: true }] },
        projectSettings: { companyName: 'BD', productName: 'Game', bundleVersion: '1.0', applicationIdentifier: 'com.bd.game', scriptingDefineSymbols: '', runInBackground: true },
      }), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }
    if (url.includes('/api/v1/bdtool/operations')) {
      return new Response(JSON.stringify({
        activeProviderId: 'akio',
        operations: [
          { id: 'unity.scene.inspect', displayName: 'Inspect Scene', domain: 'unity', description: 'Inspect scene', effect: 'read', risk: 'R0', requiresEditor: true, supportsDryRun: true, inputSchemaJson: '{}', resultSchemaJson: '{}', availability: 'available', availabilityNote: '' },
        ],
      }), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }
    if (url.includes('/api/v1/bdtool/activity')) {
      return new Response(JSON.stringify({ summaries: [], detail: null }), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }
    if (url.includes('/api/v1/settings/storage/open') && init?.method === 'POST') {
      return new Response(JSON.stringify({ opened: true, path: 'C:\\Users\\Demo\\AppData\\Local\\BDTool' }), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }
    if (url.includes('/api/v1/settings/storage/migrate') && init?.method === 'POST') {
      return new Response(JSON.stringify({
        status: {
          activeDataDirectory: 'D:\\Tools\\BDToolStudio\\data',
          clientRootDirectory: 'D:\\Tools\\BDToolStudio',
          clientDataDirectory: 'D:\\Tools\\BDToolStudio\\data',
          systemDataDirectory: 'C:\\Users\\Demo\\AppData\\Local\\BDTool',
          isUsingClientDataDirectory: true,
          canMigrateToClientDirectory: false,
          clientDataDirectoryExists: true,
        },
        migrated: true,
        restartRequired: true,
        restarting: false,
      }), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }
    if (url.includes('/api/v1/settings/storage')) {
      return new Response(JSON.stringify({
        activeDataDirectory: 'C:\\Users\\Demo\\AppData\\Local\\BDTool',
        clientRootDirectory: 'D:\\Tools\\BDToolStudio',
        clientDataDirectory: 'D:\\Tools\\BDToolStudio\\data',
        systemDataDirectory: 'C:\\Users\\Demo\\AppData\\Local\\BDTool',
        isUsingClientDataDirectory: false,
        canMigrateToClientDirectory: true,
        clientDataDirectoryExists: false,
      }), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }
    if (url.includes('/api/v1/bdtool/artifacts')) {
      return new Response(JSON.stringify({ totalCount: 0, items: [] }), { status: 200, headers: { 'Content-Type': 'application/json' } })
    }
    return new Response(JSON.stringify({}), { status: 200, headers: { 'Content-Type': 'application/json' } })
  })
}

describe('BDTool Studio Web Fusion', () => {
  it('renders Unity header pill, aggregated multi-key model settings, bottom-left model picker, and formation dialog', async () => {
    stubFetchForBdtool()
    const directBootstrap = {
      ...bootstrap,
      seats: [],
      targets: [
        {
          ...bootstrap.targets[0],
          key: 'dsh:direct-model',
          provider: 'dsh' as const,
          instanceId: 'direct-model',
          displayName: 'Direct Model API',
          defaultModel: 'agg::prof-1::gpt-5.2',
          modelList: ['agg::prof-1::gpt-5.2', 'agg::prof-1::gpt-5-mini', 'agg::prof-2::deepseek-chat'],
        },
      ],
    }
    const api = {
      ...createApi('test'),
      bootstrap: async () => directBootstrap,
      formations: async () => ({
        runs: [],
        templates: [],
        presets: [
          { id: 'solo-review', name: '统筹 + 执行 + 审核（标准三席）', description: '三席编队', roles: ['coordinator', 'executor', 'reviewer'] as const },
        ],
      }),
    }
    const workbench = createWorkbench(api as unknown as ReturnType<typeof createApi>, () => 'ws://127.0.0.1')
    vi.spyOn(workbench, 'start').mockImplementation(() => {})
    workbench.store.setState({
      ...directBootstrap,
      workspaceId: directBootstrap.workspaces[0].id,
      seatId: '',
      bootstrapReady: true,
      connection: 'online',
    })

    render(<App workbench={workbench} />)

    await waitFor(() => expect(screen.getByText('Unity 6000.6.0f1')).toBeTruthy())
    expect(screen.getByText('OpenAI Main (gpt-5.2)')).toBeTruthy()

    const modelSelect = await screen.findByLabelText('新会话模型')
    expect(modelSelect.innerHTML).toContain('gpt-5.2')
    expect(modelSelect.innerHTML).toContain('deepseek-chat')

    fireEvent.click(screen.getByRole('button', { name: '拉编队' }))
    await waitFor(() => expect(screen.getByText('统筹 + 执行 + 审核（标准三席）')).toBeTruthy())
    fireEvent.click(screen.getByRole('button', { name: '关闭' }))

    fireEvent.click(screen.getByText('Unity 6000.6.0f1'))
    await waitFor(() => expect(screen.getByRole('tab', { name: 'Unity' }).getAttribute('aria-selected')).toBe('true'))
    await screen.findByText('双轨就绪')
    fireEvent.click(screen.getByText('工程设置与包管理'))
    await waitFor(() => expect(screen.getByText('com.bdtool.ai-core')).toBeTruthy())
    await waitFor(() => expect(screen.getByText(/\[CS0103\] Assets\/Scripts\/Test\.cs:12:5/)).toBeTruthy())
    fireEvent.click(screen.getByRole('button', { name: '刷新 Console' }))
    await waitFor(() => expect(screen.getByText(/\[CS0103\] Assets\/Scripts\/Test\.cs:12:5/)).toBeTruthy())

    expect(screen.queryByRole('tab', { name: '操作' })).toBeNull()
    fireEvent.click(screen.getByRole('tab', { name: '工作视察' }))
    expect(screen.getByRole('region', { name: '工作活动记录' })).toBeTruthy()

    fireEvent.click(screen.getByText('OpenAI Main (gpt-5.2)'))
    await waitFor(() => expect(screen.getByText(/多 Key 模型配置（嵌合模式）/)).toBeTruthy())
    await waitFor(() => expect(screen.getByText(/3 个可用模型/)).toBeTruthy())
    expect(screen.getByText(/sk-ab\.\.\.yz/)).toBeTruthy()
    expect(screen.getByText(/sk-ds\.\.\.99/)).toBeTruthy()
  })

  it('submits bottom-left aggregated model choice and toggles per-key enabled models', async () => {
    const fetchSpy = stubFetchForBdtool()
    const directTarget = {
      ...bootstrap.targets[0],
      key: 'dsh:direct-model',
      provider: 'dsh' as const,
      instanceId: 'direct-model',
      displayName: 'Direct Model API',
      defaultModel: 'agg::prof-1::gpt-5.2',
      modelList: ['agg::prof-1::gpt-5.2', 'agg::prof-1::gpt-5-mini', 'agg::prof-2::deepseek-chat'],
    }
    const createdSeat = { ...bootstrap.seats[0], id: 'seat-agg', provider: 'dsh' as const, instanceId: 'direct-model', model: 'agg::prof-2::deepseek-chat' }
    const createGroup = vi.fn(async () => ({ group: { ...bootstrap.groups[0], id: 'grp-agg' }, seat: createdSeat }))
    const send = vi.fn(async (_seatId: string, req: { clientRequestId: string }) => ({
      receipt: { clientRequestId: req.clientRequestId, seatId: createdSeat.id, turnId: 'turn-1', state: 'accepted' as const, errorMessage: '', seq: 1, updatedAt: '2026-12-05T00:00:00Z' },
      seat: createdSeat,
    }))
    const directBootstrap = { ...bootstrap, seats: [], targets: [directTarget] }
    const api = {
      ...createApi('test'),
      bootstrap: async () => directBootstrap,
      createGroup,
      send,
    }
    const workbench = createWorkbench(api as unknown as ReturnType<typeof createApi>, () => 'ws://127.0.0.1')
    vi.spyOn(workbench, 'start').mockImplementation(() => {})
    workbench.store.setState({
      ...directBootstrap,
      workspaceId: directBootstrap.workspaces[0].id,
      seatId: '',
      bootstrapReady: true,
      connection: 'online',
    })

    render(<App workbench={workbench} />)

    const modelSelect = await screen.findByLabelText('新会话模型')
    await waitFor(() => expect(modelSelect.innerHTML).toContain('agg::prof-2::deepseek-chat'))
    fireEvent.change(modelSelect, { target: { value: 'agg::prof-2::deepseek-chat' } })
    fireEvent.change(screen.getByLabelText('新会话首条消息'), { target: { value: '使用 DeepSeek 模型检查场景' } })
    fireEvent.click(screen.getByRole('button', { name: '开始会话' }))

    await waitFor(() => expect(createGroup).toHaveBeenCalledWith(expect.objectContaining({
      provider: 'dsh',
      instanceId: 'direct-model',
      model: 'agg::prof-2::deepseek-chat',
    })))
    await waitFor(() => expect(send).toHaveBeenCalledWith(createdSeat.id, expect.objectContaining({
      model: 'agg::prof-2::deepseek-chat',
    })))

    fireEvent.click(screen.getByText('OpenAI Main (gpt-5.2)'))
    const o3Checkbox = await screen.findByRole('checkbox', { name: 'o3' })
    fireEvent.click(o3Checkbox)
    await waitFor(() => expect(fetchSpy).toHaveBeenCalledWith(
      expect.stringContaining('/api/v1/bdtool/profiles/prof-1/models'),
      expect.objectContaining({ method: 'PUT' }),
    ))
  })

  it('opens custom StyledSelect listbox and rich context menus across sidebar, header, operations, and model key cards', async () => {
    stubFetchForBdtool()
    const directTarget = {
      ...bootstrap.targets[0],
      key: 'dsh:direct-model',
      provider: 'dsh' as const,
      instanceId: 'direct-model',
      displayName: 'Direct Model API',
      defaultModel: 'agg::prof-1::gpt-5.2',
      modelList: ['agg::prof-1::gpt-5.2', 'agg::prof-1::gpt-5-mini', 'agg::prof-2::deepseek-chat'],
    }
    const directBootstrap = { ...bootstrap, targets: [directTarget] }
    const api = {
      ...createApi('test'),
      bootstrap: async () => directBootstrap,
    }
    const workbench = createWorkbench(api as unknown as ReturnType<typeof createApi>, () => 'ws://127.0.0.1')
    vi.spyOn(workbench, 'start').mockImplementation(() => {})
    workbench.store.setState({
      ...directBootstrap,
      workspaceId: directBootstrap.workspaces[0].id,
      seatId: '',
      bootstrapReady: true,
      connection: 'online',
    })

    render(<App workbench={workbench} />)

    // StyledSelect custom dropdown opens a portal listbox instead of ugly OS popup
    const triggers = document.querySelectorAll('.bd-select-trigger')
    expect(triggers.length).toBeGreaterThanOrEqual(3)
    fireEvent.click(triggers[1]!)
    const listbox = await screen.findByRole('listbox', { name: '新会话模型' })
    expect(listbox.textContent).toContain('OpenAI Main')
    expect(listbox.textContent).toContain('deepseek-chat')
    fireEvent.click(within(listbox).getByRole('option', { name: 'deepseek-chat' }))
    expect((screen.getByRole('combobox', { name: '新会话模型' }) as HTMLSelectElement).value).toBe('agg::prof-2::deepseek-chat')

    // Context menu on Unity header pill
    await waitFor(() => expect(screen.getByText('Unity 6000.6.0f1')).toBeTruthy())
    fireEvent.contextMenu(screen.getByText('Unity 6000.6.0f1'))
    const headerMenu = await screen.findByRole('menu')
    expect(headerMenu.textContent).toContain('打开工作视察与活动')
    fireEvent.click(screen.getByRole('menuitem', { name: '打开工作视察与活动' }))
    await waitFor(() => expect(screen.getByRole('tab', { name: '工作视察' }).getAttribute('aria-selected')).toBe('true'))

    // Context menu on Sidebar workspace heading
    const projectHeading = document.querySelector('.project-heading')!
    fireEvent.contextMenu(projectHeading)
    const wsMenu = await screen.findByRole('menu')
    expect(wsMenu.textContent).toContain('在此项目新建会话')
    expect(wsMenu.textContent).toContain('在此项目拉编队')

    // Context menu on Model Key card inside Settings dialog
    fireEvent.click(screen.getByText('OpenAI Main (gpt-5.2)'))
    await waitFor(() => expect(screen.getByText(/多 Key 模型配置（嵌合模式）/)).toBeTruthy())
    const profileCard = await waitFor(() => {
      const el = document.querySelector('.bdtool-profile-item')
      if (!el) throw new Error('missing profile card')
      return el
    })
    fireEvent.contextMenu(profileCard)
    const keyMenu = await screen.findByRole('menu')
    expect(keyMenu.textContent).toContain('全选此 Key 模型')
    expect(keyMenu.textContent).toContain('拉取可用模型')
  })

  it('opens 插件专区 (Plugin Hub), toggles built-in plugins dynamically, and imports external bdtool-plugin.json', async () => {
    stubFetchForBdtool()
    const directBootstrap = {
      ...bootstrap,
      seats: [],
      targets: [bootstrap.targets[0]],
    }
    const api = {
      ...createApi('test'),
      bootstrap: async () => directBootstrap,
    }
    const workbench = createWorkbench(api as unknown as ReturnType<typeof createApi>, () => 'ws://127.0.0.1')
    vi.spyOn(workbench, 'start').mockImplementation(() => {})
    workbench.store.setState({
      ...directBootstrap,
      workspaceId: directBootstrap.workspaces[0].id,
      seatId: '',
      bootstrapReady: true,
      connection: 'online',
    })

    render(<App workbench={workbench} />)

    await waitFor(() => expect(screen.getByText('Unity 6000.6.0f1')).toBeTruthy())
    expect(screen.getByRole('button', { name: '拉编队' })).toBeTruthy()
    fireEvent.click(screen.getByText('Unity 6000.6.0f1'))
    await waitFor(() => expect(screen.getByRole('tab', { name: 'Unity' })).toBeTruthy())

    // Open 插件专区 from sidebar
    fireEvent.click(screen.getByRole('button', { name: '插件专区' }))
    await waitFor(() => expect(screen.getByText(/插件专区（Plugin Hub）/)).toBeTruthy())
    expect(screen.getByText('Unity 工程与操作套件')).toBeTruthy()
    expect(screen.getByText('多 Agent 协作编队')).toBeTruthy()

    // Toggle Unity and Formation off -> slots disappear dynamically
    fireEvent.click(screen.getByRole('switch', { name: '启用 Unity 工程与操作套件' }))
    await waitFor(() => expect(screen.queryByText('Unity 6000.6.0f1')).toBeNull())
    expect(screen.queryByRole('tab', { name: 'Unity' })).toBeNull()

    fireEvent.click(screen.getByRole('switch', { name: '启用 多 Agent 协作编队' }))
    await waitFor(() => expect(screen.queryByRole('button', { name: '拉编队' })).toBeNull())

    // Import an external declarative plugin -> adds inspector tab and quick prompt
    const importInput = screen.getByLabelText('外部插件目录路径')
    fireEvent.change(importInput, { target: { value: 'E:/Plugins/shader-inspector' } })
    fireEvent.click(screen.getByRole('button', { name: '导入插件' }))
    await waitFor(() => expect(screen.getAllByText('Shader 辅助检查器').length).toBeGreaterThanOrEqual(1))
    await waitFor(() => expect(screen.getByRole('tab', { name: 'Shader' })).toBeTruthy())

    // Re-enable Unity and remove external plugin
    fireEvent.click(screen.getByRole('switch', { name: '启用 Unity 工程与操作套件' }))
    await waitFor(() => expect(screen.getByText('Unity 6000.6.0f1')).toBeTruthy())

    fireEvent.click(screen.getByRole('button', { name: '卸载 Shader 辅助检查器' }))
    await waitFor(() => expect(screen.queryByText('Shader 辅助检查器')).toBeNull())
    expect(screen.queryByRole('tab', { name: 'Shader' })).toBeNull()
  })

  it('builds multi-lane Git graph layout and renders interactive branch graph & commit detail in GitPanel', async () => {
    stubFetchForBdtool()
    const commits = [
      { sha: 'c444444', shortSha: 'c444444', parentShas: ['c333333', 'c222222'], authorName: 'Alice', authorEmail: 'a@b.c', authoredAt: '2026-12-05T08:00:00Z', subject: 'merge: feat/ui into main', refs: [{ name: 'main', kind: 'head' as const }] },
      { sha: 'c333333', shortSha: 'c333333', parentShas: ['c111111'], authorName: 'Bob', authorEmail: 'b@b.c', authoredAt: '2026-12-05T07:00:00Z', subject: 'feat: core update', refs: [] },
      { sha: 'c222222', shortSha: 'c222222', parentShas: ['c111111'], authorName: 'Alice', authorEmail: 'a@b.c', authoredAt: '2026-12-05T06:00:00Z', subject: 'feat: branch graph UI', refs: [{ name: 'feat/ui', kind: 'branch' as const }] },
      { sha: 'c111111', shortSha: 'c111111', parentShas: [], authorName: 'Alice', authorEmail: 'a@b.c', authoredAt: '2026-12-05T05:00:00Z', subject: 'chore: init', refs: [{ name: 'v1.0.0', kind: 'tag' as const }] },
    ]
    const layout = buildGitGraphLayout(commits)
    expect(layout.laneCount).toBe(2)
    expect(layout.nodes[0]?.lane).toBe(0)
    expect(layout.nodes[2]?.lane).toBe(1)
    expect(layout.edges.some((e) => e.isMerge && e.fromRow === 0 && e.toRow === 2)).toBe(true)

    const api = {
      ...createApi('test'),
      bootstrap: async () => ({ ...bootstrap, seats: [], targets: [bootstrap.targets[0]] }),
      gitStatus: async () => ({
        workspaceId: bootstrap.workspaces[0].id,
        rootPath: bootstrap.workspaces[0].rootPath,
        isGitRepository: true,
        branch: 'main',
        headSha: 'c444444',
        isEmptyRepo: false,
        fileList: [],
      }),
      gitGraph: async () => ({
        workspaceId: bootstrap.workspaces[0].id,
        isGitRepository: true,
        currentBranch: 'main',
        headSha: 'c444444',
        unbornHead: false,
        branches: [
          { name: 'main', fullName: 'refs/heads/main', tipSha: 'c444444', isCurrent: true, isRemote: false, upstream: 'origin/main', trackSummary: 'ahead 1' },
          { name: 'feat/ui', fullName: 'refs/heads/feat/ui', tipSha: 'c222222', isCurrent: false, isRemote: false },
        ],
        commits,
      }),
      gitCommit: async (_ws: string, sha: string) => ({
        sha,
        shortSha: sha.slice(0, 7),
        parentShas: ['c111111'],
        authorName: 'Alice',
        authorEmail: 'a@b.c',
        authoredAt: '2026-12-05T06:00:00Z',
        subject: 'feat: branch graph UI',
        body: 'Added SVG branch lanes',
        files: [{ path: 'src/GitGraphView.tsx', status: 'A', additions: 42, deletions: 0, binary: false }],
        diffText: '@@ -0,0 +1,2 @@\n+export function GitGraphView() {}',
      }),
    }
    const workbench = createWorkbench(api as unknown as ReturnType<typeof createApi>, () => 'ws://127.0.0.1')
    vi.spyOn(workbench, 'start').mockImplementation(() => {})
    workbench.store.setState({
      ...bootstrap,
      seats: [],
      targets: [bootstrap.targets[0]],
      workspaceId: bootstrap.workspaces[0].id,
      seatId: '',
      bootstrapReady: true,
      connection: 'online',
    })

    render(<App workbench={workbench} />)
    fireEvent.click(screen.getByRole('button', { name: 'Git Diff' }))
    fireEvent.click(await screen.findByRole('tab', { name: '分支图' }))

    await waitFor(() => expect(screen.getByText('merge: feat/ui into main')).toBeTruthy())
    expect(screen.getByText('ahead 1')).toBeTruthy()
    expect(screen.getByText('feat: branch graph UI')).toBeTruthy()

    fireEvent.click(screen.getByText('feat: branch graph UI'))
    await waitFor(() => expect(screen.getByText('Added SVG branch lanes')).toBeTruthy())
    expect(screen.getByText('src/GitGraphView.tsx')).toBeTruthy()
  })

  it('triggers host window edge resize on mouseDown near edges when custom titlebar is active', () => {
    const postMessage = vi.fn()
    const listeners = new Set<(event: { data: unknown }) => void>()
    window.__WORKBENCH_CONFIG__ = { titleBar: 'custom', token: 'test' }
    Object.defineProperty(window, 'chrome', {
      configurable: true,
      value: {
        webview: {
          postMessage,
          addEventListener: (_: string, l: (event: { data: unknown }) => void) => listeners.add(l),
          removeEventListener: (_: string, l: (event: { data: unknown }) => void) => listeners.delete(l),
        },
      },
    })

    const api = { ...createApi('test'), bootstrap: async () => bootstrap }
    const workbench = createWorkbench(api as unknown as ReturnType<typeof createApi>, () => 'ws://127.0.0.1')
    vi.spyOn(workbench, 'start').mockImplementation(() => {})
    workbench.store.setState({ ...bootstrap, workspaceId: bootstrap.workspaces[0].id, bootstrapReady: true, connection: 'online' })

    render(<App workbench={workbench} />)
    fireEvent.mouseDown(document.body, { button: 0, clientX: window.innerWidth - 2, clientY: window.innerHeight - 2 })
    expect(postMessage).toHaveBeenCalledWith({ type: 'window', action: 'resize', edge: 'bottomRight' })

    delete window.__WORKBENCH_CONFIG__
    delete (window as { chrome?: unknown }).chrome
  })

  it('persists default window resolution preset and notifies host window', async () => {
    stubFetchForBdtool()
    const postMessage = vi.fn()
    Object.defineProperty(window, 'chrome', {
      configurable: true,
      value: {
        webview: {
          postMessage,
          addEventListener: () => {},
          removeEventListener: () => {},
        },
      },
    })

    let preferences = { ...bootstrap.preferences }
    const savePreferences = vi.fn(async (patch) => (preferences = { ...preferences, ...patch }))
    const api = { ...createApi('test'), bootstrap: async () => ({ ...bootstrap, preferences }), savePreferences }
    const workbench = createWorkbench(api as unknown as ReturnType<typeof createApi>, () => 'ws://127.0.0.1')
    vi.spyOn(workbench, 'start').mockImplementation(() => {})
    workbench.store.setState({ ...bootstrap, preferences, workspaceId: bootstrap.workspaces[0].id, bootstrapReady: true, connection: 'online' })

    render(<App workbench={workbench} />)
    fireEvent.click(screen.getByRole('button', { name: '设置' }))
    const dialog = within(await screen.findByRole('dialog', { name: '设置' }))
    const resolutionSelect = dialog.getByRole('combobox', { name: '默认分辨率' }) as HTMLSelectElement
    expect(resolutionSelect.value).toBe('1440x900')
    expect(within(resolutionSelect).getAllByRole('option').map((o) => (o as HTMLOptionElement).value))
      .toEqual(['1280x720', '1440x900', '1600x900', '1920x1080', '2560x1440', 'maximized'])

    fireEvent.change(resolutionSelect, { target: { value: '1920x1080' } })
    await waitFor(() => expect(savePreferences).toHaveBeenCalledWith({ windowResolution: '1920x1080' }))
    expect(postMessage).toHaveBeenCalledWith({ type: 'window', action: 'setResolution', resolution: '1920x1080' })

    delete (window as { chrome?: unknown }).chrome
  })

  it('renders Stage 18 formation collaboration trace, leases, review bundle, and context drawer in Inspector', async () => {
    stubFetchForBdtool()
    const subagents = vi.fn(async (seatId: string) => ({
      seatId,
      runningCount: 1,
      totalCount: 2,
      updatedAt: '2026-12-05T10:00:00Z',
      formationRunId: 'fmt-demo',
      formationObjective: '角色跳跃手感重构',
      formationStatus: 'InProgress',
      cards: [
        {
          id: 'formation:exec-1',
          source: 'formation' as const,
          state: 'running' as const,
          title: '执行 · 跳跃控制器',
          agentName: '执行',
          provider: 'dsh' as const,
          stage: '执行中',
          detail: '角色：执行 · 任务：调整跳跃重力 (ManualInProgress)',
          progressNow: '处理中 · 调整跳跃重力',
          seatId: 'seat-exec-1',
          startedAt: '2026-12-05T09:50:00Z',
          updatedAt: '2026-12-05T10:00:00Z',
          role: 'executor',
          taskId: 'task-jump',
          taskTitle: '调整跳跃重力',
          taskState: 'ManualInProgress',
          heldLeases: ['Assets/Scripts/PlayerJump.cs'],
          changedPaths: ['Assets/Scripts/PlayerJump.cs'],
        },
        {
          id: 'formation:rev-1',
          source: 'formation' as const,
          state: 'idle' as const,
          title: '审核 · 质量门禁',
          agentName: '审核',
          provider: 'dsh' as const,
          stage: '等待交接审核',
          detail: '角色：审核',
          seatId: 'seat-rev-1',
          startedAt: '2026-12-05T09:50:00Z',
          updatedAt: '2026-12-05T09:55:00Z',
          role: 'reviewer',
        },
      ],
      collaborationTrace: [
        {
          timestamp: '2026-12-05T09:52:00Z',
          kind: 'task.submitted',
          taskId: 'task-jump',
          taskTitle: '调整跳跃重力',
          fromSeatId: 'exec-1',
          toSeatId: 'rev-1',
          actorId: 'exec-1',
          summary: '已完成二段跳重力与地面检测修复',
          changedPaths: ['Assets/Scripts/PlayerJump.cs'],
        },
      ],
      activeLeases: [
        {
          leaseId: 'lease-1',
          relativePath: 'Assets/Scripts/PlayerJump.cs',
          holderId: 'exec-1',
          worktreePath: '.worktrees/jump-fix',
          acquiredAtUtc: '2026-12-05T09:50:00Z',
          expiresAtUtc: '2026-12-05T10:10:00Z',
        },
      ],
      reviewBundle: {
        formationId: 'fmt-demo',
        objective: '角色跳跃手感重构',
        formationStatus: 'InProgress',
        generatedAtUtc: '2026-12-05T10:00:00Z',
        changedFiles: ['Assets/Scripts/PlayerJump.cs'],
        diffSummary: '',
        collaborationTrace: [],
        activeLeases: [],
        activityIds: ['act-jump-001'],
        artifactPaths: ['artifacts/jump.png'],
        unityZeroErrorsVerified: true,
        unverifiedItems: [],
        message: '变更 1 项 · 轨迹 1 条 · Activity 1 条',
      },
    }))
    const subagentContext = vi.fn(async () => ({
      card: {
        id: 'formation:exec-1',
        source: 'formation' as const,
        state: 'running' as const,
        title: '执行 · 跳跃控制器',
        agentName: '执行',
        stage: '执行中',
        detail: '角色：执行',
        seatId: 'seat-exec-1',
        startedAt: '2026-12-05T09:50:00Z',
        updatedAt: '2026-12-05T10:00:00Z',
        heldLeases: ['Assets/Scripts/PlayerJump.cs'],
        changedPaths: ['Assets/Scripts/PlayerJump.cs'],
        taskTitle: '调整跳跃重力',
        taskState: 'ManualInProgress',
      },
      items: [],
      summary: '- **席位角色**: 执行',
      sourceLabel: '编队成员 · 执行',
      updatedAt: '2026-12-05T10:00:00Z',
    }))

    const api = { ...createApi('test'), bootstrap: async () => bootstrap, batchHandoffs: async () => ({ items: [] }), subagents, subagentContext }
    const workbench = createWorkbench(api as unknown as ReturnType<typeof createApi>, () => 'ws://127.0.0.1')
    vi.spyOn(workbench, 'start').mockImplementation(() => {})
    workbench.store.setState({
      ...bootstrap,
      workspaceId: bootstrap.workspaces[0].id,
      seatId: bootstrap.seats[0].id,
      bootstrapReady: true,
      connection: 'online',
    })

    render(<App workbench={workbench} />)
    fireEvent.click(screen.getByRole('button', { name: 'Git Diff' }))
    fireEvent.click(await screen.findByRole('tab', { name: '工作视察' }))

    fireEvent.click(await screen.findByText('展开协作记录'))
    expect(screen.getByText('已完成二段跳重力与地面检测修复')).toBeTruthy()
    expect(screen.getByText('Console 零报错')).toBeTruthy()
    expect(screen.getByText('act-jump-001')).toBeTruthy()
    expect(screen.getByText(/持有者：exec-1/)).toBeTruthy()

    fireEvent.click(screen.getByRole('button', { name: '执行 · 跳跃控制器' }))
    const drawer = await screen.findByRole('dialog')
    await waitFor(() => expect(within(drawer).getByText('调整跳跃重力')).toBeTruthy())
    expect(within(drawer).getAllByText('Assets/Scripts/PlayerJump.cs').length).toBeGreaterThanOrEqual(1)
  })

  it('supports manual client update checks in General Settings and independent external plugin updates in Plugin Hub', async () => {
    stubFetchForBdtool()
    const host = new EventTarget()
    const postMessage = vi.fn()
    window.__WORKBENCH_CONFIG__ = { titleBar: 'custom', token: 'test', appVersion: '1.3.0' }
    Object.defineProperty(window, 'chrome', {
      configurable: true,
      value: {
        webview: {
          postMessage,
          addEventListener: host.addEventListener.bind(host),
          removeEventListener: host.removeEventListener.bind(host),
        },
      },
    })

    const api = { ...createApi('test'), bootstrap: async () => ({ ...bootstrap, seats: [], targets: [bootstrap.targets[0]] }) }
    const workbench = createWorkbench(api as unknown as ReturnType<typeof createApi>, () => 'ws://127.0.0.1')
    vi.spyOn(workbench, 'start').mockImplementation(() => {})
    workbench.store.setState({
      ...bootstrap,
      seats: [],
      targets: [bootstrap.targets[0]],
      workspaceId: bootstrap.workspaces[0].id,
      seatId: '',
      bootstrapReady: true,
      connection: 'online',
    })

    render(<App workbench={workbench} />)
    fireEvent.click(screen.getByRole('button', { name: '设置' }))
    const dialog = within(await screen.findByRole('dialog', { name: '设置' }))

    // 1. Client update check & apply + local data directory migration in Settings -> General
    expect(dialog.getByText('BDTool Studio · v1.3.0')).toBeTruthy()
    await waitFor(() => expect(dialog.getByText(/C:\\Users\\Demo\\AppData\\Local\\BDTool/)).toBeTruthy())
    fireEvent.click(dialog.getByRole('button', { name: '迁移到程序目录 (data/)' }))
    await waitFor(() => expect(dialog.getByText('程序同级目录 (data/)')).toBeTruthy())
    expect(dialog.getByText(/D:\\Tools\\BDToolStudio\\data/)).toBeTruthy()
    fireEvent.click(dialog.getByRole('button', { name: '检查客户端更新' }))
    expect(postMessage).toHaveBeenCalledWith({ type: 'appUpdate', action: 'check' })

    act(() => {
      host.dispatchEvent(new MessageEvent('message', {
        data: { type: 'appUpdateStatus', currentVersion: '1.3.0', status: 'available', latestVersion: '1.4.0' },
      }))
    })
    expect(dialog.getByText(/发现新版 v1\.4\.0/)).toBeTruthy()
    fireEvent.click(dialog.getByRole('button', { name: /更新至 v1\.4\.0/ }))
    expect(postMessage).toHaveBeenCalledWith({ type: 'appUpdate', action: 'apply' })

    // 2. Plugin Hub separates builtin ("随客户端更新") from external plugin independent hot updates
    fireEvent.click(dialog.getByRole('button', { name: '插件专区' }))
    await waitFor(() => expect(dialog.getByText(/插件专区（Plugin Hub）/)).toBeTruthy())
    expect(dialog.getAllByText('随客户端更新').length).toBeGreaterThanOrEqual(1)

    fireEvent.change(dialog.getByLabelText('外部插件目录路径'), { target: { value: 'E:/Plugins/shader-inspector' } })
    fireEvent.click(dialog.getByRole('button', { name: '导入插件' }))
    await waitFor(() => expect(dialog.getByText('Shader 辅助检查器')).toBeTruthy())

    fireEvent.click(dialog.getByRole('button', { name: '检查插件更新' }))
    await waitFor(() => expect(dialog.getByText('可更新 v2.0.0')).toBeTruthy())

    fireEvent.click(dialog.getByRole('button', { name: '更新至 v2.0.0' }))
    await waitFor(() => expect(dialog.getByText('Shader 辅助检查器 已热更新至 v2.0.0')).toBeTruthy())
    expect(dialog.getByText(/custom\.shader-inspector · v2\.0\.0/)).toBeTruthy()

    delete window.__WORKBENCH_CONFIG__
    delete (window as { chrome?: unknown }).chrome
  })
})
