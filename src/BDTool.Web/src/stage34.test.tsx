// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, it, vi } from 'vitest'
import { ReviewEvidence } from './components/ReviewEvidence'
import { DispatchActions } from './components/DispatchActions'
import { SingleTaskDispatch } from './components/SingleTaskDispatch'
import { TaskInspection } from './components/TaskInspection'
import { createApi } from './lib/api'
import { createWorkbench } from './store/workbenchStore'
import { bootstrap, seat, timestamp } from './test/fixtures'
import type { WorkbenchReviewEvidence, WorkbenchSeatSubagentCard } from './types/workbench'

afterEach(() => { cleanup(); vi.unstubAllGlobals() })

const card: WorkbenchSeatSubagentCard = {
  id: 'dispatch:abc', source: 'dispatch', state: 'completed', executionStatus: 'completed', acceptanceStatus: 'pending',
  reviewStatus: 'pending', evidenceStatus: 'none', taskId: 't', attemptId: 'a', callerSeatId: seat.id, nextResponsibleSeatId: seat.id,
  title: '核对单位', agentName: '执行者', stage: '', detail: '', startedAt: timestamp, updatedAt: timestamp,
  unverifiedItems: ['角色高度'],
}
const hash = 'a'.repeat(64)
const entry: WorkbenchReviewEvidence = {
  requestId: 'r', reviewerSeatId: seat.id, taskId: 't', attemptId: 'a', createdAt: timestamp,
  method: '解码 double', files: [{ path: 'assets/model.fbx', sha256: hash, currentSha256: hash, fingerprintStatus: 'match' }],
  measuredValues: ['UnitScaleFactor=2', 'OriginalUnitScaleFactor=3'], decision: '已取得两个字段值', conclusion: 'partial',
}

it('sends optional requirements inside the task card and leaves scopes intact after a capability rejection', async () => {
  const wb = createWorkbench()
  wb.store.setState(bootstrap)
  const dispatch = vi.spyOn(wb.api, 'dispatchTask').mockResolvedValueOnce({ errorCode: 'TASK_CAPABILITY_UNSUPPORTED', error: '能力不符' })
    .mockResolvedValueOnce({ dispatchId: 'd', status: 'failed', error: '文件范围无效' })
    .mockResolvedValueOnce({ dispatchId: 'd2', status: 'running' })
  render(<SingleTaskDispatch workbench={wb} seatId={seat.id} updated={() => {}} />)
  fireEvent.click(screen.getByText('派发单任务'))
  for (const label of ['任务目标', '必要背景', '验收标准', '停止条件']) fireEvent.change(screen.getByLabelText(label), { target: { value: label } })
  fireEvent.change(screen.getByLabelText('可读范围'), { target: { value: 'assets/model.fbx' } })
  const capabilities = screen.getByLabelText(/所需能力/)
  expect(screen.getByLabelText('可读范围').tagName).toBe('TEXTAREA')
  expect(screen.getByLabelText('可写范围').tagName).toBe('TEXTAREA')
  fireEvent.change(capabilities, { target: { value: 'fbx.global-settings.units\nunknown' } })
  fireEvent.click(screen.getByRole('button', { name: '确认派发' }))
  expect(await screen.findByText(/替代方案：/)).toBeTruthy()
  expect(dispatch.mock.calls[0][1].taskCard).toMatchObject({ requiredCapabilities: ['fbx.global-settings.units', 'unknown'], readScope: 'assets/model.fbx', writeScope: 'none' })
  expect(dispatch).toHaveBeenCalledTimes(1)
  fireEvent.change(capabilities, { target: { value: '' } })
  fireEvent.change(screen.getByLabelText('可读范围'), { target: { value: 'assets/model.fbx\nassets/other.fbx' } })
  fireEvent.click(screen.getByRole('button', { name: '确认派发' }))
  await waitFor(() => expect(dispatch).toHaveBeenCalledTimes(2))
  expect(dispatch.mock.calls[1][1].taskCard).not.toHaveProperty('requiredCapabilities')
  expect(dispatch.mock.calls[1][1].taskCard).toMatchObject({ readScope: 'assets/model.fbx\nassets/other.fbx', writeScope: 'none' })
  expect(await screen.findByText('文件范围无效')).toBeTruthy()
  expect(screen.queryByText(/派发回执/)).toBeNull()
  fireEvent.change(capabilities, { target: { value: 'fbx.global-settings.units' } })
  fireEvent.click(screen.getByRole('button', { name: '确认派发' }))
  expect(await screen.findByText(/派发回执：running/)).toBeTruthy()
})

it('requires a current recheck for a recorded match and preserves formal rejection over supplemental findings', () => {
  const snapshot = { ...card, reviewEvidence: [entry], evidenceStatus: 'match', fingerprintBasis: 'recorded', reviewStatus: 'passed', nextResponsibleSeatId: null }
  const { rerender } = render(<TaskInspection card={snapshot} />)
  expect(screen.getByText('机器文件指纹：指纹匹配（列表登记快照，打开详情重验）')).toBeTruthy()
  expect(screen.getByText('下一责任人：主审（打开详情重验）')).toBeTruthy()
  expect(screen.queryByText(/无需跟进/)).toBeNull()
  rerender(<TaskInspection card={{ ...snapshot, fingerprintBasis: 'current', acceptanceStatus: 'rejected' }} />)
  expect(screen.getByText('结论：审核未通过')).toBeTruthy()
  expect(screen.getByText('审核决定：未通过')).toBeTruthy()
  expect(screen.queryByText(/无需跟进/)).toBeNull()
})

it('keeps the structured executor conclusion separate from pending and reviewed decisions without guessing from previews', () => {
  const report = '仅取得文件指纹，尚未取得单位字段。'
  const preview = '{"conclusion":"截断的原执行报告…'
  const { rerender } = render(<TaskInspection card={{ ...card, executorConclusion: report, outputPreview: preview }} />)
  expect(screen.getByText(`执行者自述：${report}`)).toBeTruthy()
  expect(screen.getByText('结论：执行已结束，尚无通过的审核结论')).toBeTruthy()
  expect(screen.getByText('审核决定：待验证')).toBeTruthy()
  rerender(<TaskInspection card={{ ...card, executorConclusion: report, reviewEvidence: [entry], reviewStatus: 'partial', fingerprintBasis: 'current', evidenceStatus: 'match' }} />)
  expect(screen.getByText(`执行者自述：${report}`)).toBeTruthy()
  expect(screen.getByText(`结论：主审决定：${entry.decision}`)).toBeTruthy()
  expect(screen.getByText('审核决定：部分通过')).toBeTruthy()
  rerender(<TaskInspection card={{ ...card, outputPreview: preview, progressNow: preview }} />)
  expect(screen.queryByText(/执行者自述|截断的原执行报告/)).toBeNull()
})

it('projects the reported review and fingerprint state independently and keeps hashes in closed details', () => {
  const wb = createWorkbench()
  const reviewed = { ...card, evidenceStatus: 'changed', reviewStatus: 'passed', reviewEvidence: [entry] }
  render(<><TaskInspection card={reviewed} /><ReviewEvidence workbench={wb} card={reviewed} seatId={seat.id} online updated={() => {}} /></>)
  expect(screen.getByText('结论：主审证据待复核')).toBeTruthy()
  expect(screen.getByText('未验证项：角色高度')).toBeTruthy()
  expect(screen.getByText(`下一责任人：原派发席位（主审） · ${seat.id}`)).toBeTruthy()
  expect(screen.getByText('审核决定：通过')).toBeTruthy()
  expect(screen.getByText('机器文件指纹：指纹已变化，需复核')).toBeTruthy()
  expect(screen.getByText('主审证据历史（1）').closest('details')?.open).toBe(false)
  expect(screen.getByText('方法：解码 double')).toBeTruthy()
  expect(screen.getByText('主审记录的实测值：UnitScaleFactor=2；OriginalUnitScaleFactor=3')).toBeTruthy()
  expect(screen.getAllByText(hash)[0].closest('details')?.open).toBe(false)
})

it.each([false, true])('posts optional explicit links (%s) and reuses the same key after an interrupted receipt', async link => {
  const wb = createWorkbench(createApi('token'))
  const fetch = vi.fn<typeof globalThis.fetch>().mockRejectedValueOnce(new TypeError('连接中断')).mockImplementation(async (_, options) => {
    const { requestId } = JSON.parse(String(options?.body))
    return Response.json({ taskId: 't', attemptId: 'a', reviewEvidence: { ...entry, requestId } })
  })
  vi.stubGlobal('fetch', fetch)
  const history = [{ id: hash, source: 'executorReport', text: '单位字段', status: 'open', reviewRequestIds: [] }]
  render(<ReviewEvidence workbench={wb} card={{ ...card, unverifiedHistory: history }} seatId={seat.id} online updated={() => {}} />)
  fireEvent.click(screen.getByText('追加主审证据'))
  if (link) fireEvent.click(screen.getByRole('checkbox', { name: '执行报告：单位字段' }))
  for (const [label, value] of [['核对方法', entry.method], ['任务内相对路径', entry.files[0].path], ['登记 SHA-256', hash],
    ['实测值（每行一项）', entry.measuredValues.join('\n')], ['主审决定', entry.decision], ['审核结论', 'partial']]) {
    fireEvent.change(screen.getByLabelText(label), { target: { value } })
  }
  const submit = screen.getByRole('button', { name: '提交主审证据' })
  fireEvent.click(submit)
  expect(await screen.findByText('连接中断')).toBeTruthy()
  fireEvent.click(submit)
  expect(await screen.findByText('主审证据已追加至原任务')).toBeTruthy()
  const [url, options] = fetch.mock.calls[0]
  expect(url).toBe(`/api/v1/seats/${seat.id}/subagents/dispatch%3Aabc/messages`)
  expect(options?.method).toBe('POST')
  expect(JSON.parse(String(options?.body))).toEqual({ action: 'reviewEvidence', taskId: 't', attemptId: 'a', requestId: expect.any(String),
    ...(link && { resolvedUnverifiedItemIds: [hash] }),
    method: entry.method, files: [{ path: entry.files[0].path, sha256: hash }], measuredValues: entry.measuredValues, decision: entry.decision, conclusion: 'partial' })
  expect(fetch.mock.calls[1][1]?.body).toBe(options?.body)
})

it('distinguishes a recorded link from its current recheck and preserves an unrelated scale gap', () => {
  const wb = createWorkbench()
  const unit = { id: hash, source: 'executorReport', text: '单位字段', status: 'linked', reviewRequestIds: [entry.requestId] }
  const scale = { id: 'b'.repeat(64), source: 'executorProgress', text: '角色高度', status: 'open', reviewRequestIds: [] }
  const snapshot = { ...card, acceptanceMode: 'independent', fingerprintBasis: 'recorded', evidenceStatus: 'match',
    acceptanceReason: '独立任务仅有记录时的证据快照。', nextAction: '打开详情复核当前文件指纹。', nextResponsibleSeatId: 'reviewer-42',
    unverifiedHistory: [unit, scale], reviewEvidence: [{ ...entry, resolvedUnverifiedItemIds: [hash] }] }
  const { rerender } = render(<TaskInspection card={snapshot} />)
  expect(screen.getByText('执行报告：单位字段 · 主审已关联，打开详情重验')).toBeTruthy()
  expect(screen.getByText(`验收依据：${snapshot.acceptanceReason}`)).toBeTruthy()
  expect(screen.getByText(`下一步：${snapshot.nextAction}`)).toBeTruthy()
  expect(screen.getByText(/下一责任人：.*reviewer-42/)).toBeTruthy()
  for (const [status, label] of [['resolved', '主审已解决'], ['stale', '关联证据需复核']]) {
    const current = { ...snapshot, fingerprintBasis: 'current', evidenceStatus: status === 'stale' ? 'changed' : 'match', unverifiedHistory: [{ ...unit, status }, scale] }
    rerender(<><TaskInspection card={current} /><ReviewEvidence workbench={wb} seatId={seat.id} online card={current} updated={() => {}} /></>)
    expect(screen.getByText(`执行报告：单位字段 · ${label}`)).toBeTruthy()
    expect(screen.getByText('执行进展：角色高度 · 仍未验证')).toBeTruthy()
    expect(screen.getByText('本次主审显式关联：执行报告：单位字段')).toBeTruthy()
  }
})

it('keeps a prior final approval distinct from a passing remeasurement of replacement content', () => {
  render(<TaskInspection card={{ ...card, acceptanceMode: 'independent', acceptanceStatus: 'passed', reviewStatus: 'passed',
    currentAcceptanceStatus: 'pending', finalAcceptanceCurrent: false, evidenceStatus: 'match', fingerprintBasis: 'current',
    reviewEvidence: [{ ...entry, conclusion: 'passed', decision: '已核对版本 B 的字段' }] }} />)
  expect(screen.getByText('历史最终验收记录：通过')).toBeTruthy()
  expect(screen.getByText('最近主审补证：通过 · 已核对版本 B 的字段')).toBeTruthy()
  expect(screen.getByText('结论：当前最终验收待定')).toBeTruthy()
  expect(screen.queryByText('结论：审核通过')).toBeNull()
})

it('records an independent review and returns newly discovered gaps even without a worker-reported gap', async () => {
  const wb = createWorkbench()
  const act = vi.spyOn(wb.api, 'dispatchAction').mockRejectedValueOnce(new TypeError('验收回执中断')).mockImplementation(async (_seat, _id, action) => ({
    taskId: 't', attemptId: 'a', requestId: action.action === 'review' ? action.requestId : undefined,
  }))
  const current = { ...card, acceptanceMode: 'independent', reviewRevision: 'revision-1', unverifiedItems: [], unverifiedHistory: [] }
  const actions = (value: WorkbenchSeatSubagentCard) => <DispatchActions workbench={wb} seatId={seat.id} card={value} online updated={() => {}} />
  const { rerender } = render(actions(current))
  fireEvent.click(screen.getByText('登记轻量任务验收'))
  fireEvent.change(screen.getByLabelText('检查结果（每行一项）'), { target: { value: ' 读取单位字段\n检查导出设置 ' } })
  fireEvent.click(screen.getByText('提交轻量验收'))
  await screen.findByText('验收回执中断')
  rerender(actions({ ...current, reviewRevision: 'revision-2' }))
  fireEvent.click(screen.getByText('以原请求重试验收'))
  await screen.findByText('轻量任务验收已登记')
  expect(act.mock.calls[0]).toEqual(act.mock.calls[1])
  expect(act).toHaveBeenCalledWith(seat.id, card.id, { action: 'review', attemptId: 'a', taskId: 't', requestId: expect.any(String), expectedReviewRevision: 'revision-1', acceptanceStatus: 'partial', checkResults: ['读取单位字段', '检查导出设置'], unverifiedItems: [] })
  rerender(actions({ ...current, acceptanceStatus: 'rejected', canResume: false }))
  expect(screen.queryByText('按现有约束或退回缺项续办')).toBeNull()
  fireEvent.change(screen.getByLabelText('主审发现的具体缺口（每行一项）'), { target: { value: ' 身高实测 0.18m，要求 1.8m ' } })
  fireEvent.click(screen.getByText('退回所列缺口'))
  await screen.findByText('已退回本次尝试，缺口已登记')
  expect(act).toHaveBeenCalledWith(seat.id, card.id, { action: 'return', attemptId: 'a', taskId: 't', missingItems: ['身高实测 0.18m，要求 1.8m'] })
  rerender(actions({ ...current, acceptanceStatus: 'rejected', canResume: true }))
  expect(screen.getByText('按现有约束或退回缺项续办')).toBeTruthy()
  expect(screen.queryByText('退回所列缺口')).toBeNull()
  const formation = { ...current, acceptanceMode: 'formation', formationId: 'f' }
  rerender(<><TaskInspection card={formation} />{actions(formation)}</>)
  expect(screen.getByText('验收方式：编队正式审核（轻量验收不适用）')).toBeTruthy()
  expect(screen.queryByText('提交轻量验收')).toBeNull()
  const old = { ...current, nextAttemptId: 'a2' }
  rerender(<>{actions(old)}<ReviewEvidence workbench={wb} seatId={seat.id} card={old} online updated={() => {}} /></>)
  expect(screen.getByText('只读核对原尝试')).toBeTruthy()
  for (const label of ['提交轻量验收', '退回所列缺口', '追加主审证据', '按现有约束或退回缺项续办']) expect(screen.queryByText(label)).toBeNull()
})
