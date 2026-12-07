import { useCallback, useEffect, useState } from 'react'
import { Activity, Copy, Image, RefreshCw, Search } from 'lucide-react'
import { artifactContentSrc, bdtoolApi } from '../lib/bdtoolApi'
import type { BdtoolActivitySummary, BdtoolArtifactItem } from '../lib/bdtoolApi'
import { errorText } from '../lib/api'
import { copyText } from '../lib/clipboard'
import { relativeTime } from '../lib/time'
import { ArtifactImagePreview } from './ArtifactImagePreview'
import { useContextMenu } from './ContextMenu'
import { ErrorLine } from './ui'

export function ActivityArtifactsPanel({
  workspaceId,
  active,
  focusedActivityId,
}: {
  workspaceId?: string
  active: boolean
  focusedActivityId?: string
}) {
  const [lookupId, setLookupId] = useState(focusedActivityId ?? '')
  const [summaries, setSummaries] = useState<BdtoolActivitySummary[]>([])
  const [detail, setDetail] = useState<unknown>(null)
  const [artifacts, setArtifacts] = useState<BdtoolArtifactItem[]>([])
  const [previewArtifact, setPreviewArtifact] = useState<BdtoolArtifactItem | null>(null)
  const [loading, setLoading] = useState(false)
  const [error, setError] = useState('')
  const { openContextMenu } = useContextMenu()

  useEffect(() => {
    if (focusedActivityId) setLookupId(focusedActivityId)
  }, [focusedActivityId])

  const load = useCallback(async (idOverride?: string) => {
    if (!active) return
    setLoading(true)
    setError('')
    try {
      const targetId = (idOverride ?? lookupId).trim() || undefined
      const [actRes, artRes] = await Promise.all([
        bdtoolApi.activity(workspaceId, targetId, 30),
        bdtoolApi.artifacts(workspaceId, 40),
      ])
      setSummaries(actRes.summaries)
      setDetail(actRes.detail)
      setArtifacts(artRes.items)
    } catch (failure) {
      setError(errorText(failure))
    } finally {
      setLoading(false)
    }
  }, [active, workspaceId, lookupId])

  useEffect(() => {
    if (active) void load()
  }, [active, load])

  return <div className="bdtool-stack">
    <section className="inspector-card">
      <header className="inspector-section-header">
        <h3><Activity size={14} /> 活动审计 (Activity)</h3>
        <button type="button" className="icon-button" aria-label="刷新活动与产物" onClick={() => void load()} disabled={loading}>
          <RefreshCw size={13} className={loading ? 'spin' : undefined} />
        </button>
      </header>
      <form className="bdtool-inline-add" onSubmit={(e) => { e.preventDefault(); void load() }}>
        <input value={lookupId} onChange={(e) => setLookupId(e.target.value)} placeholder="输入 ActivityId 精准回读…" />
        <button type="submit" className="secondary-button"><Search size={13} />查询</button>
      </form>
      <ErrorLine>{error}</ErrorLine>
      {!!detail && <pre className="bdtool-json-output">{JSON.stringify(detail, null, 2)}</pre>}
      {summaries.length === 0 ? <p className="panel-empty">暂无活动记录</p> : (
        <div className="bdtool-op-list">
          {summaries.map((item) => (
            <button type="button" key={item.activityId} className={`bdtool-op-item ${lookupId === item.activityId ? 'selected' : ''}`}
              onClick={() => { setLookupId(item.activityId); void load(item.activityId) }}
              onContextMenu={(event) => openContextMenu(event, [
                { id: 'act-read', label: '查看完整审计详情', icon: <Search size={13} />, onSelect: () => { setLookupId(item.activityId); void load(item.activityId) } },
                { id: 'act-copy', label: '复制 ActivityId', icon: <Copy size={13} />, onSelect: () => { void copyText(item.activityId).catch(() => {}) } },
                { id: 'act-refresh', label: '刷新活动列表', icon: <RefreshCw size={13} />, onSelect: () => void load() },
              ])}>
              <div>
                <strong className="mono">{item.operationId}</strong>
                <small>{item.source} · {item.providerId} · {relativeTime(item.startedAt)}</small>
              </div>
              <span className={`bdtool-badge ${String(item.status).toLowerCase() === 'completed' || item.status === 2 ? 'ready' : ''}`}>
                {String(item.status)}
              </span>
            </button>
          ))}
        </div>
      )}
    </section>

    <section className="inspector-card">
      <header className="inspector-section-header"><h3><Image size={14} /> 产物与截图 ({artifacts.length})</h3></header>
      {artifacts.length === 0 ? <p className="panel-empty">暂无生成产物</p> : (
        <div className="bdtool-sublist">
          {artifacts.map((art) => (
            <div key={art.artifactId} className="bdtool-mini-row"
              onContextMenu={(event) => openContextMenu(event, [
                ...(art.contentType.startsWith('image/') ? [{
                  id: 'art-preview', label: previewArtifact?.artifactId === art.artifactId ? '收起预览' : '预览截图', icon: <Image size={13} />,
                  onSelect: () => setPreviewArtifact(previewArtifact?.artifactId === art.artifactId ? null : art),
                }] : []),
                { id: 'art-copy-name', label: '复制文件名', icon: <Copy size={13} />, onSelect: () => { void copyText(art.fileName).catch(() => {}) } },
                { id: 'art-copy-id', label: '复制 ArtifactId', icon: <Copy size={13} />, onSelect: () => { void copyText(art.artifactId).catch(() => {}) } },
              ])}>
              <div className="truncate">
                <strong className="truncate">{art.fileName}</strong>
                <small className="mono">{art.contentType} · {Math.max(1, Math.round(art.sizeBytes / 1024))} KB</small>
              </div>
              {art.contentType.startsWith('image/') && (
                <button type="button" className="secondary-button" onClick={() => setPreviewArtifact(previewArtifact?.artifactId === art.artifactId ? null : art)}>
                  {previewArtifact?.artifactId === art.artifactId ? '收起' : '预览'}
                </button>
              )}
            </div>
          ))}
        </div>
      )}
      {previewArtifact && (
        <ArtifactImagePreview
          src={artifactContentSrc(previewArtifact.contentUrl)}
          label={previewArtifact.fileName}
          subtitle={`${Math.max(1, Math.round(previewArtifact.sizeBytes / 1024))} KB`}
        />
      )}
    </section>
  </div>
}
