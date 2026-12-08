import { useCallback, useEffect, useMemo, useState } from 'react'
import { CheckCircle2, KeyRound, Layers, Pencil, Plus, RefreshCw, ShieldCheck, Star, Trash2, Zap } from 'lucide-react'
import { bdtoolApi } from '../lib/bdtoolApi'
import type { BdtoolModelProbeResult, BdtoolModelProfile, ModelProviderKind } from '../lib/bdtoolApi'
import { errorText } from '../lib/api'
import { useContextMenu } from './ContextMenu'
import { StyledSelect } from './StyledSelect'
import { ErrorLine } from './ui'

interface Preset {
  label: string
  providerKind: ModelProviderKind
  baseUrl: string
  modelId: string
  cliCommand?: string
}

const presets: Preset[] = [
  { label: 'OpenAI (Chat)', providerKind: 'openAiCompatible', baseUrl: 'https://api.openai.com/v1', modelId: 'gpt-5.2' },
  { label: 'OpenAI Responses', providerKind: 'openAiResponses', baseUrl: 'https://api.openai.com/v1', modelId: 'gpt-5.2-codex' },
  { label: 'Anthropic Claude', providerKind: 'anthropic', baseUrl: 'https://api.anthropic.com', modelId: 'claude-sonnet-4-5' },
  { label: 'Google Gemini', providerKind: 'gemini', baseUrl: 'https://generativelanguage.googleapis.com', modelId: 'gemini-2.5-pro' },
  { label: 'DeepSeek', providerKind: 'openAiCompatible', baseUrl: 'https://api.deepseek.com/v1', modelId: 'deepseek-chat' },
  { label: 'Ollama 本地', providerKind: 'openAiCompatible', baseUrl: 'http://127.0.0.1:11434/v1', modelId: 'qwen2.5-coder:14b' },
  { label: 'Codex CLI', providerKind: 'codexCli', baseUrl: 'https://api.openai.com/v1', modelId: 'gpt-5.2-codex', cliCommand: 'codex' },
  { label: 'Claude Code CLI', providerKind: 'claudeCli', baseUrl: 'https://api.anthropic.com', modelId: 'claude-sonnet-4-5', cliCommand: 'claude' },
  { label: 'Custom ACP CLI', providerKind: 'acpCli', baseUrl: '', modelId: 'custom-acp', cliCommand: '' },
]

const providerLabels: Record<string, string> = {
  openAiCompatible: 'OpenAI 兼容',
  openAiResponses: 'OpenAI Responses',
  anthropic: 'Anthropic',
  gemini: 'Google Gemini',
  codexCli: 'Codex CLI',
  claudeCli: 'Claude Code CLI',
  acpCli: 'Custom ACP CLI',
  openCodeCli: 'OpenCode CLI',
}

function normalizeKind(kind: BdtoolModelProfile['providerKind']): ModelProviderKind {
  if (typeof kind === 'string') return kind as ModelProviderKind
  const map: ModelProviderKind[] = ['openAiCompatible', 'openAiResponses', 'anthropic', 'gemini', 'codexCli', 'claudeCli', 'acpCli', 'openCodeCli']
  return map[kind] ?? 'openAiCompatible'
}

export function formatContextLimit(tokens?: number): string {
  if (!tokens || !Number.isFinite(tokens) || tokens <= 0) return ''
  if (tokens >= 1_000_000) {
    const m = tokens / 1_000_000
    return `${Number.isInteger(m) ? m : m.toFixed(1)}M`
  }
  if (tokens >= 1_000) return `${Math.round(tokens / 1_000)}k`
  return String(tokens)
}

function effectiveEnabled(profile: BdtoolModelProfile): string[] {
  if (profile.enabledModelsConfigured || profile.enabledModels?.length) return profile.enabledModels ?? []
  return profile.modelId ? [profile.modelId] : []
}

function candidateModelsForProfile(profile: BdtoolModelProfile): string[] {
  const ordered = new Set<string>()
  for (const m of profile.enabledModels ?? []) if (m) ordered.add(m)
  if (profile.modelId) ordered.add(profile.modelId)
  for (const m of profile.discoveredModels ?? []) if (m) ordered.add(m)
  return [...ordered]
}

export function ModelProfilesSettings({ workspaceId, onProfilesChanged }: { workspaceId?: string; onProfilesChanged?: () => void }) {
  const [profiles, setProfiles] = useState<BdtoolModelProfile[]>([])
  const [activeId, setActiveId] = useState('')
  const [loading, setLoading] = useState(true)
  const [saving, setSaving] = useState(false)
  const [probingId, setProbingId] = useState('')
  const [updatingModelsId, setUpdatingModelsId] = useState('')
  const [expandedModelIds, setExpandedModelIds] = useState<Record<string, boolean>>({})
  const [customModelInputs, setCustomModelInputs] = useState<Record<string, string>>({})
  const [contextLimitInputs, setContextLimitInputs] = useState<Record<string, string>>({})
  const [probeResult, setProbeResult] = useState<BdtoolModelProbeResult | null>(null)
  const [syncMessage, setSyncMessage] = useState('')
  const [error, setError] = useState('')

  const [editingId, setEditingId] = useState<string | undefined>()
  const [displayName, setDisplayName] = useState('')
  const [providerKind, setProviderKind] = useState<ModelProviderKind>('openAiCompatible')
  const [baseUrl, setBaseUrl] = useState('https://api.openai.com/v1')
  const [modelId, setModelId] = useState('gpt-5.2')
  const [reasoningEffort, setReasoningEffort] = useState('medium')
  const [customCliCommand, setCustomCliCommand] = useState('')
  const [customCliArgs, setCustomCliArgs] = useState('')
  const [systemPrompt, setSystemPrompt] = useState('')
  const [apiKeyInput, setApiKeyInput] = useState('')
  const [clearKey, setClearKey] = useState(false)
  const { openContextMenu } = useContextMenu()

  const load = useCallback(async () => {
    setLoading(true)
    setError('')
    try {
      const data = await bdtoolApi.profiles()
      setProfiles(data.profiles)
      setActiveId(data.activeProfileId)
    } catch (failure) {
      setError(errorText(failure))
    } finally {
      setLoading(false)
    }
  }, [])

  useEffect(() => { void load() }, [load])

  const aggregatedSummary = useMemo(() => {
    const entries: Array<{ profileId: string; profileName: string; modelId: string; contextLimit?: number }> = []
    for (const p of profiles) {
      const kind = normalizeKind(p.providerKind)
      if (kind === 'codexCli' || kind === 'claudeCli' || kind === 'acpCli' || kind === 'openCodeCli') continue
      for (const m of effectiveEnabled(p)) {
        entries.push({ profileId: p.id, profileName: p.displayName, modelId: m, contextLimit: p.modelContextLimits?.[m] })
      }
    }
    return entries
  }, [profiles])

  function resetForm(preset?: Preset) {
    setEditingId(undefined)
    setDisplayName(preset ? preset.label : '')
    setProviderKind(preset?.providerKind ?? 'openAiCompatible')
    setBaseUrl(preset?.baseUrl ?? 'https://api.openai.com/v1')
    setModelId(preset?.modelId ?? '')
    setReasoningEffort('medium')
    setCustomCliCommand(preset?.cliCommand ?? '')
    setCustomCliArgs('')
    setSystemPrompt('')
    setApiKeyInput('')
    setClearKey(false)
  }

  function startEdit(profile: BdtoolModelProfile) {
    setEditingId(profile.id)
    setDisplayName(profile.displayName)
    setProviderKind(normalizeKind(profile.providerKind))
    setBaseUrl(profile.baseUrl)
    setModelId(profile.modelId)
    setReasoningEffort(profile.reasoningEffort || 'medium')
    setCustomCliCommand(profile.customCliCommand || '')
    setCustomCliArgs(profile.customCliArgs || '')
    setSystemPrompt(profile.systemPrompt || '')
    setApiKeyInput('')
    setClearKey(false)
  }

  async function save(setActive = false) {
    if (!displayName.trim() || !modelId.trim()) {
      setError('请填写配置名称与默认模型 ID')
      return
    }
    setSaving(true)
    setError('')
    setSyncMessage('')
    try {
      const existing = editingId ? profiles.find((p) => p.id === editingId) : undefined
      const primaryModel = modelId.trim()
      const currentEnabled = existing ? effectiveEnabled(existing) : []
      const nextEnabled = currentEnabled.includes(primaryModel) ? currentEnabled : [primaryModel, ...currentEnabled]
      const apiKey = clearKey ? '' : (apiKeyInput.trim() ? apiKeyInput.trim() : undefined)
      const res = await bdtoolApi.saveProfile({
        id: editingId,
        displayName: displayName.trim(),
        providerKind,
        baseUrl: baseUrl.trim(),
        modelId: primaryModel,
        reasoningEffort,
        customCliCommand: customCliCommand.trim(),
        customCliArgs: customCliArgs.trim(),
        systemPrompt: systemPrompt.trim(),
        apiKey,
        enabledModels: nextEnabled,
        discoveredModels: existing?.discoveredModels,
        setActive: setActive || !editingId,
      })
      setProfiles(res.profiles)
      setActiveId(res.activeProfileId)
      setApiKeyInput('')
      setClearKey(false)
      if (!editingId) {
        setEditingId(res.profile.id)
        setExpandedModelIds((prev) => ({ ...prev, [res.profile.id]: true }))
      }
      onProfilesChanged?.()
    } catch (failure) {
      setError(errorText(failure))
    } finally {
      setSaving(false)
    }
  }

  async function saveModelsForProfile(
    profile: BdtoolModelProfile,
    nextEnabled: string[],
    nextDiscovered?: string[],
    nextContextLimits?: Record<string, number>,
  ) {
    setUpdatingModelsId(profile.id)
    setError('')
    try {
      const res = await bdtoolApi.updateProfileModels(
        profile.id,
        nextEnabled,
        nextDiscovered ?? profile.discoveredModels,
        nextContextLimits,
      )
      setProfiles(res.profiles)
      setActiveId(res.activeProfileId)
      onProfilesChanged?.()
    } catch (failure) {
      setError(errorText(failure))
    } finally {
      setUpdatingModelsId('')
    }
  }

  async function saveModelContextLimit(profile: BdtoolModelProfile, targetModel: string) {
    const key = `${profile.id}::${targetModel}`
    const raw = (contextLimitInputs[key] ?? '').trim()
    const nextLimits: Record<string, number> = { ...(profile.modelContextLimits ?? {}) }
    if (!raw) {
      delete nextLimits[targetModel]
    } else {
      const parsed = Number(raw)
      if (!Number.isFinite(parsed) || parsed <= 0) {
        setError('上下文上限请输入正整数（单位 tokens，例如 128000）')
        return
      }
      nextLimits[targetModel] = Math.round(parsed)
    }
    await saveModelsForProfile(profile, effectiveEnabled(profile), profile.discoveredModels, nextLimits)
  }

  async function toggleModel(profile: BdtoolModelProfile, targetModel: string) {
    const current = effectiveEnabled(profile)
    const exists = current.includes(targetModel)
    const next = exists ? current.filter((m) => m !== targetModel) : [...current, targetModel]
    await saveModelsForProfile(profile, next)
  }

  async function addCustomModel(profile: BdtoolModelProfile) {
    const raw = (customModelInputs[profile.id] ?? '').trim()
    if (!raw) return
    const currentEnabled = effectiveEnabled(profile)
    const currentDiscovered = profile.discoveredModels ?? []
    const nextEnabled = currentEnabled.includes(raw) ? currentEnabled : [...currentEnabled, raw]
    const nextDiscovered = currentDiscovered.includes(raw) ? currentDiscovered : [...currentDiscovered, raw]
    setCustomModelInputs((prev) => ({ ...prev, [profile.id]: '' }))
    await saveModelsForProfile(profile, nextEnabled, nextDiscovered)
  }

  async function activate(id: string) {
    setError('')
    try {
      const res = await bdtoolApi.activateProfile(id)
      setProfiles(res.profiles)
      setActiveId(res.activeProfileId)
      onProfilesChanged?.()
    } catch (failure) {
      setError(errorText(failure))
    }
  }

  async function probe(id: string) {
    setProbingId(id)
    setError('')
    setProbeResult(null)
    try {
      const res = await bdtoolApi.probeProfile(id)
      setProbeResult(res)
      setExpandedModelIds((prev) => ({ ...prev, [id]: true }))
      const refreshed = await bdtoolApi.profiles()
      setProfiles(refreshed.profiles)
      setActiveId(refreshed.activeProfileId)
      onProfilesChanged?.()
    } catch (failure) {
      setError(errorText(failure))
    } finally {
      setProbingId('')
    }
  }

  async function syncCli(id: string, host: 'codex' | 'claude') {
    setError('')
    setSyncMessage('')
    try {
      const res = await bdtoolApi.syncCli(id, host, workspaceId)
      setSyncMessage(res.message || `已同步至 ${res.targetConfigPath}`)
    } catch (failure) {
      setError(errorText(failure))
    }
  }

  async function remove(id: string) {
    setError('')
    try {
      const res = await bdtoolApi.deleteProfile(id)
      setProfiles(res.profiles)
      setActiveId(res.activeProfileId)
      if (editingId === id) resetForm()
      onProfilesChanged?.()
    } catch (failure) {
      setError(errorText(failure))
    }
  }

  return <>
    <div className="settings-card settings-pad">
      <div className="bdtool-row-between">
        <div>
          <h3><KeyRound size={15} /> 多 Key 模型配置（嵌合模式）</h3>
          <p className="muted">API Key 经 Windows DPAPI 加密隔离存储。可同时启用多个 Key 下的不同模型，直接在对话左下角随时切换。</p>
        </div>
        <div className="bdtool-actions">
          <button type="button" className="secondary-button" onClick={() => resetForm()}><Plus size={14} />新建 Key</button>
          <button type="button" className="secondary-button" onClick={() => void load()} disabled={loading}><RefreshCw size={14} /></button>
        </div>
      </div>
      <div className="bdtool-presets">
        {presets.map((preset) => (
          <button type="button" key={preset.label} className="bdtool-chip" onClick={() => resetForm(preset)}>
            {preset.label}
          </button>
        ))}
      </div>
    </div>

    <div className="settings-card settings-pad">
      <div className="bdtool-row-between">
        <h3><Layers size={15} /> 当前嵌合模型池 <small>{aggregatedSummary.length} 个可用模型</small></h3>
      </div>
      {aggregatedSummary.length === 0 ? (
        <p className="muted">尚未启用任何直连模型；添加 API Key 并勾选需要启用的模型后，将自动出现在对话左下角模型选择器中。</p>
      ) : (
        <div className="bdtool-chip-list">
          {aggregatedSummary.map((entry) => {
            const limitBadge = formatContextLimit(entry.contextLimit)
            return (
              <span key={`${entry.profileId}:${entry.modelId}`} className="bdtool-badge ready">
                {entry.modelId} · {entry.profileName}{limitBadge ? ` · ${limitBadge}` : ''}
              </span>
            )
          })}
        </div>
      )}
    </div>

    <ErrorLine>{error}</ErrorLine>
    {syncMessage && <div className="bdtool-banner success" role="status"><CheckCircle2 size={14} /><span>{syncMessage}</span></div>}
    {probeResult && (
      <div className={`bdtool-banner ${probeResult.reachable ? 'success' : 'warn'}`} role="status">
        <div>
          <strong>{probeResult.reachable ? `连通成功 (${probeResult.latencyMs}ms)` : `探测失败 (${probeResult.statusCode})`}</strong>
          <small> · {probeResult.message}（可在下方 Key 卡片内勾选需要启用的模型）</small>
        </div>
      </div>
    )}

    <section className="settings-card settings-pad">
      <h3>已配置 Key 列表 <small>{profiles.length}</small></h3>
      {loading ? <p className="muted">正在加载配置…</p> : profiles.length === 0 ? <p className="muted">暂无配置，请点击上方预设或填写下方表单添加。</p> : (
        <ul className="settings-list">
          {profiles.map((p) => {
            const kind = normalizeKind(p.providerKind)
            const active = p.id === activeId || p.isActive
            const enabled = effectiveEnabled(p)
            const candidates = candidateModelsForProfile(p)
            const expanded = expandedModelIds[p.id] ?? (candidates.length > 1)
            const busyModels = updatingModelsId === p.id
            return (
              <li key={p.id} className={`bdtool-profile-item ${active ? 'active' : ''}`}
                onContextMenu={(event) => openContextMenu(event, [
                  ...(!active ? [{ id: 'activate', label: '设为默认 Key', icon: <Star size={13} />, onSelect: () => void activate(p.id) }] : []),
                  { id: 'probe', label: '拉取可用模型', icon: <Zap size={13} />, disabled: probingId === p.id, onSelect: () => void probe(p.id) },
                  { id: 'expand', label: expanded ? '收起模型勾选' : '展开模型勾选', icon: <Layers size={13} />, onSelect: () => setExpandedModelIds((prev) => ({ ...prev, [p.id]: !expanded })) },
                  { id: 'select-all', label: '全选此 Key 模型', disabled: busyModels || candidates.length === 0, onSelect: () => void saveModelsForProfile(p, candidates) },
                  { id: 'clear-models', label: '清空此 Key 模型', disabled: busyModels || enabled.length === 0, onSelect: () => void saveModelsForProfile(p, []) },
                  { id: 'sep-1', separator: true },
                  { id: 'sync-codex', label: '同步至 Codex CLI', onSelect: () => void syncCli(p.id, 'codex') },
                  { id: 'sync-claude', label: '同步至 Claude Code CLI', onSelect: () => void syncCli(p.id, 'claude') },
                  { id: 'sep-2', separator: true },
                  { id: 'edit', label: '编辑配置', icon: <Pencil size={13} />, onSelect: () => startEdit(p) },
                  { id: 'delete', label: '删除 Key', icon: <Trash2 size={13} />, danger: true, onSelect: () => void remove(p.id) },
                ])}>
                <div className="bdtool-row-between">
                  <div>
                    <strong className="bdtool-profile-title">
                      <span>{p.displayName}</span>
                      {active && <span className="bdtool-badge is-brand">默认 Key</span>}
                      <span className="bdtool-badge ready">已启用 {enabled.length} 个模型</span>
                    </strong>
                    <small className="bdtool-profile-meta">{providerLabels[kind] ?? kind} · {p.baseUrl || p.customCliCommand || '本地 CLI'}</small>
                    <small className="bdtool-profile-meta">密钥：{p.hasApiKey ? <span className="mono">{p.maskedApiKey} (DPAPI)</span> : '未设置'}</small>
                  </div>
                  <div className="bdtool-actions">
                    <button type="button" className="secondary-button" onClick={() => setExpandedModelIds((prev) => ({ ...prev, [p.id]: !expanded }))}>
                      {expanded ? '收起模型' : `选择模型 (${candidates.length})`}
                    </button>
                    <button type="button" className="secondary-button" onClick={() => void probe(p.id)} disabled={probingId === p.id}>
                      <Zap size={13} />{probingId === p.id ? '拉取中…' : '拉取模型'}
                    </button>
                    {!active && <button type="button" className="primary-button" onClick={() => void activate(p.id)}>设为默认</button>}
                    <button type="button" className="secondary-button" onClick={() => void syncCli(p.id, 'codex')} title="同步到 .codex（自动备份）">同步 Codex</button>
                    <button type="button" className="secondary-button" onClick={() => void syncCli(p.id, 'claude')} title="同步到 .claude（自动备份）">同步 Claude</button>
                    <button type="button" className="secondary-button" onClick={() => startEdit(p)}>编辑</button>
                    <button type="button" className="secondary-button" onClick={() => void remove(p.id)} aria-label={`删除 ${p.displayName}`}><Trash2 size={13} /></button>
                  </div>
                </div>

                {expanded && (
                  <div className="bdtool-model-picker-box">
                    <div className="bdtool-row-between">
                      <small className="muted">勾选此 Key 下参与嵌合模式的模型：</small>
                      <div className="bdtool-actions">
                        <button type="button" className="text-button" disabled={busyModels || candidates.length === 0}
                          onClick={() => void saveModelsForProfile(p, candidates)}>全选</button>
                        <button type="button" className="text-button" disabled={busyModels || enabled.length === 0}
                          onClick={() => void saveModelsForProfile(p, [])}>清空</button>
                      </div>
                    </div>
                    <div className="bdtool-model-grid">
                      {candidates.map((m) => {
                        const checked = enabled.includes(m)
                        const limit = p.modelContextLimits?.[m]
                        const limitLabel = formatContextLimit(limit)
                        const inputKey = `${p.id}::${m}`
                        const inputValue = contextLimitInputs[inputKey] ?? (limit != null ? String(limit) : '')
                        return (
                          <div key={m} className={`bdtool-model-row ${checked ? 'checked' : ''}`}>
                            <label className={`bdtool-model-toggle ${checked ? 'checked' : ''}`}>
                              <input type="checkbox" checked={checked} disabled={busyModels} onChange={() => void toggleModel(p, m)} />
                              <span className="mono truncate" title={m}>{m}</span>
                            </label>
                            <div className="bdtool-model-limit-controls">
                              {limitLabel && <span className="bdtool-badge bdtool-context-limit-badge" title={`上下文上限 ${limit?.toLocaleString()} tokens`}>{limitLabel}</span>}
                              <input
                                type="number"
                                min={1024}
                                step={1000}
                                className="bdtool-model-limit-input mono"
                                aria-label={`${m} 上下文上限`}
                                placeholder="tokens"
                                disabled={busyModels}
                                value={inputValue}
                                onChange={(e) => setContextLimitInputs((prev) => ({ ...prev, [inputKey]: e.target.value }))}
                                onKeyDown={(e) => {
                                  if (e.key === 'Enter') {
                                    e.preventDefault()
                                    void saveModelContextLimit(p, m)
                                  }
                                }}
                              />
                              <button
                                type="button"
                                className="text-button"
                                aria-label={`保存 ${m} 上下文上限`}
                                disabled={busyModels}
                                onClick={() => void saveModelContextLimit(p, m)}
                              >
                                保存
                              </button>
                            </div>
                          </div>
                        )
                      })}
                    </div>
                    <div className="bdtool-inline-add">
                      <input
                        value={customModelInputs[p.id] ?? ''}
                        onChange={(e) => setCustomModelInputs((prev) => ({ ...prev, [p.id]: e.target.value }))}
                        placeholder="手动添加模型 ID（如 gpt-5-mini / deepseek-reasoner）"
                        onKeyDown={(e) => {
                          if (e.key === 'Enter') {
                            e.preventDefault()
                            void addCustomModel(p)
                          }
                        }}
                      />
                      <button type="button" className="secondary-button" disabled={busyModels || !(customModelInputs[p.id] ?? '').trim()}
                        onClick={() => void addCustomModel(p)}><Plus size={13} />添加并启用</button>
                    </div>
                  </div>
                )}
              </li>
            )
          })}
        </ul>
      )}
    </section>

    <section className="settings-card settings-pad">
      <h3><ShieldCheck size={15} /> {editingId ? '编辑 Key 配置' : '新增 Key 配置'}</h3>
      <div className="bdtool-form-grid">
        <label>Key 名称<input value={displayName} onChange={(e) => setDisplayName(e.target.value)} placeholder="如：OpenAI 主力 / DeepSeek" /></label>
        <label>协议类型
          <StyledSelect aria-label="协议类型" value={providerKind} onChange={(val) => setProviderKind(val as ModelProviderKind)}>
            {Object.entries(providerLabels).map(([k, label]) => <option key={k} value={k}>{label}</option>)}
          </StyledSelect>
        </label>
        <label>API Base URL<input value={baseUrl} onChange={(e) => setBaseUrl(e.target.value)} placeholder="https://api.openai.com/v1" /></label>
        <label>默认模型 ID<input value={modelId} onChange={(e) => setModelId(e.target.value)} placeholder="gpt-5.2 / claude-sonnet-4-5" /></label>
        <label>推理强度
          <StyledSelect aria-label="推理强度" value={reasoningEffort} onChange={setReasoningEffort}>
            <option value="low">low</option>
            <option value="medium">medium</option>
            <option value="high">high</option>
          </StyledSelect>
        </label>
        <label>API Key（留空保持原密钥）
          <input type="password" value={apiKeyInput} onChange={(e) => { setApiKeyInput(e.target.value); setClearKey(false) }} placeholder={editingId ? '••••••••（留空不改）' : 'sk-...'} />
        </label>
        {(providerKind === 'codexCli' || providerKind === 'claudeCli' || providerKind === 'acpCli') && <>
          <label>CLI 命令<input value={customCliCommand} onChange={(e) => setCustomCliCommand(e.target.value)} placeholder="codex / claude / 可执行文件路径" /></label>
          <label>CLI 参数<input value={customCliArgs} onChange={(e) => setCustomCliArgs(e.target.value)} placeholder="可选附加参数" /></label>
        </>}
      </div>
      <label className="bdtool-field-full">系统提示词（可选）
        <textarea rows={2} value={systemPrompt} onChange={(e) => setSystemPrompt(e.target.value)} placeholder="附加给 Unity AI 助手的领域规则…" />
      </label>
      <div className="bdtool-row-between">
        {editingId ? <label className="settings-rules"><input type="checkbox" checked={clearKey} onChange={(e) => setClearKey(e.target.checked)} />清空已保存密钥</label> : <span />}
        <div className="bdtool-actions">
          <button type="button" className="secondary-button" disabled={saving} onClick={() => void save(false)}>保存</button>
          <button type="button" className="primary-button" disabled={saving} onClick={() => void save(true)}>{saving ? '保存中…' : '保存并设为默认'}</button>
        </div>
      </div>
    </section>
  </>
}
