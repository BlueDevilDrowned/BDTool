import { useEffect, useRef, useState } from 'react'
import { useStore } from 'zustand'
import { useShallow } from 'zustand/react/shallow'
import { ArrowUpRight, Bell, CheckCheck, CircleAlert, CircleCheck, Volume2, VolumeX, X } from 'lucide-react'
import { relativeTime } from '../lib/time'
import { seatAttentionCount, totalBadgeCounts } from '../store/workbenchStore'
import type { Workbench, WorkbenchToastItem } from '../store/workbenchStore'

export function RedDotBadge({
  count,
  tone = 'red',
  pulse = false,
  title,
  className = '',
}: {
  count: number
  tone?: 'red' | 'completed'
  pulse?: boolean
  title?: string
  className?: string
}) {
  if (count <= 0) return null
  const label = count > 99 ? '99+' : String(count)
  return (
    <span
      className={`red-dot-badge tone-${tone} ${pulse ? 'is-pulse' : ''} ${className}`.trim()}
      aria-hidden="true"
      title={title}
    >
      {label}
    </span>
  )
}

export function NotificationBell({
  workbench,
  open: controlledOpen,
  onOpenChange,
}: {
  workbench: Workbench
  open?: boolean
  onOpenChange?: (open: boolean) => void
}) {
  const {
    seats, groups, transcripts, backgroundAttentionSeats, unreadCompletedSeats, notifications, preferences,
  } = useStore(workbench.store, useShallow((state) => ({
    seats: state.seats,
    groups: state.groups,
    transcripts: state.transcripts,
    backgroundAttentionSeats: state.backgroundAttentionSeats,
    unreadCompletedSeats: state.unreadCompletedSeats,
    notifications: state.notifications,
    preferences: state.preferences,
  })))

  const [uncontrolledOpen, setUncontrolledOpen] = useState(false)
  const isControlled = controlledOpen !== undefined
  const open = isControlled ? controlledOpen : uncontrolledOpen
  const setOpen = (next: boolean | ((prev: boolean) => boolean)) => {
    const resolved = typeof next === 'function' ? next(open) : next
    if (!isControlled) setUncontrolledOpen(resolved)
    onOpenChange?.(resolved)
  }
  const root = useRef<HTMLDivElement>(null)
  const { attentionTotal, completedUnreadTotal, total } = totalBadgeCounts({
    seats, groups, transcripts, backgroundAttentionSeats, unreadCompletedSeats,
  })
  const soundOn = preferences.soundEnabled !== false

  useEffect(() => {
    if (!open) return
    function dismiss(event: PointerEvent) {
      if (event.target instanceof Node && !root.current?.contains(event.target)) setOpen(false)
    }
    function onKey(event: KeyboardEvent) {
      if (event.key === 'Escape') {
        event.preventDefault()
        setOpen(false)
      }
    }
    document.addEventListener('pointerdown', dismiss)
    document.addEventListener('keydown', onKey)
    return () => {
      document.removeEventListener('pointerdown', dismiss)
      document.removeEventListener('keydown', onKey)
    }
  }, [open])

  const archivedGroups = new Set(groups.filter((g) => g.archived).map((g) => g.id))
  const pendingAttentionSeats = seats
    .filter((s) => !s.archived && !archivedGroups.has(s.groupId))
    .map((s) => ({ seat: s, count: seatAttentionCount({ transcripts, backgroundAttentionSeats }, s.id) }))
    .filter((entry) => entry.count > 0)

  return (
    <div className="notification-anchor" ref={root}>
      <button
        type="button"
        className={`icon-button notification-bell ${attentionTotal > 0 ? 'has-attention' : completedUnreadTotal > 0 ? 'has-completed' : ''}`}
        aria-label={total > 0 ? `通知中心 (${total})` : '通知中心'}
        aria-expanded={open}
        title={total > 0 ? `待处理 ${attentionTotal} · 未读完成 ${completedUnreadTotal}` : '通知中心'}
        onClick={() => setOpen((value) => !value)}
      >
        <Bell size={17} />
        <RedDotBadge
          count={total}
          tone={attentionTotal > 0 ? 'red' : 'completed'}
          pulse={attentionTotal > 0}
          className="notification-bell-badge"
        />
      </button>

      {open && (
        <div className="notification-popover" role="dialog" aria-label="通知列表">
          <header className="notification-popover-head">
            <strong>通知中心</strong>
            <div className="notification-popover-actions">
              <button
                type="button"
                className="icon-button"
                aria-label={soundOn ? '静音提示音' : '开启提示音'}
                title={soundOn ? '点击静音' : '点击开启音效'}
                onClick={() => workbench.setPreferences({ soundEnabled: !soundOn })}
              >
                {soundOn ? <Volume2 size={14} /> : <VolumeX size={14} />}
              </button>
              <button
                type="button"
                className="text-button"
                disabled={!notifications.length && completedUnreadTotal === 0}
                onClick={() => workbench.markAllNotificationsRead()}
              >
                <CheckCheck size={13} />全部已读
              </button>
            </div>
          </header>

          <div className="notification-popover-list">
            {pendingAttentionSeats.length > 0 && (
              <section className="notification-group">
                <h4>需要操作 · {attentionTotal}</h4>
                {pendingAttentionSeats.map(({ seat, count }) => (
                  <button
                    key={`att-${seat.id}`}
                    type="button"
                    className="notification-item is-attention"
                    onClick={() => {
                      workbench.selectSeat(seat.id)
                      setOpen(false)
                    }}
                  >
                    <CircleAlert size={15} />
                    <span className="notification-item-body">
                      <strong>{seat.title}</strong>
                      <small>{count} 项待确认或等待输入</small>
                    </span>
                    <RedDotBadge count={count} tone="red" pulse />
                  </button>
                ))}
              </section>
            )}

            {notifications.length > 0 ? (
              <section className="notification-group">
                <h4>最近动态</h4>
                {notifications.slice(0, 15).map((item) => (
                  <div key={item.id} className={`notification-item ${item.read ? 'is-read' : 'is-unread'} kind-${item.kind}`}>
                    <button
                      type="button"
                      className="notification-item-main"
                      onClick={() => {
                        workbench.selectSeat(item.seatId)
                        setOpen(false)
                      }}
                    >
                      {item.kind === 'completed' ? <CircleCheck size={15} /> : <CircleAlert size={15} />}
                      <span className="notification-item-body">
                        <strong>{item.title}</strong>
                        <small className="truncate">{item.summary}</small>
                        <time dateTime={item.timestamp}>{relativeTime(item.timestamp)}</time>
                      </span>
                    </button>
                    <button
                      type="button"
                      className="icon-button notification-item-dismiss"
                      aria-label="移除此通知"
                      onClick={() => workbench.dismissNotification(item.id)}
                    >
                      <X size={12} />
                    </button>
                  </div>
                ))}
              </section>
            ) : pendingAttentionSeats.length === 0 ? (
              <p className="notification-empty">暂无待处理操作或未读通知</p>
            ) : null}
          </div>
        </div>
      )}
    </div>
  )
}

function ToastCard({ toast, workbench }: { toast: WorkbenchToastItem; workbench: Workbench }) {
  useEffect(() => {
    const duration = toast.kind === 'completed' ? 5_500 : 14_000
    const timer = setTimeout(() => workbench.dismissToast(toast.id), duration)
    return () => clearTimeout(timer)
  }, [toast.id, toast.kind, workbench])

  return (
    <article className={`notification-toast kind-${toast.kind}`} role={toast.kind === 'completed' ? 'status' : 'alert'}>
      <span className="notification-toast-icon">
        {toast.kind === 'completed' ? <CircleCheck size={17} /> : <CircleAlert size={17} />}
      </span>
      <div className="notification-toast-body">
        <strong>{toast.title}</strong>
        <p className="truncate">{toast.summary}</p>
      </div>
      <div className="notification-toast-actions">
        <button
          type="button"
          className="text-button"
          onClick={() => {
            workbench.selectSeat(toast.seatId)
            workbench.dismissToast(toast.id)
          }}
        >
          {toast.kind === 'completed' ? '查看' : '处理'}
          <ArrowUpRight size={13} />
        </button>
        <button
          type="button"
          className="icon-button"
          aria-label="关闭提醒"
          onClick={() => workbench.dismissToast(toast.id)}
        >
          <X size={13} />
        </button>
      </div>
    </article>
  )
}

export function NotificationToasts({ workbench }: { workbench: Workbench }) {
  const toasts = useStore(workbench.store, (state) => state.toasts)
  if (!toasts.length) return null
  return (
    <div className="notification-toasts" aria-live="polite" aria-label="实时提醒">
      {toasts.map((toast) => <ToastCard key={toast.id} toast={toast} workbench={workbench} />)}
    </div>
  )
}
