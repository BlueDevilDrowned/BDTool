import { WORKBENCH_TOKEN_HEADER } from '../types/workbench'
import { ApiError, readToken } from './api'

export type ModelProviderKind =
  | 'openAiCompatible'
  | 'openAiResponses'
  | 'anthropic'
  | 'gemini'
  | 'codexCli'
  | 'claudeCli'
  | 'acpCli'
  | 'openCodeCli'

export interface BdtoolModelProfile {
  id: string
  displayName: string
  providerKind: ModelProviderKind | number
  baseUrl: string
  modelId: string
  reasoningEffort: string
  customCliCommand: string
  customCliArgs: string
  extraHeadersJson: string
  systemPrompt: string
  hasApiKey: boolean
  maskedApiKey: string
  enabledModels: string[]
  enabledModelsConfigured?: boolean
  discoveredModels: string[]
  modelContextLimits?: Record<string, number>
  isActive: boolean
  createdAtUtc: string
  updatedAtUtc: string
}

export interface BdtoolAggregatedModelEntry {
  selectionKey: string
  profileId: string
  profileName: string
  modelId: string
}

export interface BdtoolAggregatedModelGroup {
  profileId: string
  displayName: string
  providerKind: ModelProviderKind | number
  hasApiKey: boolean
  isActive: boolean
  models: BdtoolAggregatedModelEntry[]
}

export interface BdtoolAggregatedModelsResponse {
  activeProfileId: string
  groups: BdtoolAggregatedModelGroup[]
  totalModels: number
}

export interface BdtoolModelProfilesResponse {
  profiles: BdtoolModelProfile[]
  activeProfileId: string
}

export interface BdtoolModelProbeResult {
  profileId: string
  reachable: boolean
  latencyMs: number
  statusCode: number
  discoveredModels: string[]
  message: string
}

export interface BdtoolCliHostSyncResult {
  targetHost: string
  succeeded: boolean
  targetConfigPath: string
  backedUpPath: string
  message: string
}

export interface BdtoolUnityConsoleStatus {
  errors: number
  warnings: number
  logs: number
  compilationFailed?: boolean | null
  compiling?: boolean | null
  sampleAgeMs?: number | null
}

export interface BdtoolUnityConsoleEntry {
  sequence: number
  timestampUtc: string
  level: string
  severity?: string | null
  logType: string
  message: string
  file?: string | null
  line?: number | null
  column?: number | null
  errorCode?: string | null
  hasStackTrace: boolean
}

export interface BdtoolUnityConsoleResponse {
  available: boolean
  providerId: string
  consoleStatus?: BdtoolUnityConsoleStatus | null
  entries: BdtoolUnityConsoleEntry[]
  compilationFailed?: boolean | null
  compiling?: boolean | null
  errorMessage?: string | null
}

export interface BdtoolUnityStatus {
  projectPath: string
  activeProviderId: string
  consoleStatus?: BdtoolUnityConsoleStatus | null
  snapshot?: {
    appVersion?: string
    projectExists?: boolean
    editor?: {
      connected?: boolean
      status?: string
      unityVersion?: string
      processId?: number
      isPlaying?: boolean
      isPaused?: boolean
      blockingDialog?: string | null
    } | null
  }
  discover?: {
    currentProjectUnityVersion?: string
    installedEditors?: Array<{ version: string; executablePath: string; source: string }>
    runningEditors?: Array<{
      processId: number
      projectPath: string
      projectName: string
      unityVersion: string
      officialPipelineConnected: boolean
      officialPort: number
      akioBridgeConnected: boolean
      akioPort: number
    }>
  }
  packages?: {
    packages?: Array<{ name: string; resolvedVersion: string; source: string; isBdtoolManaged: boolean }>
    plugins?: Array<{ packageName: string; role: string; installed: boolean; declaredReference: string; localSourceAvailable: boolean }>
  }
  projectSettings?: {
    companyName?: string
    productName?: string
    bundleVersion?: string
    applicationIdentifier?: string
    scriptingDefineSymbols?: string
    runInBackground?: boolean
    buildScenes?: Array<{ path: string; enabled: boolean }>
  } | null
}

export interface BdtoolOperationEntry {
  id: string
  displayName: string
  domain: string
  description: string
  effect: string
  risk: string
  requiresEditor: boolean
  supportsDryRun: boolean
  inputSchemaJson: string
  resultSchemaJson: string
  availability: string
  availabilityNote: string
}

export interface BdtoolActivitySummary {
  activityId: string
  startedAt: string
  finishedAt?: string
  source: string
  operationId: string
  humanSummary?: string
  providerId: string
  status: string | number
  durationMilliseconds?: number
  errorCode: string
  hasArtifacts: boolean
}

export interface BdtoolArtifactItem {
  artifactId: string
  fileName: string
  relativePath: string
  contentType: string
  sizeBytes: number
  lastModifiedUtc: string
  contentUrl: string
}

async function bdRequest<T>(path: string, method = 'GET', body?: object): Promise<T> {
  const headers = new Headers({ Accept: 'application/json' })
  const token = readToken()
  if (token) headers.set(WORKBENCH_TOKEN_HEADER, token)
  if (body) headers.set('Content-Type', 'application/json')
  const response = await fetch(`/api/v1/bdtool${path}`, {
    method,
    headers,
    body: body ? JSON.stringify(body) : undefined,
    cache: 'no-store',
  })
  if (!response.ok) {
    const detail = response.headers.get('content-type')?.includes('json')
      ? await response.json().catch(() => undefined) as { message?: string; code?: string } | undefined
      : undefined
    throw new ApiError(response.status, detail?.message || `请求失败 (${response.status})`, detail?.code)
  }
  return response.status === 204 ? undefined as T : response.json() as Promise<T>
}

export function artifactContentSrc(url: string) {
  const token = readToken()
  if (!token) return url
  const parsed = new URL(url, window.location.href)
  parsed.searchParams.set('token', token)
  return parsed.pathname + parsed.search
}

export interface BdtoolArtifactImageRef {
  key: string
  label: string
  src: string
  relativePath?: string
  artifactId?: string
  width?: number
  height?: number
}

const IMAGE_EXT_RE = /\.(png|jpe?g|webp|gif|svg)$/i

export function buildArtifactContentUrl(
  ref: { artifactId?: string; relativePath?: string },
  workspaceId?: string,
) {
  const wsParam = `workspaceId=${encodeURIComponent(workspaceId ?? '')}`
  if (ref.artifactId) {
    return artifactContentSrc(`/api/v1/bdtool/artifacts/${encodeURIComponent(ref.artifactId)}/content?${wsParam}`)
  }
  if (ref.relativePath) {
    return artifactContentSrc(`/api/v1/bdtool/artifacts/by-path/content?relativePath=${encodeURIComponent(ref.relativePath)}&${wsParam}`)
  }
  return ''
}

export function extractImageArtifactsFromPayload(
  payload: unknown,
  workspaceId?: string,
): BdtoolArtifactImageRef[] {
  if (!payload || typeof payload !== 'object') return []
  const obj = payload as Record<string, unknown>
  const found: BdtoolArtifactImageRef[] = []
  const seen = new Set<string>()

  const pushRef = (
    artifactId: string | undefined,
    relativePath: string | undefined,
    label: string,
    contentType?: string,
    width?: number,
    height?: number,
  ) => {
    const isImage = (contentType && contentType.startsWith('image/'))
      || (relativePath && IMAGE_EXT_RE.test(relativePath))
      || (label && IMAGE_EXT_RE.test(label))
    if (!isImage || (!artifactId && !relativePath)) return
    const src = buildArtifactContentUrl({ artifactId, relativePath }, workspaceId)
    if (!src) return
    const dedupKey = artifactId || relativePath || src
    if (seen.has(dedupKey)) return
    seen.add(dedupKey)
    found.push({ key: dedupKey, label, src, relativePath, artifactId, width, height })
  }

  const artifacts = obj.artifacts
  if (Array.isArray(artifacts)) {
    for (const item of artifacts) {
      if (!item || typeof item !== 'object') continue
      const art = item as Record<string, unknown>
      const artifactId = typeof art.artifactId === 'string' ? art.artifactId : undefined
      const relativePath = typeof art.relativePath === 'string' ? art.relativePath : undefined
      const fileName = typeof art.fileName === 'string' ? art.fileName : undefined
      const contentType = typeof art.contentType === 'string' ? art.contentType : undefined
      pushRef(artifactId, relativePath, fileName || relativePath || artifactId || '截图预览', contentType)
    }
  }

  const data = obj.data && typeof obj.data === 'object' ? (obj.data as Record<string, unknown>) : undefined
  if (data) {
    const width = typeof data.width === 'number' ? data.width : undefined
    const height = typeof data.height === 'number' ? data.height : undefined
    const nestedArtifact = data.artifact && typeof data.artifact === 'object'
      ? (data.artifact as Record<string, unknown>)
      : undefined
    if (nestedArtifact) {
      pushRef(
        typeof nestedArtifact.artifactId === 'string' ? nestedArtifact.artifactId : undefined,
        typeof nestedArtifact.relativePath === 'string' ? nestedArtifact.relativePath : undefined,
        typeof nestedArtifact.fileName === 'string' ? nestedArtifact.fileName : '截图预览',
        typeof nestedArtifact.contentType === 'string' ? nestedArtifact.contentType : undefined,
        width,
        height,
      )
    }
    const artId = typeof data.artifactId === 'string' ? data.artifactId : undefined
    const artPath = typeof data.artifactPath === 'string'
      ? data.artifactPath
      : typeof data.screenshotPath === 'string'
        ? data.screenshotPath
        : undefined
    if (artId || artPath) {
      const viewLabel = typeof data.view === 'string' && data.view ? `${data.view} 截图` : '截图预览'
      pushRef(artId, artPath, artPath?.split('/').pop() || viewLabel, artPath ? undefined : 'image/png', width, height)
    }
  }

  return found
}

export function extractImageArtifactsFromToolOutput(
  outputText: string,
  workspaceId?: string,
): BdtoolArtifactImageRef[] {
  if (!outputText) return []
  const cleaned = outputText.replace(/^\[ActivityId:\s*[a-f0-9-]+\]\s*/i, '').trim()
  if (!cleaned.startsWith('{')) return []
  try {
    return extractImageArtifactsFromPayload(JSON.parse(cleaned), workspaceId)
  } catch {
    return []
  }
}

export function formatModelSelectionLabel(value: string, groups?: BdtoolAggregatedModelGroup[]): string {
  if (!value) return ''
  if (value.startsWith('agg::')) {
    const [, profileId, modelId] = value.split('::', 3)
    const groupName = groups?.find((g) => g.profileId === profileId)?.displayName
    return groupName ? `${modelId} · ${groupName}` : (modelId || value)
  }
  if (value.includes('::')) {
    return value.split('::', 2)[1] || value
  }
  return value
}

export const bdtoolApi = {
  profiles: () => bdRequest<BdtoolModelProfilesResponse>('/profiles'),
  saveProfile: (payload: {
    id?: string
    displayName: string
    providerKind: ModelProviderKind
    baseUrl: string
    modelId: string
    reasoningEffort: string
    customCliCommand?: string
    customCliArgs?: string
    extraHeadersJson?: string
    systemPrompt?: string
    apiKey?: string | null
    enabledModels?: string[]
    discoveredModels?: string[]
    setActive?: boolean
  }) => bdRequest<{ profile: BdtoolModelProfile } & BdtoolModelProfilesResponse>('/profiles', 'POST', payload),
  updateProfileModels: (
    id: string,
    enabledModels: string[],
    discoveredModels?: string[],
    modelContextLimits?: Record<string, number>,
  ) =>
    bdRequest<{ profile: BdtoolModelProfile } & BdtoolModelProfilesResponse>(
      `/profiles/${encodeURIComponent(id)}/models`,
      'PUT',
      modelContextLimits !== undefined
        ? { enabledModels, discoveredModels, modelContextLimits }
        : { enabledModels, discoveredModels },
    ),
  aggregatedModels: () => bdRequest<BdtoolAggregatedModelsResponse>('/models/aggregated'),
  activateProfile: (id: string) => bdRequest<BdtoolModelProfilesResponse>(`/profiles/${encodeURIComponent(id)}/activate`, 'POST', {}),
  probeProfile: (id: string) => bdRequest<BdtoolModelProbeResult>(`/profiles/${encodeURIComponent(id)}/probe`, 'POST', {}),
  syncCli: (id: string, targetHost: 'codex' | 'claude', workspaceId?: string) =>
    bdRequest<BdtoolCliHostSyncResult>(`/profiles/${encodeURIComponent(id)}/sync-cli`, 'POST', { targetHost, workspaceId }),
  deleteProfile: (id: string) => bdRequest<BdtoolModelProfilesResponse>(`/profiles/${encodeURIComponent(id)}`, 'DELETE'),

  unityStatus: (workspaceId?: string) =>
    bdRequest<BdtoolUnityStatus>(`/unity/status${workspaceId ? `?workspaceId=${encodeURIComponent(workspaceId)}` : ''}`),
  unityConsole: (workspaceId?: string, level: 'log' | 'warn' | 'error' = 'warn', tail = 20) => {
    const params = new URLSearchParams({ level, tail: String(tail) })
    if (workspaceId) params.set('workspaceId', workspaceId)
    return bdRequest<BdtoolUnityConsoleResponse>(`/unity/console?${params.toString()}`)
  },
  launchUnity: (workspaceId?: string, editorPath?: string, dryRun = false) =>
    bdRequest<{ status: string | number; data?: { message?: string; processId?: number } }>('/unity/launch', 'POST', { workspaceId, editorPath, dryRun }),
  setupUnityPlugins: (workspaceId?: string, provider = 'both', dryRun = false) =>
    bdRequest<{ status: string | number; data?: { summary?: string } }>('/unity/packages/setup', 'POST', { workspaceId, provider, sourceMode: 'auto', includeTestFramework: true, dryRun }),
  installUnityPackage: (workspaceId: string | undefined, packageName: string, versionOrReference = '') =>
    bdRequest<{ status: string | number; data?: { message?: string } }>('/unity/packages/install', 'POST', { workspaceId, packageName, versionOrReference, sourceMode: 'auto', dryRun: false }),
  removeUnityPackage: (workspaceId: string | undefined, packageName: string) =>
    bdRequest<{ status: string | number; data?: { message?: string } }>('/unity/packages/remove', 'POST', { workspaceId, packageName, dryRun: false }),
  updateUnitySettings: (payload: Record<string, unknown>) =>
    bdRequest<{ status: string | number; data?: Record<string, unknown> }>('/unity/settings', 'POST', payload),
  bootstrapProject: (workspaceId?: string, provider = 'both') =>
    bdRequest<{ status: string | number; data?: { summary?: string } }>('/unity/bootstrap', 'POST', {
      workspaceId, provider, sourceMode: 'auto', installPlugins: true, installSkills: true, installAgents: true, setupCodexMcp: true, setupMcpJson: true, dryRun: false,
    }),
  switchProvider: (workspaceId: string | undefined, providerId: 'akio' | 'official') =>
    bdRequest<BdtoolUnityStatus>('/provider', 'POST', { workspaceId, providerId }),

  operations: (workspaceId?: string) =>
    bdRequest<{ activeProviderId: string; operations: BdtoolOperationEntry[] }>(`/operations${workspaceId ? `?workspaceId=${encodeURIComponent(workspaceId)}` : ''}`),
  executeOperation: (workspaceId: string | undefined, operationId: string, inputJson: string, dryRun: boolean, timeoutSeconds = 60) =>
    bdRequest<{ activityId: string; result: unknown }>('/operations/execute', 'POST', { workspaceId, operationId, inputJson, dryRun, timeoutSeconds }),

  activity: (workspaceId?: string, activityId?: string, limit = 40) => {
    const params = new URLSearchParams()
    if (workspaceId) params.set('workspaceId', workspaceId)
    if (activityId) params.set('activityId', activityId)
    params.set('limit', String(limit))
    return bdRequest<{ summaries: BdtoolActivitySummary[]; detail: unknown }>(`/activity?${params.toString()}`)
  },
  artifacts: (workspaceId?: string, limit = 60) => {
    const params = new URLSearchParams()
    if (workspaceId) params.set('workspaceId', workspaceId)
    params.set('limit', String(limit))
    return bdRequest<{ totalCount: number; items: BdtoolArtifactItem[] }>(`/artifacts?${params.toString()}`)
  },
}
