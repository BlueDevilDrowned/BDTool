import type { WorkbenchPreferences } from '../types/workbench'

export const paneLimits = {
  sidebarWidth: { min: 200, max: 420, initial: 260, label: '侧栏宽度', css: '--sidebar-width' },
  inspectorWidth: { min: 240, max: 560, initial: 320, label: '检视栏宽度', css: '--inspector-width' },
} as const

export const fontSizeLimits = {
  min: 12, max: 20, initial: 14,
} as const

export const defaultShortcuts = {
  toggleSidebar: 'Ctrl+B', toggleInspector: 'Ctrl+L', toggleTerminal: 'Ctrl+`',
  newSession: 'Ctrl+N', focusSearch: 'Ctrl+K', openSettings: 'Ctrl+,', renameSeat: 'F2',
} as const

export const defaultWindowResolution = '1440x900'

export const windowResolutionPresets = [
  { value: '1280x720', label: '1280 × 720 (HD)' },
  { value: '1440x900', label: '1440 × 900 (默认)' },
  { value: '1600x900', label: '1600 × 900 (宽屏)' },
  { value: '1920x1080', label: '1920 × 1080 (Full HD)' },
  { value: '2560x1440', label: '2560 × 1440 (2K QHD)' },
  { value: 'maximized', label: '最大化窗口' },
] as const

export const defaultPreferences: WorkbenchPreferences = {
  theme: 'dark', defaultPermissionMode: 'auto', collapseStepsByDefault: true, typewriterStreaming: true,
  sidebarWidth: paneLimits.sidebarWidth.initial, inspectorWidth: paneLimits.inspectorWidth.initial,
  followUpMode: 'steer', fontFamily: '', monoFontFamily: '', fontSize: fontSizeLimits.initial, shortcuts: defaultShortcuts,
  windowResolution: defaultWindowResolution,
  soundEnabled: true, completionSound: true, attentionSound: true, soundVolume: 70, desktopNotifications: true,
  formationPolicy: 'ask',
  replyLanguage: 'zh-CN',
}

export function mergePreferencePatch(base: WorkbenchPreferences, patch?: Partial<WorkbenchPreferences>): WorkbenchPreferences
export function mergePreferencePatch(base: Partial<WorkbenchPreferences>, patch?: Partial<WorkbenchPreferences>): Partial<WorkbenchPreferences>
export function mergePreferencePatch(base: Partial<WorkbenchPreferences>, patch?: Partial<WorkbenchPreferences>) {
  return patch?.shortcuts ? { ...base, ...patch, shortcuts: { ...base.shortcuts, ...patch.shortcuts } } : { ...base, ...patch }
}
