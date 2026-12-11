import type { WorkbenchSeatSubagentCard } from '../types/workbench'
import { isContentLayerEmpty, ShortIdBadge, ThreeLayerFaultCard } from './HandoffDiagnostics'

export const gapSourceLabels: Record<string, string> = {
  executorProgress: '执行进展', executorReport: '执行报告', review: '轻量验收', formationSubmission: '编队提交', formationVerification: '编队复核',
}
const gapStatusLabels: Record<string, string> = {
  open: '仍未验证', linked: '主审已关联，打开详情重验', resolved: '主审已解决', stale: '关联证据需复核',
}

export const taskStatusLabels: Record<string, string> = {
  running: '执行中', blocked: '受阻', waitingEnvironment: '等环境', waitingReview: '等审核',
  completed: '执行结束', failed: '失败', cancelled: '已取消', unknown: '未知', attention: '待核对', idle: '空闲',
  pending: '待验证', partial: '部分通过', passed: '通过', rejected: '未通过',
  match: '指纹匹配', changed: '指纹已变化，需复核', none: '暂无主审补证',
}

type HistoryItem = NonNullable<WorkbenchSeatSubagentCard['unverifiedHistory']>[number]

export function isOpenGap(item: HistoryItem) {
  return item.status === 'open' || item.status === 'stale'
}

function GapHistory({ items }: { items: HistoryItem[] }) {
  const outstanding = items.filter(isOpenGap)
  const records = items.filter(item => !isOpenGap(item))
  const row = (item: HistoryItem) => <small className="subagent-action" key={item.id}>{gapSourceLabels[item.source] ?? item.source}：{item.text} · {gapStatusLabels[item.status] ?? item.status}</small>
  return <>
    {outstanding.length > 0 && <small className="subagent-action">开放未验证项：{outstanding.length} 项</small>}
    {outstanding.map(row)}
    {records.length > 0 && <details><summary>已解决及关联登记快照（{records.length}）</summary>{records.map(row)}</details>}
  </>
}

export function TaskInspection({ card, compact = false }: { card: WorkbenchSeatSubagentCard; compact?: boolean }) {
  const labels = taskStatusLabels
  const execution = card.executionStatus || card.state
  const contentNoOutput = isContentLayerEmpty(card.contentLayer) || card.contentEmpty === true
  const acceptance = card.reviewStatus ?? card.acceptanceStatus
  const currentFinal = card.currentAcceptanceStatus ?? (card.finalAcceptanceCurrent == null ? null : card.finalAcceptanceCurrent ? 'passed' : 'pending')
  const executor = (card.source === 'formation' ? card.title : card.agentName) || '未知'
  const latest = card.reviewEvidence?.at(-1)
  const formation = card.acceptanceMode === 'formation' || !!card.formationId || card.source === 'formation'
  const needsRecheck = card.evidenceStatus === 'changed' || card.evidenceStatus === 'unknown'
  const recordedOnly = card.fingerprintBasis === 'recorded' && card.evidenceStatus !== 'none'
  const rejected = card.acceptanceStatus === 'rejected' || acceptance === 'rejected'
  let conclusion = execution === 'completed' ? '执行已结束，尚无通过的审核结论' : labels[execution] ?? execution
  if (acceptance && acceptance !== 'pending') conclusion = `审核${labels[acceptance] ?? acceptance}`
  if (latest?.decision && !card.acceptanceMode && !formation) conclusion = `主审决定：${latest.decision}`
  if (needsRecheck) conclusion = '主审证据待复核'
  if (rejected) conclusion = '审核未通过'
  if (currentFinal) conclusion = currentFinal === 'pending' ? '当前最终验收待定' : `当前最终验收${labels[currentFinal] ?? currentFinal}`
  if (recordedOnly && !needsRecheck && !rejected && card.acceptanceStatus === 'passed' && acceptance === 'passed') conclusion = '最终验收记录快照：通过（打开详情重验）'
  if (execution === 'failed') conclusion = `执行失败，未完成交付；${card.nextAttemptId ? '已由新尝试接手' : '等待处理'}`
  if (contentNoOutput) conclusion = `内容层无产出，未完成交付；${card.nextAttemptId ? '已由新尝试接手' : '等待核对或人工恢复'}`
  let nextOwnerLabel = '待明确'
  let nextOwnerId: string | null | undefined = null
  if (card.nextAttemptId) {
    nextOwnerLabel = '新尝试'
    nextOwnerId = card.nextAttemptId
  } else if (card.nextResponsibleSeatId) {
    if (card.nextResponsibleSeatId === card.seatId) nextOwnerLabel = executor
    else if (card.nextResponsibleSeatId === card.callerSeatId) nextOwnerLabel = formation ? '原派发席位' : '原派发席位（主审）'
    else nextOwnerLabel = '指定席位'
    nextOwnerId = card.nextResponsibleSeatId
  } else if (execution === 'failed') nextOwnerLabel = '待明确'
  else if (contentNoOutput) nextOwnerLabel = '主审（核对内容层产出）'
  else if (!card.acceptanceMode && recordedOnly) nextOwnerLabel = '主审（打开详情重验）'
  else if (card.unverifiedHistory?.some(isOpenGap)) nextOwnerLabel = '主审（核对开放项）'
  else if (card.finalAcceptanceCurrent === true || (!card.acceptanceMode && card.reviewStatus === 'passed' && !needsRecheck && !rejected)) nextOwnerLabel = '无需跟进'
  const evidence = card.evidenceStatus ? labels[card.evidenceStatus] ?? card.evidenceStatus : `${card.evidenceRefs?.length ?? 0} 条证据引用`
  const intervene = card.nextAttemptId ? false : card.needsIntervention ?? (card.state === 'attention' || (card.attentionCount ?? 0) > 0 ? true : contentNoOutput ? true : undefined)
  if (compact) return <>
    <small className="subagent-action task-conclusion truncate" title={conclusion}>结论：{conclusion}</small>
    {!!card.unverifiedHistory?.some(isOpenGap) && <small className="subagent-action truncate">开放未验证项：{card.unverifiedHistory.filter(isOpenGap).map(item => item.text).join('；')}</small>}
    {intervene && <small className="subagent-action truncate" title={card.blockerReason || undefined}>待介入{card.blockerReason && `：${card.blockerReason}`}</small>}
    {!intervene && card.source !== 'dispatch' && card.progressNow && <small className="subagent-action truncate" title={card.progressNow}>{card.progressNow}</small>}
  </>
  return <>
    <small className="subagent-action task-conclusion">结论：{conclusion}</small>
    <small className="subagent-action">下一责任人：{nextOwnerLabel}{nextOwnerId ? <> · <ShortIdBadge value={nextOwnerId} /></> : null}</small>
    <small className="subagent-action">需要介入：{intervene == null ? '未知' : intervene ? '是' : '否'}{card.blockerReason && ` · ${card.blockerReason}`}</small>
    <small className="subagent-action">下一步：{card.nextAction || card.nextStep || (nextOwnerLabel === '无需跟进' ? '无需操作' : '未上报')}</small>
    <ThreeLayerFaultCard httpLayer={card.httpLayer} streamLayer={card.streamLayer} contentLayer={card.contentLayer} />
    {card.unverifiedHistory && <GapHistory items={card.unverifiedHistory} />}
    <details><summary>执行与验收详情</summary>
    {(card.source === 'dispatch' || formation) && <small className="subagent-action">验收方式：{formation ? '编队正式审核（轻量验收不适用）' : '独立轻量任务验收（编队正式审核不适用）'}</small>}
    {card.acceptanceMode && <small className="subagent-action">历史最终验收记录：{card.acceptanceStatus === 'pending' ? '尚无最终决定' : labels[card.acceptanceStatus ?? 'unknown'] ?? card.acceptanceStatus}</small>}
    {card.reviewRevision && <small className="subagent-action">审核版本：<ShortIdBadge value={card.reviewRevision} /></small>}
    {card.acceptanceReason && <small className="subagent-action">验收依据：{card.acceptanceReason}</small>}
    {card.executorConclusion?.trim() && <small className="subagent-action">执行者自述：{card.executorConclusion}</small>}
    {!card.unverifiedHistory && <small className="subagent-action">未验证项：{card.unverifiedItems?.join('；') || (card.unverifiedItems ? '未列出' : '未上报')}</small>}
    {card.source !== 'dispatch' && card.progressNow && <small className="subagent-action">进展：<span>{card.progressNow}</span></small>}
    <small className="subagent-action">执行：{contentNoOutput ? '内容层无产出（未完成）' : (labels[execution] ?? execution)}</small>
    <small className="subagent-action">{card.evidenceStatus ? '机器文件指纹' : '证据'}：{evidence}{recordedOnly && '（列表登记快照，打开详情重验）'}{latest && card.fingerprintBasis === 'current' && '（当前重验）'}</small>
    {latest && <small className="subagent-action">主审字段复测：{latest.measuredValues.join('；')}</small>}
    {latest && card.acceptanceMode && <small className="subagent-action">最近主审补证：{latest.conclusion ? labels[latest.conclusion] : '未作结论'} · {latest.decision}</small>}
    {!card.acceptanceMode && <small className="subagent-action">审核决定：{rejected ? labels.rejected : acceptance ? labels[acceptance] ?? acceptance : '未知'}</small>}
    <small className="subagent-action">执行负责人：{executor} · 实际模型：{card.actualModel || '未知'}</small>
    </details>
  </>
}
