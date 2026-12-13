import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react'
import {
  ArrowUp, ClipboardPaste, Cpu, Eraser, FileCode2, FilePlus2, Folder, FolderPlus, GitBranch, KeyRound, LoaderCircle, Paperclip, SlidersHorizontal, Sparkles, X,
} from 'lucide-react'
import type { WorkbenchAgentTarget, WorkbenchContextAttachment, WorkbenchPermissionMode, WorkbenchWorkspace } from '../types/workbench'
import type { WorkflowCatalogItem } from '../contracts/workflow'
import type { DraftContextItem, DraftImage, Workbench } from '../store/workbenchStore'
import { errorText } from '../lib/api'
import {
  extractDroppedBatch, formatBytes, groupDirectoryInputFiles, imageMimeTypes, isImageFile,
  maxContextFileBytes, maxImageBytes, maxImages, readFileBase64,
} from '../lib/attachment'
import type { DroppedFolder } from '../lib/attachment'
import { bdtoolApi, formatModelSelectionLabel } from '../lib/bdtoolApi'
import type { BdtoolAggregatedModelGroup } from '../lib/bdtoolApi'
import { isFileDrag, useGlobalDragReset } from '../lib/useGlobalDragReset'
import { agentStatusLabels } from './AgentStatusRow'
import { useContextMenu } from './ContextMenu'
import { StyledSelect } from './StyledSelect'
import { AgentMark, BrandMark, ErrorLine, IconButton, pickDefaultTarget } from './ui'
import { SlashTemplateMenu, useSlashTemplates } from './SlashTemplateMenu'
import { usePluginHost } from '../plugins/pluginRegistry'
import { PLUGIN_IDS } from '../plugins/types'
import { normalizeWorkflowCatalog } from './WorkflowPipeline'

const suggestions = ['检查当前 Unity 工程状态与场景结构', '帮我分析拖入的图片或文件', '梳理这个文件夹的结构与入口', '检查最近的改动有没有问题']
const titleLength = 24
const generalWorkspaceOption = '__general__'

type StagedItem =
  | { id: string; kind: 'image'; name: string; file: File }
  | { id: string; kind: 'file'; name: string; file: File }
  | { id: string; kind: 'folder'; name: string; folder: DroppedFolder }
  | { id: string; kind: 'linkedPath'; name: string; path: string }

function sessionTitle(prompt: string, staged: StagedItem[]) {
  const line = prompt.split('\n', 1)[0].trim()
  if (line) return line.length > titleLength ? `${line.slice(0, titleLength)}…` : line
  const first = staged[0]?.name || '新会话'
  return first.length > titleLength ? `${first.slice(0, titleLength)}…` : first
}

export function HomeComposer({ workbench, workspace, workspaces, targets, permissionMode, online, more, addWorkspace }: {
  workbench: Workbench; workspace?: WorkbenchWorkspace; workspaces: WorkbenchWorkspace[]; targets: WorkbenchAgentTarget[]
  permissionMode: WorkbenchPermissionMode; online: boolean; more: () => void; addWorkspace?: () => void
}) {
  const [targetKey, setTargetKey] = useState(() => pickDefaultTarget(targets)?.key ?? '')
  const [selectedModel, setSelectedModel] = useState('')
  const [selectedWorkspaceId, setSelectedWorkspaceId] = useState(() => workspace?.id ?? generalWorkspaceOption)
  const [selectedWorkflowId, setSelectedWorkflowId] = useState('')
  const [workflowCatalog, setWorkflowCatalog] = useState<WorkflowCatalogItem[]>([])
  const [aggregatedGroups, setAggregatedGroups] = useState<BdtoolAggregatedModelGroup[]>([])
  const [prompt, setPrompt] = useState('')
  const [staged, setStaged] = useState<StagedItem[]>([])
  const [dragging, setDragging] = useState(false)
  const [pending, setPending] = useState('')
  const [error, setError] = useState('')
  const input = useRef<HTMLTextAreaElement>(null)
  const imagePicker = useRef<HTMLInputElement>(null)
  const filePicker = useRef<HTMLInputElement>(null)
  const folderPicker = useRef<HTMLInputElement>(null)
  const mounted = useRef(false)
  const creating = useRef(false)
  const { openContextMenu } = useContextMenu()
  const { isEnabled, externalQuickPrompts } = usePluginHost()
  const modelHubEnabled = isEnabled(PLUGIN_IDS.modelHub)
  const workflowEnabled = isEnabled(PLUGIN_IDS.workflow)
  const target = targets.find((entry) => entry.key === targetKey)
  const ready = target?.availability === 'ready'
  const supportsImages = target?.capabilities.supportsImages === true
  const canSend = online && ready && (!!prompt.trim() || staged.length > 0)
  const slash = useSlashTemplates(prompt, !online, (text) => {
    setPrompt(text)
    input.current?.focus()
  })
  const clearDragging = useCallback(() => setDragging(false), [])
  useGlobalDragReset(clearDragging)

  useEffect(() => {
    setSelectedWorkspaceId(workspace?.id ?? generalWorkspaceOption)
  }, [workspace?.id])

  useEffect(() => {
    if (!online || !workflowEnabled || typeof workbench.api?.workflowCatalog !== 'function') {
      if (!workflowEnabled) setWorkflowCatalog([])
      return
    }
    let active = true
    void workbench.api.workflowCatalog().then((res) => {
      if (active) setWorkflowCatalog(normalizeWorkflowCatalog(res))
    }, () => {})
    return () => { active = false }
  }, [online, workflowEnabled, workbench])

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

  function stageFiles(files: File[]) {
    setError('')
    setStaged((current) => {
      const next = [...current]
      let imgCount = next.filter((item) => item.kind === 'image').length
      for (const file of files) {
        if (isImageFile(file)) {
          if (!supportsImages) {
            setError('当前选择的 Agent 不支持图片附件')
            continue
          }
          if (file.size > maxImageBytes) {
            setError('单张图片最多 10 MiB')
            continue
          }
          if (imgCount >= maxImages) {
            setError('每条消息最多 8 张图片')
            continue
          }
          imgCount++
          next.push({ id: crypto.randomUUID(), kind: 'image', name: file.name, file })
        } else {
          if (file.size > maxContextFileBytes) {
            setError(`单个文件最多 20 MiB (${file.name})`)
            continue
          }
          next.push({ id: crypto.randomUUID(), kind: 'file', name: file.name, file })
        }
      }
      return next
    })
  }

  function stageFolders(folders: DroppedFolder[]) {
    if (!folders.length) return
    setError('')
    setStaged((current) => [
      ...current,
      ...folders.map((folder) => ({
        id: crypto.randomUUID(),
        kind: 'folder' as const,
        name: folder.name,
        folder,
      })),
    ])
  }

  function stageLinkedPaths(paths: string[]) {
    if (!paths.length) return
    setError('')
    setStaged((current) => [
      ...current,
      ...paths.map((p) => ({
        id: crypto.randomUUID(),
        kind: 'linkedPath' as const,
        name: p.split(/[\\/]/).filter(Boolean).at(-1) || p,
        path: p,
      })),
    ])
  }

  async function pickNativeFiles() {
    try {
      const picked = await workbench.api.pickFiles()
      if (!picked.supported) {
        filePicker.current?.click()
        return
      }
      if (!picked.cancelled && picked.paths.length) {
        stageLinkedPaths(picked.paths)
      }
    } catch (failure) {
      setError(errorText(failure))
    }
  }

  async function pickNativeFolder() {
    try {
      const picked = await workbench.api.pickFolder()
      if (!picked.supported) {
        folderPicker.current?.click()
        return
      }
      if (!picked.cancelled && picked.path) {
        stageLinkedPaths([picked.path])
      }
    } catch (failure) {
      setError(errorText(failure))
    }
  }

  async function submit() {
    if (!canSend || !target || creating.current) return
    const text = prompt.trim()
    const stagedSnapshot = [...staged]
    const clientRequestId = crypto.randomUUID()
    const modelToUse = selectedModel || undefined
    creating.current = true
    setPending(text || `已附带 ${stagedSnapshot.length} 项内容`)
    setPrompt('')
    setError('')
    try {
      const useGeneral = selectedWorkspaceId === generalWorkspaceOption || !selectedWorkspaceId
      const result = await workbench.api.createGroup({
        ...(useGeneral ? {} : { workspaceId: selectedWorkspaceId }),
        kind: 'single',
        title: sessionTitle(text, stagedSnapshot),
        provider: target.provider,
        instanceId: target.instanceId,
        ...(modelToUse ? { model: modelToUse } : {}),
        deferNativeSession: true,
      })
      const current = workbench.store.getState()
      const targetWorkspaceId = result.seat.workspaceId
      workbench.saveSession(
        result.group,
        result.seat,
        mounted.current && !current.seatId && (current.workspaceId === targetWorkspaceId || !current.workspaceId),
        result.workspace,
      )

      const uploadedImages: (DraftImage & { attachment: NonNullable<DraftImage['attachment']> })[] = []
      const uploadedContexts: (DraftContextItem & { context: WorkbenchContextAttachment })[] = []
      for (const item of stagedSnapshot) {
        if (item.kind === 'image') {
          const dataBase64 = await readFileBase64(item.file)
          const att = await workbench.api.uploadAttachment(result.seat.id, {
            fileName: item.file.name,
            mimeType: item.file.type || 'image/png',
            dataBase64,
          })
          uploadedImages.push({ id: item.id, fileName: att.fileName, attachment: att })
        } else if (item.kind === 'file') {
          const dataBase64 = await readFileBase64(item.file)
          const ctx = await workbench.api.uploadContextFile(result.seat.id, {
            fileName: item.file.name,
            mimeType: item.file.type || undefined,
            dataBase64,
          })
          uploadedContexts.push({ id: item.id, kind: ctx.kind, name: ctx.name, sizeBytes: ctx.sizeBytes, fileCount: ctx.fileCount, context: ctx })
        } else if (item.kind === 'folder') {
          const entries = await Promise.all(item.folder.entries.map(async ({ relativePath, file }) => ({
            relativePath,
            mimeType: file.type || undefined,
            dataBase64: await readFileBase64(file),
          })))
          const ctx = await workbench.api.uploadContextFolder(result.seat.id, {
            folderName: item.folder.name,
            entries,
          })
          uploadedContexts.push({ id: item.id, kind: ctx.kind, name: ctx.name, sizeBytes: ctx.sizeBytes, fileCount: ctx.fileCount, context: ctx })
        } else if (item.kind === 'linkedPath') {
          const linked = await workbench.api.linkSeatContext(result.seat.id, { path: item.path, bindToSeat: false })
          for (const ctx of linked.items) {
            uploadedContexts.push({ id: crypto.randomUUID(), kind: ctx.kind, name: ctx.name, sizeBytes: ctx.sizeBytes, fileCount: ctx.fileCount, context: ctx })
          }
        }
      }

      const attachmentIds = uploadedImages.map((img) => img.attachment.attachmentId)
      const contextIds = uploadedContexts.map((ctx) => ctx.context.contextId)
      workbench.editDraft(result.seat.id, (draft) => ({
        ...draft,
        prompt: text,
        images: uploadedImages,
        contexts: uploadedContexts,
        ...(modelToUse ? { model: modelToUse } : {}),
      }))
      if (selectedWorkflowId && typeof workbench.api.createWorkflow === 'function') {
        await workbench.api.createWorkflow({
          workflowId: selectedWorkflowId,
          workspaceId: useGeneral ? (targetWorkspaceId || undefined) : selectedWorkspaceId,
          seatId: result.seat.id,
          objective: text || sessionTitle(text, stagedSnapshot),
        })
      } else {
        workbench.outgoing.submit(result.seat.id, {
          clientRequestId,
          prompt: text || undefined,
          ...(attachmentIds.length ? { attachmentIds } : {}),
          ...(contextIds.length ? { contextIds } : {}),
          ...(modelToUse ? { model: modelToUse } : {}),
          ...(target.capabilities.supportsPermissionMode ? { permissionMode } : {}),
        }, target.capabilities.supportsSteer === true)
      }
      if (mounted.current) setStaged([])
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

  return <div className={`home-start ${dragging ? 'chat-main-dragging' : ''}`}
    onDragOver={(event) => {
      if (!isFileDrag(event.dataTransfer)) return
      event.preventDefault()
      setDragging(true)
    }}
    onDragLeave={(event) => {
      if (!(event.relatedTarget instanceof Node) || !event.currentTarget.contains(event.relatedTarget)) setDragging(false)
    }}
    onDrop={(event) => {
      setDragging(false)
      if (!isFileDrag(event.dataTransfer)) return
      event.preventDefault()
      const items = Array.from(event.dataTransfer.items ?? [])
      const hasEntryApi = items.some((item) => typeof (item as DataTransferItem & { webkitGetAsEntry?: unknown }).webkitGetAsEntry === 'function')
      if (hasEntryApi) {
        void extractDroppedBatch(event.dataTransfer).then((batch) => {
          if (batch.images.length || batch.files.length) stageFiles([...batch.images, ...batch.files])
          if (batch.folders.length) stageFolders(batch.folders)
        })
      } else {
        const files = Array.from(event.dataTransfer.files ?? [])
        if (files.length) stageFiles(files)
      }
    }}>
    <div className="home-hero">
      <div className="empty-icon"><BrandMark /></div>
      <h2>今天想让 Agent 做点什么</h2>
      <p>无需先绑定工作区即可开始自由对话，支持直接拖入图片、文件或文件夹</p>
    </div>
    <form className={`composer home-composer ${dragging ? 'composer-dragging' : ''}`} aria-label="开始新会话" onSubmit={(event) => { event.preventDefault(); void submit() }}>
      {staged.length > 0 && (
        <div className="draft-contexts" aria-label="待发送附件">
          {staged.map((item) => (
            <div className="context-chip" key={item.id}>
              <span className="context-chip-main">
                {item.kind === 'folder' || item.kind === 'linkedPath' ? <Folder size={13} /> : item.kind === 'image' ? <Paperclip size={13} /> : <FileCode2 size={13} />}
                <span className="truncate context-chip-name">{item.name}</span>
                <span className="context-chip-meta">
                  {item.kind === 'folder'
                    ? `${item.folder.entries.length} 个文件`
                    : item.kind === 'linkedPath'
                      ? '本地路径'
                      : formatBytes(item.file.size)}
                </span>
              </span>
              <IconButton className="context-chip-remove" label={`移除 ${item.name}`} onClick={() => setStaged((curr) => curr.filter((x) => x.id !== item.id))}>
                <X size={12} />
              </IconButton>
            </div>
          ))}
        </div>
      )}
      <SlashTemplateMenu open={slash.open} matches={slash.matches} activeIndex={slash.activeIndex} onSelect={slash.select} />
      <textarea ref={input} rows={2} value={prompt} aria-label="新会话首条消息"
        placeholder={online ? `向 ${target?.displayName ?? 'Agent'} 描述任务，或直接拖入图片 / 文件 / 文件夹…` : '等待网关连接…'}
        onChange={(event) => setPrompt(event.target.value)}
        onPaste={(event) => {
          const files = Array.from(event.clipboardData.files ?? [])
          const pasted = files.length ? files : Array.from(event.clipboardData.items ?? []).flatMap((item) => item.getAsFile() ?? [])
          if (!pasted.length) return
          event.preventDefault()
          stageFiles(pasted)
        }}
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
            id: 'clear', label: '清空输入', icon: <Eraser size={13} />, disabled: !prompt && !staged.length,
            onSelect: () => { setPrompt(''); setStaged([]) },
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
          if (slash.handleKeyDown(event)) return
          if (event.key === 'Enter' && !event.shiftKey && !event.nativeEvent.isComposing && event.keyCode !== 229) {
            event.preventDefault()
            void submit()
          }
        }} />
      <div className="composer-controls">
        <div className="composer-options">
          <input ref={imagePicker} hidden type="file" accept={imageMimeTypes.join(',')} multiple onChange={(event) => {
            const files = Array.from(event.currentTarget.files ?? [])
            event.currentTarget.value = ''
            if (files.length) stageFiles(files)
          }} />
          <input ref={filePicker} hidden type="file" multiple onChange={(event) => {
            const files = Array.from(event.currentTarget.files ?? [])
            event.currentTarget.value = ''
            if (files.length) stageFiles(files)
          }} />
          <input ref={folderPicker} hidden type="file" {...({ webkitdirectory: '', directory: '' } as Record<string, string>)} multiple onChange={(event) => {
            const files = Array.from(event.currentTarget.files ?? [])
            event.currentTarget.value = ''
            const folders = groupDirectoryInputFiles(files)
            if (folders.length) stageFolders(folders)
          }} />
          <IconButton label="添加图片" title={supportsImages ? '选择图片' : '此 Agent 暂不支持图片'} disabled={!online || !supportsImages} onClick={() => imagePicker.current?.click()}><Paperclip size={15} /></IconButton>
          <IconButton label="连接文件" title="选择文件连接到对话" disabled={!online} onClick={() => void pickNativeFiles()}><FilePlus2 size={15} /></IconButton>
          <IconButton label="连接文件夹" title="选择文件夹连接到对话" disabled={!online} onClick={() => void pickNativeFolder()}><FolderPlus size={15} /></IconButton>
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
            <StyledSelect variant="chip" aria-label="新会话项目" value={selectedWorkspaceId} onChange={(next) => {
              setSelectedWorkspaceId(next)
              if (next !== generalWorkspaceOption) workbench.selectWorkspace(next)
            }}>
              <option value={generalWorkspaceOption}>自由对话（无项目绑定）</option>
              {workspaces.map((entry) => <option key={entry.id} value={entry.id}>{entry.name}</option>)}
            </StyledSelect>
          </div>
          {workflowEnabled && (
            <div className="home-chip"><GitBranch size={13} />
              <StyledSelect variant="chip" aria-label="新会话工作流" value={selectedWorkflowId} onChange={setSelectedWorkflowId}>
                <option value="">自由对话</option>
                {workflowCatalog.map((wf) => <option key={wf.id} value={wf.id}>{wf.name}</option>)}
              </StyledSelect>
            </div>
          )}
          {addWorkspace && <button type="button" className="home-chip home-more" title="添加一个本地项目作为工作区" onClick={addWorkspace}>
            <FolderPlus size={13} />添加工作区
          </button>}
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
