import { useEffect, useMemo, useRef, useState } from 'react'
import { createPortal } from 'react-dom'
import { Code2, Copy, Eye, FileCode2, FolderOpen, Maximize2, X } from 'lucide-react'
import type { WorkbenchOutputPreview, WorkbenchOutputReference } from '../types/workbench'
import { errorText } from '../lib/api'
import type { WorkbenchApi } from '../lib/api'
import { copyText } from '../lib/clipboard'
import { Dialog, IconButton } from './ui'
import { Markdown } from './Markdown'

export type PreviewTarget = {
  path?: string
  itemId?: string
  line?: number
  endLine?: number
  label?: string
  nonce: number
}

function basename(value: string) {
  const normalized = value.replaceAll('\\', '/').replace(/\/+$/, '')
  const index = normalized.lastIndexOf('/')
  return index >= 0 ? normalized.slice(index + 1) : normalized
}

function formatBytes(sizeBytes: number) {
  if (sizeBytes < 1024) return `${sizeBytes} B`
  if (sizeBytes < 1024 * 1024) return `${(sizeBytes / 1024).toFixed(1)} KB`
  return `${(sizeBytes / (1024 * 1024)).toFixed(1)} MB`
}

function inferPreviewKind(preview: WorkbenchOutputPreview, fallbackPath?: string): 'text' | 'image' | 'video' | 'audio' | 'binary' {
  if (preview.kind) return preview.kind
  if (preview.content !== undefined) return 'text'
  if (preview.url) {
    const p = preview.path || fallbackPath || ''
    if (/\.(?:mp4|m4v|mov|webm|ogv)$/i.test(p)) return 'video'
    if (/\.(?:mp3|wav|ogg|oga|m4a|flac)$/i.test(p)) return 'audio'
    return 'image'
  }
  return 'binary'
}

export function PreviewPanel({
  seatId,
  target,
  api,
  onClose,
}: {
  seatId?: string
  target?: PreviewTarget
  api: WorkbenchApi
  onClose?: () => void
}) {
  const [preview, setPreview] = useState<WorkbenchOutputPreview>()
  const [loading, setLoading] = useState(false)
  const [error, setError] = useState('')
  const [status, setStatus] = useState('')
  const [mdMode, setMdMode] = useState<'rendered' | 'source'>('rendered')
  const [zoom, setZoom] = useState(false)
  const activeLineRef = useRef<HTMLDivElement>(null)

  const reference: WorkbenchOutputReference | undefined = useMemo(() => {
    if (!target) return undefined
    if (target.path) return { path: target.path }
    if (target.itemId) return { itemId: target.itemId }
    return undefined
  }, [target])

  useEffect(() => {
    if (!seatId || !reference) {
      setPreview(undefined)
      setLoading(false)
      setError('')
      return
    }
    let active = true
    setLoading(true)
    setError('')
    setStatus('')
    setZoom(false)
    setMdMode('rendered')
    void api.previewOutput(seatId, reference).then((result) => {
      if (!active) return
      setPreview(result)
      setLoading(false)
    }).catch((failure) => {
      if (!active) return
      setPreview(undefined)
      setError(errorText(failure))
      setLoading(false)
    })
    return () => { active = false }
  }, [api, seatId, reference, target?.nonce])

  const displayPath = preview?.path || target?.path || target?.label || ''
  const fileName = displayPath ? basename(displayPath) : (target?.label || '文件预览')
  const kind = preview ? inferPreviewKind(preview, target?.path) : undefined
  const isMarkdown = kind === 'text' && (
    preview?.language === 'markdown' || /\.(?:md|markdown)$/i.test(displayPath)
  )
  const highlightStart = target?.line
  const highlightEnd = target?.endLine ?? target?.line
  const lines = useMemo(() => {
    if (kind !== 'text' || preview?.content === undefined) return []
    return preview.content.split(/\r?\n/)
  }, [kind, preview?.content])

  useEffect(() => {
    if (!highlightStart || kind !== 'text' || (isMarkdown && mdMode === 'rendered')) return
    const element = activeLineRef.current
    if (element && typeof element.scrollIntoView === 'function') {
      element.scrollIntoView({ block: 'center' })
    }
  }, [highlightStart, kind, isMarkdown, mdMode, preview])

  if (!target || (!target.path && !target.itemId)) {
    return (
      <section className="inspector-card preview-empty" aria-label="文件预览">
        <FileCode2 size={24} strokeWidth={1.5} />
        <p>点击对话中的文件链接、代码路径或图片即可在此预览</p>
      </section>
    )
  }

  if (!seatId) {
    return (
      <section className="inspector-card preview-empty" aria-label="文件预览">
        <p>请先选择一个会话以预览文件</p>
      </section>
    )
  }

  async function handleCopyPath() {
    if (!displayPath) return
    try {
      await copyText(displayPath)
      setStatus('路径已复制')
    } catch (failure) {
      setStatus(`复制失败 · ${errorText(failure)}`)
    }
  }

  async function handleCopyContent() {
    if (preview?.content === undefined) return
    try {
      await copyText(preview.content)
      setStatus('内容已复制')
    } catch (failure) {
      setStatus(`复制失败 · ${errorText(failure)}`)
    }
  }

  async function handleReveal() {
    if (!seatId || !reference) return
    try {
      await api.revealOutput(seatId, reference)
    } catch (failure) {
      setError(errorText(failure))
    }
  }

  return (
    <section className="inspector-card preview-panel" aria-label={`文件预览：${fileName}`}>
      <header className="preview-header">
        <div className="preview-title-row">
          <strong className="truncate" title={fileName}>{fileName}</strong>
          <div className="preview-badges">
            {preview?.language && <span className="preview-badge mono">{preview.language}</span>}
            {preview?.lineCount !== undefined && <span className="preview-badge">{preview.lineCount} 行</span>}
            {preview?.sizeBytes !== undefined && <span className="preview-badge">{formatBytes(preview.sizeBytes)}</span>}
            {highlightStart !== undefined && (
              <span className="preview-badge preview-badge-accent mono">
                L{highlightStart}{highlightEnd && highlightEnd !== highlightStart ? `-L${highlightEnd}` : ''}
              </span>
            )}
            {onClose && (
              <IconButton label="关闭预览" onClick={onClose}>
                <X size={14} />
              </IconButton>
            )}
          </div>
        </div>
        {displayPath && (
          <div className="preview-path mono truncate" title={displayPath}>{displayPath}</div>
        )}
        <div className="preview-toolbar">
          {isMarkdown && (
            <div className="preview-mode-group" role="group" aria-label="Markdown 视图">
              <button
                type="button"
                className={`preview-tool-btn ${mdMode === 'rendered' ? 'active' : ''}`}
                aria-pressed={mdMode === 'rendered'}
                onClick={() => setMdMode('rendered')}
              >
                <Eye size={12} /> 渲染
              </button>
              <button
                type="button"
                className={`preview-tool-btn ${mdMode === 'source' ? 'active' : ''}`}
                aria-pressed={mdMode === 'source'}
                onClick={() => setMdMode('source')}
              >
                <Code2 size={12} /> 源码
              </button>
            </div>
          )}
          {kind === 'image' && preview?.url && (
            <button type="button" className="preview-tool-btn" onClick={() => setZoom(true)}>
              <Maximize2 size={12} /> 大图
            </button>
          )}
          {displayPath && (
            <button type="button" className="preview-tool-btn" onClick={() => void handleCopyPath()}>
              <Copy size={12} /> 复制路径
            </button>
          )}
          {kind === 'text' && preview?.content !== undefined && (
            <button type="button" className="preview-tool-btn" onClick={() => void handleCopyContent()}>
              <Copy size={12} /> 复制内容
            </button>
          )}
          <button
            type="button"
            className="preview-tool-btn"
            title="在资源管理器中显示"
            onClick={() => void handleReveal()}
          >
            <FolderOpen size={12} /> 在资源管理器中显示
          </button>
        </div>
        {preview?.truncated && (
          <div className="preview-truncated" role="note">文件较大，仅显示前 256 KB 内容</div>
        )}
        {status && <div className="preview-status" role="status">{status}</div>}
      </header>

      {loading ? (
        <p className="panel-empty">正在加载预览…</p>
      ) : error ? (
        <p className="copy-error" role="alert">{error}</p>
      ) : kind === 'text' ? (
        isMarkdown && mdMode === 'rendered' ? (
          <div className="preview-markdown">
            <Markdown text={preview?.content ?? ''} renderOutputs={false} />
          </div>
        ) : (
          <div className="preview-code" role="region" aria-label="文件内容">
            {lines.map((lineText, index) => {
              const lineNum = index + 1
              const isActive = highlightStart !== undefined
                && lineNum >= highlightStart
                && lineNum <= (highlightEnd ?? highlightStart)
              return (
                <div
                  key={lineNum}
                  ref={lineNum === highlightStart ? activeLineRef : undefined}
                  data-line={lineNum}
                  className={`preview-line ${isActive ? 'preview-line-active' : ''}`}
                >
                  <span className="preview-line-num">{lineNum}</span>
                  <span className="preview-line-text">{lineText || ' '}</span>
                </div>
              )
            })}
          </div>
        )
      ) : kind === 'image' && preview?.url ? (
        <div className="preview-media">
          <button
            type="button"
            className="preview-image-btn"
            aria-label={`查看大图 ${fileName}`}
            onClick={() => setZoom(true)}
          >
            <img src={preview.url} alt={fileName} referrerPolicy="no-referrer" />
          </button>
        </div>
      ) : kind === 'video' && preview?.url ? (
        <div className="preview-media">
          <video src={preview.url} aria-label={fileName} controls playsInline preload="metadata" />
        </div>
      ) : kind === 'audio' && preview?.url ? (
        <div className="preview-media">
          <audio src={preview.url} aria-label={fileName} controls preload="metadata" />
        </div>
      ) : (
        <div className="preview-binary">
          <p>该文件为二进制格式，暂不支持文本预览。</p>
          <button type="button" className="secondary-button" onClick={() => void handleReveal()}>
            在资源管理器中显示
          </button>
        </div>
      )}

      {zoom && kind === 'image' && preview?.url && createPortal(
        <Dialog title={fileName} className="image-dialog" close={() => setZoom(false)}>
          <img src={preview.url} alt={fileName} referrerPolicy="no-referrer" />
        </Dialog>,
        document.body,
      )}
    </section>
  )
}
