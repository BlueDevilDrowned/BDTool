import { Component, lazy, Suspense, useCallback, useEffect, useRef, useState } from 'react'
import type { ReactNode } from 'react'
import { useStore } from 'zustand'
import { useShallow } from 'zustand/react/shallow'
import { ChevronRight, Blocks, Cpu, Folder, FolderPlus, KeyRound, Moon, Network, PanelRight, PanelLeftOpen, Plus, RefreshCw, Settings, Sun, TerminalSquare, X } from 'lucide-react'
import { totalBadgeCounts } from './store/workbenchStore'
import type { Workbench } from './store/workbenchStore'
import { emptyTranscript } from './store/transcript'
import { Sidebar } from './components/Sidebar'
import type { SidebarModal } from './components/Sidebar'
import { Chat } from './components/Chat'
import { ConversationWorkers } from './components/ConversationWorkers'
import { ContextMenuProvider, useContextMenu } from './components/ContextMenu'
import { NotificationBell, NotificationToasts, RedDotBadge } from './components/NotificationCenter'
import { PluginHostProvider, usePluginHost } from './plugins/pluginRegistry'
import { PLUGIN_IDS } from './plugins/types'
import { AgentMark, BrandMark, IconButton, seatTarget } from './components/ui'
import { useWorkbenchFonts } from './lib/font'
import { initNotificationAudioUnlock } from './lib/notifications'
import { transitionTheme, useWorkbenchTheme } from './lib/theme'
import { shortcutActions, shortcutFromEvent, shortcutTitle } from './lib/shortcuts'
import { isFileDrag } from './lib/useGlobalDragReset'
import { SeatActions } from './components/SeatActions'
import { ContextMeter, formatUsdCost } from './components/ContextMeter'
import { SessionInfo } from './components/SessionInfo'
import { PreviewPanel } from './components/PreviewPanel'
import type { PreviewTarget } from './components/PreviewPanel'
import { desktopWidth, PaneResize, paneStyle, paneWidths, threePaneWidth } from './components/PaneResize'
import { PreferencesCheck } from './components/PreferencesCheck'
import { HomeComposer } from './components/HomeComposer'
import { startWindowDrag, TitleBar } from './components/TitleBar'
import { useHostMaximized, usesCustomTitleBar, useHostWindowResize } from './lib/hostWindow'
import type { SettingsPage } from './components/SettingsView'
import type { InspectorTab } from './components/Inspector'
import type { OpenOutputTarget } from './components/ChatOutput'
import { bdtoolApi, formatModelSelectionLabel } from './lib/bdtoolApi'
import type { BdtoolUnityStatus } from './lib/bdtoolApi'

const Inspector = lazy(() => import('./components/Inspector'))
const TerminalDrawer = lazy(() => import('./components/TerminalDrawer'))
const SettingsView = lazy(() => import('./components/SettingsView'))
const connectionLabels = { online: '网关已连接', connecting: '正在连接', reconnecting: '正在重连', offline: '网关未连接' }
type PaneVisibility = { sidebar: boolean; inspector: boolean }

class WorkbenchErrorBoundary extends Component<{ children: ReactNode }, { error?: Error }> {
  state: { error?: Error } = {}
  static getDerivedStateFromError(error: Error) { return { error } }
  render() {
    if (!this.state.error) return this.props.children
    return (
      <div className="bdtool-error-boundary" role="alert">
        <h2>界面渲染出现异常</h2>
        <p>{this.state.error.message}</p>
        <button type="button" className="primary-button" onClick={() => this.setState({ error: undefined })}>恢复界面</button>
      </div>
    )
  }
}

export function App({ workbench }: { workbench: Workbench }) {
  const { workspaceId, online } = useStore(workbench.store,
    useShallow(({ workspaceId, connection, bootstrapReady, bootstrapError }) => ({
      workspaceId,
      online: connection === 'online' && bootstrapReady && !bootstrapError,
    })))
  return (
    <ContextMenuProvider>
      <PluginHostProvider online={online} workspaceId={workspaceId}>
        <WorkbenchApp workbench={workbench} />
      </PluginHostProvider>
    </ContextMenuProvider>
  )
}

function WorkbenchApp({ workbench }: { workbench: Workbench }) {
  const [viewport, setViewport] = useState(() => window.innerWidth)
  const [panes, setPanes] = useState<PaneVisibility>(() => ({ sidebar: viewport >= desktopWidth, inspector: viewport >= 1446 }))
  const [searchRequest, requestSearch] = useState(0)
  const [terminalOpen, setTerminalOpen] = useState(false)
  const [visitedTerminalWorkspaces, setVisitedTerminalWorkspaces] = useState<string[]>([])
  const [modal, setModal] = useState<SidebarModal | null>(null)
  const [pickingFolder, setPickingFolder] = useState(false)
  const [settingsOpen, setSettingsOpen] = useState(false)
  const [settingsPage, setSettingsPage] = useState<SettingsPage>('general')
  const [inspectorTabRequest, setInspectorTabRequest] = useState<{ tab: InspectorTab; activityId?: string; nonce: number }>()
  const [previewRequest, setPreviewRequest] = useState<PreviewTarget>()
  const [activePopover, setActivePopover] = useState<'none' | 'workers' | 'context' | 'notifications'>('none')
  const contextPopoverOpen = activePopover === 'context'
  const workersPopoverOpen = activePopover === 'workers'
  const notificationsPopoverOpen = activePopover === 'notifications'
  const contextPopoverRef = useRef<HTMLDivElement>(null)
  const [unityStatus, setUnityStatus] = useState<BdtoolUnityStatus | null>(null)
  const [activeModelLabel, setActiveModelLabel] = useState('')
  const [customChrome] = useState(usesCustomTitleBar)
  const hostMaximized = useHostMaximized(customChrome)
  useHostWindowResize(customChrome, hostMaximized)
  const { openContextMenu } = useContextMenu()
  const { isEnabled } = usePluginHost()
  const unityEnabled = isEnabled(PLUGIN_IDS.unity)
  const modelHubEnabled = isEnabled(PLUGIN_IDS.modelHub)
  const formationEnabled = isEnabled(PLUGIN_IDS.formation)
  const terminalEnabled = isEnabled(PLUGIN_IDS.terminal)
  const folderLock = useRef(false)
  const preferenceChecking = useStore(workbench.store, (state) => !!state.preferencesCheck)
  const unityRevision = useStore(workbench.store, (state) => state.unityRevision ?? 0)
  const { workspaces, groups, seats, targets, workspaceId, seatId, bootstrapReady, bootstrapError, notice, connection, transcript, themePreference, preferences,
    backgroundAttentionSeats, unreadCompletedSeats, transcripts } = useStore(workbench.store,
    useShallow(({ workspaces, groups, seats, targets, workspaceId, seatId, bootstrapReady, bootstrapError, notice, connection, transcripts, theme, preferences,
      backgroundAttentionSeats, unreadCompletedSeats }) => ({
      workspaces, groups, seats, targets, workspaceId, seatId, bootstrapReady, bootstrapError, notice, connection, transcript: transcripts[seatId] ?? emptyTranscript,
      themePreference: theme, preferences, backgroundAttentionSeats, unreadCompletedSeats, transcripts,
    })))
  const totalBadges = totalBadgeCounts({ seats, groups, transcripts, backgroundAttentionSeats, unreadCompletedSeats })
  const baseTitleRef = useRef(typeof document !== 'undefined' ? document.title || 'BDTool Studio' : 'BDTool Studio')
  const theme = useWorkbenchTheme(themePreference)
  useWorkbenchFonts(preferences, bootstrapReady)
  const workspace = workspaces.find((entry) => entry.id === workspaceId)
  const seat = seats.find((entry) => entry.id === seatId)
  const group = seat && groups.find((entry) => entry.id === seat.groupId)
  const target = seat ? seatTarget(seat, targets) : undefined
  const seatTitle = seat?.title
  const usage = transcript.contextUsage
  const usedTokens = usage?.usedTokens ?? usage?.totalTokens
  const windowTokens = usage?.windowTokens ?? usage?.contextWindow
  const contextPercent = usage?.usedPercentage ??
    (usedTokens != null && windowTokens != null && windowTokens > 0 ? (usedTokens * 100) / windowTokens : undefined)
  const contextCostLabel = formatUsdCost(usage?.costUsd)
  const contextModelLabel = seat ? formatModelSelectionLabel(seat.model || target?.defaultModel || '') : ''
  const hasPreview = !!(previewRequest && (previewRequest.path || previewRequest.itemId))
  const { sidebar: sidebarOpen, inspector: gitOpen } = panes
  const { shortcuts } = preferences
  const desktop = viewport >= desktopWidth
  const widths = paneWidths(viewport, preferences.sidebarWidth, preferences.inspectorWidth, sidebarOpen, gitOpen)
  const online = connection === 'online' && bootstrapReady && !bootstrapError
  const showConnectionIssue = !online
  const overlayInspector = gitOpen && !desktop
  const closeInspector = useCallback(() => {
    setPanes((current) => ({ ...current, inspector: false }))
    document.getElementById('workbench-inspector-toggle')?.focus({ preventScroll: true })
  }, [])

  useEffect(() => {
    const resize = () => {
      const width = window.innerWidth
      setViewport(width)
      if (width < threePaneWidth) setPanes((current) => current.sidebar && current.inspector ? { ...current, inspector: false } : current)
    }
    window.addEventListener('resize', resize)
    return () => window.removeEventListener('resize', resize)
  }, [])

  const showPane = useCallback((pane: keyof PaneVisibility, visible?: boolean) => {
    setPanes((current) => {
      const open = visible ?? !current[pane]
      if (open && window.innerWidth < threePaneWidth) return { sidebar: pane === 'sidebar', inspector: pane === 'inspector' }
      return { ...current, [pane]: open }
    })
  }, [])

  useEffect(() => {
    if (searchRequest) document.getElementById('workbench-search')?.focus()
  }, [searchRequest])

  useEffect(() => {
    if (!overlayInspector) return
    function escape(event: KeyboardEvent) {
      if (event.key === 'Escape' && !event.defaultPrevented && !document.querySelector('dialog[open]')) {
        event.preventDefault()
        closeInspector()
      }
    }
    window.addEventListener('keydown', escape)
    return () => window.removeEventListener('keydown', escape)
  }, [overlayInspector, closeInspector])

  useEffect(() => {
    if (!seat) setActivePopover((cur) => (cur === 'notifications' ? cur : 'none'))
  }, [seat])

  useEffect(() => {
    if (!contextPopoverOpen) return
    function onPointerDown(event: MouseEvent) {
      if (contextPopoverRef.current && event.target instanceof Node && !contextPopoverRef.current.contains(event.target)) {
        setActivePopover((cur) => (cur === 'context' ? 'none' : cur))
      }
    }
    function onEscape(event: KeyboardEvent) {
      if (event.key === 'Escape' && !event.defaultPrevented) {
        event.preventDefault()
        setActivePopover('none')
      }
    }
    window.addEventListener('mousedown', onPointerDown)
    window.addEventListener('keydown', onEscape)
    return () => {
      window.removeEventListener('mousedown', onPointerDown)
      window.removeEventListener('keydown', onEscape)
    }
  }, [contextPopoverOpen])

  useEffect(() => {
    if (!online || !workspaceId) return
    let active = true
    if (unityEnabled) {
      void bdtoolApi.unityStatus(workspaceId).then((next) => {
        if (active) setUnityStatus(next)
      }, () => {})
    } else {
      setUnityStatus(null)
    }
    if (modelHubEnabled) {
      void bdtoolApi.profiles().then((res) => {
        if (!active) return
        const current = res?.profiles?.find((p) => p.id === res.activeProfileId || p.isActive)
        setActiveModelLabel(current ? `${current.displayName} (${current.modelId})` : '')
      }, () => {})
    } else {
      setActiveModelLabel('')
    }
    return () => { active = false }
  }, [online, workspaceId, settingsOpen, unityEnabled, modelHubEnabled, unityRevision])

  const openInspectorTab = useCallback((tab: InspectorTab, activityId?: string) => {
    showPane('inspector', true)
    setInspectorTabRequest((prev) => ({ tab, activityId, nonce: (prev?.nonce ?? 0) + 1 }))
  }, [showPane])

  const openOutputPreview = useCallback((target: OpenOutputTarget) => {
    setPreviewRequest((prev) => ({ ...target, nonce: (prev?.nonce ?? 0) + 1 }))
  }, [])

  useEffect(() => {
    function onInspectActivity(event: Event) {
      const activityId = (event as CustomEvent<string>).detail
      if (activityId) openInspectorTab('subagents', activityId)
    }
    function onPreviewOutput(event: Event) {
      const detail = (event as CustomEvent<OpenOutputTarget>).detail
      if (detail && (detail.path || detail.itemId)) openOutputPreview(detail)
    }
    function onOpenModels() {
      setSettingsPage('models')
      setSettingsOpen(true)
    }
    function onEditFormation(event: Event) {
      const runId = (event as CustomEvent<string>).detail
      if (runId) {
        setSettingsOpen(false)
        setModal({ type: 'formation', editRunId: runId })
      }
    }
    window.addEventListener('bdtool:inspect-activity', onInspectActivity)
    window.addEventListener('bdtool:preview-output', onPreviewOutput)
    window.addEventListener('bdtool:open-models', onOpenModels)
    window.addEventListener('bdtool:edit-formation', onEditFormation)
    return () => {
      window.removeEventListener('bdtool:inspect-activity', onInspectActivity)
      window.removeEventListener('bdtool:preview-output', onPreviewOutput)
      window.removeEventListener('bdtool:open-models', onOpenModels)
      window.removeEventListener('bdtool:edit-formation', onEditFormation)
    }
  }, [openInspectorTab, openOutputPreview])

  useEffect(() => {
    initNotificationAudioUnlock()
  }, [])

  useEffect(() => {
    const base = baseTitleRef.current
    document.title = totalBadges.total > 0 ? `(${totalBadges.total}) ${base}` : base
  }, [totalBadges.total])

  useEffect(() => {
    function onFocus() {
      if (seatId) workbench.markSeatRead(seatId)
    }
    window.addEventListener('focus', onFocus)
    return () => window.removeEventListener('focus', onFocus)
  }, [workbench, seatId])

  useEffect(() => {
    workbench.start()
    return () => workbench.stop()
  }, [workbench])

  useEffect(() => {
    if (terminalOpen) setVisitedTerminalWorkspaces((ids) => ids.includes(workspaceId) ? ids : [...ids, workspaceId])
  }, [terminalOpen, workspaceId])

  function toggleTerminal() {
    setTerminalOpen((open) => !open)
  }

  const renameSeat = useCallback(() => {
    if (seat) setModal({ type: 'rename', entry: { kind: 'seat', id: seat.id, title: seat.title } })
  }, [seat])

  useEffect(() => {
    function onShortcut(event: KeyboardEvent) {
      if (event.defaultPrevented || event.repeat || event.isComposing) return
      if (!event.ctrlKey && !event.altKey && !event.metaKey && event.target instanceof Element &&
        event.target.closest('input, textarea, [contenteditable]:not([contenteditable="false"])')) return
      const binding = shortcutFromEvent(event)
      const action = binding && shortcutActions.find((key) => shortcuts[key] === binding)
      if (!action) return
      event.preventDefault()
      switch (action) {
        case 'toggleSidebar': showPane('sidebar'); break
        case 'toggleInspector': showPane('inspector'); break
        case 'toggleTerminal': toggleTerminal(); break
        case 'newSession':
          if (bootstrapReady && targets.length && !modal) { setSettingsOpen(false); setModal({ type: 'session' }) }
          break
        case 'focusSearch':
          if (!modal) { setSettingsOpen(false); showPane('sidebar', true); requestSearch((value) => value + 1) }
          break
        case 'openSettings': if (!modal) { setSettingsPage('general'); setSettingsOpen((open) => !open) } break
        case 'renameSeat':
          if (!modal && seat) { setSettingsOpen(false); renameSeat() }
          break
      }
    }
    window.addEventListener('keydown', onShortcut)
    return () => window.removeEventListener('keydown', onShortcut)
  }, [shortcuts, showPane, workspace, targets.length, modal, seat, renameSeat])

  useEffect(() => {
    function preventUnhandledFileNavigation(event: DragEvent) {
      if (!event.defaultPrevented && isFileDrag(event.dataTransfer)) {
        event.preventDefault()
      }
    }
    window.addEventListener('dragover', preventUnhandledFileNavigation)
    window.addEventListener('drop', preventUnhandledFileNavigation)
    return () => {
      window.removeEventListener('dragover', preventUnhandledFileNavigation)
      window.removeEventListener('drop', preventUnhandledFileNavigation)
    }
  }, [])

  async function addWorkspace() {
    if (folderLock.current) return
    folderLock.current = true
    setPickingFolder(true)
    try {
      const picked = await workbench.api.pickFolder()
      if (!picked.supported) setModal({ type: 'workspace' })
      else if (!picked.cancelled && picked.path) {
        const added = await workbench.api.addWorkspace(picked.path)
        workbench.saveWorkspace(added)
      }
    } catch (error) {
      workbench.reportError(error)
    } finally {
      setPickingFolder(false)
      folderLock.current = false
    }
  }

  return <WorkbenchErrorBoundary><div
    className={`workbench-frame ${customChrome ? 'custom-chrome' : ''} ${hostMaximized ? 'window-maximized' : ''}`}
    onContextMenu={(event) => openContextMenu(event, [
      { id: 'new-session', label: '新建会话', icon: <Plus size={13} />, shortcut: shortcuts.newSession || undefined, disabled: !bootstrapReady || !targets.length, onSelect: () => setModal({ type: 'session' }) },
      ...(formationEnabled ? [{ id: 'formation', label: '拉编队', icon: <Network size={13} />, disabled: !bootstrapReady, onSelect: () => setModal({ type: 'formation' }) }] : []),
      { id: 'sep-nav', separator: true },
      ...(terminalEnabled ? [{ id: 'toggle-terminal', label: terminalOpen ? '隐藏终端' : '打开终端', icon: <TerminalSquare size={13} />, shortcut: shortcuts.toggleTerminal || undefined, onSelect: toggleTerminal }] : []),
      { id: 'toggle-inspector', label: gitOpen ? '收起检视面板' : '打开检视面板', icon: <PanelRight size={13} />, shortcut: shortcuts.toggleInspector || undefined, onSelect: () => showPane('inspector') },
      { id: 'sep-prefs', separator: true },
      { id: 'plugins-hub', label: '插件专区', icon: <Blocks size={13} />, onSelect: () => { setSettingsPage('plugins'); setSettingsOpen(true) } },
      ...(modelHubEnabled ? [{ id: 'models', label: '模型与密钥', icon: <KeyRound size={13} />, onSelect: () => { setSettingsPage('models'); setSettingsOpen(true) } }] : []),
      { id: 'settings', label: '打开设置', icon: <Settings size={13} />, shortcut: shortcuts.openSettings || undefined, onSelect: () => { setSettingsPage('general'); setSettingsOpen(true) } },
      { id: 'theme', label: theme === 'dark' ? '切换浅色主题' : '切换深色主题', icon: theme === 'dark' ? <Sun size={13} /> : <Moon size={13} />, onSelect: () => workbench.setPreferences({ theme: theme === 'dark' ? 'light' : 'dark' }) },
    ])}
  >
    {customChrome && <TitleBar toggleSidebar={() => showPane('sidebar')} sidebarTitle={shortcutTitle('切换左侧栏', shortcuts.toggleSidebar)} />}
    <div className="workbench-shell">
    <Sidebar workbench={workbench} visible={sidebarOpen} width={widths.sidebar} hide={() => showPane('sidebar', false)} modal={modal} setModal={setModal} shortcuts={shortcuts}
      theme={theme} toggleTheme={(event) => transitionTheme(event.currentTarget, () => workbench.setPreferences({ theme: theme === 'dark' ? 'light' : 'dark' }))} openSettings={(page) => { setSettingsPage(page ?? 'general'); setSettingsOpen(true) }} addWorkspace={() => void addWorkspace()}
      pickingFolder={pickingFolder} />
    {sidebarOpen && desktop && <PaneResize pane="sidebarWidth" width={widths.sidebar} maxWidth={widths.sidebarMax} disabled={preferenceChecking} save={(sidebarWidth) => workbench.setPreferences({ sidebarWidth })} />}
    <main className="workspace-main">
      <header className="workspace-header" onMouseDown={customChrome ? startWindowDrag : undefined}>
        {!sidebarOpen && (
          <IconButton className="badge-anchor" label="展开侧边栏" title={shortcutTitle('展开左侧栏', shortcuts.toggleSidebar)} onClick={() => showPane('sidebar', true)}>
            <PanelLeftOpen size={17} />
            <RedDotBadge count={totalBadges.total} tone={totalBadges.attentionTotal > 0 ? 'red' : 'completed'} pulse={totalBadges.attentionTotal > 0} />
          </IconButton>
        )}
        <div className="workspace-heading">
          <div className="workspace-crumbs">
            {workspace && <><Folder size={15} /><span className="workspace-crumb truncate" title={workspace.rootPath}>{workspace.name}</span><ChevronRight size={13} /></>}
            {seat && <AgentMark target={target} provider={seat.provider} />}
            <h1 className="truncate" title={seatTitle}>{seatTitle || '工作台'}</h1>
          </div>
        </div>
        <div className="workspace-tools">
          {unityEnabled && <button type="button" className="bdtool-header-pill" title="查看与配置 Unity 编辑器/插件/工程设置"
            onClick={() => openInspectorTab('unity')}
            onContextMenu={(event) => openContextMenu(event, [
              { id: 'open-unity', label: '打开 Unity 状态面板', icon: <Cpu size={13} />, onSelect: () => openInspectorTab('unity') },
              { id: 'open-work', label: '打开工作视察与活动', onSelect: () => openInspectorTab('subagents') },
              { id: 'sep-u', separator: true },
              { id: 'refresh-u', label: '刷新 Unity 状态', icon: <RefreshCw size={13} />, onSelect: () => { void bdtoolApi.unityStatus(workspace?.id).then(setUnityStatus, () => {}) } },
            ])}>
            <Cpu size={13} />
            <span>{unityStatus?.snapshot?.editor?.connected
              ? `Unity ${unityStatus.snapshot.editor.unityVersion || ''}`
              : (unityStatus?.discover?.currentProjectUnityVersion ? `Unity ${unityStatus.discover.currentProjectUnityVersion}` : 'Unity')}</span>
            {unityStatus?.activeProviderId && <em className="bdtool-pill-sub">{unityStatus.activeProviderId}</em>}
          </button>}
          {modelHubEnabled && <button type="button" className="bdtool-header-pill" title="配置 CC-Switch 模型与 API Key"
            onClick={() => { setSettingsPage('models'); setSettingsOpen(true) }}
            onContextMenu={(event) => openContextMenu(event, [
              { id: 'open-models', label: '打开模型与密钥设置', icon: <KeyRound size={13} />, onSelect: () => { setSettingsPage('models'); setSettingsOpen(true) } },
              { id: 'refresh-models', label: '刷新模型状态', icon: <RefreshCw size={13} />, onSelect: () => {
                void bdtoolApi.profiles().then((res) => {
                  const active = res.profiles.find((p) => p.isActive || p.id === res.activeProfileId)
                  setActiveModelLabel(active ? `${active.displayName} (${active.modelId})` : '')
                }, () => {})
              } },
            ])}>
            <KeyRound size={13} />
            <span className="truncate">{activeModelLabel || '模型配置'}</span>
          </button>}
          <span className={`connection-pill ${connection === 'online' && !online ? 'connecting' : connection}`} title={bootstrapError || undefined}><i />
            <span>{connection === 'online' && !online ? bootstrapError ? '数据同步失败' : '正在同步' : connectionLabels[connection]}</span>
          </span>
          <span className="header-divider" />
          <NotificationBell
            workbench={workbench}
            open={notificationsPopoverOpen}
            onOpenChange={(next) => setActivePopover(next ? 'notifications' : 'none')}
          />
          {seat && group && <SeatActions key={seat.id} formation={group.kind === 'formation'} renameShortcut={shortcuts.renameSeat}
            rename={renameSeat}
            archive={() => void workbench.archiveGroup(group.id, true)}
            remove={() => setModal({ type: 'delete', entry: { kind: 'seat', id: seat.id, title: seat.title } })} />}
          {terminalEnabled && <IconButton label="终端" title={shortcutTitle('终端', shortcuts.toggleTerminal)} aria-pressed={terminalOpen} onClick={toggleTerminal}><TerminalSquare size={19} /></IconButton>}
          <IconButton id="workbench-inspector-toggle" label="工作视察与变更" title={shortcutTitle('工作视察与变更', shortcuts.toggleInspector)} aria-pressed={gitOpen} onClick={() => openInspectorTab('changes')}><PanelRight size={18} /></IconButton>
          {seat && (
            <div className="context-popover-anchor" ref={contextPopoverRef}>
              <button
                type="button"
                className={`bdtool-header-pill context-status-pill ${contextPercent != null && contextPercent >= 90 ? 'is-danger' : contextPercent != null && contextPercent >= 70 ? 'is-warn' : ''}`}
                title="查看会话信息与上下文用量明细"
                aria-label="会话与上下文"
                aria-expanded={contextPopoverOpen}
                aria-controls={contextPopoverOpen ? 'session-context-popover' : undefined}
                onClick={() => setActivePopover((cur) => (cur === 'context' ? 'none' : 'context'))}
              >
                <span className="context-pill-pct">{contextPercent != null ? `${Math.round(contextPercent)}%` : '上下文'}</span>
                {contextCostLabel && <em className="bdtool-pill-sub">{contextCostLabel}</em>}
                {contextModelLabel && <span className="context-pill-model truncate">{contextModelLabel}</span>}
              </button>
              {contextPopoverOpen && (
                <section id="session-context-popover" className="context-popover" role="region" aria-label="会话上下文浮层">
                  <ContextMeter key={JSON.stringify([seat.id, seat.externalSessionId])} workbench={workbench} seat={seat} active={online && contextPopoverOpen} />
                  <SessionInfo workbench={workbench} seat={seat} target={target} workspace={workspace} />
                </section>
              )}
            </div>
          )}
          {seat && <ConversationWorkers workbench={workbench} seatId={seat.id} online={online}
            open={workersPopoverOpen}
            onOpenChange={(next) => setActivePopover(next ? 'workers' : 'none')}
            openHistory={() => openInspectorTab('subagents')}
            onPreviewOutput={openOutputPreview}
            onOpenChanges={() => openInspectorTab('changes')} />}
        </div>
      </header>
      {showConnectionIssue && <div className="connection-banner" role="status">
        <span>{bootstrapError || (connection === 'reconnecting' ? '连接中断，正在自动重连' : connection === 'online' ? '正在同步工作区与本机 Agent…' : '正在连接本机 Workbench 网关…')}</span>
        <button type="button" className="text-button" onClick={() => workbench.start()}><RefreshCw size={14} />立即重连</button>
      </div>}
      {notice && <div className="notice-banner" role="alert"><span>{notice}</span>
        <IconButton label="关闭提示" onClick={() => workbench.store.setState({ notice: '' })}><X size={16} /></IconButton>
      </div>}
      <PreferencesCheck workbench={workbench} />
      <div className="workspace-body">
        <div className="conversation-column">
          {seat ? <Chat key={seat.id} workbench={workbench} seat={seat} title={seatTitle || seat.title} target={target} transcript={transcript} online={online}
            collapseSteps={preferences.collapseStepsByDefault} typewriter={preferences.typewriterStreaming} defaultPermissionMode={preferences.defaultPermissionMode} onOpenOutput={openOutputPreview} onOpenWorkflows={() => openInspectorTab('subagents')} /> :
            bootstrapReady && targets.length ? <HomeComposer key={workspace?.id ?? 'general'} workbench={workbench} workspace={workspace} workspaces={workspaces} targets={targets}
              permissionMode={preferences.defaultPermissionMode} online={online} more={() => setModal({ type: 'session' })} addWorkspace={() => void addWorkspace()} /> :
            <div className="home-empty">
              <div className="empty-icon"><BrandMark /></div>
              <h2>{workspace ? '开始一段新会话' : 'BDTool Studio 工作台'}</h2>
              <p>{workspace ? bootstrapReady ? '未发现可用的本机 Agent，请先启动或登录 Agent' : '等待本机网关连接后载入工作区' : bootstrapReady ? '未发现可用的本机 Agent，请先配置模型或添加工作区' : '等待本机网关连接后载入工作区'}</p>
              {bootstrapReady && !workspace && <button className="primary-button" disabled={pickingFolder} onClick={() => void addWorkspace()}><FolderPlus size={16} />添加工作区</button>}
            </div>}
          {terminalEnabled && visitedTerminalWorkspaces.filter((id) => id === workspaceId || workspaces.some((entry) => entry.id === id)).map((id) => {
            const visible = terminalOpen && workspaceId === id
            return <Suspense key={id} fallback={visible && <div className="drawer-loading">正在加载终端…</div>}>
              <TerminalDrawer workbench={workbench} workspaceId={id} visible={visible} online={online} theme={theme}
                monoFontFamily={preferences.monoFontFamily} fontSize={preferences.fontSize} close={() => setTerminalOpen(false)} />
            </Suspense>
          })}
        </div>
        {hasPreview && (
          <aside className="preview-drawer" aria-label="文件预览抽屉">
            <PreviewPanel
              seatId={seat?.id}
              target={previewRequest}
              api={workbench.api}
              onClose={() => setPreviewRequest(undefined)}
            />
          </aside>
        )}
        {overlayInspector && <button className="inspector-scrim" type="button" aria-label="收起检视浮层" onClick={closeInspector} />}
        {gitOpen && desktop && <PaneResize pane="inspectorWidth" width={widths.inspector} maxWidth={widths.inspectorMax} disabled={preferenceChecking} save={(inspectorWidth) => workbench.setPreferences({ inspectorWidth })} />}
        <Suspense fallback={gitOpen && <aside id="workbench-inspector" className="git-panel panel-empty" style={paneStyle('inspectorWidth', widths.inspector)}>正在加载检视面板…</aside>}>
          <Inspector workbench={workbench} workspace={workspace} seat={seat} target={target} visible={gitOpen} online={online} width={widths.inspector} close={closeInspector}
            tabRequest={inspectorTabRequest} onUnityStatus={setUnityStatus}
            revision={Math.max(0, ...transcript.receipts.filter((receipt) => receipt.state === 'completed').map((receipt) => receipt.seq))} />
        </Suspense>
      </div>
    </main>
    {settingsOpen && <Suspense fallback={null}><SettingsView workbench={workbench} theme={theme} initialPage={settingsPage} workspaceId={workspace?.id} workspaceName={workspace?.name} close={() => setSettingsOpen(false)} /></Suspense>}
    <NotificationToasts workbench={workbench} />
    </div>
  </div></WorkbenchErrorBoundary>
}
