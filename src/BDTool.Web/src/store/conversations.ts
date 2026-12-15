import type { WorkbenchSeatSession, WorkbenchThreadGroup } from '../types/workbench'

/** Keep all seats in the store; project owned work onto its navigable conversation. */
export function conversationIndex(seats: WorkbenchSeatSession[], groups: WorkbenchThreadGroup[]) {
  const activeGroups = new Set(groups.filter(group => !group.archived).map(group => group.id))
  const active = seats.filter(seat => !seat.archived && activeGroups.has(seat.groupId))
  const byId = new Map(active.map(seat => [seat.id, seat]))
  const roots = active.filter(seat => !seat.ownerSeatId && !(seat.groupId === `grp-${seat.id}` && /^Workflow wf-/i.test(seat.title)))
  const rootBySeat = new Map(roots.map(seat => [seat.id, seat]))
  const members = new Map(roots.map(seat => [seat.id, [seat]]))
  for (const seat of active) {
    if (!seat.ownerSeatId) continue
    const visited = new Set<string>()
    let owner = byId.get(seat.ownerSeatId)
    while (owner?.ownerSeatId && owner.workspaceId === seat.workspaceId && !visited.has(owner.id)) {
      visited.add(owner.id)
      owner = byId.get(owner.ownerSeatId)
    }
    if (owner && !owner.ownerSeatId && owner.workspaceId === seat.workspaceId) {
      rootBySeat.set(seat.id, owner)
      members.get(owner.id)!.push(seat)
    }
  }
  return { roots, rootBySeat, members }
}
