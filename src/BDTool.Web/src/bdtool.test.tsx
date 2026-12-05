// @vitest-environment jsdom

import { afterAll, afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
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
  return vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
    const url = typeof input === 'string' ? input : input instanceof Request ? input.url : String(input)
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
            isActive: true,
            createdAtUtc: '2026-12-05T00:00:00Z',
            updatedAtUtc: '2026-12-05T00:00:00Z',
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
  it('renders Unity header status pill, Unity inspector tab, Operations tab, and CC-Switch model settings', async () => {
    stubFetchForBdtool()
    const workbench = createWorkbench({ ...createApi('test'), bootstrap: async () => bootstrap }, () => 'ws://127.0.0.1')
    vi.spyOn(workbench, 'start').mockImplementation(() => {})
    workbench.store.setState({
      ...bootstrap,
      workspaceId: bootstrap.workspaces[0].id,
      seatId: bootstrap.seats[0].id,
      bootstrapReady: true,
      connection: 'online',
    })

    render(<App workbench={workbench} />)

    await waitFor(() => expect(screen.getByText('Unity 6000.6.0f1')).toBeTruthy())
    expect(screen.getByText('OpenAI Main (gpt-5.2)')).toBeTruthy()

    fireEvent.click(screen.getByText('Unity 6000.6.0f1'))
    await waitFor(() => expect(screen.getByRole('tab', { name: 'Unity' }).getAttribute('aria-selected')).toBe('true'))
    await waitFor(() => expect(screen.getByText('com.bdtool.ai-core')).toBeTruthy())

    fireEvent.click(screen.getByRole('tab', { name: '操作' }))
    await waitFor(() => expect(screen.getAllByText('unity.scene.inspect').length).toBeGreaterThanOrEqual(2))

    fireEvent.click(screen.getByText('OpenAI Main (gpt-5.2)'))
    await waitFor(() => expect(screen.getByText(/CC-Switch 模型端点与 DPAPI 加密密钥/)).toBeTruthy())
    expect(screen.getByText(/sk-ab\.\.\.yz/)).toBeTruthy()
  })
})
