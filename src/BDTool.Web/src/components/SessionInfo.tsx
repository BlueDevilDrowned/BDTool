import { useStore } from 'zustand'
import { Download } from 'lucide-react'
import type { WorkbenchAgentTarget, WorkbenchSeatSession, WorkbenchTranscriptItem, WorkbenchWorkspace } from '../types/workbench'
import type { Workbench } from '../store/workbenchStore'
import { relativeTime } from '../lib/time'
import { permissionLabels } from './PermissionPicker'
import { AgentMark } from './ui'

export function formatSessionMarkdown(seat: WorkbenchSeatSession, items: WorkbenchTranscriptItem[]) {
  const lines: string[] = [
    `# ${seat.title || '会话记录'}`,
    '',
    `- 会话 ID: \`${seat.id}\``,
    `- 提供方: ${seat.provider}`,
    `- 模型: ${seat.model || '默认'}`,
    `- 更新时间: ${seat.updatedAt}`,
    '',
    '---',
    '',
  ]
  for (const entry of items) {
    if (entry.kind === 'userMessage') {
      lines.push(`## 用户 (${entry.updatedAt})`, '', entry.text || '', '')
    } else if (entry.kind === 'assistantMessage') {
      lines.push(`## 助手 (${entry.updatedAt})`, '', entry.text || '', '')
    } else if (entry.kind === 'toolCall') {
      const name = entry.tool?.name || entry.text || '工具调用'
      lines.push(`### 工具: ${name}`, '')
      if (entry.tool?.inputJson) lines.push('```json', entry.tool.inputJson, '```', '')
      if (entry.tool?.outputText) lines.push('```text', entry.tool.outputText, '```', '')
    } else if (entry.kind === 'reasoning' && entry.text) {
      lines.push('> 思考过程', `> ${entry.text.replace(/\r?\n/g, '\n> ')}`, '')
    }
  }
  return lines.join('\n')
}

export function SessionInfo({
  workbench,
  seat,
  target,
  workspace,
}: {
  workbench: Workbench
  seat: WorkbenchSeatSession
  target?: WorkbenchAgentTarget
  workspace?: WorkbenchWorkspace
}) {
  const items = useStore(workbench.store, (state) => state.transcripts[seat.id]?.items)
  const turns = new Set(items?.flatMap((item) => (item.turnId ? [item.turnId] : []))).size
  const directory = seat.workingDirectory || workspace?.rootPath || '自由对话（无项目绑定）'

  function exportMarkdown() {
    const content = formatSessionMarkdown(seat, items ?? [])
    const blob = new Blob([content], { type: 'text/markdown;charset=utf-8' })
    if (typeof URL.createObjectURL !== 'function') return
    const url = URL.createObjectURL(blob)
    const safeTitle = (seat.title || 'session').replace(/[\\/:*?"<>|]/g, '_').trim() || 'session'
    const anchor = document.createElement('a')
    anchor.href = url
    anchor.download = `${safeTitle}.md`
    document.body.appendChild(anchor)
    anchor.click()
    anchor.remove()
    setTimeout(() => URL.revokeObjectURL?.(url), 1_000)
  }

  return (
    <section className="inspector-card session-info-card" aria-label="会话信息">
      <header className="inspector-section-header">
        <h3>会话信息</h3>
        <span className={`session-state ${seat.running ? 'running' : ''}`}>{seat.running ? '运行中' : '空闲'}</span>
      </header>
      <dl className="inspector-source">
        <div>
          <dt>后端</dt>
          <dd>
            <AgentMark target={target} provider={seat.provider} />
            {target?.displayName ?? seat.provider}
          </dd>
        </div>
        <div>
          <dt>模型</dt>
          <dd className="mono">{seat.model || target?.defaultModel || '默认'}</dd>
        </div>
        <div>
          <dt>目录</dt>
          <dd className="mono truncate" title={directory}>{directory}</dd>
        </div>
        {seat.thinking && <div><dt>思考</dt><dd className="mono">{seat.thinking}</dd></div>}
        {seat.permissionMode && <div><dt>权限</dt><dd>{permissionLabels[seat.permissionMode]}</dd></div>}
        <div><dt>轮次</dt><dd>{turns}</dd></div>
        <div><dt>消息</dt><dd>{items?.length ?? 0}</dd></div>
        <div><dt>更新</dt><dd><time dateTime={seat.updatedAt}>{relativeTime(seat.updatedAt)}</time></dd></div>
      </dl>
      <div className="session-info-actions">
        <button type="button" className="secondary-button session-export-button" onClick={exportMarkdown}>
          <Download size={13} />导出 Markdown
        </button>
      </div>
    </section>
  )
}
