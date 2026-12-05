import { useEffect, useRef, useState } from 'react'
import { Terminal } from '@xterm/xterm'
import { FitAddon } from '@xterm/addon-fit'
import { ChevronDown, ClipboardPaste, Copy, Eraser, Plus, TerminalSquare, X } from 'lucide-react'
import type { WorkbenchTerminalInfo } from '../types/workbench'
import type { Workbench } from '../store/workbenchStore'
import { errorText } from '../lib/api'
import { copyText } from '../lib/clipboard'
import { useContextMenu } from './ContextMenu'
import { ErrorLine, IconButton } from './ui'
import '@xterm/xterm/css/xterm.css'
import type { WorkbenchTheme } from '../lib/theme'
import { buildTerminalFontFamily, terminalFontSize } from '../lib/font'

const terminalThemes = {
  dark: { background: '#1A1A18', foreground: '#E8E6DC', cursor: '#D97757', selectionBackground: '#4A4540' },
  light: { background: '#F5F4ED', foreground: '#141413', cursor: '#C96442', selectionBackground: '#E3DCCB' },
}

export default function TerminalDrawer({ workbench, workspaceId, visible, online, theme, monoFontFamily, fontSize, close }: {
  workbench: Workbench; workspaceId: string; visible: boolean; online: boolean; theme: WorkbenchTheme;
  monoFontFamily: string; fontSize: number; close: () => void
}) {
  const [terminals, setTerminals] = useState<WorkbenchTerminalInfo[]>([])
  const [current, setCurrent] = useState('')
  const [error, setError] = useState('')
  const [busy, setBusy] = useState(false)
  const [loading, setLoading] = useState(false)
  const [closing, setClosing] = useState<string[]>([])
  const mutation = useRef(0)
  const { openContextMenu } = useContextMenu()

  useEffect(() => {
    if (!workspaceId || !online) return
    let live = true
    const version = mutation.current
    setLoading(true)
    setError('')
    workbench.api.terminals(workspaceId).then((entries) => {
      if (!live || version !== mutation.current) return
      setTerminals((current) => entries.map((entry) => current.find((info) => info.terminalId === entry.terminalId && !info.running) ?? entry))
    }).catch((failure: unknown) => { if (live) setError(errorText(failure)) })
      .finally(() => { if (live) setLoading(false) })
    return () => { live = false }
  }, [workspaceId, online, workbench])

  useEffect(() => {
    setCurrent((id) => terminals.some((entry) => entry.terminalId === id) ? id : terminals[0]?.terminalId ?? '')
  }, [terminals])

  async function create() {
    if (busy || loading || !online || !workspaceId) return
    mutation.current++
    setBusy(true)
    setError('')
    try {
      const info = await workbench.api.createTerminal(workspaceId, 100, 24)
      setTerminals((entries) => [...entries.filter((entry) => entry.terminalId !== info.terminalId), info])
      setCurrent(info.terminalId)
    } catch (failure) {
      setError(errorText(failure))
    } finally {
      setBusy(false)
    }
  }

  async function remove(terminalId: string) {
    mutation.current++
    setClosing((list) => [...list, terminalId])
    setError('')
    try {
      await workbench.api.closeTerminal(terminalId)
      setTerminals((entries) => entries.filter((entry) => entry.terminalId !== terminalId))
    } catch (failure) {
      setError(errorText(failure))
    } finally {
      setClosing((list) => list.filter((id) => id !== terminalId))
    }
  }

  return <section className="terminal-drawer" hidden={!visible} aria-label="内置终端">
    <header className="terminal-header">
      <div className="terminal-heading"><TerminalSquare size={16} /><h2>终端</h2></div>
      <div className="terminal-tabs" aria-label="终端标签">
        {terminals.map((info, index) => <div key={info.terminalId} className={`terminal-tab ${current === info.terminalId ? 'selected' : ''}`}
          onContextMenu={(event) => openContextMenu(event, [
            { id: 'term-new', label: '新建终端', icon: <Plus size={13} />, disabled: !online || !workspaceId || busy || loading, onSelect: () => void create() },
            { id: 'term-cwd', label: '复制工作目录', icon: <Copy size={13} />, onSelect: () => { void copyText(info.cwd).catch(() => {}) } },
            { id: 'sep-t1', separator: true },
            { id: 'term-close', label: `关闭终端 ${index + 1}`, icon: <X size={13} />, danger: true, disabled: !online || loading || closing.includes(info.terminalId), onSelect: () => void remove(info.terminalId) },
          ])}>
          <button type="button" aria-pressed={current === info.terminalId} onClick={() => setCurrent(info.terminalId)} title={info.cwd}>
            <i className={info.running ? 'running' : ''} />终端 {index + 1}
          </button>
          <IconButton label={`关闭终端 ${index + 1}`} disabled={!online || loading || closing.includes(info.terminalId)} onClick={() => void remove(info.terminalId)}><X size={13} /></IconButton>
        </div>)}
      </div>
      <IconButton label="新建终端" disabled={!online || !workspaceId || busy || loading} onClick={() => void create()}><Plus size={16} /></IconButton>
      <IconButton label="折叠终端" onClick={close}><ChevronDown size={17} /></IconButton>
    </header>
    <ErrorLine>{error}</ErrorLine>
    {!terminals.length && <div className="terminal-empty">
      {!workspaceId ? '选择工作区以创建终端' : !online ? '等待网关连接' : loading ? '正在读取终端…' : '使用 + 打开本机终端'}
    </div>}
    {terminals.map((info) => <TerminalPane key={info.terminalId} workbench={workbench} info={info} visible={visible && current === info.terminalId} online={online} theme={theme}
      monoFontFamily={monoFontFamily} fontSize={fontSize}
      onCreateTerminal={() => void create()}
      onExit={(exitCode) => setTerminals((entries) => entries.map((entry) => entry.terminalId === info.terminalId ? { ...entry, running: false, exitCode } : entry))} />)}
  </section>
}

function TerminalPane({ workbench, info, visible, online, theme, monoFontFamily, fontSize, onCreateTerminal, onExit }: {
  workbench: Workbench; info: WorkbenchTerminalInfo; visible: boolean; online: boolean; theme: WorkbenchTheme;
  monoFontFamily: string; fontSize: number; onCreateTerminal: () => void; onExit: (exitCode: number) => void
}) {
  const host = useRef<HTMLDivElement>(null)
  const state = useRef({ info, online, theme, monoFontFamily, fontSize, onExit })
  state.current = { info, online, theme, monoFontFamily, fontSize, onExit }
  const terminalRef = useRef<Terminal>(null)
  const fitVisible = useRef<() => void>(() => {})
  const terminalId = info.terminalId
  const { openContextMenu } = useContextMenu()

  useEffect(() => {
    const container = host.current
    if (!container) return
    const { columns, rows } = state.current.info
    const terminal = new Terminal({
      cols: columns, rows, fontFamily: buildTerminalFontFamily(state.current.monoFontFamily), fontSize: terminalFontSize(state.current.fontSize), lineHeight: 1.25,
      cursorBlink: true, scrollback: 5000, allowProposedApi: false,
      theme: terminalThemes[state.current.theme],
    })
    terminalRef.current = terminal
    const fit = new FitAddon()
    terminal.loadAddon(fit)
    terminal.open(container)
    const sendSize = () => {
      if (state.current.info.running) workbench.resizeTerminal(terminalId, terminal.cols, terminal.rows)
    }
    fitVisible.current = () => {
      if (container.clientWidth > 0 && container.clientHeight > 0) fit.fit()
    }
    const resize = terminal.onResize(sendSize)
    const data = terminal.onData((chunk) => {
      if (state.current.online && state.current.info.running) workbench.terminalInput(terminalId, chunk)
    })
    const observer = new ResizeObserver(() => fitVisible.current())
    observer.observe(container)
    let detach: (() => void) | undefined
    detach = workbench.attachTerminal(terminalId, (message) => {
      if (message.type === 'terminal.output') terminal.write(message.data)
      else {
        terminal.writeln(`\r\n[终端已退出 · ${message.exitCode}]`)
        state.current.onExit(message.exitCode)
        detach?.()
        detach = undefined
      }
    }, () => {
      terminal.reset()
      sendSize()
    })

    return () => {
      detach?.()
      observer.disconnect()
      resize.dispose()
      data.dispose()
      terminal.dispose()
      terminalRef.current = null
      fitVisible.current = () => {}
    }
  }, [workbench, terminalId])

  useEffect(() => {
    if (terminalRef.current) terminalRef.current.options.theme = terminalThemes[theme]
  }, [theme])

  useEffect(() => {
    const terminal = terminalRef.current
    if (!terminal) return
    const family = buildTerminalFontFamily(monoFontFamily)
    const size = terminalFontSize(fontSize)
    if (terminal.options.fontFamily !== family) terminal.options.fontFamily = family
    if (terminal.options.fontSize !== size) terminal.options.fontSize = size
    if (!visible) return
    const frame = requestAnimationFrame(() => fitVisible.current())
    return () => cancelAnimationFrame(frame)
  }, [monoFontFamily, fontSize, visible])

  return <div className="terminal-viewport" hidden={!visible}
    onContextMenu={(event) => {
      const selectedText = terminalRef.current?.getSelection() ?? ''
      openContextMenu(event, [
        { id: 'tp-copy', label: '复制选中文本', icon: <Copy size={13} />, disabled: !selectedText, onSelect: () => { void copyText(selectedText).catch(() => {}) } },
        {
          id: 'tp-paste', label: '粘贴到终端', icon: <ClipboardPaste size={13} />, disabled: !online || !info.running,
          onSelect: () => {
            void navigator.clipboard?.readText().then((clip) => {
              if (clip) workbench.terminalInput(terminalId, clip)
            }, () => {})
          },
        },
        { id: 'tp-clear', label: '清空终端屏幕', icon: <Eraser size={13} />, onSelect: () => { terminalRef.current?.clear(); if (online && info.running) workbench.terminalInput(terminalId, '\x0c') } },
        { id: 'sep-tp', separator: true },
        { id: 'tp-new', label: '新建终端标签', icon: <Plus size={13} />, disabled: !online, onSelect: onCreateTerminal },
      ])
    }}>
    {!online && <div className="terminal-disconnected">连接中断 · 等待重连</div>}
    <div className="terminal-host" ref={host} />
  </div>
}
