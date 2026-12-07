// @vitest-environment jsdom

import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterAll, afterEach, beforeAll, expect, it, vi } from 'vitest'
import { PreviewPanel } from './components/PreviewPanel'
import { createApi } from './lib/api'
import { seat } from './test/fixtures'

const dialogPrototype = HTMLDialogElement.prototype
const originalDialogMethods = ['showModal', 'close'].map((name) => [name, Object.getOwnPropertyDescriptor(dialogPrototype, name)] as const)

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
})

it('renders text preview with line numbers and highlights the requested line range', async () => {
  const previewOutput = vi.fn(async () => ({
    path: 'C:/project/Assets/Scripts/Player.cs',
    url: '',
    kind: 'text' as const,
    content: 'using UnityEngine;\npublic class Player {\n  void Update() {}\n}',
    language: 'cs',
    lineCount: 4,
    truncated: false,
    sizeBytes: 64,
    mimeType: 'text/x-csharp; charset=utf-8',
  }))

  const view = render(
    <PreviewPanel
      seatId={seat.id}
      target={{ path: 'Assets/Scripts/Player.cs', line: 2, endLine: 3, nonce: 1 }}
      api={{ ...createApi('test'), previewOutput }}
    />,
  )

  expect(await screen.findByText('Player.cs')).toBeTruthy()
  expect(previewOutput).toHaveBeenCalledWith(seat.id, { path: 'Assets/Scripts/Player.cs' })
  const activeLines = Array.from(view.container.querySelectorAll('.preview-line-active')).map((el) =>
    el.getAttribute('data-line'),
  )
  expect(activeLines).toEqual(['2', '3'])
})

it('supports markdown rendered and source toggle', async () => {
  const previewOutput = vi.fn(async () => ({
    path: 'C:/project/README.md',
    url: '',
    kind: 'text' as const,
    content: '# 标题\n\n正文段落',
    language: 'markdown',
    lineCount: 3,
    truncated: false,
    sizeBytes: 24,
    mimeType: 'text/markdown; charset=utf-8',
  }))

  const view = render(
    <PreviewPanel
      seatId={seat.id}
      target={{ path: 'README.md', nonce: 1 }}
      api={{ ...createApi('test'), previewOutput }}
    />,
  )

  await waitFor(() => expect(view.container.querySelector('.preview-markdown h1')?.textContent).toBe('标题'))
  fireEvent.click(screen.getByRole('button', { name: '源码' }))
  expect(view.container.querySelector('.preview-code')).toBeTruthy()
  expect(screen.getByText('# 标题')).toBeTruthy()
  fireEvent.click(screen.getByRole('button', { name: '渲染' }))
  expect(view.container.querySelector('.preview-markdown h1')?.textContent).toBe('标题')
})

it('renders image preview with zoom dialog', async () => {
  const previewOutput = vi.fn(async () => ({
    path: 'C:/project/shot.png',
    url: '/outputs/token123',
    kind: 'image' as const,
    sizeBytes: 2048,
    mimeType: 'image/png',
  }))

  render(
    <PreviewPanel
      seatId={seat.id}
      target={{ path: 'shot.png', nonce: 1 }}
      api={{ ...createApi('test'), previewOutput }}
    />,
  )

  const img = await screen.findByRole('img', { name: 'shot.png' })
  expect(img.getAttribute('src')).toBe('/outputs/token123')
  fireEvent.click(screen.getByRole('button', { name: '大图' }))
  expect(screen.getByRole('dialog')).toBeTruthy()
})
