import { createContext, useCallback, useContext, useEffect, useMemo, useState } from 'react'
import type { ReactNode } from 'react'
import { pluginApi } from '../lib/pluginApi'
import { PLUGIN_IDS } from './types'
import type { ExternalPluginInspectorTab, ExternalPluginQuickPrompt, PluginRegistrySnapshot, PluginRuntimeInfo, PluginUpdateInfo } from './types'

const defaultBuiltInFallback: PluginRuntimeInfo[] = [
  {
    manifest: {
      id: PLUGIN_IDS.modelHub, name: '多 Key 模型与嵌合池', version: '1.0.0',
      description: '管理多组 API Key 并聚合为嵌合模型池。', author: 'BDTool', category: 'models',
      coreRequired: false, defaultEnabled: true, icon: 'key-round',
      permissions: ['secrets.access', 'network.outbound', 'cli.sync', 'ui.slot'],
      slots: ['header.pills', 'settings.pages', 'composer.modelSources'], settingsPageId: 'models', sourceKind: 'builtin',
    },
    enabled: true, globalEnabled: true, workspaceOverrides: {}, settings: {},
    health: { healthy: true, message: '已就绪', checkedAtUtc: '' },
  },
  {
    manifest: {
      id: PLUGIN_IDS.unity, name: 'Unity 工程与操作套件', version: '1.0.0',
      description: 'Unity 编辑器关联、UPM 包管理、71 项操作与活动产物审计。', author: 'BDTool', category: 'engine',
      coreRequired: false, defaultEnabled: true, icon: 'cpu',
      permissions: ['workspace.read', 'workspace.write', 'unity.editor', 'operations.execute', 'ui.slot'],
      slots: ['header.pills', 'inspector.tabs', 'contextMenu.contributions', 'composer.quickActions'], sourceKind: 'builtin',
    },
    enabled: true, globalEnabled: true, workspaceOverrides: {}, settings: {},
    health: { healthy: true, message: '已就绪', checkedAtUtc: '' },
  },
  {
    manifest: {
      id: PLUGIN_IDS.formation, name: '多 Agent 协作编队', version: '1.0.0',
      description: '统筹 + 执行 + 审核多席位协同调度。', author: 'BDTool', category: 'collaboration',
      coreRequired: false, defaultEnabled: true, icon: 'network',
      permissions: ['workspace.read', 'sessions.orchestrate', 'ui.slot'],
      slots: ['sidebar.nav', 'modals', 'contextMenu.contributions'], sourceKind: 'builtin',
    },
    enabled: true, globalEnabled: true, workspaceOverrides: {}, settings: {},
    health: { healthy: true, message: '已就绪', checkedAtUtc: '' },
  },
  {
    manifest: {
      id: PLUGIN_IDS.git, name: 'Git 变更与差异检视', version: '1.0.0',
      description: '工作区文件变动与统一 Diff 查看。', author: 'BDTool', category: 'tools',
      coreRequired: false, defaultEnabled: true, icon: 'git-branch',
      permissions: ['workspace.read', 'ui.slot'],
      slots: ['inspector.tabs', 'contextMenu.contributions'], sourceKind: 'builtin',
    },
    enabled: true, globalEnabled: true, workspaceOverrides: {}, settings: {},
    health: { healthy: true, message: '已就绪', checkedAtUtc: '' },
  },
  {
    manifest: {
      id: PLUGIN_IDS.terminal, name: 'ConPTY 内置终端', version: '1.0.0',
      description: '多标签本机交互式终端抽屉。', author: 'BDTool', category: 'tools',
      coreRequired: false, defaultEnabled: true, icon: 'terminal-square',
      permissions: ['process.spawn', 'workspace.read', 'workspace.write', 'ui.slot'],
      slots: ['header.actions', 'drawers', 'contextMenu.contributions'], sourceKind: 'builtin',
    },
    enabled: true, globalEnabled: true, workspaceOverrides: {}, settings: {},
    health: { healthy: true, message: '已就绪', checkedAtUtc: '' },
  },
  {
    manifest: {
      id: PLUGIN_IDS.ecosystem, name: 'Skill / Rule / MCP 生态中心', version: '1.0.0',
      description: '跨宿主 Rule、Skill 与 MCP 状态管理。', author: 'BDTool', category: 'ecosystem',
      coreRequired: false, defaultEnabled: true, icon: 'sparkles',
      permissions: ['workspace.read', 'workspace.write', 'ui.slot'],
      slots: ['sidebar.nav', 'settings.pages'], settingsPageId: 'skills', sourceKind: 'builtin',
    },
    enabled: true, globalEnabled: true, workspaceOverrides: {}, settings: {},
    health: { healthy: true, message: '已就绪', checkedAtUtc: '' },
  },
]

export type ExternalInspectorTabSlot = ExternalPluginInspectorTab & { pluginId: string; pluginName: string }
export type ExternalQuickPromptSlot = ExternalPluginQuickPrompt & { pluginId: string; pluginName: string }

interface PluginHostValue {
  plugins: PluginRuntimeInfo[]
  loading: boolean
  error: string
  pluginUpdates: Record<string, PluginUpdateInfo>
  checkingUpdates: boolean
  isEnabled: (pluginId: string) => boolean
  refresh: () => Promise<void>
  setEnabled: (pluginId: string, enabled: boolean, workspaceId?: string) => Promise<void>
  clearWorkspaceOverride: (pluginId: string, workspaceId: string) => Promise<void>
  updateSettings: (pluginId: string, settings: Record<string, string>) => Promise<void>
  importExternal: (directoryPath: string) => Promise<void>
  removeExternal: (pluginId: string) => Promise<void>
  checkUpdates: (pluginId?: string) => Promise<PluginUpdateInfo[]>
  updateExternalPlugin: (pluginId: string) => Promise<PluginUpdateInfo>
  externalInspectorTabs: ExternalInspectorTabSlot[]
  externalQuickPrompts: ExternalQuickPromptSlot[]
}

const PluginHostContext = createContext<PluginHostValue>({
  plugins: defaultBuiltInFallback,
  loading: false,
  error: '',
  pluginUpdates: {},
  checkingUpdates: false,
  isEnabled: () => true,
  refresh: async () => {},
  setEnabled: async () => {},
  clearWorkspaceOverride: async () => {},
  updateSettings: async () => {},
  importExternal: async () => {},
  removeExternal: async () => {},
  checkUpdates: async () => [],
  updateExternalPlugin: async () => ({ pluginId: '', sourceKind: 'external', currentVersion: '', hasUpdate: false, status: 'upToDate' }),
  externalInspectorTabs: [],
  externalQuickPrompts: [],
})

export function usePluginHost() {
  return useContext(PluginHostContext)
}

export function PluginHostProvider({
  online,
  workspaceId,
  children,
}: {
  online: boolean
  workspaceId?: string
  children: ReactNode
}) {
  const [plugins, setPlugins] = useState<PluginRuntimeInfo[]>(defaultBuiltInFallback)
  const [loading, setLoading] = useState(false)
  const [error, setError] = useState('')
  const [pluginUpdates, setPluginUpdates] = useState<Record<string, PluginUpdateInfo>>({})
  const [checkingUpdates, setCheckingUpdates] = useState(false)

  const applySnapshot = useCallback((snapshot?: PluginRegistrySnapshot) => {
    if (snapshot && Array.isArray(snapshot.plugins) && snapshot.plugins.length > 0) {
      setPlugins(snapshot.plugins)
    }
  }, [])

  const refresh = useCallback(async () => {
    if (!online) return
    setLoading(true)
    setError('')
    try {
      const snapshot = await pluginApi.list(workspaceId)
      applySnapshot(snapshot)
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : String(failure))
    } finally {
      setLoading(false)
    }
  }, [online, workspaceId, applySnapshot])

  useEffect(() => {
    if (!online) return
    void refresh()
  }, [online, workspaceId, refresh])

  useEffect(() => {
    function onPluginsUpdated(event: Event) {
      const snap = (event as CustomEvent<PluginRegistrySnapshot>).detail
      if (snap) applySnapshot(snap)
      else void refresh()
    }
    window.addEventListener('bdtool:plugins-updated', onPluginsUpdated)
    return () => window.removeEventListener('bdtool:plugins-updated', onPluginsUpdated)
  }, [applySnapshot, refresh])

  const enabledMap = useMemo(() => {
    const map = new Map<string, boolean>()
    for (const entry of plugins) {
      map.set(entry.manifest.id, entry.enabled)
    }
    return map
  }, [plugins])

  const isEnabled = useCallback((pluginId: string) => {
    if (enabledMap.has(pluginId)) return enabledMap.get(pluginId)!
    if (pluginId === PLUGIN_IDS.workflow && enabledMap.has(PLUGIN_IDS.formation)) {
      return enabledMap.get(PLUGIN_IDS.formation)!
    }
    if (pluginId === PLUGIN_IDS.formation && enabledMap.has(PLUGIN_IDS.workflow)) {
      return enabledMap.get(PLUGIN_IDS.workflow)!
    }
    return true
  }, [enabledMap])

  const setEnabled = useCallback(async (pluginId: string, enabled: boolean, targetWs?: string) => {
    const res = await pluginApi.setEnabled(pluginId, enabled, targetWs)
    applySnapshot(res.snapshot)
  }, [applySnapshot])

  const clearWorkspaceOverride = useCallback(async (pluginId: string, targetWs: string) => {
    const res = await pluginApi.clearWorkspaceOverride(pluginId, targetWs)
    applySnapshot(res.snapshot)
  }, [applySnapshot])

  const updateSettings = useCallback(async (pluginId: string, settings: Record<string, string>) => {
    const res = await pluginApi.updateSettings(pluginId, settings)
    applySnapshot(res.snapshot)
  }, [applySnapshot])

  const importExternal = useCallback(async (directoryPath: string) => {
    const res = await pluginApi.importExternal(directoryPath)
    applySnapshot(res.snapshot)
  }, [applySnapshot])

  const removeExternal = useCallback(async (pluginId: string) => {
    const res = await pluginApi.removeExternal(pluginId)
    applySnapshot(res.snapshot)
  }, [applySnapshot])

  const checkUpdates = useCallback(async (pluginId?: string) => {
    setCheckingUpdates(true)
    try {
      const res = await pluginApi.checkUpdates(pluginId, workspaceId)
      setPluginUpdates((prev) => {
        const next = { ...prev }
        for (const item of res.updates ?? []) {
          next[item.pluginId] = item
        }
        return next
      })
      return res.updates ?? []
    } finally {
      setCheckingUpdates(false)
    }
  }, [workspaceId])

  const updateExternalPlugin = useCallback(async (pluginId: string) => {
    const res = await pluginApi.updatePlugin(pluginId, workspaceId)
    applySnapshot(res.snapshot)
    setPluginUpdates((prev) => ({ ...prev, [pluginId]: res.updateResult }))
    return res.updateResult
  }, [applySnapshot, workspaceId])

  const externalInspectorTabs = useMemo<ExternalInspectorTabSlot[]>(() => {
    const list: ExternalInspectorTabSlot[] = []
    for (const p of plugins) {
      if (!p.enabled || !p.externalContributions?.inspectorTabs?.length) continue
      for (const tab of p.externalContributions.inspectorTabs) {
        list.push({ ...tab, pluginId: p.manifest.id, pluginName: p.manifest.name })
      }
    }
    return list
  }, [plugins])

  const externalQuickPrompts = useMemo<ExternalQuickPromptSlot[]>(() => {
    const list: ExternalQuickPromptSlot[] = []
    for (const p of plugins) {
      if (!p.enabled || !p.externalContributions?.quickPrompts?.length) continue
      for (const qp of p.externalContributions.quickPrompts) {
        list.push({ ...qp, pluginId: p.manifest.id, pluginName: p.manifest.name })
      }
    }
    return list
  }, [plugins])

  return (
    <PluginHostContext.Provider
      value={{
        plugins,
        loading,
        error,
        pluginUpdates,
        checkingUpdates,
        isEnabled,
        refresh,
        setEnabled,
        clearWorkspaceOverride,
        updateSettings,
        importExternal,
        removeExternal,
        checkUpdates,
        updateExternalPlugin,
        externalInspectorTabs,
        externalQuickPrompts,
      }}
    >
      {children}
    </PluginHostContext.Provider>
  )
}
