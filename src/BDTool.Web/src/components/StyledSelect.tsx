import { Children, isValidElement, useEffect, useId, useLayoutEffect, useMemo, useRef, useState } from 'react'
import type { ChangeEvent, ReactElement, ReactNode } from 'react'
import { createPortal } from 'react-dom'
import { Check, ChevronDown, Search } from 'lucide-react'

type ParsedOption = {
  value: string
  label: string
  disabled?: boolean
  group?: string
}

function nodeText(node: ReactNode): string {
  if (typeof node === 'string' || typeof node === 'number') return String(node)
  if (Array.isArray(node)) return node.map(nodeText).join('')
  if (isValidElement(node)) return nodeText((node as ReactElement<{ children?: ReactNode }>).props.children)
  return ''
}

function parseSelectChildren(children: ReactNode): ParsedOption[] {
  const list: ParsedOption[] = []
  Children.forEach(children, (child) => {
    if (!isValidElement(child)) return
    if (child.type === 'option') {
      const props = child.props as { value?: string | number; disabled?: boolean; children?: ReactNode }
      const text = nodeText(props.children)
      const val = props.value !== undefined ? String(props.value) : text
      list.push({ value: val, label: text, disabled: props.disabled })
    } else if (child.type === 'optgroup') {
      const groupProps = child.props as { label?: string; children?: ReactNode }
      const groupLabel = groupProps.label ?? ''
      Children.forEach(groupProps.children, (sub) => {
        if (!isValidElement(sub) || sub.type !== 'option') return
        const props = sub.props as { value?: string | number; disabled?: boolean; children?: ReactNode }
        const text = nodeText(props.children)
        const val = props.value !== undefined ? String(props.value) : text
        list.push({ value: val, label: text, disabled: props.disabled, group: groupLabel })
      })
    } else if ((child.props as { children?: ReactNode })?.children) {
      list.push(...parseSelectChildren((child.props as { children?: ReactNode }).children))
    }
  })
  return list
}

export function StyledSelect({
  value,
  onChange,
  disabled,
  'aria-label': ariaLabel,
  className = '',
  variant = 'field',
  searchable,
  children,
}: {
  value: string
  onChange: (value: string, element?: HTMLElement) => void
  disabled?: boolean
  'aria-label'?: string
  className?: string
  variant?: 'chip' | 'field' | 'inline'
  searchable?: boolean
  children: ReactNode
}) {
  const [open, setOpen] = useState(false)
  const [filter, setFilter] = useState('')
  const [coords, setCoords] = useState<{ left: number; top: number; minWidth: number; maxHeight: number }>({
    left: 0,
    top: 0,
    minWidth: 180,
    maxHeight: 280,
  })
  const triggerRef = useRef<HTMLButtonElement>(null)
  const popupRef = useRef<HTMLDivElement>(null)
  const searchRef = useRef<HTMLInputElement>(null)
  const nativeRef = useRef<HTMLSelectElement>(null)
  const listId = useId()

  const options = useMemo(() => parseSelectChildren(children), [children])
  const selected = options.find((opt) => opt.value === value) ?? options[0]
  const showSearch = searchable ?? options.length >= 8

  const filtered = useMemo(() => {
    const q = filter.trim().toLowerCase()
    if (!q) return options
    return options.filter((opt) =>
      opt.label.toLowerCase().includes(q) || (opt.group && opt.group.toLowerCase().includes(q)),
    )
  }, [options, filter])

  const grouped = useMemo(() => {
    const sections: Array<{ label?: string; items: ParsedOption[] }> = []
    for (const opt of filtered) {
      const last = sections.at(-1)
      if (!last || last.label !== opt.group) {
        sections.push({ label: opt.group, items: [opt] })
      } else {
        last.items.push(opt)
      }
    }
    return sections
  }, [filtered])

  useLayoutEffect(() => {
    if (!open || !triggerRef.current) return
    const rect = triggerRef.current.getBoundingClientRect()
    const popupWidth = Math.max(rect.width, variant === 'chip' ? 230 : 210)
    const margin = 8
    const spaceBelow = window.innerHeight - rect.bottom - margin
    const spaceAbove = rect.top - margin
    const openUp = spaceBelow < 180 && spaceAbove > spaceBelow
    const availableHeight = Math.max(130, Math.min(320, openUp ? spaceAbove - 6 : spaceBelow - 6))
    const left = Math.min(Math.max(margin, rect.left), Math.max(margin, window.innerWidth - popupWidth - margin))
    const popupHeight = popupRef.current?.getBoundingClientRect().height ?? Math.min(availableHeight, 260)
    const top = openUp
      ? Math.max(margin, rect.top - Math.min(popupHeight, availableHeight) - 6)
      : Math.min(window.innerHeight - margin - 60, rect.bottom + 6)
    setCoords({ left, top, minWidth: popupWidth, maxHeight: availableHeight })
  }, [open, variant, filtered.length])

  useEffect(() => {
    if (!open) {
      setFilter('')
      return
    }
    if (showSearch) {
      requestAnimationFrame(() => searchRef.current?.focus())
    }
    function onPointerDown(event: PointerEvent) {
      const target = event.target
      if (!(target instanceof Node)) return
      if (triggerRef.current?.contains(target) || popupRef.current?.contains(target)) return
      setOpen(false)
    }
    function onKeyDown(event: KeyboardEvent) {
      if (event.key === 'Escape') {
        event.preventDefault()
        event.stopPropagation()
        setOpen(false)
        triggerRef.current?.focus()
      }
    }
    function onResize() {
      setOpen(false)
    }
    window.addEventListener('pointerdown', onPointerDown, true)
    window.addEventListener('keydown', onKeyDown, true)
    window.addEventListener('resize', onResize)
    return () => {
      window.removeEventListener('pointerdown', onPointerDown, true)
      window.removeEventListener('keydown', onKeyDown, true)
      window.removeEventListener('resize', onResize)
    }
  }, [open, showSearch])

  function handleNativeChange(event: ChangeEvent<HTMLSelectElement>) {
    onChange(event.target.value, triggerRef.current ?? event.currentTarget)
  }

  function pick(nextValue: string) {
    setOpen(false)
    if (nextValue !== value) {
      onChange(nextValue, triggerRef.current ?? undefined)
    }
    triggerRef.current?.focus()
  }

  const hostDialog = triggerRef.current?.closest('dialog[open]')
  const portalHost = hostDialog instanceof HTMLElement ? hostDialog : document.body

  return (
    <div className={`bd-select bd-select-${variant} ${open ? 'open' : ''} ${disabled ? 'disabled' : ''} ${className}`}>
      <button
        ref={triggerRef}
        type="button"
        className="bd-select-trigger"
        disabled={disabled}
        aria-haspopup="listbox"
        aria-expanded={open}
        aria-controls={open ? listId : undefined}
        onClick={() => !disabled && setOpen((prev) => !prev)}
      >
        <span className="bd-select-value truncate" title={selected?.label}>
          {selected?.label ?? ''}
        </span>
        <ChevronDown size={13} className="bd-select-chevron" aria-hidden="true" />
      </button>
      <select
        ref={nativeRef}
        className="bd-select-native"
        aria-label={ariaLabel}
        value={value}
        disabled={disabled}
        tabIndex={-1}
        onChange={handleNativeChange}
      >
        {children}
      </select>
      {open &&
        createPortal(
          <div
            ref={popupRef}
            id={listId}
            role="listbox"
            aria-label={ariaLabel}
            className="bd-select-popup"
            style={{
              left: `${coords.left}px`,
              top: `${coords.top}px`,
              minWidth: `${coords.minWidth}px`,
              maxHeight: `${coords.maxHeight}px`,
            }}
          >
            {showSearch && (
              <div className="bd-select-search">
                <Search size={12} />
                <input
                  ref={searchRef}
                  type="text"
                  value={filter}
                  placeholder="搜索选项…"
                  onChange={(e) => setFilter(e.target.value)}
                />
              </div>
            )}
            <div className="bd-select-options">
              {grouped.length === 0 ? (
                <div className="bd-select-empty">无匹配项</div>
              ) : (
                grouped.map((section, idx) => (
                  <div key={`${section.label ?? 'default'}-${idx}`} className="bd-select-group">
                    {section.label && <div className="bd-select-group-label">{section.label}</div>}
                    {section.items.map((opt) => {
                      const active = opt.value === value
                      return (
                        <button
                          key={`${opt.group ?? ''}:${opt.value}`}
                          type="button"
                          role="option"
                          aria-selected={active}
                          disabled={opt.disabled}
                          className={`bd-select-option ${active ? 'selected' : ''}`}
                          onClick={() => !opt.disabled && pick(opt.value)}
                        >
                          <span className="bd-select-option-label truncate">{opt.label}</span>
                          {active && <Check size={13} className="bd-select-option-check" aria-hidden="true" />}
                        </button>
                      )
                    })}
                  </div>
                ))
              )}
            </div>
          </div>,
          portalHost,
        )}
    </div>
  )
}
