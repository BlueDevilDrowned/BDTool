import { useEffect, useLayoutEffect, useRef, useState } from 'react'
import { ArrowUp, ClipboardPaste, Cpu, Eraser, Folder, KeyRound, LoaderCircle, SlidersHorizontal, Sparkles } from 'lucide-react'
import type { WorkbenchAgentTarget, WorkbenchPermissionMode, WorkbenchWorkspace } from '../types/workbench'
import type { Workbench } from '../store/workbenchStore'
import { errorText } from '../lib/api'
import { bdtoolApi, formatModelSelectionLabel } from '../lib/bdtoolApi'
import type { BdtoolAggregatedModelGroup } from '../lib/bdtoolApi'
import { agentStatusLabels } from './AgentStatusRow'
import { useContextMenu } from './ContextMenu'
import { StyledSelect } from './StyledSelect'
import { AgentMark, BrandMark, ErrorLine } from './ui'
import { usePluginHost } from '../plugins/pluginRegistry'
import { PLUGIN_IDS } from '../plugins/types'

const suggestions = ['检查当前 Unity 工程状态与场景结构', '在场景中创建一个测试空物体并检查组件', '梳理这个项目的结构与入口', '检查最近的改动有没有问题']
const titleLength = 24

function sessionTitle(prompt: string) {
  const line = prompt.split('\n', 1)[0].trim()
  return line.length > titleLength ? `${line.slice(0, titleLength)}…` : line
}

export function HomeComposer({ workbench, workspace, workspaces, targets, permissionMode, online, more }: {
  workbench: Workbench; workspace: WorkbenchWorkspace; workspaces: WorkbenchWorkspace[]; targets: WorkbenchAgentTarget[]
  permissionMode: WorkbenchPermissionMode; online: boolean; more: () => void
}) {
  const [targetKey, setTargetKey] = useState(() =>
    targets.find((entry) => entry.instanceId === 'direct-model' && entry.availability === 'ready')?.key
    ?? targets.find((entry) => entry.availability === 'ready')?.key
    ?? targets[0]?.key
    ?? '')
  const [selectedModel, setSelectedModel] = useState('')
  const [aggregatedGroups, setAggregatedGroups] = useState<BdtoolAggregatedModelGroup[]>([])
  const [prompt, setPrompt] = useState('')
  const [pending, setPending] = useState('')
  const [error, setError] = useState('')
  const input = useRef<HTMLTextAreaElement>(null)
  const mounted = useRef(false)
  const creating = useRef(false)
  const { openContextMenu } = useContextMenu()
  const { isEnabled, externalQuickPrompts } = usePluginHost()
  const modelHubEnabled = isEnabled(PLUGIN_IDS.modelHub)
  const target = targets.find((entry) => entry.key === targetKey)
  const ready = target?.availability === 'ready'
  const canSend = online && ready && !!prompt.trim()

  useEffect(() => {
    if (!online || !modelHubEnabled) {
      if (!modelHubEnabled) setAggregatedGroups([])
      return
    }
    let active = true
    void bdtoolApi.aggregatedModels().then((res) => {
      if (active && Array.isArray(res?.groups)) setAggregatedGroups(res.groups)
    }, () => {})
    return () => { active = false }
  }, [online, targets, modelHubEnabled])

  useLayoutEffect(() => {
    mounted.current = true
    return () => { mounted.current = false }
  }, [])

  useLayoutEffect(() => {
    const field = input.current
    if (!field) return
    field.style.height = 'auto'
    field.style.height = `${Math.min(field.scrollHeight, 220)}px`
  }, [prompt, pending])

  useLayoutEffect(() => {
    if (error) input.current?.focus()
  }, [error])

  const hasAggregated = aggregatedGroups.some((g) => g.models.length > 0)
  const fallbackModels = target?.modelList ?? []
  const showModelSelect = (target?.capabilities.supportsModelSelection ?? false) || hasAggregated
  const effectiveDefault = target?.defaultModel || aggregatedGroups.find((g) => g.isActive)?.models[0]?.selectionKey || aggregatedGroups[0]?.models[0]?.selectionKey || ''

  async function submit() {
    if (!canSend || !target || creating.current) return
    const text = prompt.trim()
    const clientRequestId = crypto.randomUUID()
    const modelToUse = selectedModel || undefined
    creating.current = true
    setPending(text)
    setPrompt('')
    setError('')
    try {
      const result = await workbench.api.createGroup({ workspaceId: workspace.id, kind: 'single', title: sessionTitle(text),
        provider: target.provider, instanceId: target.instanceId, ...(modelToUse ? { model: modelToUse } : {}), deferNativeSession: true })
      const current = workbench.store.getState()
      workbench.saveSession(result.group, result.seat, mounted.current && !current.seatId && current.workspaceId === workspace.id)
      workbench.editDraft(result.seat.id, (draft) => ({ ...draft, prompt: text, ...(modelToUse ? { model: modelToUse } : {}) }))
      workbench.outgoing.submit(result.seat.id, { clientRequestId, prompt: text,
        ...(modelToUse ? { model: modelToUse } : {}),
        ...(target.capabilities.supportsPermissionMode ? { permissionMode } : {}) }, target.capabilities.supportsSteer === true)
    } catch (failure) {
      if (mounted.current) {
        setPrompt(prompt)
        setError(errorText(failure))
      } else workbench.reportError(failure)
    } finally {
      creating.current = false
      if (mounted.current) setPending('')
    }
  }

  if (pending) return <div className="chat-main">
    <div className="timeline"><div className="timeline-content">
      <article className="message-user"><div className="user-bubble"><p>{pending}</p></div></article>
      <p className="composer-sending" role="status"><LoaderCircle className="spin" size={14} />正在创建会话…</p>
    </div></div>
  </div>

  return <div className="home-start">
    <div className="home-hero">
      <div className="empty-icon"><BrandMark /></div>
      <h2>今天想让 Agent 做点什么</h2>
      <p>输入任务直接开始，或在下方切换模型、Agent 与项目</p>
    </div>
    <form className="composer home-composer" aria-label="开始新会话" onSubmit={(event) => { event.preventDefault(); void submit() }}>
      <textarea ref={input} rows={2} value={prompt} aria-label="新会话首条消息"
        placeholder={online ? `向 ${target?.displayName ?? 'Agent'} 描述任务…` : '等待网关连接…'}
        onChange={(event) => setPrompt(event.target.value)}
        onContextMenu={(event) => openContextMenu(event, [
          {
            id: 'paste', label: '从剪贴板粘贴', icon: <ClipboardPaste size={13} />,
            onSelect: () => {
              void navigator.clipboard?.readText().then((clip) => {
                if (clip) setPrompt((prev) => prev ? `${prev}${clip}` : clip)
              }, () => {})
            },
          },
          {
            id: 'clear', label: '清空输入', icon: <Eraser size={13} />, disabled: !prompt,
            onSelect: () => setPrompt(''),
          },
          { id: 'sep-1', separator: true },
          ...suggestions.map((text, index) => ({
            id: `tpl-${index}`, label: `插入：${text}`, icon: <Sparkles size={13} />,
            onSelect: () => { setPrompt(text); input.current?.focus() },
          })),
          ...externalQuickPrompts.map((qp) => ({
            id: `ext-qp-${qp.pluginId}-${qp.id}`, label: `[${qp.pluginName}] ${qp.label}`, icon: <Sparkles size={13} />,
            onSelect: () => { setPrompt(qp.prompt); input.current?.focus() },
          })),
        ])}
        onKeyDown={(event) => {
          if (event.key === 'Enter' && !event.shiftKey && !event.nativeEvent.isComposing && event.keyCode !== 229) {
            event.preventDefault()
            void submit()
          }
        }} />
      <div className="composer-controls">
        <div className="composer-options">
          <div className="home-chip"><AgentMark target={target} />
            <StyledSelect variant="chip" aria-label="新会话 Agent" value={targetKey} onChange={(next) => { setTargetKey(next); setSelectedModel('') }}>
              {targets.map((entry) => <option key={entry.key} value={entry.key}>
                {entry.displayName}{entry.availability === 'ready' ? '' : `（${agentStatusLabels[entry.availability]}）`}
              </option>)}
            </StyledSelect>
          </div>
          {showModelSelect && (hasAggregated || fallbackModels.length > 0) ? (
            <div className="home-chip"><Cpu size={13} />
              <StyledSelect variant="chip" aria-label="新会话模型" value={selectedModel} onChange={setSelectedModel}>
                <option value="">{effectiveDefault ? `默认 · ${formatModelSelectionLabel(effectiveDefault, aggregatedGroups)}` : '默认模型'}</option>
                {target?.instanceId === 'direct-model' && hasAggregated
                  ? aggregatedGroups.map((group) => (
                      <optgroup key={group.profileId} label={group.displayName}>
                        {group.models.map((m) => (
                          <option key={m.selectionKey} value={m.selectionKey}>{m.modelId}</option>
                        ))}
                      </optgroup>
                    ))
                  : [...new Set(fallbackModels.filter(Boolean))].map((value) => (
                      <option key={value} value={value}>{formatModelSelectionLabel(value, aggregatedGroups)}</option>
                    ))}
              </StyledSelect>
            </div>
          ) : (
            <button type="button" className="home-chip home-more" title="前往模型与密钥添加 API Key 并启用模型"
              onClick={() => window.dispatchEvent(new CustomEvent('bdtool:open-models'))}>
              <KeyRound size={13} />配置模型 / Key
            </button>
          )}
          <div className="home-chip"><Folder size={14} />
            <StyledSelect variant="chip" aria-label="新会话项目" value={workspace.id} onChange={(next) => workbench.selectWorkspace(next)}>
              {workspaces.map((entry) => <option key={entry.id} value={entry.id}>{entry.name}</option>)}
            </StyledSelect>
          </div>
          <button type="button" className="home-chip home-more" title="挂载已有会话或自定义标题" onClick={more}>
            <SlidersHorizontal size={13} />更多选项
          </button>
        </div>
        <button type="submit" className="icon-button send-button" aria-label="开始会话" title="开始会话" disabled={!canSend}><ArrowUp size={18} /></button>
      </div>
    </form>
    <ErrorLine>{error || (target && !ready ? target.statusDetail || `${target.displayName} 当前无法连接` : '')}</ErrorLine>
    <div className="home-suggestions" aria-label="建议任务">
      {suggestions.map((text) => <button type="button" key={text} onClick={() => {
        setPrompt(text)
        input.current?.focus()
      }}>{text}</button>)}
    </div>
  </div>
}
