import { useCallback, useEffect, useRef, useState } from 'react'
import { AlertTriangle, CheckCircle2, Copy, Cpu, Download, FileCode2, Play, RefreshCw, Rocket, Settings, Sparkles, Terminal, Trash2 } from 'lucide-react'
import { bdtoolApi } from '../lib/bdtoolApi'
import type { BdtoolUnityConsoleEntry, BdtoolUnityConsoleResponse, BdtoolUnityStatus } from '../lib/bdtoolApi'
import { errorText } from '../lib/api'
import { copyText } from '../lib/clipboard'
import type { Workbench } from '../store/workbenchStore'
import { seatTarget } from './ui'
import { useContextMenu } from './ContextMenu'
import { ErrorLine } from './ui'

export function UnityPanel({
  workbench,
  seatId,
  workspaceId,
  active,
  unityRevision = 0,
  onStatusLoaded,
}: {
  workbench?: Workbench
  seatId?: string
  workspaceId?: string
  active: boolean
  unityRevision?: number
  onStatusLoaded?: (status: BdtoolUnityStatus) => void
}) {
  const [status, setStatus] = useState<BdtoolUnityStatus | null>(null)
  const [consoleData, setConsoleData] = useState<BdtoolUnityConsoleResponse | null>(null)
  const [consoleLoading, setConsoleLoading] = useState(false)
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
  const settingsSyncedRef = useRef(false)

  const refresh = useCallback(async (silent = false) => {
    if (!active) return
    if (!silent) {
      setLoading(true)
      setError('')
    }
    try {
      const next = await bdtoolApi.unityStatus(workspaceId)
      setStatus(next)
      onStatusLoaded?.(next)
      if (next.projectSettings && (!silent || !settingsSyncedRef.current)) {
        settingsSyncedRef.current = true
        setCompanyName(next.projectSettings.companyName ?? '')
        setProductName(next.projectSettings.productName ?? '')
        setBundleVersion(next.projectSettings.bundleVersion ?? '')
        setAppId(next.projectSettings.applicationIdentifier ?? '')
        setDefines(next.projectSettings.scriptingDefineSymbols ?? '')
        setRunInBg(next.projectSettings.runInBackground ?? true)
      }
    } catch (failure) {
      if (!silent) setError(errorText(failure))
    } finally {
      if (!silent) setLoading(false)
    }
  }, [active, workspaceId, onStatusLoaded])

  const refreshConsole = useCallback(async (silent = false) => {
    if (!silent) setConsoleLoading(true)
    try {
      const nextConsole = await bdtoolApi.unityConsole(workspaceId, 'warn', 20)
      setConsoleData(nextConsole)
    } catch (failure) {
      if (!silent) setError(errorText(failure))
    } finally {
      if (!silent) setConsoleLoading(false)
    }
  }, [workspaceId])

  useEffect(() => {
    settingsSyncedRef.current = false
  }, [workspaceId])

  useEffect(() => {
    if (!active) return
    void refresh(false)
  }, [active, refresh])

  useEffect(() => {
    if (!active || unityRevision <= 0) return
    void refresh(true)
    void refreshConsole(true)
  }, [active, unityRevision, refresh, refreshConsole])

  const editor = status?.snapshot?.editor
  const connected = !!editor?.connected

  useEffect(() => {
    if (!active || !connected) return
    void refreshConsole(true)
    const timer = setInterval(() => {
      void refresh(true)
      void refreshConsole(true)
    }, 4_000)
    return () => clearInterval(timer)
  }, [active, connected, refresh, refreshConsole])

  async function runAction(key: string, action: () => Promise<string>) {
    setBusy(key)
    setError('')
    setNotice('')
    try {
      const msg = await action()
      setNotice(msg)
      await refresh(false)
    } catch (failure) {
      setError(errorText(failure))
    } finally {
      setBusy('')
    }
  }

  function openEntryPreview(entry: BdtoolUnityConsoleEntry) {
    if (!entry.file) return
    window.dispatchEvent(new CustomEvent('bdtool:preview-output', {
      detail: {
        path: entry.file,
        line: entry.line ?? undefined,
        label: entry.file.split(/[\\/]/).pop() || entry.file,
      },
    }))
  }

  function askAiToFix(entry: BdtoolUnityConsoleEntry) {
    const kindLabel = entry.level === 'error' || entry.severity === 'error' ? '错误' : '警告'
    const codePart = entry.errorCode ? `[${entry.errorCode}] ` : ''
    const locPart = entry.file ? `${entry.file}${entry.line ? `:${entry.line}` : ''}${entry.column ? `:${entry.column}` : ''} ` : ''
    const prompt = `请排查并修复以下 Unity Console ${kindLabel}：\n${codePart}${locPart}${entry.message || '(无正文摘要)'}`

    if (workbench && seatId) {
      const state = workbench.store.getState()
      const seat = state.seats.find((item) => item.id === seatId)
      if (seat && !seat.running && typeof workbench.outgoing?.submit === 'function') {
        const target = seatTarget(seat, state.targets)
        workbench.editDraft(seat.id, (draft) => ({ ...draft, prompt }))
        workbench.outgoing.submit(
          seat.id,
          {
            clientRequestId: crypto.randomUUID(),
            prompt,
            ...(seat.permissionMode ? { permissionMode: seat.permissionMode } : {}),
          },
          target?.capabilities.supportsSteer === true,
        )
        return
      }
    }
    window.dispatchEvent(new CustomEvent('bdtool:quote-to-composer', { detail: prompt }))
  }

  const runningEditors = status?.discover?.runningEditors ?? []
  const plugins = status?.packages?.plugins ?? []
  const installedPluginsCount = plugins.filter((p) => p.installed).length
  const effectiveConsole = consoleData?.consoleStatus ?? status?.consoleStatus
  const compilationFailed = consoleData?.compilationFailed ?? effectiveConsole?.compilationFailed
  const compiling = consoleData?.compiling ?? effectiveConsole?.compiling
  const playModeLabel = editor?.isPlaying ? (editor.isPaused ? '运行中 (已暂停)' : 'PlayMode 运行中') : '编辑模式'
  const blockingDialog = editor?.blockingDialog

  return <div className="bdtool-stack">
    <section className="inspector-card"
      onContextMenu={(event) => openContextMenu(event, [
        { id: 'u-refresh', label: '刷新 Unity 状态', icon: <RefreshCw size={13} />, onSelect: () => void refresh(false) },
        ...(status?.projectPath ? [{ id: 'u-copy-path', label: '复制工程路径', icon: <Copy size={13} />, onSelect: () => { void copyText(status.projectPath).catch(() => {}) } }] : []),
        { id: 'u-plugin', label: '一键安装 / 校验双轨插件', icon: <Download size={13} />, onSelect: () => void runAction('setupPlugins', async () => (await bdtoolApi.setupUnityPlugins(workspaceId, 'both', false)).data?.summary || '双轨插件配置完成') },
      ])}>
      <header className="inspector-section-header">
        <h3><Cpu size={14} /> Unity 编辑器状态</h3>
        <button type="button" className="icon-button" aria-label="刷新 Unity 状态" onClick={() => void refresh(false)} disabled={loading}>
          <RefreshCw size={13} className={loading ? 'spin' : undefined} />
        </button>
      </header>
      <dl className="inspector-source">
        <div><dt>连接</dt><dd>{connected ? `已连接 (${editor?.unityVersion || 'Unity'})` : (editor?.status || '未连接')}</dd></div>
        {connected && <div><dt>运行态</dt><dd>{playModeLabel}</dd></div>}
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
      {blockingDialog && (
        <div className="bdtool-banner warn bdtool-mt" role="alert">
          <AlertTriangle size={14} />
          <span>阻塞弹窗：{blockingDialog}</span>
        </div>
      )}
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

    <section className="inspector-card" aria-label="Console 与编译状态">
      <header className="inspector-section-header">
        <h3><Terminal size={14} /> Console 与编译状态</h3>
        <button
          type="button"
          className="icon-button"
          aria-label="刷新 Console"
          title="刷新 Console 与编译状态"
          onClick={() => void refreshConsole(false)}
          disabled={consoleLoading}
        >
          <RefreshCw size={13} className={consoleLoading ? 'spin' : undefined} />
        </button>
      </header>
      {effectiveConsole ? (
        <>
          <dl className="inspector-source">
            <div>
              <dt>编译状态</dt>
              <dd>
                {compiling
                  ? '编译中…'
                  : compilationFailed
                    ? <span className="bdtool-badge error"><AlertTriangle size={12} /> 编译失败</span>
                    : '编译正常'}
              </dd>
            </div>
            <div>
              <dt>日志计数</dt>
              <dd className="mono">
                {effectiveConsole.errors} 错误 · {effectiveConsole.warnings} 警告 · {effectiveConsole.logs} 日志
              </dd>
            </div>
          </dl>
          {consoleData?.entries && consoleData.entries.length > 0 && (
            <div className="bdtool-sublist bdtool-mt">
              {consoleData.entries.slice(0, 8).map((entry) => (
                <div key={entry.sequence} className="bdtool-mini-row unity-console-entry">
                  <div className="truncate unity-console-entry-body">
                    {entry.file ? (
                      <button
                        type="button"
                        className="text-button mono unity-console-file-link"
                        title="在预览窗口打开文件"
                        onClick={() => openEntryPreview(entry)}
                      >
                        <FileCode2 size={12} />
                        [{entry.errorCode || entry.severity || entry.level}] {entry.file}{entry.line ? `:${entry.line}` : ''}{entry.column ? `:${entry.column}` : ''}
                      </button>
                    ) : (
                      <strong className="mono">[{entry.errorCode || entry.severity || entry.level}]</strong>
                    )}
                    <small className="truncate" title={entry.message}>{entry.message || '(无正文摘要)'}</small>
                  </div>
                  <button
                    type="button"
                    className="secondary-button unity-fix-button"
                    title="发送到对话让 AI 修复"
                    onClick={() => askAiToFix(entry)}
                  >
                    <Sparkles size={12} />让 AI 修复
                  </button>
                </div>
              ))}
            </div>
          )}
        </>
      ) : (
        <p className="panel-empty">
          {consoleData?.errorMessage || (connected ? '正在读取 Console 诊断摘要…' : '连接 Unity Editor 后可查看实时编译状态与日志摘要')}
        </p>
      )}
    </section>

    <section className="inspector-card" aria-label="双轨插件就绪度">
      <header className="inspector-section-header">
        <h3>双轨插件就绪度</h3>
        <button type="button" className="secondary-button" disabled={!!busy} onClick={() => void runAction('setupPlugins', async () => {
          const res = await bdtoolApi.setupUnityPlugins(workspaceId, 'both', false)
          return res.data?.summary || '双轨插件配置完成'
        })}>一键安装双轨插件</button>
      </header>
      {plugins.length === 0 ? (
        <p className="panel-empty">未检测到 Unity Packages/manifest.json</p>
      ) : (
        <div className="bdtool-row-between">
          <small className="muted">已安装 {installedPluginsCount} / {plugins.length} 个核心插件</small>
          <span className={`bdtool-badge ${installedPluginsCount === plugins.length ? 'ready' : ''}`}>
            {installedPluginsCount === plugins.length ? '双轨就绪' : '待补齐'}
          </span>
        </div>
      )}
    </section>

    <details className="inspector-card unity-advanced-details">
      <summary><Settings size={14} /> 工程设置与包管理</summary>
      <div className="unity-advanced-body">
        {plugins.length > 0 && (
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
        {status?.projectSettings && (
          <div className="bdtool-form-compact bdtool-mt">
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
        )}
      </div>
    </details>
  </div>
}
