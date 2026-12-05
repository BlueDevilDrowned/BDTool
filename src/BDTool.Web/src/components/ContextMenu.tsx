import { createContext, useCallback, useContext, useEffect, useLayoutEffect, useRef, useState } from 'react'
import type { MouseEvent as ReactMouseEvent, ReactNode } from 'react'
import { createPortal } from 'react-dom'

export type ContextMenuItem =
  | {
      id: string
      label: string
      icon?: ReactNode
      shortcut?: string
      danger?: boolean
      disabled?: boolean
      checked?: boolean
      separator?: false
      onSelect: () => void
    }
  | {
      id: string
      separator: true
    }

type MenuState = {
  x: number
  y: number
  items: ContextMenuItem[]
  portalHost: HTMLElement
}

type ContextMenuApi = {
  openContextMenu: (
    event: ReactMouseEvent<HTMLElement> | { clientX: number; clientY: number; currentTarget?: EventTarget | null; preventDefault?: () => void; stopPropagation?: () => void },
    items: ContextMenuItem[],
  ) => void
  closeContextMenu: () => void
}

const ContextMenuContext = createContext<ContextMenuApi>({
  openContextMenu: () => {},
  closeContextMenu: () => {},
})

export function useContextMenu() {
  return useContext(ContextMenuContext)
}

export function ContextMenuProvider({ children }: { children: ReactNode }) {
  const [menu, setMenu] = useState<MenuState | null>(null)
  const menuRef = useRef<HTMLDivElement>(null)
  const [coords, setCoords] = useState<{ left: number; top: number }>({ left: 0, top: 0 })

  const closeContextMenu = useCallback(() => setMenu(null), [])

  const openContextMenu = useCallback<ContextMenuApi['openContextMenu']>((event, items) => {
    event.preventDefault?.()
    event.stopPropagation?.()
    const compact = items.filter((item, index, arr) => {
      if (!('separator' in item && item.separator)) return true
      const prev = arr[index - 1]
      const next = arr[index + 1]
      return prev && next && !('separator' in prev && prev.separator) && !('separator' in next && next.separator)
    })
    if (!compact.length) return
    const targetEl = event.currentTarget instanceof HTMLElement ? event.currentTarget : null
    const hostDialog = targetEl?.closest('dialog[open]')
    const portalHost = hostDialog instanceof HTMLElement ? hostDialog : document.body
    const dialogRect = hostDialog instanceof HTMLElement ? hostDialog.getBoundingClientRect() : null
    setCoords({ left: event.clientX - (dialogRect?.left ?? 0), top: event.clientY - (dialogRect?.top ?? 0) })
    setMenu({ x: event.clientX, y: event.clientY, items: compact, portalHost })
  }, [])

  useLayoutEffect(() => {
    if (!menu || !menuRef.current) return
    const rect = menuRef.current.getBoundingClientRect()
    const dialogRect = menu.portalHost !== document.body ? menu.portalHost.getBoundingClientRect() : null
    const originLeft = dialogRect ? dialogRect.left : 0
    const originTop = dialogRect ? dialogRect.top : 0
    const boundsW = dialogRect && dialogRect.width > 0 ? dialogRect.width : window.innerWidth
    const boundsH = dialogRect && dialogRect.height > 0 ? dialogRect.height : window.innerHeight
    const margin = 8
    const maxLeft = Math.max(margin, boundsW - rect.width - margin)
    const maxTop = Math.max(margin, boundsH - rect.height - margin)
    setCoords({
      left: Math.min(Math.max(margin, menu.x - originLeft), maxLeft),
      top: Math.min(Math.max(margin, menu.y - originTop), maxTop),
    })
  }, [menu])

  useEffect(() => {
    if (!menu) return
    function onPointerDown(event: PointerEvent) {
      if (menuRef.current && event.target instanceof Node && menuRef.current.contains(event.target)) return
      setMenu(null)
    }
    function onKeyDown(event: KeyboardEvent) {
      if (event.key === 'Escape') {
        event.preventDefault()
        setMenu(null)
      }
    }
    function onDismiss() {
      setMenu(null)
    }
    window.addEventListener('pointerdown', onPointerDown, true)
    window.addEventListener('keydown', onKeyDown, true)
    window.addEventListener('scroll', onDismiss, true)
    window.addEventListener('resize', onDismiss)
    window.addEventListener('blur', onDismiss)
    return () => {
      window.removeEventListener('pointerdown', onPointerDown, true)
      window.removeEventListener('keydown', onKeyDown, true)
      window.removeEventListener('scroll', onDismiss, true)
      window.removeEventListener('resize', onDismiss)
      window.removeEventListener('blur', onDismiss)
    }
  }, [menu])

  return (
    <ContextMenuContext.Provider value={{ openContextMenu, closeContextMenu }}>
      {children}
      {menu && createPortal(
        <div
          ref={menuRef}
          className="bd-context-menu"
          role="menu"
          style={{ left: `${coords.left}px`, top: `${coords.top}px` }}
          onContextMenu={(e) => { e.preventDefault(); e.stopPropagation() }}
        >
          {menu.items.map((item) =>
            item.separator ? (
              <div key={item.id} className="bd-context-sep" role="separator" />
            ) : (
              <button
                key={item.id}
                type="button"
                role="menuitem"
                className={`bd-context-item ${item.danger ? 'danger' : ''}`}
                disabled={item.disabled}
                onClick={() => {
                  setMenu(null)
                  item.onSelect()
                }}
              >
                <span className="bd-context-icon">{item.icon}</span>
                <span className="bd-context-label">{item.label}</span>
                {item.checked !== undefined && <span className="bd-context-check">{item.checked ? '✓' : ''}</span>}
                {item.shortcut && <kbd className="bd-context-kbd">{item.shortcut}</kbd>}
              </button>
            ),
          )}
        </div>,
        menu.portalHost,
      )}
    </ContextMenuContext.Provider>
  )
}
