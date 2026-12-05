import { useCallback, useEffect, useState } from 'react'
import { CheckCircle2, KeyRound, Plus, RefreshCw, ShieldCheck, Trash2, Zap } from 'lucide-react'
import { bdtoolApi } from '../lib/bdtoolApi'
import type { BdtoolModelProbeResult, BdtoolModelProfile, ModelProviderKind } from '../lib/bdtoolApi'
import { errorText } from '../lib/api'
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
}

function normalizeKind(kind: BdtoolModelProfile['providerKind']): ModelProviderKind {
  if (typeof kind === 'string') return kind as ModelProviderKind
  const map: ModelProviderKind[] = ['openAiCompatible', 'openAiResponses', 'anthropic', 'gemini', 'codexCli', 'claudeCli', 'acpCli']
  return map[kind] ?? 'openAiCompatible'
}

export function ModelProfilesSettings({ workspaceId, onProfilesChanged }: { workspaceId?: string; onProfilesChanged?: () => void }) {
  const [profiles, setProfiles] = useState<BdtoolModelProfile[]>([])
  const [activeId, setActiveId] = useState('')
  const [loading, setLoading] = useState(true)
  const [saving, setSaving] = useState(false)
  const [probingId, setProbingId] = useState('')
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
      setError('请填写配置名称与模型 ID')
      return
    }
    setSaving(true)
    setError('')
    setSyncMessage('')
    try {
      const apiKey = clearKey ? '' : (apiKeyInput.trim() ? apiKeyInput.trim() : undefined)
      const res = await bdtoolApi.saveProfile({
        id: editingId,
        displayName: displayName.trim(),
        providerKind,
        baseUrl: baseUrl.trim(),
        modelId: modelId.trim(),
        reasoningEffort,
        customCliCommand: customCliCommand.trim(),
        customCliArgs: customCliArgs.trim(),
        systemPrompt: systemPrompt.trim(),
        apiKey,
        setActive: setActive || !editingId,
      })
      setProfiles(res.profiles)
      setActiveId(res.activeProfileId)
      setApiKeyInput('')
      setClearKey(false)
      if (!editingId) setEditingId(res.profile.id)
      onProfilesChanged?.()
    } catch (failure) {
      setError(errorText(failure))
    } finally {
      setSaving(false)
    }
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
          <h3><KeyRound size={15} /> CC-Switch 模型端点与 DPAPI 加密密钥</h3>
          <p className="muted">API Key 经 Windows DPAPI 加密隔离存储于本机，界面仅展示脱敏掩码。</p>
        </div>
        <div className="bdtool-actions">
          <button type="button" className="secondary-button" onClick={() => resetForm()}><Plus size={14} />新建配置</button>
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

    <ErrorLine>{error}</ErrorLine>
    {syncMessage && <div className="bdtool-banner success" role="status"><CheckCircle2 size={14} /><span>{syncMessage}</span></div>}
    {probeResult && (
      <div className={`bdtool-banner ${probeResult.reachable ? 'success' : 'warn'}`} role="status">
        <div>
          <strong>{probeResult.reachable ? `连通成功 (${probeResult.latencyMs}ms)` : `探测失败 (${probeResult.statusCode})`}</strong>
          <small> · {probeResult.message}</small>
          {probeResult.discoveredModels.length > 0 && (
            <div className="bdtool-chip-list">
              {probeResult.discoveredModels.slice(0, 12).map((m) => (
                <button type="button" key={m} className="bdtool-chip" onClick={() => setModelId(m)} title="点击填入模型 ID">{m}</button>
              ))}
            </div>
          )}
        </div>
      </div>
    )}

    <section className="settings-card settings-pad">
      <h3>已保存配置 <small>{profiles.length}</small></h3>
      {loading ? <p className="muted">正在加载配置…</p> : profiles.length === 0 ? <p className="muted">暂无配置，请点击上方预设或填写下方表单添加。</p> : (
        <ul className="settings-list">
          {profiles.map((p) => {
            const kind = normalizeKind(p.providerKind)
            const active = p.id === activeId || p.isActive
            return (
              <li key={p.id} className={`bdtool-profile-item ${active ? 'active' : ''}`}>
                <div className="bdtool-row-between">
                  <div>
                    <strong>{p.displayName} {active && <span className="bdtool-badge brand">当前激活</span>}</strong>
                    <small>{providerLabels[kind] ?? kind} · <code>{p.modelId}</code> · {p.baseUrl || p.customCliCommand || '本地 CLI'}</small>
                    <small>密钥：{p.hasApiKey ? <span className="mono">{p.maskedApiKey} (DPAPI)</span> : '未设置'}</small>
                  </div>
                  <div className="bdtool-actions">
                    {!active && <button type="button" className="primary-button" onClick={() => void activate(p.id)}>设为当前</button>}
                    <button type="button" className="secondary-button" onClick={() => void probe(p.id)} disabled={probingId === p.id}>
                      <Zap size={13} />{probingId === p.id ? '探测中…' : '测速/拉取模型'}
                    </button>
                    <button type="button" className="secondary-button" onClick={() => void syncCli(p.id, 'codex')} title="同步到 .codex（自动备份）">同步 Codex</button>
                    <button type="button" className="secondary-button" onClick={() => void syncCli(p.id, 'claude')} title="同步到 .claude（自动备份）">同步 Claude</button>
                    <button type="button" className="secondary-button" onClick={() => startEdit(p)}>编辑</button>
                    <button type="button" className="secondary-button" onClick={() => void remove(p.id)} aria-label={`删除 ${p.displayName}`}><Trash2 size={13} /></button>
                  </div>
                </div>
              </li>
            )
          })}
        </ul>
      )}
    </section>

    <section className="settings-card settings-pad">
      <h3><ShieldCheck size={15} /> {editingId ? '编辑模型配置' : '新增模型配置'}</h3>
      <div className="bdtool-form-grid">
        <label>配置名称<input value={displayName} onChange={(e) => setDisplayName(e.target.value)} placeholder="如：OpenAI 主力" /></label>
        <label>协议类型
          <select value={providerKind} onChange={(e) => setProviderKind(e.target.value as ModelProviderKind)}>
            {Object.entries(providerLabels).map(([k, label]) => <option key={k} value={k}>{label}</option>)}
          </select>
        </label>
        <label>API Base URL<input value={baseUrl} onChange={(e) => setBaseUrl(e.target.value)} placeholder="https://api.openai.com/v1" /></label>
        <label>模型 ID<input value={modelId} onChange={(e) => setModelId(e.target.value)} placeholder="gpt-5.2 / claude-sonnet-4-5" /></label>
        <label>推理强度
          <select value={reasoningEffort} onChange={(e) => setReasoningEffort(e.target.value)}>
            <option value="low">low</option>
            <option value="medium">medium</option>
            <option value="high">high</option>
          </select>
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
          <button type="button" className="primary-button" disabled={saving} onClick={() => void save(true)}>{saving ? '保存中…' : '保存并设为当前'}</button>
        </div>
      </div>
    </section>
  </>
}
