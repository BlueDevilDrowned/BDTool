import { Plus, X } from 'lucide-react'
import type {
  WorkbenchAgentTarget, WorkbenchFormationMemberRequest, WorkbenchFormationMemberSummary,
  WorkbenchFormationRole, WorkbenchFormationUpdateMemberRequest, WorkbenchPermissionMode,
} from '../types/workbench'
import { allowedThinking, defaultThinkingForModel } from '../lib/modelThinking'
import { formatModelSelectionLabel } from '../lib/bdtoolApi'
import { AgentMark, IconButton } from './ui'
import { StyledSelect } from './StyledSelect'
import { permissionLabels } from './PermissionPicker'

export const formationRoles: Record<WorkbenchFormationRole, string> = {
  coordinator: '统筹', executor: '执行', reviewer: '审核', outsider: '外援', learner: '学习',
}

export type FormationSeat = {
  id: string
  sessionId?: string
  displayName?: string
  role: WorkbenchFormationRole
  targetKey: string
  model: string
  effort: string
  permissionMode?: WorkbenchPermissionMode
  running?: boolean
}
const roles: WorkbenchFormationRole[] = ['executor', 'reviewer', 'outsider', 'learner']
const limits = { coordinator: 1, executor: 4, reviewer: 63, outsider: 2, learner: 1 }
const desktopModel = (target?: WorkbenchAgentTarget) => target?.provider === 'antigravity' || (target?.provider === 'dsh' && target.instanceId !== 'direct-model')
const targetOf = (targets: WorkbenchAgentTarget[], row: FormationSeat) => targets.find((target) => target.key === row.targetKey)

export function newFormationSeat(role: WorkbenchFormationRole, targets: WorkbenchAgentTarget[], id: string): FormationSeat {
  const target = targets.find((entry) => entry.availability === 'ready') ?? (role === 'coordinator' ? undefined : targets[0])
  return { id, role, targetKey: target?.key ?? '', model: '', effort: '' }
}

function effortOptions(row: FormationSeat, rows: FormationSeat[], targets: WorkbenchAgentTarget[]) {
  const target = targetOf(targets, row)
  if (target?.provider === 'cursor') return allowedThinking(target, row.model)
  if (target?.provider !== 'codex') return []
  const peers = rows.filter((other) => other.id !== row.id && other.role === row.role && targetOf(targets, other)?.provider === 'codex')
  return allowedThinking(target, row.model).filter((effort) => peers.every((peer) => allowedThinking(targetOf(targets, peer), peer.model).includes(effort)))
}

export function formationMembers(rows: FormationSeat[], targets: WorkbenchAgentTarget[]): WorkbenchFormationMemberRequest[] | undefined {
  if (!rows.some((row) => row.role === 'executor') || rows.length > 64 ||
      rows.some((row) => {
        const target = targetOf(targets, row)
        return !target || (row.role === 'coordinator' && target.availability !== 'ready')
      }) || rows.filter((row) => row.role === 'coordinator').length !== 1) return undefined
  return rows.map((row) => {
    const target = targetOf(targets, row)!
    const effort = effortOptions(row, rows, targets).includes(row.effort) ? row.effort : ''
    const model = desktopModel(target) ? '' : row.model || (target.provider === 'cursor' && effort ? target.defaultModel : '')
    return { role: row.role, instanceId: target.instanceId, model, effort, dispatchMode: 'session' }
  })
}

export function seatsFromFormationMembers(members: WorkbenchFormationMemberSummary[], targets: WorkbenchAgentTarget[]): FormationSeat[] {
  return members.map((member) => {
    const matched = targets.find((entry) =>
      entry.instanceId === member.instanceId && (!member.provider || entry.provider === member.provider))
      ?? targets.find((entry) => entry.instanceId === member.instanceId)
      ?? targets[0]
    return {
      id: member.id,
      sessionId: member.sessionId,
      displayName: member.displayName,
      role: member.role,
      targetKey: matched?.key ?? '',
      model: member.model || '',
      effort: member.effort || '',
      permissionMode: member.permissionMode,
      running: member.running,
    }
  })
}

export function formationUpdateMembers(rows: FormationSeat[], targets: WorkbenchAgentTarget[]): WorkbenchFormationUpdateMemberRequest[] | undefined {
  if (!rows.length || rows.length > 64 || rows.some((row) => !targetOf(targets, row))) return undefined
  return rows.map((row) => {
    const target = targetOf(targets, row)!
    const effort = effortOptions(row, rows, targets).includes(row.effort) ? row.effort : ''
    const model = desktopModel(target) ? '' : row.model || ''
    return {
      id: row.id,
      sessionId: row.sessionId,
      role: row.role,
      displayName: row.displayName?.trim() || undefined,
      provider: target.provider,
      instanceId: target.instanceId,
      model,
      effort,
      permissionMode: row.permissionMode,
    }
  })
}

export function FormationSeats({ rows, targets, update, editableNames = false }: {
  rows: FormationSeat[]; targets: WorkbenchAgentTarget[]; update: (rows: FormationSeat[]) => void; editableNames?: boolean
}) {
  const count = (role: WorkbenchFormationRole) => rows.filter((row) => row.role === role).length
  const addable = roles.filter((role) => count(role) < limits[role])

  function reconcile(next: FormationSeat[], changed?: FormationSeat) {
    const target = changed && targetOf(targets, changed)
    const shared = target?.provider === 'codex' ? changed : undefined
    update(next.map((row) => {
      const effort = shared && row.role === shared.role && targetOf(targets, row)?.provider === 'codex'
        ? shared.effort : row.effort
      return { ...row, effort: effortOptions(row, next, targets).includes(effort) ? effort : '' }
    }))
  }

  function change(row: FormationSeat, patch: Partial<FormationSeat>, syncEffort = false) {
    const next = { ...row, ...patch }
    reconcile(rows.map((entry) => entry.id === row.id ? next : entry), syncEffort ? next : undefined)
  }

  function changeSeat(row: FormationSeat, patch: Partial<FormationSeat>) {
    const next = { ...row, ...patch }
    const peer = rows.find((entry) => entry.id !== row.id && entry.role === next.role && targetOf(targets, entry)?.provider === 'codex')
    change(row, { ...patch, effort: targetOf(targets, next)?.provider === 'codex' ? peer?.effort ?? '' : '' })
  }

  function addSeat(role: WorkbenchFormationRole) {
    const row = newFormationSeat(role, targets, crypto.randomUUID())
    const peer = rows.find((entry) => entry.role === role && targetOf(targets, entry)?.provider === 'codex')
    reconcile([...rows, { ...row, effort: targetOf(targets, row)?.provider === 'codex' ? peer?.effort ?? '' : '' }])
  }

  return <section className="formation-seats" aria-labelledby="formation-seats-title">
    <header><h3 id="formation-seats-title">席位配置</h3><span className="count">{rows.length} 席</span></header>
    {rows.map((row, index) => {
      const target = targetOf(targets, row)
      const leader = row.role === 'coordinator'
      const name = leader ? '统筹' : `席位 ${index + 1}`
      const effortList = effortOptions(row, rows, targets)
      const defaultEffort = defaultThinkingForModel(target, row.model)
      const models = target ? [...new Set(target.modelList.filter((model) => model && model !== target.defaultModel))] : []
      return <article className="formation-seat" key={row.id} aria-label={name}>
        <header><AgentMark target={target} />
          {leader ? <strong>统筹</strong> :
            <StyledSelect variant="inline" aria-label={`${name}角色`} value={row.role} onChange={(val) => changeSeat(row, { role: val as WorkbenchFormationRole })}>
              {roles.map((role) => <option key={role} value={role} disabled={role !== row.role && (count(role) >= limits[role] ||
                (row.role === 'executor' && count('executor') === 1))}>{formationRoles[role]}</option>)}
            </StyledSelect>}
          {!leader && <IconButton label={`移除${name}`} disabled={row.running || (row.role === 'executor' && count('executor') === 1)}
            onClick={() => reconcile(rows.filter((entry) => entry.id !== row.id))}><X size={15} /></IconButton>}
        </header>
        {editableNames && (
          <label>席位名称<input type="text" aria-label={`${name}名称`} value={row.displayName ?? ''} placeholder={`${formationRoles[row.role]} · 席位`}
            onChange={(event) => change(row, { displayName: event.target.value })} /></label>
        )}
        <label>{leader ? '统筹实例' : 'Agent'}<StyledSelect aria-label={leader ? '统筹实例' : `${name} Agent`} value={row.targetKey}
          disabled={row.running}
          onChange={(val) => changeSeat(row, { targetKey: val, model: '' })}>
          {!row.targetKey && <option value="">{leader ? '请选择已连接的 Agent' : '未发现 Agent'}</option>}
          {targets.map((entry) => <option key={entry.key} value={entry.key} disabled={leader && entry.availability !== 'ready'}>{entry.displayName}</option>)}
        </StyledSelect></label>
        {target && <div className="formation-field-grid">
          {!desktopModel(target) && target.capabilities.supportsModelSelection ? <label>模型<StyledSelect aria-label={`${name}模型`} value={row.model}
            onChange={(val) => change(row, { model: val })}>
            <option value="">{target.defaultModel ? formatModelSelectionLabel(target.defaultModel) : '实例默认'}</option>
            {models.map((model) => <option key={model} value={model}>{formatModelSelectionLabel(model)}</option>)}
          </StyledSelect></label> : target.defaultModel && <div className="formation-readonly" title="沿用原生会话模型"><span>模型 · 桌面端</span><strong className="truncate">{formatModelSelectionLabel(target.defaultModel)}</strong></div>}
          {!!effortList.length && <label>思考档位<StyledSelect aria-label={`${name}思考档位`} value={effortList.includes(row.effort) ? row.effort : ''}
            onChange={(val) => change(row, { effort: val }, true)}>
            <option value="">{defaultEffort && effortList.includes(defaultEffort) ? defaultEffort : '默认档位'}</option>
            {effortList.map((effort) => <option key={effort}>{effort}</option>)}
          </StyledSelect></label>}
          {desktopModel(target) && target.defaultThinking && <div className="formation-readonly" title="沿用原生会话思考档位"><span>思考档位 · 桌面端</span><strong>{target.defaultThinking}</strong></div>}
          {editableNames && (
            <label>权限模式<StyledSelect aria-label={`${name}权限模式`} value={row.permissionMode ?? 'auto'}
              onChange={(val) => change(row, { permissionMode: val as WorkbenchPermissionMode })}>
              {Object.entries(permissionLabels).map(([mode, label]) => <option key={mode} value={mode}>{label}</option>)}
            </StyledSelect></label>
          )}
        </div>}
      </article>
    })}
    <div className="formation-add-seats" aria-label="添加席位">
      {addable.map((role) => <button key={role} type="button" className="secondary-button" disabled={rows.length >= 64}
        onClick={() => addSeat(role)}><Plus size={13} />添加{formationRoles[role]}</button>)}
    </div>
  </section>

}
