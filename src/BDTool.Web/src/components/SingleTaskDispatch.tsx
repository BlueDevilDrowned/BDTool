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
  const [receiptId, setReceiptId] = useState('')
  const [alternative, setAlternative] = useState('')
  const lock = useRef(false)
  const request = useRef<{ key: string; id: string } | null>(null)
  return <details><summary>派发单任务</summary><form className="task-input-form" onSubmit={async e => {
    e.preventDefault()
    if (lock.current) return
    const data = new FormData(e.currentTarget)
    const baseCard = Object.fromEntries(Object.keys(fields).map(key => [key, String(data.get(key) ?? '').trim()]))
    if (Object.values(baseCard).some(value => !value)) { setFailure('请完整填写任务卡'); return }
    const requiredCapabilities = String(data.get('capabilities') ?? '').split(/[\n,，]/).map(name => name.trim()).filter(Boolean)
    if (requiredCapabilities.length > 32 || requiredCapabilities.some(name => name.length > 96) || new Set(requiredCapabilities).size !== requiredCapabilities.length) {
      setFailure('所需能力最多 32 项，每项不超过 96 个字符，且不能重复'); return
    }
    const taskCard = { ...baseCard, ...(requiredCapabilities.length > 0 && { requiredCapabilities }) }
    if (model && !target?.modelList.includes(model)) { setFailure('所选模型当前不可用'); return }
    const key = JSON.stringify([seatId, taskCard, model])
    if (request.current && request.current.key !== key) { setFailure('上一请求结果尚未核对，请先在工作视察中确认'); return }
    request.current ??= { key, id: crypto.randomUUID() }
    lock.current = true; setBusy(true); setFailure(''); setReceipt(''); setReceiptId(''); setAlternative('')
    try {
      const result = await workbench.api.dispatchTask(seatId, { requestId: request.current.id, prompt: baseCard.goal, taskCard, ...(model && { model }) })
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
  }}><fieldset disabled={busy}><legend>单任务卡与派发前模型选择</legend>
    {Object.entries(fields).map(([key, name]) => <label key={key}>{name}
      {key === 'readScope' || key === 'writeScope'
        ? <textarea name={key} placeholder="每行一个相对文件路径，或 none" defaultValue={key === 'writeScope' ? 'none' : ''} required />
        : <input name={key} required />}</label>)}
    <label>所需能力（可选，每行一项）<textarea name="capabilities" placeholder="例如 fbx.global-settings.units" /></label>
    <label>执行模型 <select value={model} disabled={!target?.capabilities.supportsModelSelection} onChange={e => setModel(e.target.value)}>
      <option value="">沿用派发默认配置</option>{target?.modelList.map(m => <option key={m} value={m}>{formatModelSelectionLabel(m)}</option>)}
    </select></label>
    <button type="submit">确认派发</button></fieldset><ErrorLine>{failure}</ErrorLine>{alternative && <p>替代方案：{alternative}</p>}{receipt && <p role="status">{receipt}</p>}
    {receiptId && <details><summary>回执标识</summary><code>{receiptId}</code></details>}</form></details>
}
