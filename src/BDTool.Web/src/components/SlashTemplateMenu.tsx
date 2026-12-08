import { useEffect, useMemo, useState } from 'react'
import type { KeyboardEvent } from 'react'

export interface SlashTemplate {
  command: string
  label: string
  description: string
  prompt: string
}

export const SLASH_TEMPLATES: readonly SlashTemplate[] = [
  { command: '/review', label: '代码审查', description: '检查潜在缺陷、边界问题与改进建议', prompt: '请对以下内容进行全面代码审查，指出潜在缺陷、边界问题与改进建议：\n' },
  { command: '/explain', label: '原理解释', description: '分步拆解核心实现与关键机制', prompt: '请用清晰的结构逐步解释这段代码或问题的核心原理：\n' },
  { command: '/fix', label: '定位修复', description: '分析报错根因并给出最小化修复方案', prompt: '请分析以下报错或异常现象，定位根因并给出最小化的修复方案：\n' },
  { command: '/unity', label: 'Unity 诊断', description: '检查 Unity 工程状态、Console 与脚本配置', prompt: '请检查当前 Unity 工程状态、Console 报错与相关脚本/场景配置：\n' },
  { command: '/summarize', label: '总结归纳', description: '提炼关键结论、变更与后续待办', prompt: '请精炼总结以上讨论的关键结论、已完成改动与下一步待办事项：\n' },
]

export function useSlashTemplates(prompt: string, disabled: boolean, apply: (text: string) => void) {
  const [dismissedPrompt, setDismissedPrompt] = useState<string | null>(null)
  const [activeIndex, setActiveIndex] = useState(0)

  const isSlashPrefix = !disabled && /^\/[^\s\r\n]*$/.test(prompt)
  const matches = useMemo(() => {
    if (!isSlashPrefix) return []
    const lower = prompt.toLowerCase()
    return SLASH_TEMPLATES.filter((entry) => entry.command.startsWith(lower))
  }, [isSlashPrefix, prompt])

  const open = isSlashPrefix && matches.length > 0 && dismissedPrompt !== prompt
  const safeIndex = matches.length ? Math.min(activeIndex, matches.length - 1) : 0

  useEffect(() => {
    setActiveIndex(0)
    if (!isSlashPrefix) setDismissedPrompt(null)
  }, [prompt, isSlashPrefix])

  function select(template: SlashTemplate) {
    setDismissedPrompt(null)
    apply(template.prompt)
  }

  function handleKeyDown(event: KeyboardEvent<HTMLTextAreaElement>): boolean {
    if (!open) return false
    if (event.key === 'ArrowDown') {
      event.preventDefault()
      setActiveIndex((index) => (index + 1) % matches.length)
      return true
    }
    if (event.key === 'ArrowUp') {
      event.preventDefault()
      setActiveIndex((index) => (index - 1 + matches.length) % matches.length)
      return true
    }
    if (event.key === 'Tab' || (event.key === 'Enter' && !event.shiftKey && !event.nativeEvent.isComposing && event.keyCode !== 229)) {
      event.preventDefault()
      select(matches[safeIndex])
      return true
    }
    if (event.key === 'Escape') {
      event.preventDefault()
      event.stopPropagation()
      setDismissedPrompt(prompt)
      return true
    }
    return false
  }

  return { open, matches, activeIndex: safeIndex, select, handleKeyDown }
}

export function SlashTemplateMenu({ open, matches, activeIndex, onSelect }: {
  open: boolean
  matches: readonly SlashTemplate[]
  activeIndex: number
  onSelect: (template: SlashTemplate) => void
}) {
  if (!open) return null
  return (
    <div className="slash-template-menu" role="listbox" aria-label="快捷指令模板">
      {matches.map((item, index) => (
        <button
          type="button"
          key={item.command}
          role="option"
          aria-selected={index === activeIndex}
          className={`slash-template-option ${index === activeIndex ? 'is-active' : ''}`}
          onMouseDown={(event) => event.preventDefault()}
          onClick={() => onSelect(item)}
        >
          <code className="slash-template-cmd">{item.command}</code>
          <strong className="slash-template-label">{item.label}</strong>
          <span className="slash-template-desc truncate">{item.description}</span>
        </button>
      ))}
    </div>
  )
}
