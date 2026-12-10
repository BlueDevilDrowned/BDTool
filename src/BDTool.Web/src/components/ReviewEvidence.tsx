import type { WorkbenchSeatSubagentCard } from '../types/workbench'
import { gapSourceLabels, taskStatusLabels } from './TaskInspection'

export function ReviewEvidence({ card }: { card: WorkbenchSeatSubagentCard }) {
  const history = card.reviewEvidence ?? []
  return <details className="task-evidence"><summary>主审证据历史（{history.length}）</summary>
    {!history.length && <p className="muted">尚无主审补证记录</p>}
    <ol>{history.map(entry => <li key={entry.requestId}>
      <time dateTime={entry.createdAt}>{new Date(entry.createdAt).toLocaleString()}</time>
      <p>方法：{entry.method}</p>
      <p>主审记录的实测值：{entry.measuredValues.join('；')}</p>
      <p>决定：{entry.decision}</p>
      <p>审核结论：{entry.conclusion ? taskStatusLabels[entry.conclusion] : '未作结论'}</p>
      {!!entry.resolvedUnverifiedItemIds?.length && <details><summary>关联记录（{entry.resolvedUnverifiedItemIds.length}）</summary><p>本次主审显式关联：{entry.resolvedUnverifiedItemIds.map(id => {
        const item = card.unverifiedHistory?.find(item => item.id === id)
        return item ? `${gapSourceLabels[item.source] ?? item.source}：${item.text}` : '历史项（无详情）'
      }).join('；')}</p></details>}
      <details><summary>文件指纹（{entry.files.length}）</summary>
        {entry.files.map(file => <div key={file.path}><p>{file.path} · {taskStatusLabels[file.fingerprintStatus || 'unknown'] ?? file.fingerprintStatus}</p>
          <p>登记 SHA-256：<code>{file.sha256}</code></p><p>{card.fingerprintBasis === 'current' ? '本次核对' : '登记时核对'} SHA-256：<code>{file.currentSha256 || '未取得'}</code></p></div>)}
        <p>审核席位：{entry.reviewerSeatId}</p>
      </details>
    </li>)}</ol>
  </details>
}
