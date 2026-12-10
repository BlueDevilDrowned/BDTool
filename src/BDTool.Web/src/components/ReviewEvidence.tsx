import { useRef, useState } from 'react'
import type { FormEvent } from 'react'
import { ApiError, errorText } from '../lib/api'
import type { Workbench } from '../store/workbenchStore'
import type { WorkbenchReviewEvidenceInput, WorkbenchSeatSubagentCard } from '../types/workbench'
import { gapSourceLabels, taskStatusLabels as labels } from './TaskInspection'
import { ErrorLine } from './ui'

export function ReviewEvidence({ workbench, seatId, card, online, updated }: {
  workbench: Workbench; seatId: string; card: WorkbenchSeatSubagentCard; online: boolean; updated: () => void
}) {
  const [fileCount, setFileCount] = useState(1)
  const [busy, setBusy] = useState(false)
  const [failure, setFailure] = useState('')
  const [message, setMessage] = useState('')
  const lock = useRef(false)
  const request = useRef<{ key: string; id: string } | null>(null)
  const history = card.reviewEvidence ?? []
  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (!online || lock.current || !card.taskId || !card.attemptId || card.executionStatus !== 'completed') return
    const form = event.currentTarget
    const data = new FormData(form)
    const text = (key: string) => String(data.get(key) ?? '').trim()
    const files = Array.from({ length: fileCount }, (_, i) => ({ path: text(`path${i}`), sha256: text(`sha${i}`).toLowerCase() }))
    const measuredValues = text('values').split('\n').map(line => line.trim()).filter(Boolean)
    const method = text('method'), decision = text('decision')
    const conclusion = text('conclusion') as WorkbenchReviewEvidenceInput['conclusion']
    setMessage(''); setFailure('')
    if (!method || !decision || !measuredValues.length || files.some(file => !file.path || !/^[a-f0-9]{64}$/.test(file.sha256))) {
      setFailure('请填写核对方法、文件路径与 SHA-256、实测值和决定'); return
    }
    if (measuredValues.length > 16 || measuredValues.some(value => value.length > 1024)) {
      setFailure('实测值最多 16 项，每项最长 1024 字符'); return
    }
    const resolvedUnverifiedItemIds = data.getAll('resolvedItem').map(String)
    if (resolvedUnverifiedItemIds.length > 64) { setFailure('每次补证最多关联 64 个历史项'); return }
    const evidence = { method, files, measuredValues, decision, ...(conclusion && { conclusion }),
      ...(resolvedUnverifiedItemIds.length && { resolvedUnverifiedItemIds }) }
    const key = JSON.stringify(evidence)
    if (request.current && request.current.key !== key && !history.some(entry => entry.requestId === request.current?.id)) {
      setFailure('上一请求结果未知，请用原内容重试或刷新证据历史'); return
    }
    if (request.current?.key !== key) request.current = { key, id: crypto.randomUUID() }
    lock.current = true; setBusy(true)
    try {
      const result = await workbench.api.dispatchAction(seatId, card.id, { action: 'reviewEvidence', taskId: card.taskId, attemptId: card.attemptId, requestId: request.current.id, ...evidence })
      if (result.taskId !== card.taskId || result.attemptId !== card.attemptId || result.reviewEvidence?.requestId !== request.current.id) throw new Error('未取得原任务的补证回执，请核对历史')
      setMessage('主审证据已追加至原任务'); request.current = null; form.reset(); setFileCount(1)
    } catch (error) {
      if (error instanceof ApiError && error.status >= 400 && error.status < 500) request.current = null
      setFailure(errorText(error))
    } finally { lock.current = false; setBusy(false); updated() }
  }
  return <section aria-label="主审补证" className="task-evidence">
    <details><summary>主审证据历史（{history.length}）</summary>
      {!history.length && <p>尚无主审补证记录</p>}
      <ol>{history.map(entry => <li key={entry.requestId}>
        <time dateTime={entry.createdAt}>{new Date(entry.createdAt).toLocaleString()}</time>
        <p>方法：{entry.method}</p><p>主审记录的实测值：{entry.measuredValues.join('；')}</p><p>决定：{entry.decision}</p>
        <p>本次主审显式关联：{entry.resolvedUnverifiedItemIds?.map(id => {
          const item = card.unverifiedHistory?.find(item => item.id === id)
          return item ? `${gapSourceLabels[item.source] ?? item.source}：${item.text}` : id
        }).join('；') || '无'}</p>
        <p>审核结论：{entry.conclusion ? labels[entry.conclusion] : '未作结论'}</p>
        <details><summary>文件指纹与记录标识</summary>
          {entry.files.map(file => <div key={file.path}><p>{file.path} · {labels[file.fingerprintStatus || 'unknown'] ?? file.fingerprintStatus}</p>
            <p>登记 SHA-256：<code>{file.sha256}</code></p><p>{card.fingerprintBasis === 'current' ? '本次核对' : '登记时核对'} SHA-256：<code>{file.currentSha256 || '未取得'}</code></p></div>)}
          <p>审核席位：{entry.reviewerSeatId} · 请求：{entry.requestId} · 任务：{entry.taskId} · 尝试：{entry.attemptId}</p>
        </details>
      </li>)}</ol>
    </details>
    {!card.nextAttemptId && card.seatId !== seatId && (!card.callerSeatId || card.callerSeatId === seatId) && card.executionStatus === 'completed' && card.taskId && card.attemptId && <details><summary>追加主审证据</summary>
      <form className="task-input-form" onSubmit={submit}><fieldset disabled={busy || !online}><legend>原任务、原尝试的主审补证</legend>
        <label>核对方法<input name="method" required maxLength={1024} /></label>
        {Array.from({ length: fileCount }, (_, i) => <fieldset key={i}><legend>证据文件 {i + 1}</legend>
          <label>任务内相对路径<input name={`path${i}`} maxLength={512} required /></label>
          <label>登记 SHA-256<input name={`sha${i}`} pattern="[0-9A-Fa-f]{64}" required /></label>
        </fieldset>)}
        <button type="button" disabled={fileCount >= 16} onClick={() => setFileCount(n => n + 1)}>添加证据文件</button>
        {fileCount > 1 && <button type="button" onClick={() => setFileCount(n => n - 1)}>移除最后一个文件</button>}
        <label>实测值（每行一项）<textarea name="values" required /></label>
        {!!card.unverifiedHistory?.length && <fieldset><legend>本次主审已解决的历史项（可选）</legend>
          {card.unverifiedHistory.map(item => <label key={item.id}><input type="checkbox" name="resolvedItem" value={item.id} />{gapSourceLabels[item.source] ?? item.source}：{item.text}</label>)}
        </fieldset>}
        <label>主审决定<textarea name="decision" required maxLength={1024} /></label>
        <label>审核结论<select name="conclusion" defaultValue=""><option value="">仅补证，不作新的审核结论</option>
          <option value="partial">部分通过</option><option value="rejected">未通过</option><option value="passed">通过</option></select></label>
        <button type="submit">提交主审证据</button>
      </fieldset><ErrorLine>{failure}</ErrorLine>{message && <p role="status">{message}</p>}</form>
    </details>}
  </section>
}
