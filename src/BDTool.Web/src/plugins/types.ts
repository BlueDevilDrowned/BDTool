export const PLUGIN_IDS = {
  modelHub: 'bdtool.model-hub',
  unity: 'bdtool.unity',
  workflow: 'bdtool.workflow',
  formation: 'bdtool.formation',
  git: 'bdtool.git',
  terminal: 'bdtool.terminal',
  ecosystem: 'bdtool.ecosystem',
} as const

export type PluginCategory = 'models' | 'engine' | 'collaboration' | 'tools' | 'ecosystem' | 'external'
export type PluginSourceKind = 'builtin' | 'external'

export interface PluginManifest {
  id: string
  name: string
  version: string
  description: string
  author: string
  category: PluginCategory | string
  coreRequired: boolean
  defaultEnabled: boolean
  icon: string
  permissions: string[]
  slots: string[]
  settingsPageId?: string | null
  sourceKind: PluginSourceKind | string
  rootPath?: string | null
  updateUrl?: string | null
  downloadUrl?: string | null
  packageSha256?: string | null
  releaseNotes?: string | null
}

export interface PluginUpdateInfo {
  pluginId: string
  sourceKind: PluginSourceKind | string
  currentVersion: string
  latestVersion?: string | null
  hasUpdate: boolean
  status: 'upToDate' | 'updateAvailable' | 'local' | 'updated' | 'reloaded' | 'error' | string
  downloadUrl?: string | null
  packageSha256?: string | null
  releaseNotes?: string | null
  error?: string | null
}

export interface PluginUpdateCheckSnapshot {
  updates: PluginUpdateInfo[]
  checkedAtUtc: string
}

export interface ExternalPluginMcpServer {
  id: string
  command: string
  args: string[]
  description?: string | null
}

export interface ExternalPluginQuickPrompt {
  id: string
  label: string
  prompt: string
}

export interface ExternalPluginInspectorTab {
  id: string
  title: string
  entryHtml: string
}

export interface ExternalPluginSettingField {
  key: string
  label: string
  type: 'text' | 'select' | string
  options: string[]
  default: string
}

export interface ExternalPluginContributions {
  mcpServers: ExternalPluginMcpServer[]
  quickPrompts: ExternalPluginQuickPrompt[]
  inspectorTabs: ExternalPluginInspectorTab[]
  settingsSchema: ExternalPluginSettingField[]
}

export interface PluginHealthStatus {
  healthy: boolean
  message: string
  checkedAtUtc: string
}

export interface PluginRuntimeInfo {
  manifest: PluginManifest
  enabled: boolean
  globalEnabled: boolean
  workspaceOverrides: Record<string, boolean>
  settings: Record<string, string>
  health: PluginHealthStatus
  externalContributions?: ExternalPluginContributions | null
}

export interface PluginRegistrySnapshot {
  plugins: PluginRuntimeInfo[]
  loadedAtUtc: string
}
