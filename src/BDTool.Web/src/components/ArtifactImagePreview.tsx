import { useState } from 'react'
import { createPortal } from 'react-dom'
import { Image as ImageIcon, Maximize2 } from 'lucide-react'
import { Dialog } from './ui'

export function ArtifactImagePreview({
  src,
  label,
  subtitle,
}: {
  src: string
  label: string
  subtitle?: string
}) {
  const [zoom, setZoom] = useState(false)
  const [failed, setFailed] = useState(false)

  return (
    <div className="bdtool-artifact-preview">
      <div className="bdtool-artifact-preview-bar">
        <span className="truncate"><ImageIcon size={12} /> {label}</span>
        <div className="bdtool-actions">
          {subtitle && <small className="mono">{subtitle}</small>}
          {!failed && (
            <button type="button" className="text-button" onClick={() => setZoom(true)} title="放大查看">
              <Maximize2 size={12} /> 大图
            </button>
          )}
        </div>
      </div>
      {failed ? (
        <p className="bdtool-artifact-error">截图加载失败，请刷新产物列表或检查文件路径。</p>
      ) : (
        <button type="button" className="bdtool-artifact-img-btn" onClick={() => setZoom(true)} aria-label={`放大查看 ${label}`}>
          <img src={src} alt={label} loading="lazy" decoding="async" onError={() => setFailed(true)} />
        </button>
      )}
      {zoom && !failed && createPortal(
        <Dialog title={label} className="image-dialog" close={() => setZoom(false)}>
          <img src={src} alt={label} />
        </Dialog>,
        document.body,
      )}
    </div>
  )
}
