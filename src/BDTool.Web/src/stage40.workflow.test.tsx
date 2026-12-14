// @vitest-environment jsdom
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterAll, afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { App } from './App'
import { ConversationWorkers } from './components/ConversationWorkers'
import { ContextMenuProvider } from './components/ContextMenu'
import { FormationDialog } from './components/FormationDialog'
import { HomeComposer } from './components/HomeComposer'
import Inspector from './components/Inspector'
import SettingsView from './components/SettingsView'
import { WorkflowDialog } from './components/WorkflowDialog'
import type { WorkflowCatalogItem, WorkflowRun } from './contracts/workflow'
import { createApi } from './lib/api'
import { PluginHostProvider } from './plugins/pluginRegistry'
import { PLUGIN_IDS } from './plugins/types'
import { createWorkbench } from './store/workbenchStore'
import { TestSocket } from './test/TestSocket'
import { bootstrap, group, seat, target, timestamp, workspace } from './test/fixtures'

const dialogPrototype = HTMLDialogElement.prototype
const originalDialogMethods = ['showModal', 'close'].map(
  (name) => [name, Object.getOwnPropertyDescriptor(dialogPrototype, name)] as const,
)

beforeAll(() => {
  Object.defineProperties(dialogPrototype, {
    showModal: { configurable: true, value(this: HTMLDialogElement) { this.open = true } },
    close: { configurable: true, value(this: HTMLDialogElement) { this.open = false } },
  })
})

afterAll(() => {
  for (const [name, descriptor] of originalDialogMethods) {
    if (descriptor) Object.defineProperty(dialogPrototype, name, descriptor)
    else Reflect.deleteProperty(dialogPrototype, name)
  }
})

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
})

const sampleCatalog: WorkflowCatalogItem[] = [
  {
    id: 'std-feature',
    name: '标准工程流水线',
    description: 'Plan → Execute → Gate → Review 四阶段受控交付',
    steps: [
      { id: 'plan', name: 'Plan', kind: 'plan' },
      { id: 'exec', name: 'Execute', kind: 'execute' },
      { id: 'gate', name: 'Gate', kind: 'gate', gateRequired: true },
      { id: 'review', name: 'Review', kind: 'review' },
    ],
  },
]

function makeSampleRun(override?: Partial<WorkflowRun>): WorkflowRun {
  return {
    runId: 'wf-run-1',
    workflowId: 'std-feature',
    workflowName: '标准工程流水线',
    workspaceId: workspace.id,
    seatId: seat.id,
    objective: '实现玩家二段跳与单测门禁',
    status: 'waiting_gate',
    currentStepId: 'step-gate',
    worktreePath: 'C:/Projects/Fox/.bdtool/worktrees/wf-run-1',
    steps: [
      { stepId: 'step-plan', name: 'Plan', kind: 'plan', order: 1, status: 'completed', summary: '已完成方案设计' },
      { stepId: 'step-exec', name: 'Execute', kind: 'execute', order: 2, status: 'completed', summary: '已完成代码改动', changedFiles: ['Assets/Scripts/PlayerJump.cs'] },
      {
        stepId: 'step-gate',
        name: 'Gate',
        kind: 'gate',
        order: 3,
        status: 'waiting_gate',
        attemptId: 'att-gate-1',
        worktreePath: 'C:/Projects/Fox/.bdtool/worktrees/wf-run-1',
        gateSummary: '构建通过，等待人工拍板合并',
        gate: {
          status: 'waiting',
          requiresApproval: true,
          summary: '构建通过，等待人工拍板合并',
          checks: [
            { name: 'dotnet test', passed: true, detail: '42 passed' },
            { name: 'Unity Console', passed: true, detail: '0 errors' },
          ],
        },
        canRetry: true,
        canApprove: true,
      },
      { stepId: 'step-review', name: 'Review', kind: 'review', order: 4, status: 'pending' },
    ],
    ...override,
  }
}

describe('Stage 40 workflow & two-level ServerInstructions', () => {
  it('defines PLUGIN_IDS.workflow alongside formation and wires all workflow + server-instructions APIs', async () => {
    expect(PLUGIN_IDS.workflow).toBe('bdtool.workflow')
    expect(PLUGIN_IDS.formation).toBe('bdtool.formation')

    const fetchMock = vi.fn<typeof fetch>().mockImplementation(async () => Response.json({}))
    vi.stubGlobal('fetch', fetchMock)
    const api = createApi('tok-40')

    await api.workflowCatalog()
    await api.listWorkflows('seat-1', 'ws-1')
    await api.createWorkflow({ workflowId: 'std-feature', workspaceId: 'ws-1', seatId: 'seat-1', objective: 'Do work' })
    await api.retryWorkflowStep('run-1', 'step-2', { requestId: 'req-1', confirmed: true })
    await api.approveWorkflowStep('run-1', 'step-3', { decision: 'approve', comment: 'LGTM' })
    await api.mergeWorkflowStep('run-1', 'step-4', { confirmed: true })
    await api.cancelWorkflow('run-1')
    await api.workflowStepDiff('run-1', 'step-2')
    await api.getServerInstructions('ws-1')
    await api.saveServerInstructions('ws-1', '# Team Rules')

    expect(fetchMock.mock.calls.map(([url, init]) => [url, init?.method, init?.body ? JSON.parse(String(init.body)) : undefined])).toEqual([
      ['/api/v1/workflows/catalog', 'GET', undefined],
      ['/api/v1/workflows?seatId=seat-1&workspaceId=ws-1', 'GET', undefined],
      ['/api/v1/workflows', 'POST', { workflowId: 'std-feature', workspaceId: 'ws-1', seatId: 'seat-1', objective: 'Do work' }],
      ['/api/v1/workflows/run-1/steps/step-2/retry', 'POST', { requestId: 'req-1', confirmed: true }],
      ['/api/v1/workflows/run-1/steps/step-3/approve', 'POST', { decision: 'approve', comment: 'LGTM' }],
      ['/api/v1/workflows/run-1/steps/step-4/merge', 'POST', { confirmed: true }],
      ['/api/v1/workflows/run-1/cancel', 'POST', {}],
      ['/api/v1/workflows/run-1/steps/step-2/diff', 'GET', undefined],
      ['/api/v1/workspaces/ws-1/server-instructions', 'GET', undefined],
      ['/api/v1/workspaces/ws-1/server-instructions', 'PUT', { content: '# Team Rules' }],
    ])
  })

  it('allows selecting a workflow in HomeComposer (default 自由对话) and triggers createWorkflow on submit', async () => {
    const createGroup = vi.fn(async () => ({ workspace, group, seat }))
    const createWorkflow = vi.fn(async () => makeSampleRun())
    const send = vi.fn(async (_id: string, req: { clientRequestId: string }) => ({
      receipt: { clientRequestId: req.clientRequestId, seatId: seat.id, turnId: 'turn-1', state: 'accepted' as const, errorMessage: '', seq: 1, updatedAt: timestamp },
      seat,
    }))
    const wb = createWorkbench({
      ...createApi('tok'),
      workflowCatalog: vi.fn(async () => ({ items: sampleCatalog })),
      createGroup,
      createWorkflow,
      send,
    })

    render(
      <ContextMenuProvider>
        <PluginHostProvider online={false} workspaceId={workspace.id}>
          <HomeComposer
            workbench={wb}
            workspace={workspace}
            workspaces={[workspace]}
            targets={[target]}
            permissionMode="auto"
            online
            more={() => {}}
          />
        </PluginHostProvider>
      </ContextMenuProvider>,
    )

    const workflowSelect = await screen.findByRole('combobox', { name: '新会话工作流' }) as HTMLSelectElement
    expect(workflowSelect.value).toBe('')
    expect(within(workflowSelect).getByRole('option', { name: '自由对话' })).toBeTruthy()
    await waitFor(() => expect(within(workflowSelect).getByRole('option', { name: '标准工程流水线' })).toBeTruthy())

    fireEvent.change(workflowSelect, { target: { value: 'std-feature' } })
    fireEvent.change(screen.getByLabelText('新会话首条消息'), { target: { value: '重构跳跃系统' } })
    fireEvent.click(screen.getByRole('button', { name: '开始会话' }))

    await waitFor(() => expect(createWorkflow).toHaveBeenCalledWith({
      workflowId: 'std-feature',
      workspaceId: workspace.id,
      seatId: seat.id,
      objective: '重构跳跃系统',
    }))
    expect(createGroup).toHaveBeenCalledTimes(1)
  })

  it('renders WorkflowRun pipeline in ConversationWorkers Progress with Gate checks, Diff, stable requestId retry, and approval', async () => {
    const run = makeSampleRun()
    const approvedRun = makeSampleRun({
      status: 'completed',
      currentStepId: 'step-review',
      steps: run.steps.map((s) => (s.stepId === 'step-gate' ? { ...s, status: 'completed', canApprove: false } : s)),
    })
    const retryWorkflowStep = vi.fn()
      .mockRejectedValueOnce(new Error('临时超时'))
      .mockResolvedValueOnce(run)
    const approveWorkflowStep = vi.fn(async () => approvedRun)
    const workflowStepDiff = vi.fn(async () => ({
      runId: run.runId,
      stepId: 'step-gate',
      worktreePath: run.worktreePath,
      unifiedDiff: '@@ -1,2 +1,3 @@\n+public int JumpCount = 2;',
      files: [{ path: 'Assets/Scripts/PlayerJump.cs', status: 'modified' }],
    }))

    const wb = createWorkbench({
      ...createApi('tok'),
      subagents: vi.fn(async () => ({ seatId: seat.id, runningCount: 0, totalCount: 0, updatedAt: timestamp, cards: [] })),
      batchHandoffs: vi.fn(async () => ({ items: [] })),
      listWorkflows: vi.fn(async () => ({ items: [run] })),
      retryWorkflowStep,
      approveWorkflowStep,
      workflowStepDiff,
    })

    render(<ConversationWorkers workbench={wb} seatId={seat.id} online openHistory={vi.fn()} />)

    fireEvent.click(await screen.findByRole('button', { name: /当前对话工作/ }))
    const progress = await screen.findByRole('region', { name: 'Progress 任务进度' })

    // Ordered step pipeline: Plan -> Execute -> Gate -> Review
    const strip = within(progress).getByRole('list', { name: '工作流步骤流水线' })
    const stepButtons = within(strip).getAllByRole('button')
    expect(stepButtons.map((b) => b.textContent)).toEqual(['✓Plan', '✓Execute', '⏳Gate', '待Review'])

    // Gate summary & checks
    expect(within(progress).getByText('Gate 检查摘要')).toBeTruthy()
    expect(within(progress).getByText('dotnet test')).toBeTruthy()

    // View Diff
    fireEvent.click(within(progress).getByRole('button', { name: '查看 Diff' }))
    expect(await within(progress).findByText(/\+public int JumpCount = 2;/)).toBeTruthy()
    expect(workflowStepDiff).toHaveBeenCalledWith('wf-run-1', 'step-gate')

    // Two-step confirmed retry with stable requestId across failure
    fireEvent.click(within(progress).getByRole('button', { name: '重跑当前步骤' }))
    fireEvent.click(within(progress).getByRole('button', { name: '确认重跑' }))
    expect(await within(progress).findByRole('alert')).toBeTruthy()
    expect(retryWorkflowStep).toHaveBeenCalledTimes(1)

    fireEvent.click(within(progress).getByRole('button', { name: '确认重跑' }))
    await waitFor(() => expect(retryWorkflowStep).toHaveBeenCalledTimes(2))
    const req1 = retryWorkflowStep.mock.calls[0][2].requestId
    const req2 = retryWorkflowStep.mock.calls[1][2].requestId
    expect(req1).toBeTruthy()
    expect(req2).toBe(req1)

    // Approve gate
    fireEvent.change(within(progress).getByLabelText('审批意见'), { target: { value: '确认合入' } })
    fireEvent.click(within(progress).getByRole('button', { name: '人工拍板通过' }))
    await waitFor(() => expect(approveWorkflowStep).toHaveBeenCalledWith('wf-run-1', 'step-gate', {
      decision: 'approve',
      approved: true,
      comment: '确认合入',
    }))
  })

  it('displays workflow step trace & worktree diff preview in Inspector 工作视察 tab while keeping BatchHandoffs', async () => {
    const run = makeSampleRun()
    const wb = createWorkbench({
      ...createApi('tok'),
      subagents: vi.fn(async () => ({ seatId: seat.id, runningCount: 0, totalCount: 0, updatedAt: timestamp, cards: [] })),
      batchHandoffs: vi.fn(async () => ({ items: [] })),
      listWorkflows: vi.fn(async () => ({ items: [run] })),
      workflowStepDiff: vi.fn(async () => ({
        worktreePath: run.worktreePath,
        unifiedDiff: '@@ -10,1 +10,2 @@\n+Debug.Log("Worktree");',
      })),
    })

    render(
      <PluginHostProvider online={false} workspaceId={workspace.id}>
        <Inspector
          workbench={wb}
          workspace={workspace}
          seat={seat}
          target={target}
          visible
          online
          revision={0}
          width={360}
          close={() => {}}
          tabRequest={{ tab: 'subagents', nonce: 1 }}
        />
      </PluginHostProvider>,
    )

    const traceSection = await screen.findByRole('region', { name: '工作流步骤追溯' })
    expect(within(traceSection).getByText('标准工程流水线')).toBeTruthy()
    fireEvent.click(within(traceSection).getByRole('button', { name: '预览 Worktree Diff' }))
    expect(await within(traceSection).findByText(/\+Debug\.Log\("Worktree"\);/)).toBeTruthy()
  })

  it('supports WorkflowDialog startup & runs inspection while preserving FormationDialog compatibility', async () => {
    const run = makeSampleRun()
    const createWorkflow = vi.fn(async () => run)
    const wb = createWorkbench({
      ...createApi('tok'),
      formations: vi.fn(async () => ({ presets: [], templates: [], runs: [] })),
      workflowCatalog: vi.fn(async () => ({ items: sampleCatalog })),
      listWorkflows: vi.fn(async () => ({ items: [run] })),
      createWorkflow,
    })

    const { unmount } = render(
      <WorkflowDialog
        workbench={wb}
        workspaceId={workspace.id}
        workspaces={[workspace]}
        targets={[target]}
        seatId={seat.id}
        close={() => {}}
      />,
    )

    expect(await screen.findByText('标准工程流水线')).toBeTruthy()
    fireEvent.change(screen.getByLabelText('任务目标'), { target: { value: '交付工作流任务' } })
    fireEvent.click(screen.getByRole('button', { name: '启动工作流' }))

    await waitFor(() => expect(createWorkflow).toHaveBeenCalledWith({
      workflowId: 'std-feature',
      workspaceId: workspace.id,
      seatId: seat.id,
      objective: '交付工作流任务',
    }))
    expect(await screen.findByRole('list', { name: '工作流步骤流水线' })).toBeTruthy()
    unmount()

    render(
      <FormationDialog
        workbench={wb}
        workspaceId={workspace.id}
        workspaces={[workspace]}
        targets={[target]}
        close={() => {}}
      />,
    )
    expect(await screen.findByRole('dialog', { name: '编队' })).toBeTruthy()
  })

  it('edits personal ServerInstructions (preferences) and workspace .bdtool/server-instructions.md in SettingsView', async () => {
    vi.stubGlobal('WebSocket', TestSocket)
    const savePreferences = vi.fn(async (patch) => ({ ...bootstrap.preferences, ...patch }))
    const getServerInstructions = vi.fn(async () => ({
      workspaceId: workspace.id,
      path: '.bdtool/server-instructions.md',
      exists: true,
      content: '# Initial Team Instructions',
    }))
    const saveServerInstructions = vi.fn(async (_wsId: string, content: string) => ({
      workspaceId: workspace.id,
      path: '.bdtool/server-instructions.md',
      exists: true,
      content,
    }))

    const wb = createWorkbench({
      ...createApi('tok'),
      bootstrap: async () => bootstrap,
      savePreferences,
      getServerInstructions,
      saveServerInstructions,
    }, () => 'ws://127.0.0.1')
    wb.store.setState({ ...bootstrap, workspaceId: workspace.id, bootstrapReady: true, connection: 'online' })

    render(
      <ContextMenuProvider>
        <PluginHostProvider online={false} workspaceId={workspace.id}>
          <SettingsView
            workbench={wb}
            theme="dark"
            workspaceId={workspace.id}
            workspaceName={workspace.name}
            close={() => {}}
          />
        </PluginHostProvider>
      </ContextMenuProvider>,
    )

    const personalBox = screen.getByLabelText('个人 ServerInstructions') as HTMLTextAreaElement
    fireEvent.change(personalBox, { target: { value: '请始终用中文回答' } })
    fireEvent.click(screen.getByRole('button', { name: '保存个人指令' }))
    await waitFor(() => expect(savePreferences).toHaveBeenCalledWith({ serverInstructions: '请始终用中文回答' }))

    const teamBox = await screen.findByLabelText('工作区团队级 ServerInstructions') as HTMLTextAreaElement
    await waitFor(() => expect(teamBox.value).toBe('# Initial Team Instructions'))
    fireEvent.change(teamBox, { target: { value: '# Updated Team Instructions' } })
    fireEvent.click(screen.getByRole('button', { name: '保存团队指令' }))
    await waitFor(() => expect(saveServerInstructions).toHaveBeenCalledWith(workspace.id, '# Updated Team Instructions'))

    const replyLangSelect = screen.getByRole('combobox', { name: '默认汇报语言' }) as HTMLSelectElement
    expect(replyLangSelect.value).toBe('zh-CN')
    fireEvent.change(replyLangSelect, { target: { value: 'auto' } })
    await waitFor(() => expect(savePreferences).toHaveBeenCalledWith({ replyLanguage: 'auto' }))
  })

  it('anchors ConversationWorkers at the far right of workspace-tools and keeps it mutually exclusive with context popover', async () => {
    vi.stubGlobal('WebSocket', TestSocket)
    vi.stubGlobal('fetch', vi.fn(async () => Response.json({ plugins: [], profiles: [] })))
    const wb = createWorkbench({
      ...createApi('tok'),
      bootstrap: async () => bootstrap,
      subagents: vi.fn(async () => ({ seatId: seat.id, runningCount: 0, totalCount: 0, updatedAt: timestamp, cards: [] })),
      batchHandoffs: vi.fn(async () => ({ items: [] })),
      listWorkflows: vi.fn(async () => ({ items: [] })),
    }, () => 'ws://127.0.0.1')
    vi.spyOn(wb, 'start').mockImplementation(() => {})
    wb.store.setState({ ...bootstrap, workspaceId: workspace.id, seatId: seat.id, bootstrapReady: true, connection: 'online' })

    const { container } = render(<App workbench={wb} />)
    const tools = container.querySelector('.workspace-tools')!
    expect(tools.lastElementChild?.classList.contains('conversation-workers')).toBe(true)

    fireEvent.click(screen.getByRole('button', { name: '会话与上下文' }))
    expect(screen.getByRole('region', { name: '会话上下文浮层' })).toBeTruthy()
    expect(screen.queryByRole('region', { name: '当前对话工作' })).toBeNull()

    fireEvent.click(screen.getByRole('button', { name: /当前对话工作/ }))
    expect(await screen.findByRole('region', { name: '当前对话工作' })).toBeTruthy()
    expect(screen.queryByRole('region', { name: '会话上下文浮层' })).toBeNull()

    fireEvent.click(screen.getByRole('button', { name: '会话与上下文' }))
    expect(screen.getByRole('region', { name: '会话上下文浮层' })).toBeTruthy()
    expect(screen.queryByRole('region', { name: '当前对话工作' })).toBeNull()
  })

  it('trims ConversationWorkers popover history to recent tasks and latest work outputs', async () => {
    const olderTs = '2026-12-13T01:00:00Z'
    const midTs = '2026-12-13T01:20:00Z'
    const latestTs = '2026-12-13T02:00:00Z'
    const cards = [
      { id: 'c1', attemptId: 'a1', callerSeatId: seat.id, source: 'dispatch' as const, title: '旧任务一', agentName: 'Worker', state: 'completed' as const, executionStatus: 'completed', stage: 'done', detail: '', changedPaths: ['src/Old1.cs'], startedAt: olderTs, updatedAt: olderTs },
      { id: 'c2', attemptId: 'a2', callerSeatId: seat.id, source: 'dispatch' as const, title: '旧任务二', agentName: 'Worker', state: 'completed' as const, executionStatus: 'completed', stage: 'done', detail: '', changedPaths: ['src/Old2.cs'], startedAt: olderTs, updatedAt: olderTs },
      { id: 'c3', attemptId: 'a3', callerSeatId: seat.id, source: 'dispatch' as const, title: '中段任务三', agentName: 'Worker', state: 'completed' as const, executionStatus: 'completed', stage: 'done', detail: '', changedPaths: ['src/Mid3.cs'], startedAt: midTs, updatedAt: midTs },
      { id: 'c4', attemptId: 'a4', callerSeatId: seat.id, source: 'dispatch' as const, title: '较近任务四', agentName: 'Worker', state: 'completed' as const, executionStatus: 'completed', stage: 'done', detail: '', startedAt: midTs, updatedAt: midTs },
      { id: 'c5', attemptId: 'a5', callerSeatId: seat.id, source: 'dispatch' as const, title: '最近任务五', agentName: 'Worker', state: 'completed' as const, executionStatus: 'completed', stage: 'done', detail: '', changedPaths: ['src/Latest5.cs'], startedAt: latestTs, updatedAt: latestTs },
      { id: 'c6', attemptId: 'a6', callerSeatId: seat.id, source: 'dispatch' as const, title: '进行中任务六', agentName: 'Worker', state: 'running' as const, executionStatus: 'running', stage: 'run', detail: '', startedAt: latestTs, updatedAt: latestTs },
    ]

    const openHistory = vi.fn()
    const wb = createWorkbench({
      ...createApi('tok'),
      subagents: vi.fn(async () => ({ seatId: seat.id, runningCount: 1, totalCount: cards.length, updatedAt: latestTs, cards })),
      batchHandoffs: vi.fn(async () => ({ items: [] })),
      listWorkflows: vi.fn(async () => ({ items: [] })),
    })

    render(<ConversationWorkers workbench={wb} seatId={seat.id} online openHistory={openHistory} />)
    fireEvent.click(await screen.findByRole('button', { name: /当前对话工作/ }))

    const progress = await screen.findByRole('region', { name: 'Progress 任务进度' })
    expect(within(progress).getByText('进行中任务六')).toBeTruthy()
    expect(within(progress).getByText('最近任务五')).toBeTruthy()
    expect(within(progress).getByText('较近任务四')).toBeTruthy()
    expect(within(progress).getByText('中段任务三')).toBeTruthy()
    expect(within(progress).queryByText('旧任务一')).toBeNull()
    expect(within(progress).queryByText('旧任务二')).toBeNull()
    expect(within(progress).getByText(/仅保留最近 3 条已结束任务/)).toBeTruthy()

    const outputs = screen.getByRole('region', { name: 'Outputs 输出内容' })
    expect(within(outputs).getByText('Latest5.cs')).toBeTruthy()
    expect(within(outputs).queryByText('Old1.cs')).toBeNull()
    expect(within(outputs).queryByText('Mid3.cs')).toBeNull()
  })
})
