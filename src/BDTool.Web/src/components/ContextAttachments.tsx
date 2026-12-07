import { useEffect, useState } from 'react'
import { FileCode2, Folder, FolderOpen, Link2, LoaderCircle, X } from 'lucide-react'
import type { WorkbenchContextAttachment } from '../types/workbench'
import type { DraftContextItem, Workbench } from '../store/workbenchStore'
import { formatBytes } from '../lib/attachment'
import { errorText } from '../lib/api'
import { Dialog, ErrorLine, IconButton } from './ui'

function ContextPreviewDialog({
  item,
  seatId,
  workbench,
  close,
}: {
  item?: WorkbenchContextAttachment
  seatId?: string
  workbench?: Workbench
  close: () => void
}) {
  const [loaded, setLoaded] = useState<{ contextId: string; content: string; error?: string }>()
  const activeId = item?.contextId
  const content = loaded && loaded.contextId === activeId ? loaded.content : item?.previewText ?? ''

  useEffect(() => {
    if (!item || !seatId || !workbench) return
    let active = true
    void workbench.api.readContextContent(seatId, item.contextId).then(
      (res) => { if (active) setLoaded({ contextId: item.contextId, content: res.content }) },
      (err) => { if (active) setLoaded({ contextId: item.contextId, content: item.previewText, error: errorText(err) }) },
    )
    return () => { active = false }
  }, [item, seatId, workbench])

  return item ? (
    <Dialog className="context-preview-dialog" title={`${item.kind === 'folder' ? '文件夹' : '文件'} · ${item.name}`} close={close}>
      <div className="context-preview-meta">
        <span className="mono truncate" title={item.path}>{item.path}</span>
        <span>{item.kind === 'folder' ? `${item.fileCount} 个文件` : `${item.lineCount} 行 · ${formatBytes(item.sizeBytes)}`}</span>
      </div>
      {loaded && loaded.contextId === activeId && loaded.error && <ErrorLine>{loaded.error}</ErrorLine>}
      <pre className="context-preview-code">{content || '（无文本预览内容）'}</pre>
    </Dialog>
  ) : null
}

export function DraftContextChips({
  items,
  disabled,
  remove,
  seatId,
  workbench,
}: {
  items: DraftContextItem[]
  disabled: boolean
  remove: (id: string) => void
  seatId?: string
  workbench?: Workbench
}) {
  const [selected, setSelected] = useState<WorkbenchContextAttachment>()
  if (!items.length) return null
  return <>
    <div className="draft-contexts" aria-label="待发送文件与文件夹">
      {items.map((item) => {
        const meta = item.context
        const pending = !meta && !item.error
        const subtitle = item.error
          ? '上传失败'
          : pending
            ? '读取中…'
            : item.kind === 'folder'
              ? `${item.fileCount ?? meta?.fileCount ?? 0} 个文件`
              : `${meta?.lineCount ? `${meta.lineCount} 行 · ` : ''}${formatBytes(item.sizeBytes)}`
        return (
          <div className={`context-chip ${item.error ? 'is-error' : ''}`} key={item.id}>
            <button
              type="button"
              className="context-chip-main"
              disabled={!meta}
              title={item.error || meta?.path || item.name}
              onClick={() => { if (meta) setSelected(meta) }}
            >
              {pending ? <LoaderCircle size={13} className="spin" /> : item.kind === 'folder' ? <Folder size={13} /> : <FileCode2 size={13} />}
              <span className="truncate context-chip-name">{item.name}</span>
              <span className="context-chip-meta">{subtitle}</span>
            </button>
            <IconButton className="context-chip-remove" disabled={disabled} label={`移除附件 ${item.name}`} onClick={() => remove(item.id)}>
              <X size={12} />
            </IconButton>
          </div>
        )
      })}
    </div>
    <ContextPreviewDialog item={selected} seatId={seatId} workbench={workbench} close={() => setSelected(undefined)} />
  </>
}

export function MessageContextChips({
  items,
  seatId,
  workbench,
}: {
  items: WorkbenchContextAttachment[]
  seatId?: string
  workbench?: Workbench
}) {
  const [selected, setSelected] = useState<WorkbenchContextAttachment>()
  if (!items.length) return null
  return <>
    <div className="message-contexts" aria-label="消息附件与上下文">
      {items.map((item) => (
        <button
          key={item.contextId}
          type="button"
          className="context-chip message-context-chip"
          title={item.path || item.name}
          onClick={() => setSelected(item)}
        >
          {item.kind === 'folder' ? <Folder size={13} /> : <FileCode2 size={13} />}
          <span className="truncate context-chip-name">{item.name}</span>
          <span className="context-chip-meta">
            {item.kind === 'folder' ? `${item.fileCount} 项` : formatBytes(item.sizeBytes)}
          </span>
        </button>
      ))}
    </div>
    <ContextPreviewDialog item={selected} seatId={seatId} workbench={workbench} close={() => setSelected(undefined)} />
  </>
}

export function SeatLinkedContextBar({
  seatId,
  workingDirectory,
  isGeneralWorkspace,
  linkedContexts,
  disabled,
  workbench,
  onPickDirectory,
}: {
  seatId: string
  workingDirectory?: string | null
  isGeneralWorkspace?: boolean
  linkedContexts?: WorkbenchContextAttachment[] | null
  disabled: boolean
  workbench: Workbench
  onPickDirectory: () => void
}) {
  const [selected, setSelected] = useState<WorkbenchContextAttachment>()
  const folderName = workingDirectory ? workingDirectory.split(/[\\/]/).filter(Boolean).at(-1) || workingDirectory : ''
  const hasLinked = (linkedContexts?.length ?? 0) > 0

  return <>
    <div className="seat-context-bar" aria-label="对话上下文与目录">
      <button
        type="button"
        className="seat-context-dir"
        disabled={disabled}
        title={workingDirectory ? `当前目录：${workingDirectory}（点击切换或连接目录）` : '当前为自由对话，点击连接本地文件夹'}
        onClick={onPickDirectory}
      >
        {isGeneralWorkspace ? <Link2 size={12} /> : <FolderOpen size={12} />}
        <span className="truncate">
          {isGeneralWorkspace ? '自由对话（未绑定项目）' : `目录: ${folderName || '默认'}`}
        </span>
        <span className="seat-context-action">切换目录</span>
      </button>
      {hasLinked && linkedContexts!.map((ctx) => (
        <div className="context-chip is-linked" key={ctx.contextId}>
          <button
            type="button"
            className="context-chip-main"
            title={`已连接：${ctx.path}`}
            onClick={() => setSelected(ctx)}
          >
            {ctx.kind === 'folder' ? <Folder size={12} /> : <FileCode2 size={12} />}
            <span className="truncate context-chip-name">{ctx.name}</span>
          </button>
          <IconButton
            className="context-chip-remove"
            disabled={disabled}
            label={`断开连接 ${ctx.name}`}
            onClick={() => { void workbench.unlinkSeatContext(seatId, ctx.contextId).catch(workbench.reportError) }}
          >
            <X size={11} />
          </IconButton>
        </div>
      ))}
    </div>
    <ContextPreviewDialog item={selected} seatId={seatId} workbench={workbench} close={() => setSelected(undefined)} />
  </>
}
