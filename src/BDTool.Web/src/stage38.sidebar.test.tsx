// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, expect, it, vi } from 'vitest'
import { ContextMenuProvider } from './components/ContextMenu'
import { Sidebar } from './components/Sidebar'
import { PluginHostProvider } from './plugins/pluginRegistry'
import { createWorkbench, totalBadgeCounts } from './store/workbenchStore'
import { bootstrap, group, otherSeat, seat, timestamp, workspace } from './test/fixtures'
import { TestSocket } from './test/TestSocket'

const single = { ...group, id: 'single', kind: 'single' as const, title: 'Auto group' }
const worker = { ...seat, id: 'worker', groupId: single.id, ownerSeatId: seat.id, running: true, title: 'Automatic worker' }
const explicit = { ...otherSeat, owner: 'external' as const }
const data = { ...bootstrap, groups: [single, group], seats: [worker, explicit, seat] }

afterEach(() => { cleanup(); vi.useRealTimers(); vi.unstubAllGlobals(); TestSocket.connections = [] })

it('projects child activity and search onto the owner while retaining explicit sessions and formation rows', async () => {
  const wb = createWorkbench()
  const snippet = 'worker evidence'
  const globalHit = { seatId: explicit.id, seatTitle: explicit.title, itemId: 'global', kind: 'text', snippet: 'global root evidence',
    updatedAt: timestamp, workspaceId: workspace.id, workspaceName: workspace.name }
  const search = vi.spyOn(wb.api, 'searchMessages').mockResolvedValue({ query: 'Automatic', results: [globalHit, {
    seatId: 'unloaded-child', ownerSeatId: seat.id, seatTitle: worker.title, itemId: 'message', kind: 'text', snippet,
    updatedAt: timestamp, workspaceId: workspace.id, workspaceName: workspace.name,
  }] })
  wb.store.setState({ ...data, workspaceId: workspace.id, seatId: explicit.id, backgroundAttentionSeats: { worker: 2 }, unreadCompletedSeats: { worker: 1 } })
  render(<ContextMenuProvider><PluginHostProvider online={false} workspaceId={workspace.id}>
    <Sidebar workbench={wb} visible width={260} theme="dark" shortcuts={{}} modal={null} pickingFolder={false}
      hide={vi.fn()} setModal={vi.fn()} toggleTheme={vi.fn()} openSettings={vi.fn()} addWorkspace={vi.fn()} />
  </PluginHostProvider></ContextMenuProvider>)
  expect(screen.queryByText(single.title)).toBeNull()
  expect(screen.getByText(group.title)).toBeTruthy()
  expect(screen.getByRole('button', { name: explicit.title })).toBeTruthy()
  expect(within(screen.getByRole('button', { name: seat.title })).getByText('1/1 子任务')).toBeTruthy()
  for (const filter of ['最近', '运行中', '待处理']) {
    fireEvent.click(screen.getByRole('button', { name: filter }))
    expect(screen.queryByRole('button', { name: worker.title })).toBeNull()
    expect(within(screen.getByRole('button', { name: seat.title })).getByTitle('2 项待处理')).toBeTruthy()
  }
  expect(totalBadgeCounts(wb.store.getState())).toEqual({ attentionTotal: 2, completedUnreadTotal: 1, total: 3 })
  fireEvent.change(screen.getByRole('searchbox'), { target: { value: 'Automatic' } })
  expect(screen.queryByRole('button', { name: seat.title })).toBeNull()
  expect(await screen.findByText(globalHit.snippet)).toBeTruthy()
  expect(search).toHaveBeenLastCalledWith('Automatic', 12, explicit.id)
  expect(screen.queryByText(snippet)).toBeNull()
  act(() => wb.selectSeat(seat.id))
  expect(screen.getByRole('button', { name: seat.title })).toBeTruthy()
  const hit = await screen.findByText(snippet)
  expect(search).toHaveBeenLastCalledWith('Automatic', 12, seat.id)
  expect(within(hit.closest('button')!).getByText(seat.title)).toBeTruthy()
  fireEvent.click(hit)
  expect(wb.store.getState().seatId).toBe(seat.id)
  expect(totalBadgeCounts(wb.store.getState()).completedUnreadTotal).toBe(0)
  expect(wb.store.getState().seats).toEqual(data.seats)
  act(() => wb.selectSeat(explicit.id))
  expect(screen.queryByText(snippet)).toBeNull()
  await waitFor(() => expect(search).toHaveBeenCalledTimes(3))
  expect(screen.queryByText(snippet)).toBeNull()
})

it('restores the owner on startup, reconnect and preferred navigation without subscribing to a child', async () => {
  vi.useFakeTimers()
  vi.stubGlobal('WebSocket', TestSocket)
  vi.stubGlobal('fetch', vi.fn(async () => new Response('{}')))
  const wb = createWorkbench()
  vi.spyOn(wb.api, 'bootstrap').mockResolvedValue(data)
  wb.store.setState({ ...data, workspaceId: workspace.id, seatId: worker.id })
  try {
    wb.start()
    const socket = TestSocket.connections[0]
    socket.open()
    await Promise.resolve()
    expect(wb.store.getState().seatId).toBe(seat.id)
    expect(socket.sent.filter(message => message.type === 'subscribe').map(message => message.seatId)).toEqual([seat.id])
    socket.close()
    await vi.advanceTimersByTimeAsync(500)
    const reconnected = TestSocket.connections[1]
    reconnected.open()
    await Promise.resolve()
    expect(reconnected.sent.filter(message => message.type === 'subscribe').map(message => message.seatId)).toEqual([seat.id])
    await wb.refresh(undefined, worker.id)
    wb.selectSeat(worker.id)
    expect(wb.store.getState().seatId).toBe(seat.id)
    wb.store.setState({ workspaceId: '', seatId: '' })
    wb.selectWorkspace(workspace.id)
    expect(wb.store.getState().seatId).toBe(explicit.id)
  } finally { wb.stop() }
})
