// @vitest-environment jsdom
import { afterEach, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { TaskInspection } from './components/TaskInspection'
import { FormationProposalCard } from './components/FormationProposalCard'
import { DispatchActions } from './components/DispatchActions'
import { SingleTaskDispatch } from './components/SingleTaskDispatch'
import { createWorkbench } from './store/workbenchStore'
import { bootstrap, item, seat, timestamp } from './test/fixtures'
import { readTaskNotificationMode, writeTaskNotificationMode } from './lib/taskNotifications'
import type { WorkbenchSeatSubagentCard } from './types/workbench'

afterEach(cleanup)

it('keeps legacy model and completion separate from observed model and acceptance', () => {
  const card: WorkbenchSeatSubagentCard = { id: 'child', source: 'native', state: 'completed', title: '检查材质', agentName: '执行者',
    model: 'requested', stage: '', detail: '', updatedAt: timestamp, startedAt: timestamp }
  const { rerender } = render(<TaskInspection card={card} />)
  expect(screen.getByText(/实际模型：未知/)).toBeTruthy()
  expect(screen.getByText('执行：执行结束')).toBeTruthy()
  expect(screen.getByText('审核决定：未知')).toBeTruthy()
  rerender(<TaskInspection card={{ ...card, actualModel: 'observed', acceptanceStatus: 'partial', needsIntervention: true,
    blockerReason: '缺少截图', nextStep: '运行视觉检查' }} />)
  expect(screen.getByText('执行：执行结束')).toBeTruthy()
  expect(screen.getByText('审核决定：部分通过')).toBeTruthy()
  expect(screen.getByText(/需要介入：是 · 缺少截图/)).toBeTruthy()
  expect(screen.getByText(/实际模型：observed/)).toBeTruthy()
})

it('submits an edited reviewer model without replacing the executor or member constraints', async () => {
  const workbench = createWorkbench()
  workbench.store.setState(bootstrap)
  const resolve = vi.spyOn(workbench, 'resolveFormationProposal').mockResolvedValue({ accepted: true })
  const members = [{ role: 'executor' as const, task: '只读核对' }, { role: 'reviewer' as const, model: 'model-a', task: '视觉检查' }]
  render(<FormationProposalCard proposal={{ proposalId: 'p', objective: '验收', members }}
    item={item('', { status: 'pending' })} workbench={workbench} online />)
  fireEvent.change(screen.getByRole('combobox', { name: '审核请求模型' }), { target: { value: 'model-b' } })
  fireEvent.click(screen.getByRole('button', { name: '批准并启动编队' }))
  await waitFor(() => expect(resolve).toHaveBeenCalledWith(seat.id, 'p', { decision: 'approve', members: [members[0], { ...members[1], model: 'model-b' }] }))
})

it('persists the local seat notification filter', () => {
  writeTaskNotificationMode('blockedOnly')
  expect(readTaskNotificationMode()).toBe('blockedOnly')
  writeTaskNotificationMode('completionSummary')
  expect(readTaskNotificationMode()).toBe('completionSummary')
})

it('only reads the existing attempt when its execution result is unknown', async () => {
  const workbench = createWorkbench()
  const card: WorkbenchSeatSubagentCard = { id: 'dispatch:d', source: 'dispatch', state: 'attention', title: '核对', agentName: 'worker',
    stage: '', detail: '', executionStatus: 'unknown', taskId: 't', attemptId: 'a', dispatchId: 'd', updatedAt: timestamp, startedAt: timestamp }
  vi.spyOn(workbench.api, 'subagentContext').mockResolvedValue({ card, items: [], sourceLabel: '派发', updatedAt: timestamp })
  const mutate = vi.spyOn(workbench.api, 'dispatchAction')
  render(<DispatchActions workbench={workbench} seatId={seat.id} card={card} online updated={() => {}} />)
  fireEvent.click(screen.getByRole('button', { name: '只读核对原尝试' }))
  expect(await screen.findByText(/未重新派发/)).toBeTruthy()
  expect(mutate).not.toHaveBeenCalled()
  expect(screen.queryByRole('button', { name: /续办/ })).toBeNull()
})

it('submits the operator model with the first dispatch and complete task card', async () => {
  const workbench = createWorkbench()
  workbench.store.setState(bootstrap)
  const submit = vi.spyOn(workbench.api, 'dispatchTask').mockResolvedValue({ dispatchId: 'd', taskId: 't', status: 'running' })
  render(<SingleTaskDispatch workbench={workbench} seatId={seat.id} updated={() => {}} />)
  fireEvent.click(screen.getByText('派发单任务'))
  for (const label of ['任务目标','必要背景','可读范围','验收标准','停止条件']) fireEvent.change(screen.getByLabelText(label), {target: {value:label}})
  fireEvent.click(screen.getByRole('button', { name: /^执行模型/ }))
  fireEvent.click(within(screen.getByRole('listbox', { name: '执行模型' })).getByRole('option', { name: 'model-b' }))
  fireEvent.click(screen.getByRole('button', {name:'确认派发'}))
  await waitFor(() => expect(submit).toHaveBeenCalledWith(seat.id,expect.objectContaining({model:'model-b', requestId:expect.any(String), taskCard:expect.objectContaining({writeScope:'none'})})))
})
