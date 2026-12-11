import { useRef, useState } from 'react'
import { useStore } from 'zustand'
import { CheckCircle2, ShieldAlert, XCircle } from 'lucide-react'
import { errorText } from '../lib/api'
import { formatModelSelectionLabel } from '../lib/bdtoolApi'
import type { Workbench } from '../store/workbenchStore'
import type { WorkbenchPreflightPathDiagnostic, WorkbenchSubagentPreflightResult } from '../types/workbench'
import { ErrorLine } from './ui'
import { StyledSelect } from './StyledSelect'
import { ShortIdBadge } from './HandoffDiagnostics'

const fields = { goal: '任务目标', background: '必要背景', readScope: '可读范围', writeScope: '可写范围', acceptanceCriteria: '验收标准', stopConditions: '停止条件' }

function collectTaskCard(form: HTMLFormElement) {
  const data = new FormData(form)
  const taskCard = Object.fromEntries(Object.keys(fields).map(key => [key, String(data.get(key) ?? '').trim()]))
  taskCard.writeScope ||= 'none'
  return taskCard
}

function collectPathDiagnostics(result: WorkbenchSubagentPreflightResult): WorkbenchPreflightPathDiagnostic[] {
  const list: WorkbenchPreflightPathDiagnostic[] = []
  if (Array.isArray(result.pathDiagnostics)) {
    for (const item of result.pathDiagnostics) {
      list.push({
        ...item,
        scope: item.scope ?? item.mode ?? 'read',
        allowed: item.allowed ?? (item.status === 'ok' || item.status === 'creatable_write_target'),
        reason: item.reason ?? item.message,
      })
    }
  }
  if (Array.isArray(result.paths)) list.push(...result.paths)
  if (Array.isArray(result.readPaths)) {
    for (const item of result.readPaths) list.push({ ...item, scope: item.scope ?? 'read' })
  }
  if (Array.isArray(result.writePaths)) {
    for (const item of result.writePaths) list.push({ ...item, scope: item.scope ?? 'write' })
  }
  return list
}

export function SingleTaskDispatch({ workbench, seatId, updated, defaultOpen = false }: {
  workbench: Workbench
  seatId: string
  updated: () => void
  defaultOpen?: boolean
}) {
  const target = useStore(workbench.store, state => {
    const caller = state.seats.find(seat => seat.id === seatId)
    return state.targets.find(t => t.provider === caller?.provider && t.instanceId === caller?.instanceId)
  })
  const seats = useStore(workbench.store, state => state.seats)
  const [model, setModel] = useState('')
  const [busy, setBusy] = useState(false)
  const [preflightBusy, setPreflightBusy] = useState(false)
  const [preflight, setPreflight] = useState<WorkbenchSubagentPreflightResult | null>(null)
  const [preflightError, setPreflightError] = useState('')
  const [failure, setFailure] = useState('')
  const [receipt, setReceipt] = useState('')
  const [receiptId, setReceiptId] = useState('')
  const [alternative, setAlternative] = useState('')
  const formRef = useRef<HTMLFormElement>(null)
  const lock = useRef(false)
  const request = useRef<{ key: string; id: string } | null>(null)

  async function runPreflight() {
    if (!formRef.current || preflightBusy || busy) return
    const taskCard = collectTaskCard(formRef.current)
    setPreflightBusy(true)
    setPreflightError('')
    try {
      const result = await workbench.api.subagentPreflight(seatId, { taskCard, ...(model && { model }) })
      setPreflight(result)
    } catch (error) {
      setPreflight(null)
      setPreflightError(errorText(error))
    } finally {
      setPreflightBusy(false)
    }
  }

  const pathDiagnostics = preflight ? collectPathDiagnostics(preflight) : []
  const preflightPassed = preflight
    ? (preflight.supported ?? preflight.ok ?? preflight.canDispatch ?? (preflight.capabilityOk !== false && preflight.modelOk !== false && pathDiagnostics.every(p => p.allowed !== false)))
    : undefined
  const missingCaps = [
    ...(preflight?.missingCapabilities ?? []),
    ...(preflight?.missingCapability ? [preflight.missingCapability] : []),
  ]
  const capabilityDenied = preflight?.capabilityOk === false || !!preflight?.missingCapability
  const capabilityText = preflight?.capabilityReason || (preflight?.supported === false && preflight?.reason ? preflight.reason : '')
  const candidateNames = preflight?.availableSeatIds?.length
    ? seats.filter(s => preflight.availableSeatIds?.includes(s.id)).map(s => s.title)
    : []

  const formContent = (
    <form
      ref={formRef}
      className="task-input-form"
      onChange={() => { if (preflight) setPreflight(null); if (preflightError) setPreflightError('') }}
      onSubmit={async e => {
        e.preventDefault()
        if (lock.current) return
        const taskCard = collectTaskCard(e.currentTarget)
        if (Object.values(taskCard).some(value => !value)) { setFailure('请完整填写任务卡'); return }
        if (model && !target?.modelList.includes(model)) { setFailure('所选模型当前不可用'); return }
        const key = JSON.stringify([seatId, taskCard, model])
        if (request.current && request.current.key !== key) { setFailure('上一请求结果尚未核对，请先在工作视察中确认'); return }
        request.current ??= { key, id: crypto.randomUUID() }
        lock.current = true; setBusy(true); setFailure(''); setReceipt(''); setReceiptId(''); setAlternative('')
        try {
          const result = await workbench.api.dispatchTask(seatId, { requestId: request.current.id, prompt: taskCard.goal, taskCard, ...(model && { model }) })
          if (result.errorCode === 'TASK_CAPABILITY_UNSUPPORTED' || result.errorCode === 'TASK_SCOPE_UNSUPPORTED') {
            request.current = null
            setFailure(result.error || '当前任务能力或执行后端不匹配')
            const candidates = workbench.store.getState().seats.filter(seat => result.availableSeatIds?.includes(seat.id)).map(seat => seat.title)
            setAlternative(candidates.length ? `保持原文件范围，改由兼容席位执行：${candidates.join('、')}。` : '由主审在原授权文件范围内复核并记录实测值；无法验证的项目保留为未验证。')
            return
          }
          if (result.status === 'failed') {
            request.current = null
            setFailure(result.error || '任务派发失败')
            return
          }
          if (!result.dispatchId) throw new Error(result.error || '未取得派发标识，请先核对原请求')
          setReceipt(`派发回执：${result.status ?? '状态未知'}${result.error ? ` · ${result.error}` : ''}`)
          setReceiptId(result.taskId || result.dispatchId)
          request.current = null
        } catch (error) { setFailure(errorText(error)) }
        finally { updated(); lock.current = false; setBusy(false) }
      }}
    >
      <fieldset disabled={busy}>
        <legend>单任务卡与派发前模型选择</legend>
        {Object.entries(fields).map(([key, name]) => <label key={key}>{name}
          {key === 'readScope' || key === 'writeScope'
            ? <textarea name={key} placeholder={key === 'writeScope' ? '留空表示不允许写入' : '每行一个相对文件路径'} required={key !== 'writeScope'} />
            : <input name={key} required />}</label>)}
        <label>执行模型 <StyledSelect aria-label="执行模型" value={model} disabled={!target?.capabilities.supportsModelSelection} onChange={setModel}>
          <option value="">沿用派发默认配置</option>{target?.modelList.map(m => <option key={m} value={m}>{formatModelSelectionLabel(m)}</option>)}
        </StyledSelect></label>
        <div className="dispatch-form-actions">
          <button type="button" className="secondary-button" disabled={preflightBusy || busy} onClick={() => void runPreflight()}>
            {preflightBusy ? '正在预检…' : '派发前预检'}
          </button>
          <button type="submit" className="primary-button">确认派发</button>
        </div>
      </fieldset>
      <ErrorLine>{preflightError}</ErrorLine>
      {preflight && (
        <section className={`preflight-report ${preflightPassed ? 'is-ok' : 'is-blocked'}`} aria-label="派发前预检诊断">
          <header className="preflight-report-header">
            {preflightPassed ? <CheckCircle2 size={14} /> : <ShieldAlert size={14} />}
            <strong>{preflightPassed ? '预检通过' : '预检存在阻断'}</strong>
            {(preflight.summary || (!preflightPassed && preflight.reason)) && <span>{preflight.summary || preflight.reason}</span>}
          </header>
          {preflight.selectedBackend && (
            <div className="preflight-diag-row">
              <span className="preflight-diag-label">执行后端：</span>
              <span>{preflight.selectedBackend}</span>
            </div>
          )}
          <div className="preflight-diag-row">
            <span className="preflight-diag-label">能力诊断：</span>
            <span>{capabilityDenied ? '能力不满足' : '能力匹配'}{capabilityText ? ` · ${capabilityText}` : ''}</span>
          </div>
          {missingCaps.length > 0 && (
            <div className="preflight-diag-row">
              <span className="preflight-diag-label">缺失能力：</span>
              <span>{missingCaps.join('、')}</span>
            </div>
          )}
          {candidateNames.length > 0 && (
            <div className="preflight-diag-row">
              <span className="preflight-diag-label">兼容席位：</span>
              <span>{candidateNames.join('、')}</span>
            </div>
          )}
          {(preflight.modelOk != null || preflight.modelReason) && (
            <div className="preflight-diag-row">
              <span className="preflight-diag-label">模型诊断：</span>
              <span>{preflight.modelOk === false ? '不可用' : '可用'}{preflight.modelReason ? ` · ${preflight.modelReason}` : ''}</span>
            </div>
          )}
          {pathDiagnostics.length > 0 && (
            <ul className="preflight-path-list" aria-label="逐路径诊断">
              {pathDiagnostics.map((entry, idx) => (
                <li key={`${entry.scope ?? 'path'}:${entry.path}:${idx}`} className={entry.allowed ? 'is-allowed' : 'is-denied'}>
                  {entry.allowed ? <CheckCircle2 size={12} /> : <XCircle size={12} />}
                  <span className="preflight-scope-tag">{entry.scope === 'read_write' ? '读写' : entry.scope === 'write' ? '写' : '读'}</span>
                  <code className="preflight-path">{entry.path}</code>
                  <span className="preflight-path-status">{entry.allowed ? '允许' : '拒绝'}{entry.reason ? ` · ${entry.reason}` : ''}</span>
                </li>
              ))}
            </ul>
          )}
          {!!preflight.warnings?.length && <p className="preflight-warn">{preflight.warnings.join('；')}</p>}
          {!!preflight.errors?.length && <p className="preflight-err">{preflight.errors.join('；')}</p>}
        </section>
      )}
      <ErrorLine>{failure}</ErrorLine>
      {alternative && <p>替代方案：{alternative}</p>}
      {receipt && <p role="status">{receipt}</p>}
      {receiptId && <details><summary>回执标识</summary><ShortIdBadge value={receiptId} asCode label="回执标识" /></details>}
    </form>
  )

  if (defaultOpen) return <div className="manual-dispatch">{formContent}</div>
  return <details className="manual-dispatch"><summary>派发单任务</summary>{formContent}</details>
}
