export type MediaKind = 'image' | 'video' | 'audio'
export type OutputLink = { path: string; line?: number; endLine?: number } | { url: string }

const absolutePath = /^[a-z]:[/\\]/i
const apparentFile = /(?:^|[/\\])[^/\\]+\.[a-z0-9][a-z0-9._-]*$/i
const codeExtension = /\.[a-z0-9][a-z0-9._-]*$/i

export function outputLink(href: string): OutputLink | undefined {
  if (/^https?:\/\//i.test(href)) {
    try {
      const url = new URL(href)
      if (!url.username && !url.password) return { url: url.href }
    } catch { return }
    return
  }

  let path = href
  if (/^file:/i.test(path)) {
    if (!/^file:\/\/\/[a-z]:[/\\]/i.test(path)) return
    path = path.slice(8)
  } else if (/^\/[a-z]:[/\\]/i.test(path)) path = path.slice(1)
  try { path = decodeURIComponent(path) } catch { return }

  let line: number | undefined
  let endLine: number | undefined
  const hashMatch = /#L(\d+)(?:-L?(\d+))?$/i.exec(path)
  if (hashMatch) {
    line = Number(hashMatch[1])
    if (hashMatch[2]) endLine = Number(hashMatch[2])
    path = path.slice(0, hashMatch.index)
  } else {
    const colonMatch = /:(\d+)(?::\d+)?$/.exec(path)
    if (colonMatch && colonMatch.index > 1) {
      line = Number(colonMatch[1])
      path = path.slice(0, colonMatch.index)
    }
  }

  const local = absolutePath.test(path)
  const relative = !/^[\\/]/.test(path) && !path.includes(':') &&
    (apparentFile.test(path) || /^\.[/\\]/.test(path))
  if ((local || relative) && !/[\x00-\x1f\x7f"<>|?*]/.test(path) && path.length <= 2048) {
    const link: OutputLink = { path }
    if (line !== undefined && Number.isFinite(line) && line > 0) link.line = line
    if (endLine !== undefined && Number.isFinite(endLine) && endLine > 0) link.endLine = endLine
    return link
  }
}

export function outputCodePath(text: string): OutputLink | undefined {
  const link = outputLink(text)
  if (!link || !('path' in link)) return undefined
  if (/^(?:file:|\/?[a-z]:[/\\]|\.\.?[/\\])/i.test(text)) return link
  if (!/\s/.test(text) && /[/\\]/.test(text) && codeExtension.test(link.path)) return link
  return undefined
}

export function mediaKind(link: OutputLink): MediaKind | undefined {
  const path = 'path' in link ? link.path : new URL(link.url).pathname
  if (/\.(?:png|gif|jpe?g|webp|avif|bmp|svg)$/i.test(path)) return 'image'
  if (/\.(?:mp4|m4v|mov|webm|ogv)$/i.test(path)) return 'video'
  if (/\.(?:mp3|wav|ogg|oga|m4a|flac)$/i.test(path)) return 'audio'
}

export function openWebOutput(url: string) {
  window.open(url, '_blank', 'noopener,noreferrer')
}
