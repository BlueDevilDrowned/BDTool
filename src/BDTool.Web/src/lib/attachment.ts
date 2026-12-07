export const imageMimeTypes = ['image/png', 'image/jpeg', 'image/webp', 'image/gif']
export const maxImages = 8
export const maxImageBytes = 10 * 1024 * 1024
export const maxContextFiles = 16
export const maxContextFileBytes = 20 * 1024 * 1024
export const maxFolderFiles = 250
export const maxFolderTotalBytes = 24 * 1024 * 1024

const ignoredFolders = new Set(['.git', '.svn', '.hg', 'node_modules', 'Library', 'Temp', 'Logs', 'obj', 'bin', '.vs', '.idea', 'dist', 'build'])

export function readImage(file: File) {
  return readFileBase64(file)
}

export function readFileBase64(file: File) {
  return new Promise<string>((resolve, reject) => {
    const reader = new FileReader()
    reader.onload = () => {
      const text = String(reader.result ?? '')
      const comma = text.indexOf(',')
      resolve(comma >= 0 ? text.slice(comma + 1) : '')
    }
    reader.onerror = () => reject(reader.error)
    reader.readAsDataURL(file)
  })
}

export function isImageFile(file: File) {
  if (imageMimeTypes.includes(file.type)) return true
  const lower = file.name.toLowerCase()
  return lower.endsWith('.png') || lower.endsWith('.jpg') || lower.endsWith('.jpeg') || lower.endsWith('.webp') || lower.endsWith('.gif')
}

export function formatBytes(bytes: number) {
  if (!Number.isFinite(bytes) || bytes <= 0) return '0 B'
  if (bytes < 1024) return `${bytes} B`
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`
  return `${(bytes / (1024 * 1024)).toFixed(1)} MB`
}

export interface DroppedFolder {
  name: string
  entries: { relativePath: string; file: File }[]
}

export interface DroppedBatch {
  images: File[]
  files: File[]
  folders: DroppedFolder[]
}

type WebkitEntry = {
  isFile: boolean
  isDirectory: boolean
  name: string
  file?: (success: (file: File) => void, error?: (err: unknown) => void) => void
  createReader?: () => { readEntries: (success: (entries: WebkitEntry[]) => void, error?: (err: unknown) => void) => void }
}

function readEntryFile(entry: WebkitEntry): Promise<File | undefined> {
  return new Promise((resolve) => {
    if (!entry.file) { resolve(undefined); return }
    entry.file((file) => resolve(file), () => resolve(undefined))
  })
}

function readAllDirectoryEntries(reader: NonNullable<WebkitEntry['createReader']> extends () => infer R ? R : never): Promise<WebkitEntry[]> {
  return new Promise((resolve) => {
    const all: WebkitEntry[] = []
    function next() {
      reader.readEntries((batch) => {
        if (!batch.length) { resolve(all); return }
        all.push(...batch)
        next()
      }, () => resolve(all))
    }
    next()
  })
}

async function walkDirectory(
  entry: WebkitEntry,
  prefix: string,
  out: { relativePath: string; file: File }[],
  budget: { bytes: number },
): Promise<void> {
  if (out.length >= maxFolderFiles || budget.bytes >= maxFolderTotalBytes) return
  if (!entry.createReader) return
  const children = await readAllDirectoryEntries(entry.createReader())
  for (const child of children) {
    if (out.length >= maxFolderFiles || budget.bytes >= maxFolderTotalBytes) break
    if (child.isDirectory) {
      if (ignoredFolders.has(child.name)) continue
      await walkDirectory(child, prefix ? `${prefix}/${child.name}` : child.name, out, budget)
    } else if (child.isFile) {
      const file = await readEntryFile(child)
      if (!file) continue
      if (budget.bytes + file.size > maxFolderTotalBytes) continue
      budget.bytes += file.size
      out.push({ relativePath: prefix ? `${prefix}/${child.name}` : child.name, file })
    }
  }
}

export async function extractDroppedBatch(dataTransfer: DataTransfer): Promise<DroppedBatch> {
  const images: File[] = []
  const files: File[] = []
  const folders: DroppedFolder[] = []

  const items = Array.from(dataTransfer.items ?? [])
  const entries = items
    .map((item) => (item as DataTransferItem & { webkitGetAsEntry?: () => unknown }).webkitGetAsEntry?.() as WebkitEntry | null | undefined)
    .filter((entry): entry is WebkitEntry => !!entry)

  if (entries.length > 0) {
    for (const entry of entries) {
      if (entry.isDirectory) {
        const collected: { relativePath: string; file: File }[] = []
        await walkDirectory(entry, '', collected, { bytes: 0 })
        folders.push({ name: entry.name || 'folder', entries: collected })
      } else if (entry.isFile) {
        const file = await readEntryFile(entry)
        if (!file) continue
        if (isImageFile(file)) images.push(file)
        else files.push(file)
      }
    }
    return { images, files, folders }
  }

  for (const file of Array.from(dataTransfer.files ?? [])) {
    if (isImageFile(file)) images.push(file)
    else files.push(file)
  }
  return { images, files, folders }
}

export function groupDirectoryInputFiles(fileList: File[]): DroppedFolder[] {
  const grouped = new Map<string, { relativePath: string; file: File }[]>()
  for (const file of fileList) {
    const rel = (file as File & { webkitRelativePath?: string }).webkitRelativePath || file.name
    const parts = rel.split('/').filter(Boolean)
    const rootName = parts.length > 1 ? parts[0] : 'folder'
    const innerRel = parts.length > 1 ? parts.slice(1).join('/') : file.name
    if (parts.some((p) => ignoredFolders.has(p))) continue
    const bucket = grouped.get(rootName) ?? []
    if (bucket.length < maxFolderFiles) {
      bucket.push({ relativePath: innerRel, file })
    }
    grouped.set(rootName, bucket)
  }
  return [...grouped.entries()].map(([name, entries]) => ({ name, entries }))
}
