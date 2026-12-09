import type { WorkbenchSeatSubagentCard } from '../types/workbench'

const labels: Record<string, string> = {
  running: '执行中', blocked: '受阻', waitingEnvironment: '等环境', waitingReview: '等审核',
  completed: '执行结束', failed: '失败', cancelled: '已取消', unknown: '未知', attention: '待核对', idle: '空闲',
  pending: '待验证', partial: '部分通过', passed: '通过', rejected: '未通过',
}

export function TaskInspection({ card }: { card: WorkbenchSeatSubagentCard }) {
  const execution = card.executionStatus || card.state
  const acceptance = card.acceptanceStatus
  const intervene = card.needsIntervention ?? (card.state === 'attention' || (card.attentionCount ?? 0) > 0 ? true : undefined)
  return <>
    <small className="subagent-action">负责人：{(card.source === 'formation' ? card.title : card.agentName) || '未知'} · 实际模型：{card.actualModel || '未知'}</small>
    <small className="subagent-action">执行：{labels[execution] ?? execution} · 验收：{acceptance ? labels[acceptance] ?? acceptance : '未知'}</small>
    <small className="subagent-action">需要介入：{intervene == null ? '未知' : intervene ? '是' : '否'}{card.blockerReason && ` · ${card.blockerReason}`}</small>
    <small className="subagent-action">进展：<span>{card.progressNow || '未上报'}</span> · 下一步：{card.nextStep || '未上报'}</small>
  </>
}
