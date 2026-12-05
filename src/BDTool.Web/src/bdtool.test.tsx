// @vitest-environment jsdom

import { afterAll, afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { App } from './App'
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
  return vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
    const url = typeof input === 'string' ? input : input instanceof Request ? input.url : String(input)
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
    if (url.includes('/api/v1/bdtool/unity/status')) {
      return new Response(JSON.stringify({
        projectPath: 'E:/Unity/Sample',
        activeProviderId: 'akio',
        snapshot: { editor: { connected: true, status: 'connected', unityVersion: '6000.6.0f1', processId: 4321 } },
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
    await waitFor(() => expect(screen.getByText('com.bdtool.ai-core')).toBeTruthy())

    fireEvent.click(screen.getByRole('tab', { name: '操作' }))
    await waitFor(() => expect(screen.getAllByText('unity.scene.inspect').length).toBeGreaterThanOrEqual(2))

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
    expect(headerMenu.textContent).toContain('打开 71 项操作目录')
    fireEvent.click(screen.getByRole('menuitem', { name: '打开 71 项操作目录' }))

    // Context menu on Operations item
    const opItems = await screen.findAllByText('unity.scene.inspect')
    fireEvent.contextMenu(opItems[0]!)
    const opMenu = await screen.findByRole('menu')
    expect(opMenu.textContent).toContain('Dry Run 预演此操作')
    expect(opMenu.textContent).toContain('复制操作 ID')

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
})
