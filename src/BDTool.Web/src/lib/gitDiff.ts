export interface ParsedDiffLine {
  kind: 'hunk' | 'added' | 'removed' | 'context' | 'meta'
  line: string
  left?: number
  right?: number
}

export function parseDiff(text: string): ParsedDiffLine[] {
  let left: number | undefined
  let right: number | undefined
  return text.replace(/\r\n/g, '\n').replace(/\n$/, '').split('\n').map((line) => {
    const hunk = /^@@ -(\d+)(?:,\d+)? \+(\d+)(?:,\d+)? @@/.exec(line)
    if (hunk) {
      left = Number(hunk[1])
      right = Number(hunk[2])
      return { kind: 'hunk', line }
    }
    if (line.startsWith('diff --git') || line.startsWith('diff --no-index')) {
      left = undefined
      right = undefined
    }
    if (left !== undefined && right !== undefined) {
      if (line.startsWith('+')) return { kind: 'added', line, right: right++ }
      if (line.startsWith('-')) return { kind: 'removed', line, left: left++ }
      if (line.startsWith(' ')) return { kind: 'context', line, left: left++, right: right++ }
    }
    return { kind: 'meta', line }
  })
}
