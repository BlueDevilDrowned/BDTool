import { useEffect, useState } from 'react'
import type { WorkbenchUpdateRequest, WorkbenchUpdateState, WorkbenchUpdateStatusMessage } from '../types/workbench'

export type HostWindowAction = 'drag' | 'minimize' | 'maximize' | 'close'
export type HostResizeEdge = 'left' | 'right' | 'top' | 'bottom' | 'topLeft' | 'topRight' | 'bottomLeft' | 'bottomRight'

type HostMessage = { type: 'windowState'; maximized: boolean; appAvatarUrl?: string }
type HostWebView = {
  postMessage: (message: { type: 'window'; action: HostWindowAction | 'resize' | 'setResolution' | 'flashTaskbar'; edge?: HostResizeEdge; resolution?: string } | WorkbenchUpdateRequest) => void
  addEventListener: (type: 'message', listener: (event: { data: unknown }) => void) => void
  removeEventListener: (type: 'message', listener: (event: { data: unknown }) => void) => void
}

function hostWebView() {
  return (window as Window & { chrome?: { webview?: HostWebView } }).chrome?.webview
}

/** 宿主注入 titleBar custom 时由前端绘制标题栏与窗口按钮 */
export function usesCustomTitleBar() {
  return window.__WORKBENCH_CONFIG__?.titleBar === 'custom' && !!hostWebView()
}

export function sendWindowAction(action: HostWindowAction) {
  hostWebView()?.postMessage({ type: 'window', action })
}

export function sendWindowResize(edge: HostResizeEdge) {
  hostWebView()?.postMessage({ type: 'window', action: 'resize', edge })
}

export function sendWindowResolution(resolution: string) {
  hostWebView()?.postMessage({ type: 'window', action: 'setResolution', resolution })
}

export function flashHostTaskbar() {
  hostWebView()?.postMessage({ type: 'window', action: 'flashTaskbar' })
}

function detectResizeEdge(x: number, y: number, width: number, height: number): { edge: HostResizeEdge; cursor: string } | null {
  const grip = 7
  const left = x <= grip
  const right = x >= width - grip
  const top = y <= grip
  const bottom = y >= height - grip
  if (top && left) return { edge: 'topLeft', cursor: 'nwse-resize' }
  if (top && right) return { edge: 'topRight', cursor: 'nesw-resize' }
  if (bottom && left) return { edge: 'bottomLeft', cursor: 'nesw-resize' }
  if (bottom && right) return { edge: 'bottomRight', cursor: 'nwse-resize' }
  if (left) return { edge: 'left', cursor: 'ew-resize' }
  if (right) return { edge: 'right', cursor: 'ew-resize' }
  if (top) return { edge: 'top', cursor: 'ns-resize' }
  if (bottom) return { edge: 'bottom', cursor: 'ns-resize' }
  return null
}

export function useHostWindowResize(enabled: boolean, maximized: boolean) {
  useEffect(() => {
    if (!enabled || maximized) {
      document.documentElement.style.cursor = ''
      return
    }
    function onPointerMove(event: MouseEvent) {
      const target = event.target instanceof Element ? event.target : null
      if (target?.closest('.window-controls')) {
        document.documentElement.style.cursor = ''
        return
      }
      const hit = detectResizeEdge(event.clientX, event.clientY, window.innerWidth, window.innerHeight)
      document.documentElement.style.cursor = hit?.cursor ?? ''
    }
    function onMouseDown(event: MouseEvent) {
      if (event.button !== 0) return
      if (!event.isTrusted && event.clientX === 0 && event.clientY === 0) return
      const target = event.target instanceof Element ? event.target : null
      if (target?.closest('.window-controls')) return
      const hit = detectResizeEdge(event.clientX, event.clientY, window.innerWidth, window.innerHeight)
      if (!hit) return
      event.preventDefault()
      event.stopPropagation()
      sendWindowResize(hit.edge)
    }
    window.addEventListener('mousemove', onPointerMove, true)
    window.addEventListener('mousedown', onMouseDown, true)
    return () => {
      document.documentElement.style.cursor = ''
      window.removeEventListener('mousemove', onPointerMove, true)
      window.removeEventListener('mousedown', onMouseDown, true)
    }
  }, [enabled, maximized])
}

export function useHostUpdate() {
  const [state, setState] = useState<WorkbenchUpdateState>({ type: 'appUpdate', phase: 'unavailable' })
  useEffect(() => {
    if (!usesCustomTitleBar()) return
    const webview = hostWebView()
    if (!webview) return
    function receive(event: { data: unknown }) {
      const message = event.data as WorkbenchUpdateState | null
      if (message?.type === 'appUpdate') setState(message)
    }
    const check = () => webview.postMessage({ type: 'appUpdate', action: 'check' })
    webview.addEventListener('message', receive)
    check()
    const interval = window.setInterval(check, 60 * 60 * 1000)
    return () => {
      window.clearInterval(interval)
      webview.removeEventListener('message', receive)
    }
  }, [])
  return state
}

export function applyHostUpdate() {
  hostWebView()?.postMessage({ type: 'appUpdate', action: 'apply' })
}

export function checkHostUpdate() {
  hostWebView()?.postMessage({ type: 'appUpdate', action: 'check' })
}

export function useHostUpdateStatus() {
  const [status, setStatus] = useState<WorkbenchUpdateStatusMessage>(() => ({
    type: 'appUpdateStatus',
    currentVersion: window.__WORKBENCH_CONFIG__?.appVersion ?? '1.3.0',
    status: hostWebView() ? 'idle' : 'uninstalled',
    message: hostWebView() ? undefined : '当前通过浏览器访问，请在桌面客户端中检查软件更新。',
  }))
  useEffect(() => {
    const webview = hostWebView()
    if (!webview) return
    function receive(event: { data: unknown }) {
      const message = event.data as WorkbenchUpdateStatusMessage | null
      if (message?.type === 'appUpdateStatus') setStatus(message)
    }
    webview.addEventListener('message', receive)
    return () => webview.removeEventListener('message', receive)
  }, [])
  return status
}

export function useHostAppAvatar() {
  const [url, setUrl] = useState(() => window.__WORKBENCH_CONFIG__?.appAvatarUrl ?? '/avatars/app.png')
  useEffect(() => {
    if (!usesCustomTitleBar()) return
    const webview = hostWebView()
    function receive(event: { data: unknown }) {
      const message = event.data as HostMessage | null
      if (message?.type === 'windowState' && typeof message.appAvatarUrl === 'string') setUrl(message.appAvatarUrl)
    }
    webview?.addEventListener('message', receive)
    return () => webview?.removeEventListener('message', receive)
  }, [])
  return url
}

export function useHostMaximized(enabled: boolean) {
  const [maximized, setMaximized] = useState(false)
  useEffect(() => {
    const webview = hostWebView()
    if (!enabled || !webview || typeof webview.addEventListener !== 'function') return
    function receive(event: { data: unknown }) {
      const message = event.data as HostMessage | null
      if (message?.type === 'windowState') setMaximized(message.maximized)
    }
    webview.addEventListener('message', receive)
    return () => webview.removeEventListener('message', receive)
  }, [enabled])
  return maximized
}
