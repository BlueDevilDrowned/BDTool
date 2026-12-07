import type { WorkbenchPreferences } from '../types/workbench'
import { flashHostTaskbar } from './hostWindow'

export type NotificationTone = 'completed' | 'attention' | 'error'

let sharedAudioContext: AudioContext | null = null
let audioUnlockAttached = false

function getAudioContext(): AudioContext | null {
  if (typeof window === 'undefined') return null
  const Ctor = window.AudioContext ?? (window as Window & { webkitAudioContext?: typeof AudioContext }).webkitAudioContext
  if (!Ctor) return null
  try {
    if (!sharedAudioContext || sharedAudioContext.state === 'closed') {
      sharedAudioContext = new Ctor()
    }
    return sharedAudioContext
  } catch {
    return null
  }
}

export function initNotificationAudioUnlock() {
  if (audioUnlockAttached || typeof document === 'undefined') return
  audioUnlockAttached = true
  const unlock = () => {
    const ctx = getAudioContext()
    if (ctx && ctx.state === 'suspended') {
      void ctx.resume().catch(() => {})
    }
  }
  document.addEventListener('pointerdown', unlock, { passive: true })
  document.addEventListener('keydown', unlock, { passive: true })
}

function scheduleTone(
  ctx: AudioContext,
  frequency: number,
  startOffset: number,
  duration: number,
  gainPeak: number,
  type: OscillatorType = 'sine',
) {
  const start = ctx.currentTime + startOffset
  const osc = ctx.createOscillator()
  const gain = ctx.createGain()
  osc.type = type
  osc.frequency.setValueAtTime(frequency, start)
  gain.gain.setValueAtTime(0.0001, start)
  gain.gain.exponentialRampToValueAtTime(Math.max(0.0002, gainPeak), start + 0.014)
  gain.gain.exponentialRampToValueAtTime(0.0001, start + duration)
  osc.connect(gain)
  gain.connect(ctx.destination)
  osc.start(start)
  osc.stop(start + duration + 0.02)
}

/** 播放提示音效：completed 为柔和上升三和弦，attention 为清晰双音提醒，error 为低沉双短音 */
export function playNotificationSound(tone: NotificationTone, volumePercent = 70) {
  const volume = Math.max(0, Math.min(1, volumePercent / 100))
  if (volume <= 0) return false
  const ctx = getAudioContext()
  if (!ctx) return false
  try {
    if (ctx.state === 'suspended') {
      void ctx.resume().catch(() => {})
    }
    const peak = 0.16 * volume
    if (tone === 'completed') {
      // 明快温暖的 C5 - E5 - G5 提示音
      scheduleTone(ctx, 523.25, 0, 0.22, peak * 0.85, 'sine')
      scheduleTone(ctx, 659.25, 0.09, 0.24, peak * 0.9, 'sine')
      scheduleTone(ctx, 783.99, 0.18, 0.34, peak, 'triangle')
    } else if (tone === 'attention') {
      // 清脆的双脉冲操作提醒音 (A4 -> D5 -> F#5)
      scheduleTone(ctx, 440, 0, 0.14, peak * 0.9, 'triangle')
      scheduleTone(ctx, 587.33, 0.11, 0.16, peak, 'triangle')
      scheduleTone(ctx, 739.99, 0.26, 0.28, peak * 0.95, 'sine')
    } else {
      // 错误提醒：低沉两短拍
      scheduleTone(ctx, 293.66, 0, 0.16, peak * 0.85, 'triangle')
      scheduleTone(ctx, 246.94, 0.16, 0.24, peak * 0.85, 'triangle')
    }
    return true
  } catch {
    return false
  }
}

export function isWindowUnfocused(): boolean {
  if (typeof document === 'undefined') return false
  return document.visibilityState === 'hidden' || !document.hasFocus()
}

export function triggerDesktopAlert(
  tone: NotificationTone,
  title: string,
  body: string,
  preferences: Pick<WorkbenchPreferences, 'soundEnabled' | 'completionSound' | 'attentionSound' | 'soundVolume' | 'desktopNotifications'>,
  onActivate?: () => void,
) {
  const soundEnabled = preferences.soundEnabled !== false
  const volume = preferences.soundVolume ?? 70
  if (soundEnabled) {
    const shouldPlay = tone === 'completed'
      ? preferences.completionSound !== false
      : preferences.attentionSound !== false
    if (shouldPlay) {
      playNotificationSound(tone, volume)
    }
  }

  if (preferences.desktopNotifications !== false && isWindowUnfocused()) {
    flashHostTaskbar()
    if (typeof Notification !== 'undefined' && Notification.permission === 'granted') {
      try {
        const notice = new Notification(title, { body, silent: true })
        if (onActivate) {
          notice.onclick = () => {
            window.focus()
            onActivate()
            notice.close()
          }
        }
      } catch {
        // 忽略宿主不支持系统通知的情况
      }
    }
  }
}
