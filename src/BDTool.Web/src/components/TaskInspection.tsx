import type { WorkbenchSeatSubagentCard } from '../types/workbench'

export const taskStatusLabels: Record<string, string> = {
  running: '执行中', blocked: '受阻', waitingEnvironment: '等环境', waitingReview: '等审核',
  completed: '执行结束', failed: '失败', cancelled: '已取消', unknown: '未知', attention: '待核对', idle: '空闲',
  pending: '待验证', partial: '部分通过', passed: '通过', rejected: '未通过',
  match: '指纹匹配', changed: '指纹已变化，需复核', none: '暂无主审补证',
}

export function TaskInspection({ card }: { card: WorkbenchSeatSubagentCard }) {
  const labels = taskStatusLabels
  const execution = card.executionStatus || card.state
  const acceptance = card.reviewStatus ?? card.acceptanceStatus
  const executor = (card.source === 'formation' ? card.title : card.agentName) || '未知'
  const latest = card.reviewEvidence?.at(-1)
  const needsRecheck = card.evidenceStatus === 'changed' || card.evidenceStatus === 'unknown'
  const recordedOnly = card.fingerprintBasis === 'recorded' && card.evidenceStatus !== 'none'
  const rejected = card.acceptanceStatus === 'rejected' || acceptance === 'rejected'
  let conclusion = execution === 'completed' ? '执行已结束，尚无通过的审核结论' : labels[execution] ?? execution
  if (acceptance && acceptance !== 'pending') conclusion = `审核${labels[acceptance] ?? acceptance}`
  if (latest?.decision) conclusion = `主审决定：${latest.decision}`
  if (needsRecheck) conclusion = '主审证据待复核'
  if (rejected) conclusion = '审核未通过'
  let nextOwner = '待明确'
  if (card.nextResponsibleSeatId) {
    if (card.nextResponsibleSeatId === card.seatId) nextOwner = executor
    else if (card.nextResponsibleSeatId === card.callerSeatId) nextOwner = '原派发席位（主审）'
    else nextOwner = '指定席位（见任务记录）'
  } else if (recordedOnly) nextOwner = '主审（打开详情重验）'
  else if (card.reviewStatus === 'passed' && !needsRecheck && !rejected) nextOwner = '无需跟进'
  const evidence = card.evidenceStatus ? labels[card.evidenceStatus] ?? card.evidenceStatus : `${card.evidenceRefs?.length ?? 0} 条证据引用`
  const intervene = card.needsIntervention ?? (card.state === 'attention' || (card.attentionCount ?? 0) > 0 ? true : undefined)
  return <>
    <small className="subagent-action task-conclusion">结论：{conclusion}</small>
    {card.executorConclusion?.trim() && <small className="subagent-action">执行者自述：{card.executorConclusion}</small>}
    <small className="subagent-action">未验证项：{card.unverifiedItems?.join('；') || (card.unverifiedItems ? '未列出' : '未上报')}</small>
    <small className="subagent-action">下一责任人：{nextOwner}</small>
    {card.source !== 'dispatch' && card.progressNow && <small className="subagent-action">进展：<span>{card.progressNow}</span></small>}
    <small className="subagent-action">执行：{labels[execution] ?? execution}</small>
    <small className="subagent-action">证据：{recordedOnly && '登记时'}{evidence}{recordedOnly && '，打开详情重验'}{latest && card.fingerprintBasis === 'current' && '（本次核对）'}</small>
    <small className="subagent-action">审核决定：{rejected ? labels.rejected : acceptance ? labels[acceptance] ?? acceptance : '未知'}</small>
    <small className="subagent-action">执行负责人：{executor} · 实际模型：{card.actualModel || '未知'}</small>
    <small className="subagent-action">需要介入：{intervene == null ? '未知' : intervene ? '是' : '否'}{card.blockerReason && ` · ${card.blockerReason}`}</small>
    <small className="subagent-action">下一步：{card.nextStep || '未上报'}</small>
  </>
}
