import { useRef, useState } from 'react'
import { Network } from 'lucide-react'
import type { WorkbenchFormationProposal, WorkbenchFormationRole, WorkbenchTranscriptItem } from '../types/workbench'
import { errorText } from '../lib/api'
import type { Workbench } from '../store/workbenchStore'
import { AgentMark, ErrorLine } from './ui'

const roleLabels: Record<WorkbenchFormationRole, string> = {
  coordinator: '统筹',
  executor: '执行',
  reviewer: '审核',
  outsider: '外部顾问',
  learner: '学习者',
}

export function FormationProposalCard({
  proposal,
  item,
  workbench,
  online,
}: {
  proposal: WorkbenchFormationProposal
  item: WorkbenchTranscriptItem
  workbench?: Workbench
  online: boolean
}) {
  const [submitting, setSubmitting] = useState<'approve' | 'reject' | null>(null)
  const [localDecision, setLocalDecision] = useState<'approve' | 'reject' | null>(null)
  const [error, setError] = useState('')
  const lockRef = useRef(false)

  const resolvedDecision = proposal.decision ?? localDecision
  const isResolved = !!proposal.resolved || !!resolvedDecision || item.status !== 'pending'
  const statusLabel = resolvedDecision === 'approve'
    ? '已批准启动'
    : resolvedDecision === 'reject'
      ? '已拒绝，单兵继续'
      : isResolved
        ? '已处理'
        : '待确认'

  async function decide(decision: 'approve' | 'reject') {
    if (!workbench || !online || isResolved || lockRef.current) return
    lockRef.current = true
    setSubmitting(decision)
    setError('')
    try {
      if (typeof workbench.resolveFormationProposal === 'function') {
        await workbench.resolveFormationProposal(item.seatId, proposal.proposalId, { decision })
      } else if (typeof workbench.api?.resolveFormationProposal === 'function') {
        await workbench.api.resolveFormationProposal(item.seatId, proposal.proposalId, { decision })
      }
      setLocalDecision(decision)
    } catch (failure) {
      setError(errorText(failure))
    } finally {
      lockRef.current = false
      setSubmitting(null)
    }
  }

  return (
    <article
      className={`approval-card formation-proposal-card ${!isResolved ? 'approval-pending' : ''}`}
      aria-label="AI 编队提议"
    >
      <div className="approval-title">
        <Network size={17} />
        <strong>AI 建议组建协作编队</strong>
        <span>{statusLabel}</span>
      </div>
      <div className="formation-proposal-body">
        <p className="formation-proposal-objective"><strong>任务目标：</strong>{proposal.objective}</p>
        {proposal.rationale && <p className="formation-proposal-rationale">{proposal.rationale}</p>}
        {(proposal.preset || proposal.maxParallel) && (
          <div className="formation-proposal-meta">
            {proposal.preset && <span className="bdtool-badge">编队预设：{proposal.preset}</span>}
            {proposal.maxParallel && <span className="bdtool-badge">并发上限：{proposal.maxParallel}</span>}
          </div>
        )}
        {!!proposal.members?.length && (
          <ul className="formation-proposal-members">
            {proposal.members.map((member, index) => (
              <li key={`${member.role}-${member.displayName ?? index}`}>
                <AgentMark provider={member.provider} name={member.displayName || roleLabels[member.role] || member.role} />
                <span className="bdtool-badge">{roleLabels[member.role] ?? member.role}</span>
                <strong>{member.displayName || member.instanceId || roleLabels[member.role]}</strong>
                {member.model && <code className="mono">{member.model}</code>}
                {member.task && <small className="truncate">{member.task}</small>}
              </li>
            ))}
          </ul>
        )}
      </div>
      {!isResolved && workbench && (
        <div className="approval-actions">
          <button
            type="button"
            className="primary-button"
            disabled={!online || !!submitting}
            onClick={() => void decide('approve')}
          >
            {submitting === 'approve' ? '正在启动编队…' : '批准并启动编队'}
          </button>
          <button
            type="button"
            className="secondary-button"
            disabled={!online || !!submitting}
            onClick={() => void decide('reject')}
          >
            {submitting === 'reject' ? '处理中…' : '拒绝，单兵继续'}
          </button>
        </div>
      )}
      <ErrorLine>{error}</ErrorLine>
    </article>
  )
}
