import { useEffect, useMemo, useState } from 'react'
import { Copy, Play, Search, Terminal } from 'lucide-react'
import { bdtoolApi, extractImageArtifactsFromPayload } from '../lib/bdtoolApi'
import type { BdtoolArtifactImageRef, BdtoolOperationEntry } from '../lib/bdtoolApi'
import { errorText } from '../lib/api'
import { copyText } from '../lib/clipboard'
import { ArtifactImagePreview } from './ArtifactImagePreview'
import { useContextMenu } from './ContextMenu'
import { ErrorLine } from './ui'

function sampleFromSchema(schemaJson: string) {
  try {
    const schema = JSON.parse(schemaJson) as { properties?: Record<string, { type?: string; default?: unknown; enum?: unknown[] }> }
    if (!schema.properties) return '{}'
    const sample: Record<string, unknown> = {}
    for (const [key, prop] of Object.entries(schema.properties)) {
      if (prop.default !== undefined) sample[key] = prop.default
      else if (prop.enum?.length) sample[key] = prop.enum[0]
      else if (prop.type === 'boolean') sample[key] = false
      else if (prop.type === 'integer' || prop.type === 'number') sample[key] = 0
      else if (prop.type === 'array') sample[key] = []
      else if (prop.type === 'object') sample[key] = {}
      else sample[key] = ''
    }
    return JSON.stringify(sample, null, 2)
  } catch {
    return '{}'
  }
}

export function OperationsPanel({
  workspaceId,
  active,
  onJumpActivity,
}: {
  workspaceId?: string
  active: boolean
  onJumpActivity: (activityId: string) => void
}) {
  const [operations, setOperations] = useState<BdtoolOperationEntry[]>([])
  const [providerId, setProviderId] = useState('')
  const [query, setQuery] = useState('')
  const [selectedId, setSelectedId] = useState('')
  const [inputJson, setInputJson] = useState('{}')
  const [dryRun, setDryRun] = useState(true)
  const [running, setRunning] = useState(false)
  const [resultText, setResultText] = useState('')
  const [resultImages, setResultImages] = useState<BdtoolArtifactImageRef[]>([])
  const [lastActivityId, setLastActivityId] = useState('')
  const [error, setError] = useState('')
  const { openContextMenu } = useContextMenu()

  useEffect(() => {
    if (!active) return
    let live = true
    void bdtoolApi.operations(workspaceId).then((res) => {
      if (!live) return
      setOperations(res.operations)
      setProviderId(res.activeProviderId)
      if (!selectedId && res.operations.length > 0) {
        setSelectedId(res.operations[0].id)
        setInputJson(sampleFromSchema(res.operations[0].inputSchemaJson))
      }
    }, (failure) => {
      if (live) setError(errorText(failure))
    })
    return () => { live = false }
  }, [active, workspaceId, selectedId])

  const filtered = useMemo(() => {
    const q = query.trim().toLowerCase()
    if (!q) return operations
    return operations.filter((op) =>
      op.id.toLowerCase().includes(q) || op.displayName.toLowerCase().includes(q) || op.description.toLowerCase().includes(q))
  }, [operations, query])

  const selected = operations.find((op) => op.id === selectedId)

  async function execute(opOverride?: BdtoolOperationEntry, dryRunOverride?: boolean, jsonOverride?: string) {
    const target = opOverride ?? selected
    if (!target) return
    setRunning(true)
    setError('')
    setResultImages([])
    try {
      const res = await bdtoolApi.executeOperation(workspaceId, target.id, jsonOverride ?? inputJson, dryRunOverride ?? dryRun)
      setLastActivityId(res.activityId)
      setResultText(JSON.stringify(res.result, null, 2))
      setResultImages(extractImageArtifactsFromPayload(res.result, workspaceId))
    } catch (failure) {
      setError(errorText(failure))
    } finally {
      setRunning(false)
    }
  }

  return <div className="bdtool-stack">
    <section className="inspector-card">
      <header className="inspector-section-header">
        <h3><Terminal size={14} /> Catalog 操作目录 ({operations.length})</h3>
        <span className="bdtool-badge">{providerId || 'akio'}</span>
      </header>
      <label className="settings-search"><Search size={14} /><input value={query} onChange={(e) => setQuery(e.target.value)} placeholder={`搜索 ${operations.length} 项 Unity/Workspace 操作…`} /></label>
      <div className="bdtool-op-list">
        {filtered.map((op) => (
          <button
            type="button"
            key={op.id}
            className={`bdtool-op-item ${op.id === selectedId ? 'selected' : ''}`}
            onClick={() => {
              setSelectedId(op.id)
              setInputJson(sampleFromSchema(op.inputSchemaJson))
              setResultText('')
              setResultImages([])
              setError('')
            }}
            onContextMenu={(event) => openContextMenu(event, [
              {
                id: 'op-fill', label: '选中并填入参数模板', icon: <Terminal size={13} />,
                onSelect: () => {
                  setSelectedId(op.id)
                  setInputJson(sampleFromSchema(op.inputSchemaJson))
                  setResultText('')
                  setError('')
                },
              },
              {
                id: 'op-dry', label: 'Dry Run 预演此操作', icon: <Play size={13} />, disabled: running,
                onSelect: () => {
                  const tpl = sampleFromSchema(op.inputSchemaJson)
                  setSelectedId(op.id)
                  setInputJson(tpl)
                  setDryRun(true)
                  void execute(op, true, tpl)
                },
              },
              { id: 'sep-op', separator: true },
              { id: 'op-copy-id', label: '复制操作 ID', icon: <Copy size={13} />, onSelect: () => { void copyText(op.id).catch(() => {}) } },
              { id: 'op-copy-tpl', label: '复制参数模板 JSON', icon: <Copy size={13} />, onSelect: () => { void copyText(sampleFromSchema(op.inputSchemaJson)).catch(() => {}) } },
            ])}
          >
            <strong className="mono">{op.id}</strong>
            <span className={`bdtool-badge ${op.availability === 'available' ? 'ready' : ''}`}>{op.effect}</span>
          </button>
        ))}
      </div>
    </section>

    {selected && (
      <section className="inspector-card">
        <header className="inspector-section-header">
          <h3 className="mono">{selected.id}</h3>
          <span className="bdtool-badge">{selected.risk}</span>
        </header>
        <p className="muted">{selected.description}</p>
        {selected.availabilityNote && <small className="muted">{selected.availabilityNote}</small>}
        <textarea className="bdtool-json-input" rows={5} value={inputJson} onChange={(e) => setInputJson(e.target.value)} aria-label="操作参数 JSON" />
        <div className="bdtool-row-between">
          <label className="settings-rules"><input type="checkbox" checked={dryRun} onChange={(e) => setDryRun(e.target.checked)} />Dry Run 预演</label>
          <button type="button" className="primary-button" disabled={running} onClick={() => void execute()}>
            <Play size={13} />{running ? '执行中…' : '执行操作'}
          </button>
        </div>
        <ErrorLine>{error}</ErrorLine>
        {lastActivityId && (
          <div className="bdtool-row-between bdtool-mt">
            <small className="mono">Activity: {lastActivityId}</small>
            <button type="button" className="text-button" onClick={() => onJumpActivity(lastActivityId)}>查看审计详情</button>
          </div>
        )}
        {resultImages.map((img) => (
          <ArtifactImagePreview
            key={img.key}
            src={img.src}
            label={img.label}
            subtitle={img.width && img.height ? `${img.width}×${img.height}` : undefined}
          />
        ))}
        {resultText && <pre className="bdtool-json-output">{resultText}</pre>}
      </section>
    )}
  </div>
}
