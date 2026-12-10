// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, it, vi } from 'vitest'
import { ReviewEvidence } from './components/ReviewEvidence'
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
  expect(screen.getByText('证据：登记时指纹匹配，打开详情重验')).toBeTruthy()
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
  expect(screen.getByText('下一责任人：原派发席位（主审）')).toBeTruthy()
  expect(screen.getByText('审核决定：通过')).toBeTruthy()
  expect(screen.getByText('证据：指纹已变化，需复核')).toBeTruthy()
  expect(screen.getByText('主审证据历史（1）').closest('details')?.open).toBe(false)
  expect(screen.getByText('方法：解码 double')).toBeTruthy()
  expect(screen.getByText('实测值：UnitScaleFactor=2；OriginalUnitScaleFactor=3')).toBeTruthy()
  expect(screen.getAllByText(hash)[0].closest('details')?.open).toBe(false)
})

it('posts evidence to the original attempt and reuses the same key after an interrupted receipt', async () => {
  const wb = createWorkbench(createApi('token'))
  const fetch = vi.fn<typeof globalThis.fetch>().mockRejectedValueOnce(new TypeError('连接中断')).mockImplementation(async (_, options) => {
    const { requestId } = JSON.parse(String(options?.body))
    return Response.json({ taskId: 't', attemptId: 'a', reviewEvidence: { ...entry, requestId } })
  })
  vi.stubGlobal('fetch', fetch)
  render(<ReviewEvidence workbench={wb} card={card} seatId={seat.id} online updated={() => {}} />)
  fireEvent.click(screen.getByText('追加主审证据'))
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
    method: entry.method, files: [{ path: entry.files[0].path, sha256: hash }], measuredValues: entry.measuredValues, decision: entry.decision, conclusion: 'partial' })
  expect(fetch.mock.calls[1][1]?.body).toBe(options?.body)
})
