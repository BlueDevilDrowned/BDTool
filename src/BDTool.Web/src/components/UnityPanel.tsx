import { useCallback, useEffect, useState } from 'react'
import { CheckCircle2, Copy, Cpu, Download, Play, RefreshCw, Rocket, Settings, Trash2 } from 'lucide-react'
import { bdtoolApi } from '../lib/bdtoolApi'
import type { BdtoolUnityStatus } from '../lib/bdtoolApi'
import { errorText } from '../lib/api'
import { copyText } from '../lib/clipboard'
import { useContextMenu } from './ContextMenu'
import { ErrorLine } from './ui'

export function UnityPanel({
  workspaceId,
  active,
  onStatusLoaded,
}: {
  workspaceId?: string
  active: boolean
  onStatusLoaded?: (status: BdtoolUnityStatus) => void
}) {
  const [status, setStatus] = useState<BdtoolUnityStatus | null>(null)
  const [loading, setLoading] = useState(false)
  const [busy, setBusy] = useState('')
  const [notice, setNotice] = useState('')
  const [error, setError] = useState('')

  const [companyName, setCompanyName] = useState('')
  const [productName, setProductName] = useState('')
  const [bundleVersion, setBundleVersion] = useState('')
  const [appId, setAppId] = useState('')
  const [defines, setDefines] = useState('')
  const [runInBg, setRunInBg] = useState(true)
  const [pkgName, setPkgName] = useState('')
  const [pkgVer, setPkgVer] = useState('')
  const { openContextMenu } = useContextMenu()

  const refresh = useCallback(async () => {
    if (!active) return
    setLoading(true)
    setError('')
    try {
      const next = await bdtoolApi.unityStatus(workspaceId)
      setStatus(next)
      onStatusLoaded?.(next)
      if (next.projectSettings) {
        setCompanyName(next.projectSettings.companyName ?? '')
        setProductName(next.projectSettings.productName ?? '')
        setBundleVersion(next.projectSettings.bundleVersion ?? '')
        setAppId(next.projectSettings.applicationIdentifier ?? '')
        setDefines(next.projectSettings.scriptingDefineSymbols ?? '')
        setRunInBg(next.projectSettings.runInBackground ?? true)
      }
    } catch (failure) {
      setError(errorText(failure))
    } finally {
      setLoading(false)
    }
  }, [active, workspaceId, onStatusLoaded])

  useEffect(() => {
    if (active) void refresh()
  }, [active, refresh])

  async function runAction(key: string, action: () => Promise<string>) {
    setBusy(key)
    setError('')
    setNotice('')
    try {
      const msg = await action()
      setNotice(msg)
      await refresh()
    } catch (failure) {
      setError(errorText(failure))
    } finally {
      setBusy('')
    }
  }

  const editor = status?.snapshot?.editor
  const runningEditors = status?.discover?.runningEditors ?? []
  const plugins = status?.packages?.plugins ?? []

  return <div className="bdtool-stack">
    <section className="inspector-card"
      onContextMenu={(event) => openContextMenu(event, [
        { id: 'u-refresh', label: '刷新 Unity 状态', icon: <RefreshCw size={13} />, onSelect: () => void refresh() },
        ...(status?.projectPath ? [{ id: 'u-copy-path', label: '复制工程路径', icon: <Copy size={13} />, onSelect: () => { void copyText(status.projectPath).catch(() => {}) } }] : []),
        { id: 'u-plugin', label: '一键安装 / 校验双轨插件', icon: <Download size={13} />, onSelect: () => void runAction('setupPlugins', async () => (await bdtoolApi.setupUnityPlugins(workspaceId, 'both', false)).data?.summary || '双轨插件配置完成') },
      ])}>
      <header className="inspector-section-header">
        <h3><Cpu size={14} /> Unity 编辑器与 Provider</h3>
        <button type="button" className="icon-button" aria-label="刷新 Unity 状态" onClick={() => void refresh()} disabled={loading}>
          <RefreshCw size={13} className={loading ? 'spin' : undefined} />
        </button>
      </header>
      <dl className="inspector-source">
        <div><dt>状态</dt><dd>{editor?.connected ? `已连接 (${editor.unityVersion || 'Unity'})` : (editor?.status || '未连接')}</dd></div>
        <div><dt>工程版本</dt><dd className="mono">{status?.discover?.currentProjectUnityVersion || '未知'}</dd></div>
        <div><dt>Provider</dt><dd className="bdtool-actions">
          {(['akio', 'official'] as const).map((p) => (
            <button
              type="button"
              key={p}
              className={`bdtool-chip ${status?.activeProviderId === p ? 'selected' : ''}`}
              disabled={!!busy}
              onClick={() => void runAction(`prov:${p}`, async () => {
                await bdtoolApi.switchProvider(workspaceId, p)
                return `已切换 Editor Provider 为 ${p}`
              })}
            >{p}</button>
          ))}
        </dd></div>
      </dl>
      <div className="bdtool-actions bdtool-mt">
        <button type="button" className="primary-button" disabled={!!busy} onClick={() => void runAction('launch', async () => {
          const res = await bdtoolApi.launchUnity(workspaceId)
          return res.data?.message || '已触发 Unity 关联/启动'
        })}><Play size={13} />{busy === 'launch' ? '启动中…' : '关联 / 启动 Unity'}</button>
        <button type="button" className="secondary-button" disabled={!!busy} onClick={() => void runAction('bootstrap', async () => {
          const res = await bdtoolApi.bootstrapProject(workspaceId, 'both')
          return res.data?.summary || '项目插件、Skill 与 MCP 已初始化'
        })}><Rocket size={13} />{busy === 'bootstrap' ? '初始化中…' : '一键配置项目'}</button>
      </div>
      {runningEditors.length > 0 && (
        <div className="bdtool-sublist">
          <small className="muted">运行中实例：{runningEditors.length}</small>
          {runningEditors.map((r) => (
            <div key={r.processId} className="bdtool-mini-row">
              <strong className="truncate">{r.projectName}</strong>
              <span className="mono">PID {r.processId} · {r.unityVersion}</span>
            </div>
          ))}
        </div>
      )}
    </section>

    <ErrorLine>{error}</ErrorLine>
    {notice && <div className="bdtool-banner success" role="status"><CheckCircle2 size={14} /><span>{notice}</span></div>}

    <section className="inspector-card">
      <header className="inspector-section-header">
        <h3>UPM 插件健康度</h3>
        <button type="button" className="secondary-button" disabled={!!busy} onClick={() => void runAction('setupPlugins', async () => {
          const res = await bdtoolApi.setupUnityPlugins(workspaceId, 'both', false)
          return res.data?.summary || '双轨插件配置完成'
        })}>一键安装双轨插件</button>
      </header>
      {plugins.length === 0 ? <p className="panel-empty">未检测到 Unity Packages/manifest.json</p> : (
        <div className="bdtool-sublist">
          {plugins.map((pl) => (
            <div key={pl.packageName} className="bdtool-mini-row">
              <div>
                <strong className="mono">{pl.packageName}</strong>
                <small>{pl.role} · {pl.installed ? '已安装' : '未安装'}</small>
              </div>
              {pl.installed ? (
                <button type="button" className="icon-button" title="卸载插件" disabled={!!busy} onClick={() => void runAction(`rm:${pl.packageName}`, async () => {
                  const res = await bdtoolApi.removeUnityPackage(workspaceId, pl.packageName)
                  return res.data?.message || `已卸载 ${pl.packageName}`
                })}><Trash2 size={13} /></button>
              ) : (
                <button type="button" className="secondary-button" disabled={!!busy} onClick={() => void runAction(`in:${pl.packageName}`, async () => {
                  const res = await bdtoolApi.installUnityPackage(workspaceId, pl.packageName)
                  return res.data?.message || `已安装 ${pl.packageName}`
                })}><Download size={13} />安装</button>
              )}
            </div>
          ))}
        </div>
      )}
      <div className="bdtool-inline-add">
        <input value={pkgName} onChange={(e) => setPkgName(e.target.value)} placeholder="com.unity.cinemachine" />
        <input value={pkgVer} onChange={(e) => setPkgVer(e.target.value)} placeholder="版本(可选)" />
        <button type="button" className="secondary-button" disabled={!!busy || !pkgName.trim()} onClick={() => void runAction('installCustom', async () => {
          const res = await bdtoolApi.installUnityPackage(workspaceId, pkgName.trim(), pkgVer.trim())
          setPkgName('')
          setPkgVer('')
          return res.data?.message || '安装包成功'
        })}>安装 UPM</button>
      </div>
    </section>

    {status?.projectSettings && (
      <section className="inspector-card">
        <header className="inspector-section-header"><h3><Settings size={14} /> ProjectSettings</h3></header>
        <div className="bdtool-form-compact">
          <label>Company<input value={companyName} onChange={(e) => setCompanyName(e.target.value)} /></label>
          <label>Product<input value={productName} onChange={(e) => setProductName(e.target.value)} /></label>
          <label>Version<input value={bundleVersion} onChange={(e) => setBundleVersion(e.target.value)} /></label>
          <label>App ID<input value={appId} onChange={(e) => setAppId(e.target.value)} /></label>
          <label>Defines<input value={defines} onChange={(e) => setDefines(e.target.value)} /></label>
          <label className="settings-rules"><input type="checkbox" checked={runInBg} onChange={(e) => setRunInBg(e.target.checked)} />后台运行 (RunInBackground)</label>
          <button type="button" className="primary-button" disabled={!!busy} onClick={() => void runAction('saveSettings', async () => {
            await bdtoolApi.updateUnitySettings({
              workspaceId,
              action: 'set',
              dryRun: false,
              companyName,
              hasCompanyName: true,
              productName,
              hasProductName: true,
              bundleVersion,
              hasBundleVersion: true,
              applicationIdentifier: appId,
              hasApplicationIdentifier: true,
              scriptingDefineSymbols: defines,
              hasScriptingDefineSymbols: true,
              runInBackground: runInBg,
              hasRunInBackground: true,
            })
            return 'Unity ProjectSettings 已保存'
          })}>保存 PlayerSettings</button>
        </div>
      </section>
    )}
  </div>
}
