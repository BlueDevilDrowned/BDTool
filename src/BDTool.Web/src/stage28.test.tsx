// @vitest-environment jsdom

import { afterAll, afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { useStore } from 'zustand'
import { Chat } from './components/Chat'
import { ContextMenuProvider } from './components/ContextMenu'
import { HomeComposer } from './components/HomeComposer'
import { EditWorkspace } from './components/WorkspaceDialogs'
import { createApi } from './lib/api'
import { createWorkbench } from './store/workbenchStore'
import { emptyTranscript } from './store/transcript'
import { bootstrap, group, seat, target, timestamp, workspace } from './test/fixtures'
import { TestSocket } from './test/TestSocket'
import type {
  WorkbenchAgentTarget,
  WorkbenchContextAttachment,
  WorkbenchCreateGroupRequest,
  WorkbenchHistoryResponse,
  WorkbenchSeatSession,
  WorkbenchThreadGroup,
  WorkbenchWorkspace,
} from './types/workbench'

const dialogPrototype = HTMLDialogElement.prototype
const originalShowModal = Object.getOwnPropertyDescriptor(dialogPrototype, 'showModal')
const originalClose = Object.getOwnPropertyDescriptor(dialogPrototype, 'close')

beforeAll(() => {
  Object.defineProperties(dialogPrototype, {
    showModal: { configurable: true, value(this: HTMLDialogElement) { this.open = true } },
    close: { configurable: true, value(this: HTMLDialogElement) { this.open = false } },
  })
})

afterAll(() => {
  if (originalShowModal) Object.defineProperty(dialogPrototype, 'showModal', originalShowModal)
  if (originalClose) Object.defineProperty(dialogPrototype, 'close', originalClose)
})

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
  TestSocket.connections = []
})

function stubAggregatedModelsFetch() {
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    const url = typeof input === 'string' ? input : input.toString()
    if (url.includes('/api/v1/bdtool/models/aggregated')) {
      return new Response(JSON.stringify({ activeProfileId: '', groups: [], totalModels: 0 }), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      })
    }
    return new Response('{}', { status: 200, headers: { 'Content-Type': 'application/json' } })
  }))
}

const directTarget: WorkbenchAgentTarget = {
  ...target,
  key: 'dsh:direct-model',
  provider: 'dsh',
  instanceId: 'direct-model',
  displayName: 'Direct Model',
  capabilities: {
    ...target.capabilities,
    supportsImages: true,
    supportsSteer: false,
  },
}

describe('Stage 28 Flexible Workspace, Drag-Drop Contexts & Multimodal Attachments', () => {
  it('starts a workspace-free general conversation with a dropped file when workspaces is empty', async () => {
    vi.stubGlobal('WebSocket', TestSocket)
    stubAggregatedModelsFetch()

    const generalWorkspace: WorkbenchWorkspace = {
      id: 'ws-general',
      name: '自由对话',
      rootPath: 'C:\\BDTool\\General',
      isGitRepository: false,
      isGeneral: true,
      pinned: true,
      createdAt: timestamp,
      updatedAt: timestamp,
    }
    const createdGroup: WorkbenchThreadGroup = {
      id: 'grp-general-1',
      workspaceId: generalWorkspace.id,
      kind: 'single',
      title: 'notes.txt',
      archived: false,
      createdAt: timestamp,
      updatedAt: timestamp,
    }
    const createdSeat: WorkbenchSeatSession = {
      id: 'seat-general-1',
      groupId: createdGroup.id,
      workspaceId: generalWorkspace.id,
      provider: 'dsh',
      instanceId: 'direct-model',
      title: 'notes.txt',
      model: 'model-a',
      thinking: '',
      owner: 'workbench',
      permissionMode: 'auto',
      workingDirectory: generalWorkspace.rootPath,
      running: false,
      lastSeq: 0,
      createdAt: timestamp,
      updatedAt: timestamp,
    }
    const uploadedCtx: WorkbenchContextAttachment = {
      contextId: 'ctx-home-file-1',
      kind: 'file',
      name: 'notes.txt',
      source: 'upload',
      path: 'C:\\BDTool\\Contexts\\notes.txt',
      mimeType: 'text/plain',
      sizeBytes: 18,
      fileCount: 1,
      lineCount: 2,
      isText: true,
      truncated: false,
      previewText: 'hello general chat',
      url: '/api/v1/seats/seat-general-1/contexts/ctx-home-file-1/content',
    }

    const createGroup = vi.fn(async (_body: WorkbenchCreateGroupRequest) => ({
      workspace: generalWorkspace,
      group: createdGroup,
      seat: createdSeat,
    }))
    const uploadContextFile = vi.fn(async () => uploadedCtx)
    const send = vi.fn(async () => ({
      receipt: {
        clientRequestId: 'req-home-1',
        seatId: createdSeat.id,
        turnId: 'turn-home-1',
        state: 'accepted' as const,
        errorMessage: '',
        seq: 1,
        updatedAt: timestamp,
      },
      seat: createdSeat,
    }))

    const api = {
      ...createApi('test-tok'),
      bootstrap: vi.fn(async () => ({
        ...bootstrap,
        workspaces: [],
        groups: [],
        seats: [],
        targets: [directTarget],
      })),
      createGroup,
      uploadContextFile,
      send,
      history: vi.fn(async (): Promise<WorkbenchHistoryResponse> => ({
        seat: createdSeat,
        items: [],
        receipts: [],
        watermarkSeq: 0,
        deliveryUnknownPending: false,
      })),
    }

    const workbench = createWorkbench(api, () => 'ws://127.0.0.1/ws/v1?token=test')
    workbench.start()
    TestSocket.connections[0].open()
    await waitFor(() => expect(workbench.store.getState().bootstrapReady).toBe(true))

    const { container } = render(
      <ContextMenuProvider>
        <HomeComposer
          workbench={workbench}
          workspaces={[]}
          targets={[directTarget]}
          permissionMode="auto"
          online={true}
          more={() => {}}
        />
      </ContextMenuProvider>,
    )

    const wsSelect = screen.getByLabelText('新会话项目') as HTMLSelectElement
    expect(wsSelect.value).toBe('__general__')
    expect(wsSelect.selectedOptions[0]?.textContent).toBe('自由对话（无项目绑定）')

    const droppedFile = new File(['hello general chat'], 'notes.txt', { type: 'text/plain' })
    const homeStart = container.querySelector('.home-start')!
    fireEvent.drop(homeStart, {
      dataTransfer: {
        types: ['Files'],
        files: [droppedFile],
        items: [],
      },
    })

    expect(await screen.findByText('notes.txt')).toBeTruthy()

    const startBtn = screen.getByRole('button', { name: '开始会话' }) as HTMLButtonElement
    expect(startBtn.disabled).toBe(false)
    fireEvent.click(startBtn)

    await waitFor(() => expect(createGroup).toHaveBeenCalledTimes(1))
    const createPayload = createGroup.mock.calls[0][0]
    expect(createPayload.workspaceId).toBeUndefined()
    expect(createPayload.provider).toBe('dsh')
    expect(createPayload.instanceId).toBe('direct-model')

    await waitFor(() => expect(uploadContextFile).toHaveBeenCalledWith(
      createdSeat.id,
      expect.objectContaining({ fileName: 'notes.txt' }),
    ))

    await waitFor(() => expect(send).toHaveBeenCalledWith(
      createdSeat.id,
      expect.objectContaining({ contextIds: [uploadedCtx.contextId] }),
    ))
    workbench.stop()
  })

  it('drops non-image file and folder onto Chat, previews in dialog, sends contextIds, and renders MessageContextChips', async () => {
    vi.stubGlobal('WebSocket', TestSocket)
    stubAggregatedModelsFetch()

    const fileCtx: WorkbenchContextAttachment = {
      contextId: 'ctx-file-1',
      kind: 'file',
      name: 'spec.md',
      source: 'upload',
      path: 'C:\\Contexts\\spec.md',
      mimeType: 'text/markdown',
      sizeBytes: 24,
      fileCount: 1,
      lineCount: 2,
      isText: true,
      truncated: false,
      previewText: '# Spec',
      url: `/api/v1/seats/${seat.id}/contexts/ctx-file-1/content`,
    }
    const folderCtx: WorkbenchContextAttachment = {
      contextId: 'ctx-folder-1',
      kind: 'folder',
      name: 'Scripts',
      source: 'upload',
      path: 'C:\\Contexts\\Scripts',
      mimeType: 'inode/directory',
      sizeBytes: 42,
      fileCount: 1,
      lineCount: 0,
      isText: true,
      truncated: false,
      previewText: 'Player.cs',
      url: `/api/v1/seats/${seat.id}/contexts/ctx-folder-1/content`,
    }

    const uploadContextFile = vi.fn(async () => fileCtx)
    const uploadContextFolder = vi.fn(async () => folderCtx)
    const readContextContent = vi.fn(async () => ({
      context: fileCtx,
      content: '# Spec\nFull preview from server',
    }))
    const send = vi.fn(async () => ({
      receipt: {
        clientRequestId: 'req-ctx-send',
        seatId: seat.id,
        turnId: 'turn-ctx-1',
        state: 'accepted' as const,
        errorMessage: '',
        seq: 1,
        updatedAt: timestamp,
      },
      seat,
    }))

    const api = {
      ...createApi('test-tok'),
      bootstrap: vi.fn(async () => bootstrap),
      uploadContextFile,
      uploadContextFolder,
      readContextContent,
      send,
      history: vi.fn(async (): Promise<WorkbenchHistoryResponse> => ({
        seat,
        items: [],
        receipts: [],
        watermarkSeq: 0,
        deliveryUnknownPending: false,
      })),
    }
    const workbench = createWorkbench(api, () => 'ws://127.0.0.1/ws/v1?token=test')
    workbench.start()
    TestSocket.connections[0].open()
    await waitFor(() => expect(workbench.store.getState().bootstrapReady).toBe(true))

    const { container, rerender } = render(
      <ContextMenuProvider>
        <Chat
          workbench={workbench}
          seat={seat}
          title={seat.title}
          target={target}
          transcript={{ ...emptyTranscript, ready: true, items: [] }}
          online={true}
          collapseSteps={false}
          typewriter={false}
          defaultPermissionMode="auto"
        />
      </ContextMenuProvider>,
    )

    const specFile = new File(['# Spec\nBody'], 'spec.md', { type: 'text/markdown' })
    const scriptFile = new File(['public class Player {}'], 'Player.cs', { type: 'text/plain' })

    const fileEntry = {
      isFile: true,
      isDirectory: false,
      name: 'spec.md',
      file: (cb: (f: File) => void) => cb(specFile),
    }
    const folderEntry = {
      isFile: false,
      isDirectory: true,
      name: 'Scripts',
      createReader: () => {
        let exhausted = false
        return {
          readEntries: (cb: (entries: unknown[]) => void) => {
            if (exhausted) {
              cb([])
              return
            }
            exhausted = true
            cb([{
              isFile: true,
              isDirectory: false,
              name: 'Player.cs',
              file: (cbFile: (f: File) => void) => cbFile(scriptFile),
            }])
          },
        }
      },
    }

    const chatMain = container.querySelector('.chat-main')!
    fireEvent.drop(chatMain, {
      dataTransfer: {
        types: ['Files'],
        files: [],
        items: [
          { webkitGetAsEntry: () => fileEntry },
          { webkitGetAsEntry: () => folderEntry },
        ],
      },
    })

    await waitFor(() => expect(uploadContextFile).toHaveBeenCalledWith(
      seat.id,
      expect.objectContaining({ fileName: 'spec.md' }),
    ))
    await waitFor(() => expect(uploadContextFolder).toHaveBeenCalledWith(
      seat.id,
      expect.objectContaining({
        folderName: 'Scripts',
        entries: [expect.objectContaining({ relativePath: 'Player.cs' })],
      }),
    ))

    const draftBar = await screen.findByLabelText('待发送文件与文件夹')
    expect(within(draftBar).getByText('spec.md')).toBeTruthy()
    expect(within(draftBar).getByText('Scripts')).toBeTruthy()

    // Click DraftContextChip to open preview dialog & load content
    const specChipButton = within(draftBar).getByText('spec.md').closest('button')!
    const scriptsChipButton = within(draftBar).getByText('Scripts').closest('button')!
    await waitFor(() => {
      expect(specChipButton.disabled).toBe(false)
      expect(scriptsChipButton.disabled).toBe(false)
    })
    fireEvent.click(specChipButton)

    await waitFor(() => expect(readContextContent).toHaveBeenCalledWith(seat.id, fileCtx.contextId))
    const dialog = await screen.findByRole('dialog')
    expect(within(dialog).getByText(/Full preview from server/)).toBeTruthy()
    fireEvent.click(within(dialog).getByRole('button', { name: '关闭' }))

    // Send message with uploaded contextIds
    const textbox = screen.getByRole('textbox', { name: '消息内容' })
    fireEvent.change(textbox, { target: { value: '请检查附件内容' } })
    const sendButton = screen.getByRole('button', { name: '发送' }) as HTMLButtonElement
    await waitFor(() => expect(sendButton.disabled).toBe(false))
    fireEvent.click(sendButton)

    await waitFor(() => expect(send).toHaveBeenCalledWith(
      seat.id,
      expect.objectContaining({
        prompt: '请检查附件内容',
        contextIds: [fileCtx.contextId, folderCtx.contextId],
      }),
    ))

    // Render transcript userMessage with contextAttachments -> MessageContextChips
    const sentRequest = (send.mock.calls[0] as unknown[])[1] as { clientRequestId: string }
    rerender(
      <ContextMenuProvider>
        <Chat
          workbench={workbench}
          seat={seat}
          title={seat.title}
          target={target}
          transcript={{
            ...emptyTranscript,
            ready: true,
            snapshotWatermark: 2,
            items: [{
              itemId: `user:${sentRequest.clientRequestId}`,
              seatId: seat.id,
              turnId: 'turn-ctx-1',
              kind: 'userMessage',
              status: 'completed',
              text: '请检查附件内容',
              seq: 1,
              updatedAt: timestamp,
              contextAttachments: [fileCtx, folderCtx],
            }],
          }}
          online={true}
          collapseSteps={false}
          typewriter={false}
          defaultPermissionMode="auto"
        />
      </ContextMenuProvider>,
    )

    const msgContexts = await screen.findByLabelText('消息附件与上下文')
    expect(within(msgContexts).getByText('spec.md')).toBeTruthy()
    expect(within(msgContexts).getByText('Scripts')).toBeTruthy()
    workbench.stop()
  })

  it('links folder via 连接文件夹, switches workingDirectory via 切换目录, and renders SeatLinkedContextBar', async () => {
    vi.stubGlobal('WebSocket', TestSocket)
    stubAggregatedModelsFetch()

    const generalWs: WorkbenchWorkspace = {
      ...workspace,
      id: 'ws-general',
      name: '自由对话',
      rootPath: 'C:\\GeneralRoot',
      isGeneral: true,
    }
    const generalGrp: WorkbenchThreadGroup = {
      ...group,
      id: 'grp-gen',
      workspaceId: generalWs.id,
    }
    const generalSeat: WorkbenchSeatSession = {
      ...seat,
      id: 'seat-gen',
      groupId: generalGrp.id,
      workspaceId: generalWs.id,
      workingDirectory: generalWs.rootPath,
      linkedContexts: [],
    }
    const linkedCtx: WorkbenchContextAttachment = {
      contextId: 'ctx-linked-1',
      kind: 'folder',
      name: 'ExternalAssets',
      source: 'linked',
      path: 'C:\\External\\ExternalAssets',
      mimeType: 'inode/directory',
      sizeBytes: 120,
      fileCount: 3,
      lineCount: 0,
      isText: true,
      truncated: false,
      previewText: 'Prefab.prefab',
      url: `/api/v1/seats/${generalSeat.id}/contexts/ctx-linked-1/content`,
    }

    const pickFolder = vi.fn()
      .mockResolvedValueOnce({ supported: true, cancelled: false, path: 'C:\\External\\ExternalAssets' })
      .mockResolvedValueOnce({ supported: true, cancelled: false, path: 'C:\\External\\ProjectNext' })
    const linkSeatContext = vi.fn(async () => ({
      items: [linkedCtx],
      seat: { ...generalSeat, linkedContexts: [linkedCtx] },
    }))
    const updateSeat = vi.fn(async (_seatId: string, patch: { workingDirectory?: string | null }) => ({
      ...generalSeat,
      linkedContexts: [linkedCtx],
      workingDirectory: patch.workingDirectory ?? generalSeat.workingDirectory,
    }))

    const api = {
      ...createApi('test-tok'),
      bootstrap: vi.fn(async () => ({
        ...bootstrap,
        workspaces: [generalWs],
        groups: [generalGrp],
        seats: [generalSeat],
      })),
      pickFolder,
      linkSeatContext,
      updateSeat,
      history: vi.fn(async (): Promise<WorkbenchHistoryResponse> => ({
        seat: generalSeat,
        items: [],
        receipts: [],
        watermarkSeq: 0,
        deliveryUnknownPending: false,
      })),
    }
    const workbench = createWorkbench(api, () => 'ws://127.0.0.1/ws/v1?token=test')
    workbench.start()
    TestSocket.connections[0].open()
    await waitFor(() => expect(workbench.store.getState().bootstrapReady).toBe(true))

    function LiveChatWrapper() {
      const liveSeat = useStore(workbench.store, (s) => s.seats.find((x) => x.id === generalSeat.id)!)
      return (
        <Chat
          workbench={workbench}
          seat={liveSeat}
          title={liveSeat.title}
          target={target}
          transcript={{ ...emptyTranscript, ready: true, items: [] }}
          online={true}
          collapseSteps={false}
          typewriter={false}
          defaultPermissionMode="auto"
        />
      )
    }

    render(
      <ContextMenuProvider>
        <LiveChatWrapper />
      </ContextMenuProvider>,
    )

    const contextBar = screen.getByLabelText('对话上下文与目录')
    expect(within(contextBar).getByText('自由对话（未绑定项目）')).toBeTruthy()

    // 1. Click 连接文件夹 -> pickFolder + linkSeatContext(..., bindToSeat: true)
    fireEvent.click(screen.getByRole('button', { name: '连接文件夹' }))

    await waitFor(() => expect(linkSeatContext).toHaveBeenCalledWith(
      generalSeat.id,
      { paths: ['C:\\External\\ExternalAssets'], bindToSeat: true },
    ))
    expect(await within(contextBar).findByText('ExternalAssets')).toBeTruthy()

    // 2. Click 切换目录 -> pickFolder + updateSeat({ workingDirectory })
    fireEvent.click(within(contextBar).getByRole('button', { name: /切换目录/ }))

    await waitFor(() => expect(updateSeat).toHaveBeenCalledWith(
      generalSeat.id,
      { workingDirectory: 'C:\\External\\ProjectNext' },
    ))
    expect(await within(contextBar).findByText('目录: ProjectNext')).toBeTruthy()
    expect(pickFolder).toHaveBeenCalledTimes(2)
    workbench.stop()
  })

  it('clears chat-drop-overlay immediately when dropping onto composer or cancelling drag via Escape/blur', async () => {
    vi.stubGlobal('WebSocket', TestSocket)
    stubAggregatedModelsFetch()

    const fileCtx: WorkbenchContextAttachment = {
      contextId: 'ctx-drop-comp-1',
      kind: 'file',
      name: 'notes.txt',
      source: 'upload',
      path: 'C:\\BDTool\\Contexts\\notes.txt',
      mimeType: 'text/plain',
      sizeBytes: 12,
      fileCount: 1,
      lineCount: 1,
      isText: true,
      truncated: false,
      previewText: 'hello world',
      url: `/api/v1/seats/${seat.id}/contexts/ctx-drop-comp-1/content`,
    }
    const uploadContextFile = vi.fn(async () => fileCtx)
    const api = {
      ...createApi('test-tok'),
      bootstrap: vi.fn(async () => ({ ...bootstrap, workspaces: [workspace], groups: [group], seats: [seat] })),
      uploadContextFile,
      history: vi.fn(async (): Promise<WorkbenchHistoryResponse> => ({
        seat, items: [], receipts: [], watermarkSeq: 0, deliveryUnknownPending: false,
      })),
    }
    const workbench = createWorkbench(api, () => 'ws://127.0.0.1/ws/v1?token=test')
    workbench.start()
    TestSocket.connections[0].open()
    await waitFor(() => expect(workbench.store.getState().bootstrapReady).toBe(true))

    const { container } = render(
      <ContextMenuProvider>
        <Chat
          workbench={workbench}
          seat={seat}
          title={seat.title}
          target={target}
          transcript={{ ...emptyTranscript, ready: true, items: [] }}
          online={true}
          collapseSteps={false}
          typewriter={false}
          defaultPermissionMode="auto"
        />
      </ContextMenuProvider>,
    )

    const composer = screen.getByRole('textbox', { name: '消息内容' }).closest('form')!
    const chatMain = container.querySelector('.chat-main')!

    // 1. Drag over composer bubbles up to chat-main and renders .chat-drop-overlay
    fireEvent.dragOver(composer, { dataTransfer: { types: ['Files'] } })
    expect(container.querySelector('.chat-drop-overlay')).toBeTruthy()
    expect(chatMain.classList.contains('chat-main-dragging')).toBe(true)
    expect(composer.classList.contains('composer-dragging')).toBe(true)

    // 2. Drop onto composer (even with stopPropagation) clears BOTH overlays immediately
    const droppedFile = new File(['hello world'], 'notes.txt', { type: 'text/plain' })
    fireEvent.drop(composer, {
      dataTransfer: { types: ['Files'], files: [droppedFile] },
    })
    expect(container.querySelector('.chat-drop-overlay')).toBeNull()
    expect(chatMain.classList.contains('chat-main-dragging')).toBe(false)
    expect(composer.classList.contains('composer-dragging')).toBe(false)
    await waitFor(() => expect(uploadContextFile).toHaveBeenCalledTimes(1))

    // 3. Drag over chat-main then cancel via Escape / window dragend / blur clears overlay
    fireEvent.dragOver(chatMain, { dataTransfer: { types: ['Files'] } })
    expect(container.querySelector('.chat-drop-overlay')).toBeTruthy()
    fireEvent.keyDown(window, { key: 'Escape' })
    expect(container.querySelector('.chat-drop-overlay')).toBeNull()

    fireEvent.dragOver(chatMain, { dataTransfer: { types: ['Files'] } })
    expect(container.querySelector('.chat-drop-overlay')).toBeTruthy()
    fireEvent(document, new Event('dragleave', { bubbles: false }))
    expect(container.querySelector('.chat-drop-overlay')).toBeNull()

    workbench.stop()
  })

  it('displays external read-only access hint in EditWorkspace and submits secondary rootPaths', async () => {
    vi.stubGlobal('WebSocket', TestSocket)
    stubAggregatedModelsFetch()

    const secondaryDir = 'D:\\ExternalAssets'
    const addedDir = 'D:\\ReferenceArt'
    const project: WorkbenchWorkspace = {
      ...workspace,
      rootPaths: [workspace.rootPath, secondaryDir],
    }
    const updateWorkspace = vi.fn(async (_id: string, patch: { name?: string; rootPaths?: string[] }) => ({
      ...project,
      name: patch.name ?? project.name,
      rootPath: patch.rootPaths?.[0] ?? project.rootPath,
      rootPaths: patch.rootPaths ?? project.rootPaths,
    }))
    const api = {
      ...createApi('test-tok'),
      bootstrap: vi.fn(async () => ({ ...bootstrap, workspaces: [project], groups: [group], seats: [seat] })),
      updateWorkspace,
    }
    const workbench = createWorkbench(api, () => 'ws://127.0.0.1/ws/v1?token=test')
    const close = vi.fn()
    const remove = vi.fn()

    render(
      <EditWorkspace
        workbench={workbench}
        project={project}
        close={close}
        remove={remove}
      />,
    )

    const foldersGroup = screen.getByRole('group', { name: '源文件夹' })
    const hint = foldersGroup.querySelector('.workspace-folders-hint')
    expect(hint).toBeTruthy()
    expect(hint!.textContent).toContain('只读外部访问权限')
    expect(hint!.textContent).toContain('unity.asset.import-external')

    fireEvent.click(within(foldersGroup).getByRole('button', { name: '手动添加路径' }))
    fireEvent.change(within(foldersGroup).getByRole('textbox', { name: '目录路径' }), {
      target: { value: addedDir },
    })
    fireEvent.click(within(foldersGroup).getByRole('button', { name: '添加路径' }))
    fireEvent.click(screen.getByRole('button', { name: '保存' }))

    await waitFor(() => expect(updateWorkspace).toHaveBeenCalledWith(project.id, {
      name: project.name,
      rootPaths: [workspace.rootPath, secondaryDir, addedDir],
    }))
    expect(close).toHaveBeenCalledTimes(1)

    workbench.stop()
  })
})
