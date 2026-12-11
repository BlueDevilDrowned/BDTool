import { useState } from 'react'
import { ChevronDown, ChevronRight } from 'lucide-react'
import type { WorkbenchLayerDiagnostic } from '../types/workbench'

export function isLongId(value?: string | null): boolean {
  if (!value) return false
  const trimmed = value.trim()
  return trimmed.length >= 40 && !/\s/.test(trimmed)
}

function shortCode(value: string): string {
  const trimmed = value.trim()
  const colon = trimmed.indexOf(':')
  if (colon > 0 && colon < 16 && trimmed.length - colon - 1 >= 24) {
    const prefix = trimmed.slice(0, colon + 1)
    const rest = trimmed.slice(colon + 1)
    return `${prefix}${rest.slice(0, 8)}…${rest.slice(-4)}`
  }
  return `${trimmed.slice(0, 8)}…${trimmed.slice(-4)}`
}

export function ShortIdBadge({ value, label, asCode = false }: {
  value?: string | null
  label?: string
  asCode?: boolean
}) {
  const [expanded, setExpanded] = useState(false)
  if (!value) return null
  if (!isLongId(value)) return asCode ? <code>{value}</code> : <>{value}</>
  const short = shortCode(value)
  return (
    <span className="short-id-wrap">
      <button
        type="button"
        className="short-id-badge"
        aria-expanded={expanded}
        aria-label={label ? `${label} 短码 ${short}` : `短码 ${short}`}
        title={value}
        onClick={() => setExpanded((prev) => !prev)}
      >
        <code>{short}</code>
        {expanded ? <ChevronDown size={11} /> : <ChevronRight size={11} />}
      </button>
      {expanded && <code className="short-id-full">{value}</code>}
    </span>
  )
}

const EMPTY_STATUSES = new Set(['empty', 'no_output', 'no-output', 'missing', 'none', 'unavailable'])
const FAILED_STATUSES = new Set(['failed', 'error', 'timeout', 'aborted', 'rejected', 'broken'])
const OK_STATUSES = new Set(['ok', 'passed', 'completed', 'success', 'present', 'received', 'valid'])

export function isContentLayerEmpty(layer?: WorkbenchLayerDiagnostic | null): boolean {
  if (layer == null) return false
  if (typeof layer === 'string') {
    const normalized = layer.trim().toLowerCase()
    return EMPTY_STATUSES.has(normalized) || normalized === 'failed'
  }
  if (typeof layer.empty === 'boolean') return layer.empty
  if (layer.hasPreOutput === false && layer.hasDraft === false) return true
  if (layer.hasOutput === false || layer.outputPresent === false) return true
  const status = (typeof layer.status === 'string' ? layer.status : '').trim().toLowerCase()
  if (status && (EMPTY_STATUSES.has(status) || FAILED_STATUSES.has(status))) return true
  if (layer.ok === false && layer.hasOutput !== true && layer.outputPresent !== true && layer.hasPreOutput !== true && layer.hasDraft !== true) return true
  return false
}

type LayerKind = 'http' | 'stream' | 'content'

function normalizeLayer(kind: LayerKind, layer?: WorkbenchLayerDiagnostic | null) {
  if (layer == null) return null
  if (typeof layer === 'string') {
    const trimmed = layer.trim()
    const lower = trimmed.toLowerCase()
    const empty = kind === 'content' && isContentLayerEmpty(layer)
    const tone = empty || FAILED_STATUSES.has(lower) ? 'error' : OK_STATUSES.has(lower) ? 'ok' : 'warn'
    const label = empty ? '内容层无产出' : OK_STATUSES.has(lower) ? '正常' : FAILED_STATUSES.has(lower) ? '异常' : (trimmed || '待核对')
    return { tone, label, detail: trimmed && trimmed !== label ? trimmed : '' }
  }
  const statusRaw = (typeof layer.status === 'string' ? layer.status : '').trim()
  const lower = statusRaw.toLowerCase()
  const stageLower = (layer.stage ?? '').trim().toLowerCase()
  const httpCode = layer.httpStatus ?? (typeof layer.status === 'number' ? layer.status : undefined)
  const empty = kind === 'content' && isContentLayerEmpty(layer)
  let tone: 'ok' | 'warn' | 'error' = 'warn'
  if (empty || layer.ok === false || FAILED_STATUSES.has(lower) || (httpCode != null && httpCode >= 400) ||
    (kind === 'stream' && (stageLower.includes('error') || stageLower.includes('overload') || stageLower === 'failed'))) {
    tone = 'error'
  } else if (layer.ok === true || OK_STATUSES.has(lower) || (httpCode != null && httpCode >= 200 && httpCode < 300) ||
    (kind === 'stream' && stageLower === 'completed') || (kind === 'content' && layer.hasDraft === true)) {
    tone = 'ok'
  }
  const bits: string[] = []
  if (httpCode != null) bits.push(`HTTP ${httpCode}`)
  if (layer.stage) bits.push(layer.stage)
  if (layer.code) bits.push(layer.code)
  if (layer.eventCount != null) bits.push(`${layer.eventCount} 事件`)
  if (layer.chunkCount != null) bits.push(`${layer.chunkCount} 分片`)
  const preferredLabel = kind === 'stream'
    ? (layer.stageLabel || statusRaw)
    : (layer.statusLabel || statusRaw)
  const label = empty
    ? '内容层无产出'
    : preferredLabel || (tone === 'ok' ? '正常' : tone === 'error' ? '异常' : '待核对')
  const extraText = layer.summary || layer.detail || layer.message || (empty && layer.statusLabel && layer.statusLabel !== label ? layer.statusLabel : '')
  const detail = [bits.join(' · '), extraText].filter(Boolean).join(' · ')
  return { tone, label, detail }
}

export function ThreeLayerFaultCard({ httpLayer, streamLayer, contentLayer }: {
  httpLayer?: WorkbenchLayerDiagnostic | null
  streamLayer?: WorkbenchLayerDiagnostic | null
  contentLayer?: WorkbenchLayerDiagnostic | null
}) {
  const rows = [
    { key: 'http', title: 'HTTP 层', data: normalizeLayer('http', httpLayer) },
    { key: 'stream', title: '流式层', data: normalizeLayer('stream', streamLayer) },
    { key: 'content', title: '内容层', data: normalizeLayer('content', contentLayer) },
  ].filter((entry): entry is { key: string; title: string; data: NonNullable<ReturnType<typeof normalizeLayer>> } => !!entry.data)

  if (!rows.length) return null
  return (
    <div className="three-layer-fault-card" role="group" aria-label="三层诊断">
      {rows.map(({ key, title, data }) => (
        <div key={key} className={`layer-row tone-${data.tone}`}>
          <span className="layer-name">{title}</span>
          <span className={`layer-status-badge tone-${data.tone}`}>{data.label}</span>
          {data.detail && <span className="layer-detail">{data.detail}</span>}
        </div>
      ))}
    </div>
  )
}
