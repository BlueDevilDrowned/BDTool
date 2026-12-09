import { useRef, useState } from 'react'
import { useStore } from 'zustand'
import { errorText } from '../lib/api'
import { formatModelSelectionLabel } from '../lib/bdtoolApi'
import type { Workbench } from '../store/workbenchStore'
import { ErrorLine } from './ui'

const fields = { goal: '任务目标', background: '必要背景', readScope: '可读范围', writeScope: '可写范围', acceptanceCriteria: '验收标准', stopConditions: '停止条件' }

export function SingleTaskDispatch({ workbench, seatId, updated }: { workbench: Workbench; seatId: string; updated: () => void }) {
  const target = useStore(workbench.store, state => {
    const caller = state.seats.find(seat => seat.id === seatId)
    return state.targets.find(t => t.provider === caller?.provider && t.instanceId === caller?.instanceId)
  })
  const [model, setModel] = useState('')
  const [busy, setBusy] = useState(false)
  const [failure, setFailure] = useState('')
  const [receipt, setReceipt] = useState('')
  const lock = useRef(false)
  const request = useRef<{ key: string; id: string } | null>(null)
  return <details><summary>派发单任务</summary><form onSubmit={async e => {
    e.preventDefault()
    if (lock.current) return
    const data = new FormData(e.currentTarget)
    const taskCard = Object.fromEntries(Object.keys(fields).map(key => [key, String(data.get(key) ?? '').trim()]))
    if (Object.values(taskCard).some(value => !value)) { setFailure('请完整填写任务卡'); return }
    if (model && !target?.modelList.includes(model)) { setFailure('所选模型当前不可用'); return }
    const key = JSON.stringify([seatId, taskCard, model])
    if (request.current && request.current.key !== key) { setFailure('上一请求结果尚未核对，请先在工作视察中确认'); return }
    request.current ??= { key, id: crypto.randomUUID() }
    lock.current = true; setBusy(true); setFailure(''); setReceipt('')
    try {
      const result = await workbench.api.dispatchTask(seatId, { requestId: request.current.id, prompt: taskCard.goal, taskCard, ...(model && { model }) })
      if (!result.dispatchId) throw new Error(result.error || '未取得派发标识，请先核对原请求')
      setReceipt(`任务 ${result.taskId ?? '未知'} · ${result.status ?? '状态未知'}${result.error ? ` · ${result.error}` : ''}`)
      request.current = null
    } catch (error) { setFailure(errorText(error)) }
    finally { updated(); lock.current = false; setBusy(false) }
  }}><fieldset disabled={busy}><legend>单任务卡与派发前模型选择</legend>
    {Object.entries(fields).map(([key, name]) => <label key={key}>{name}<input name={key} defaultValue={key === 'writeScope' ? 'none' : ''} required /></label>)}
    <label>执行模型 <select value={model} disabled={!target?.capabilities.supportsModelSelection} onChange={e => setModel(e.target.value)}>
      <option value="">沿用派发默认配置</option>{target?.modelList.map(m => <option key={m} value={m}>{formatModelSelectionLabel(m)}</option>)}
    </select></label>
    <button type="submit">确认派发</button></fieldset><ErrorLine>{failure}</ErrorLine>{receipt && <p role="status">{receipt}</p>}</form></details>
}
