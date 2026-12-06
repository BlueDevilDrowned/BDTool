import { WORKBENCH_TOKEN_HEADER } from '../types/workbench'
import { ApiError, readToken } from './api'
import type { PluginRegistrySnapshot, PluginRuntimeInfo, PluginUpdateCheckSnapshot, PluginUpdateInfo } from '../plugins/types'

async function requestJson<T>(path: string, init?: RequestInit): Promise<T> {
  const headers = new Headers(init?.headers)
  const token = readToken()
  if (token) headers.set(WORKBENCH_TOKEN_HEADER, token)
  if (init?.body && !headers.has('Content-Type')) headers.set('Content-Type', 'application/json')

  const response = await fetch(path, { ...init, headers })
  const text = await response.text()
  const data = text ? JSON.parse(text) : undefined
  if (!response.ok) {
    throw new ApiError(response.status, (data as { message?: string } | undefined)?.message || `${response.status}`)
  }
  return data as T
}

export const pluginApi = {
  list: (workspaceId?: string) =>
    requestJson<PluginRegistrySnapshot>(`/api/v1/plugins${workspaceId ? `?workspaceId=${encodeURIComponent(workspaceId)}` : ''}`),

  setEnabled: (pluginId: string, enabled: boolean, workspaceId?: string) =>
    requestJson<{ plugin: PluginRuntimeInfo; snapshot: PluginRegistrySnapshot }>(`/api/v1/plugins/${encodeURIComponent(pluginId)}/enabled`, {
      method: 'PUT',
      body: JSON.stringify({ enabled, ...(workspaceId ? { workspaceId } : {}) }),
    }),

  clearWorkspaceOverride: (pluginId: string, workspaceId: string) =>
    requestJson<{ plugin: PluginRuntimeInfo; snapshot: PluginRegistrySnapshot }>(
      `/api/v1/plugins/${encodeURIComponent(pluginId)}/override?workspaceId=${encodeURIComponent(workspaceId)}`,
      { method: 'DELETE' },
    ),

  updateSettings: (pluginId: string, settings: Record<string, string>) =>
    requestJson<{ plugin: PluginRuntimeInfo; snapshot: PluginRegistrySnapshot }>(`/api/v1/plugins/${encodeURIComponent(pluginId)}/settings`, {
      method: 'PUT',
      body: JSON.stringify({ settings }),
    }),

  importExternal: (directoryPath: string) =>
    requestJson<{ plugin: PluginRuntimeInfo; snapshot: PluginRegistrySnapshot }>('/api/v1/plugins/external/import', {
      method: 'POST',
      body: JSON.stringify({ directoryPath }),
    }),

  removeExternal: (pluginId: string) =>
    requestJson<{ removed: boolean; snapshot: PluginRegistrySnapshot }>(`/api/v1/plugins/external/${encodeURIComponent(pluginId)}`, {
      method: 'DELETE',
    }),

  checkUpdates: (pluginId?: string, workspaceId?: string) =>
    requestJson<PluginUpdateCheckSnapshot>(`/api/v1/plugins/updates/check${workspaceId ? `?workspaceId=${encodeURIComponent(workspaceId)}` : ''}`, {
      method: 'POST',
      body: JSON.stringify({ ...(pluginId ? { pluginId } : {}), ...(workspaceId ? { workspaceId } : {}) }),
    }),

  updatePlugin: (pluginId: string, workspaceId?: string) =>
    requestJson<{ plugin: PluginRuntimeInfo; updateResult: PluginUpdateInfo; snapshot: PluginRegistrySnapshot }>(
      `/api/v1/plugins/${encodeURIComponent(pluginId)}/update${workspaceId ? `?workspaceId=${encodeURIComponent(workspaceId)}` : ''}`,
      {
        method: 'POST',
        body: JSON.stringify(workspaceId ? { workspaceId } : {}),
      },
    ),

  externalUiUrl: (pluginId: string, entryHtml: string, workspaceId?: string) => {
    const cleaned = entryHtml.replace(/^\/+/, '')
    const query = workspaceId ? `?workspaceId=${encodeURIComponent(workspaceId)}` : ''
    return `/api/v1/plugins/${encodeURIComponent(pluginId)}/ui/${cleaned}${query}`
  },
}
