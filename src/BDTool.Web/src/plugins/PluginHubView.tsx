import { useMemo, useState } from 'react'
import {
  Blocks, CheckCircle2, Cpu, Download, FolderPlus, GitBranch, KeyRound, Network,
  Puzzle, RefreshCw, Shield, Sparkles, TerminalSquare, Trash2, Wrench,
} from 'lucide-react'
import { errorText } from '../lib/api'
import { ErrorLine } from '../components/ui'
import { StyledSelect } from '../components/StyledSelect'
import { usePluginHost } from './pluginRegistry'
import type { PluginCategory, PluginRuntimeInfo } from './types'

const categoryLabels: Record<string, string> = {
  all: '全部插件',
  models: 'AI 模型',
  engine: 'Unity 引擎',
  collaboration: '协作编队',
  tools: '开发工具',
  ecosystem: '生态同步',
  external: '外部扩展',
}

function pluginIcon(icon: string) {
  switch (icon) {
    case 'key-round': return <KeyRound size={16} />
    case 'cpu': return <Cpu size={16} />
    case 'network': return <Network size={16} />
    case 'git-branch': return <GitBranch size={16} />
    case 'terminal-square': return <TerminalSquare size={16} />
    case 'sparkles': return <Sparkles size={16} />
    default: return <Puzzle size={16} />
  }
}

export function PluginHubView({
  workspaceId,
  workspaceName,
  onOpenSettingsPage,
}: {
  workspaceId?: string
  workspaceName?: string
  onOpenSettingsPage?: (page: string) => void
}) {
  const { plugins, loading, error, pluginUpdates, checkingUpdates, refresh, setEnabled, clearWorkspaceOverride, updateSettings, importExternal, removeExternal, checkUpdates, updateExternalPlugin } = usePluginHost()
  const [category, setCategory] = useState<'all' | PluginCategory>('all')
  const [busyId, setBusyId] = useState('')
  const [localError, setLocalError] = useState('')
  const [notice, setNotice] = useState('')
  const [importPath, setImportPath] = useState('')
  const [expandedId, setExpandedId] = useState('')
  const [draftSettings, setDraftSettings] = useState<Record<string, Record<string, string>>>({})

  const filtered = useMemo(
    () => (category === 'all' ? plugins : plugins.filter((p) => p.manifest.category === category)),
    [plugins, category],
  )
  const enabledCount = plugins.filter((p) => p.enabled).length
  const externalCount = plugins.filter((p) => p.manifest.sourceKind === 'external').length

  async function runOp(key: string, fn: () => Promise<void>, successMessage?: string) {
    setBusyId(key)
    setLocalError('')
    setNotice('')
    try {
      await fn()
      if (successMessage) setNotice(successMessage)
    } catch (failure) {
      setLocalError(errorText(failure))
    } finally {
      setBusyId('')
    }
  }

  function settingValue(plugin: PluginRuntimeInfo, key: string, fallback: string) {
    return draftSettings[plugin.manifest.id]?.[key] ?? plugin.settings[key] ?? fallback
  }

  function updateDraftSetting(pluginId: string, key: string, value: string) {
    setDraftSettings((prev) => ({
      ...prev,
      [pluginId]: { ...(prev[pluginId] ?? {}), [key]: value },
    }))
  }

  return (
    <>
      <div className="settings-card settings-pad">
        <div className="bdtool-row-between">
          <div>
            <h3><Blocks size={15} /> 插件专区（Plugin Hub） <small>{enabledCount}/{plugins.length} 已启用</small></h3>
            <p className="muted">工作台基于微内核插件架构构建。所有核心能力与外部扩展均可按全局或当前项目灵活启用、停用与配置。</p>
          </div>
          <div className="bdtool-actions">
            <button
              type="button"
              className="secondary-button"
              disabled={checkingUpdates || externalCount === 0}
              onClick={() => void runOp('check-updates', async () => {
                const updates = await checkUpdates()
                const available = updates.filter((u) => u.hasUpdate).length
                setNotice(available > 0 ? `发现 ${available} 个外部插件有新版可更新` : '所有外部插件均为最新版本')
              })}
            >
              <Download size={14} />{checkingUpdates ? '检查中…' : '检查插件更新'}
            </button>
            <button type="button" className="secondary-button" onClick={() => void refresh()} disabled={loading}>
              <RefreshCw size={14} className={loading ? 'spin' : undefined} />刷新
            </button>
          </div>
        </div>
        <div className="bdtool-presets" role="tablist" aria-label="插件分类">
          {Object.entries(categoryLabels).map(([key, label]) => (
            <button
              key={key}
              type="button"
              className={`bdtool-chip ${category === key ? 'selected' : ''}`}
              onClick={() => setCategory(key as 'all' | PluginCategory)}
            >
              {label}
            </button>
          ))}
        </div>
      </div>

      <ErrorLine>{localError || error}</ErrorLine>
      {notice && <div className="bdtool-banner success" role="status"><CheckCircle2 size={14} /><span>{notice}</span></div>}

      <section className="settings-card settings-pad">
        <h3>已注册插件 <small>{filtered.length}</small></h3>
        <div className="bdtool-sublist">
          {filtered.map((plugin) => {
            const { manifest } = plugin
            const hasOverride = !!workspaceId && Object.prototype.hasOwnProperty.call(plugin.workspaceOverrides, workspaceId)
            const isExpanded = expandedId === manifest.id
            const busy = busyId === manifest.id
            const updateInfo = pluginUpdates[manifest.id]
            return (
              <article key={manifest.id} className={`bdtool-plugin-card ${plugin.enabled ? 'enabled' : 'disabled'}`}>
                <div className="bdtool-row-between">
                  <div className="bdtool-plugin-head">
                    <span className="bdtool-plugin-icon">{pluginIcon(manifest.icon)}</span>
                    <div>
                      <strong className="bdtool-profile-title">
                        <span>{manifest.name}</span>
                        <span className="bdtool-badge">{manifest.sourceKind === 'builtin' ? '官方内置' : '外部扩展'}</span>
                        <span className={`bdtool-badge ${plugin.enabled ? 'ready' : ''}`}>
                          {plugin.enabled ? '已启用' : '已停用'}
                        </span>
                        {manifest.sourceKind === 'builtin' && <span className="bdtool-badge">随客户端更新</span>}
                        {updateInfo?.hasUpdate && <span className="bdtool-badge is-brand">可更新 v{updateInfo.latestVersion}</span>}
                        {!updateInfo?.hasUpdate && (updateInfo?.status === 'upToDate' || updateInfo?.status === 'updated') &&
                          <span className="bdtool-badge ready">已是最新</span>}
                        {hasOverride && <span className="bdtool-badge is-brand">本项目覆盖</span>}
                      </strong>
                      <small className="bdtool-profile-meta">{manifest.description}</small>
                      <small className="bdtool-profile-meta mono">
                        {manifest.id} · v{manifest.version} · {plugin.health.message || '就绪'}
                        {updateInfo?.error ? ` · 更新检查失败：${updateInfo.error}` : ''}
                      </small>
                    </div>
                  </div>
                  <div className="bdtool-actions">
                    {manifest.sourceKind === 'external' && (
                      <button
                        type="button"
                        className={updateInfo?.hasUpdate ? 'primary-button' : 'secondary-button'}
                        disabled={busy}
                        onClick={() => void runOp(manifest.id, async () => {
                          const res = await updateExternalPlugin(manifest.id)
                          setNotice(res.status === 'updated'
                            ? `${manifest.name} 已热更新至 v${res.currentVersion}`
                            : `${manifest.name} 已重载（v${res.currentVersion}）`)
                        })}
                      >
                        <Download size={13} />{updateInfo?.hasUpdate ? `更新至 v${updateInfo.latestVersion}` : (manifest.updateUrl ? '更新插件' : '重载插件')}
                      </button>
                    )}
                    {manifest.settingsPageId && onOpenSettingsPage && plugin.enabled && (
                      <button
                        type="button"
                        className="secondary-button"
                        onClick={() => onOpenSettingsPage(manifest.settingsPageId!)}
                      >
                        <Wrench size={13} />配置
                      </button>
                    )}
                    <button
                      type="button"
                      className="secondary-button"
                      onClick={() => setExpandedId(isExpanded ? '' : manifest.id)}
                    >
                      {isExpanded ? '收起详情' : '详情与权限'}
                    </button>
                    {manifest.sourceKind === 'external' && (
                      <button
                        type="button"
                        className="secondary-button"
                        aria-label={`卸载 ${manifest.name}`}
                        disabled={busy}
                        onClick={() => void runOp(manifest.id, () => removeExternal(manifest.id), `已卸载插件 ${manifest.name}`)}
                      >
                        <Trash2 size={13} />
                      </button>
                    )}
                    <input
                      className="settings-switch"
                      type="checkbox"
                      role="switch"
                      aria-label={`启用 ${manifest.name}`}
                      checked={plugin.globalEnabled}
                      disabled={busy || manifest.coreRequired}
                      onChange={(e) => void runOp(manifest.id, () => setEnabled(manifest.id, e.target.checked))}
                    />
                  </div>
                </div>

                {isExpanded && (
                  <div className="bdtool-model-picker-box">
                    <div className="bdtool-row-between">
                      <small className="muted bdtool-inline-meta"><Shield size={12} /> 声明权限：{manifest.permissions.join(', ') || '无'}</small>
                      <small className="muted">扩展槽：{manifest.slots.join(', ') || '无'}</small>
                    </div>

                    {workspaceId && (
                      <div className="bdtool-row-between">
                        <small className="muted">当前项目（{workspaceName || workspaceId}）覆盖策略：</small>
                        <div className="bdtool-actions">
                          <button
                            type="button"
                            className="secondary-button"
                            disabled={busy || manifest.coreRequired}
                            onClick={() => void runOp(
                              manifest.id,
                              () => setEnabled(manifest.id, !plugin.enabled, workspaceId),
                              `已为当前项目${plugin.enabled ? '停用' : '启用'} ${manifest.name}`,
                            )}
                          >
                            {plugin.enabled ? '仅在当前项目停用' : '仅在当前项目启用'}
                          </button>
                          {hasOverride && (
                            <button
                              type="button"
                              className="text-button"
                              disabled={busy}
                              onClick={() => void runOp(
                                manifest.id,
                                () => clearWorkspaceOverride(manifest.id, workspaceId),
                                '已恢复跟随全局开关',
                              )}
                            >
                              恢复跟随全局
                            </button>
                          )}
                        </div>
                      </div>
                    )}

                    {plugin.externalContributions && (
                      <div className="bdtool-sublist">
                        {plugin.externalContributions.quickPrompts.length > 0 && (
                          <small className="muted">快捷指令：{plugin.externalContributions.quickPrompts.map((q) => q.label).join(' · ')}</small>
                        )}
                        {plugin.externalContributions.inspectorTabs.length > 0 && (
                          <small className="muted">检视页签：{plugin.externalContributions.inspectorTabs.map((t) => t.title).join(' · ')}</small>
                        )}
                        {plugin.externalContributions.mcpServers.length > 0 && (
                          <small className="muted">MCP 服务：{plugin.externalContributions.mcpServers.map((m) => m.id).join(' · ')}</small>
                        )}
                        {plugin.externalContributions.settingsSchema.length > 0 && (
                          <div className="bdtool-form-grid">
                            {plugin.externalContributions.settingsSchema.map((field) => (
                              <label key={field.key}>
                                {field.label || field.key}
                                {field.type === 'select' && field.options.length > 0 ? (
                                  <StyledSelect
                                    aria-label={field.label || field.key}
                                    value={settingValue(plugin, field.key, field.default)}
                                    onChange={(val) => updateDraftSetting(manifest.id, field.key, val)}
                                  >
                                    {field.options.map((opt) => <option key={opt} value={opt}>{opt}</option>)}
                                  </StyledSelect>
                                ) : (
                                  <input
                                    value={settingValue(plugin, field.key, field.default)}
                                    onChange={(e) => updateDraftSetting(manifest.id, field.key, e.target.value)}
                                  />
                                )}
                              </label>
                            ))}
                            <div className="bdtool-actions">
                              <button
                                type="button"
                                className="primary-button"
                                disabled={busy}
                                onClick={() => {
                                  const next: Record<string, string> = {}
                                  for (const f of plugin.externalContributions!.settingsSchema) {
                                    next[f.key] = settingValue(plugin, f.key, f.default)
                                  }
                                  void runOp(manifest.id, () => updateSettings(manifest.id, next), '插件参数已保存')
                                }}
                              >
                                保存插件设置
                              </button>
                            </div>
                          </div>
                        )}
                      </div>
                    )}
                  </div>
                )}
              </article>
            )
          })}
        </div>
      </section>

      <section className="settings-card settings-pad">
        <h3><FolderPlus size={15} /> 加载外部声明式插件（bdtool-plugin.json）</h3>
        <p className="muted">支持从本地目录导入或自动扫描 %LOCALAPPDATA%\BDTool\plugins\ 与工作区 .bdtool\plugins\ 下的插件包，无需重新编译主程序即可扩展快捷指令、MCP 服务与检视面板。</p>
        <div className="bdtool-inline-add">
          <input
            value={importPath}
            onChange={(e) => setImportPath(e.target.value)}
            placeholder="输入包含 bdtool-plugin.json 的插件目录路径…"
            aria-label="外部插件目录路径"
          />
          <button
            type="button"
            className="primary-button"
            disabled={busyId === 'import' || !importPath.trim()}
            onClick={() => void runOp('import', async () => {
              await importExternal(importPath.trim())
              setImportPath('')
            }, '外部插件导入并启用成功')}
          >
            导入插件
          </button>
        </div>
      </section>
    </>
  )
}
