// This preference filters this client's seat events; it does not register a gateway wait.
export type TaskNotificationMode = 'completionSummary' | 'blockedOnly'
const key = 'bdtool.task-notifications'

export function readTaskNotificationMode(): TaskNotificationMode {
  return globalThis.localStorage?.getItem(key) === 'blockedOnly' ? 'blockedOnly' : 'completionSummary'
}

export function writeTaskNotificationMode(mode: TaskNotificationMode) {
  localStorage.setItem(key, mode)
}
