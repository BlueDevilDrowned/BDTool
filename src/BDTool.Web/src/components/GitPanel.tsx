import { useCallback, useEffect, useRef, useState } from 'react'
import { CircleCheck, Copy, File, FileCode2, GitBranch, GitCommitHorizontal, RefreshCw, X } from 'lucide-react'
import type { WorkbenchGitDiffResult, WorkbenchGitFileStatus, WorkbenchGitSnapshot } from '../types/workbench'
import type { Workbench } from '../store/workbenchStore'
import { errorText } from '../lib/api'
import { copyText } from '../lib/clipboard'
import { parseDiff } from '../lib/gitDiff'
import { useContextMenu } from './ContextMenu'
import GitGraphView from './GitGraphView'
import { ErrorLine, IconButton } from './ui'

export { parseDiff }

interface FileEntry {
  file: WorkbenchGitFileStatus
  staged: boolean
  status: string
}

function FileSection({ title, entries, active, choose, onRefresh }: {
  title: string; entries: FileEntry[]; active: FileEntry | null; choose: (entry: FileEntry) => void; onRefresh: () => void
}) {
  const { openContextMenu } = useContextMenu()
  if (!entries.length) return null
  return <details className="git-section" open>
    <summary>{title}<span className="count">{entries.length}</span></summary>
    {entries.map((entry) => {
      const { file } = entry
      const name = file.path.split(/[\\/]/).at(-1)
      const selected = active?.file.path === file.path && active.staged === entry.staged
      return <button type="button" className={`git-file ${selected ? 'selected' : ''}`} key={file.path} title={file.path}
        aria-pressed={selected} onClick={() => choose(entry)}
        onContextMenu={(event) => openContextMenu(event, [
          { id: 'git-diff', label: '查看 Diff 详情', icon: <FileCode2 size={13} />, onSelect: () => choose(entry) },
          { id: 'git-copy', label: '复制相对路径', icon: <Copy size={13} />, onSelect: () => { void copyText(file.path).catch(() => {}) } },
          { id: 'sep-git', separator: true },
          { id: 'git-refresh', label: '刷新 Git 状态', icon: <RefreshCw size={13} />, onSelect: onRefresh },
        ])}>
        {file.isBinary ? <File size={15} /> : <FileCode2 size={15} />}
        <span className="truncate">{name}</span>
        {file.additions > 0 && <span className="additions">+{file.additions}</span>}
        {file.deletions > 0 && <span className="deletions">−{file.deletions}</span>}
        <span className="git-file-status">{entry.status}</span>
      </button>
    })}
  </details>
}

export default function GitPanel({ workbench, workspaceId, active, revision }: {
  workbench: Workbench; workspaceId: string; active: boolean; revision: number
}) {
  const [mode, setMode] = useState<'changes' | 'graph'>('changes')
  const [lastSnapshot, setSnapshot] = useState<WorkbenchGitSnapshot>()
  const snapshot = lastSnapshot?.workspaceId === workspaceId ? lastSnapshot : undefined
  const [error, setError] = useState('')
  const [loading, setLoading] = useState(false)
  const [picked, setPicked] = useState<{ project: string; entry: FileEntry }>()
  const selection = picked?.project === workspaceId ? picked.entry : null
  const [diff, setDiff] = useState<WorkbenchGitDiffResult>()
  const [diffError, setDiffError] = useState('')
  const statusVersion = useRef(0)
  const diffVersion = useRef(0)

  const load = useCallback(async () => {
    if (!workspaceId || !active) return
    const version = ++statusVersion.current
    setLoading(true)
    setError('')
    try {
      const result = await workbench.api.gitStatus(workspaceId)
      if (version === statusVersion.current) setSnapshot(result)
    } catch (failure) {
      if (version === statusVersion.current) setError(errorText(failure))
    } finally {
      if (version === statusVersion.current) setLoading(false)
    }
  }, [workspaceId, workbench, active])

  const requestDiff = useCallback(async (entry: FileEntry) => {
    const version = ++diffVersion.current
    setDiff(undefined)
    setDiffError('')
    try {
      const result = await workbench.api.gitDiff(workspaceId, entry.file.path, entry.staged)
      if (version === diffVersion.current) setDiff(result)
    } catch (failure) {
      if (version === diffVersion.current) setDiffError(errorText(failure))
    }
  }, [workspaceId, workbench])

  useEffect(() => {
    void load()
    return () => { statusVersion.current++ }
  }, [load, revision])

  useEffect(() => {
    if (active && selection) void requestDiff(selection)
    return () => { diffVersion.current++ }
  }, [active, selection, requestDiff, revision])

  const files = snapshot?.fileList ?? (snapshot as unknown as { files?: WorkbenchGitFileStatus[] })?.files ?? []
  const changed = (value: string) => !!value.trim() && value !== '.'
  const staged = files.filter((file) => !file.isUntracked && changed(file.indexStatus)).map((file) => ({ file, staged: true, status: file.indexStatus }))
  const unstaged = files.filter((file) => !file.isUntracked && changed(file.worktreeStatus)).map((file) => ({ file, staged: false, status: file.worktreeStatus }))
  const untracked = files.filter((file) => file.isUntracked).map((file) => ({ file, staged: false, status: '?' }))
  const stats = files.reduce((sum, file) => ({ additions: sum.additions + file.additions, deletions: sum.deletions + file.deletions }), { additions: 0, deletions: 0 })
  const choose = (entry: FileEntry) => setPicked({ project: workspaceId, entry })

  return <section className="inspector-card" aria-label="Git Diff">
    <header className="inspector-section-header">
      <div className="segmented git-mode-tabs" role="tablist" aria-label="Git 视图切换">
        <button type="button" role="tab" aria-selected={mode === 'changes'} aria-pressed={mode === 'changes'} onClick={() => setMode('changes')}>
          更改{files.length > 0 && <span className="git-mode-count">{files.length}</span>}
        </button>
        <button type="button" role="tab" aria-selected={mode === 'graph'} aria-pressed={mode === 'graph'} onClick={() => setMode('graph')}>
          <GitBranch size={12} />分支图
        </button>
      </div>
      {mode === 'changes' && (
        <IconButton label="刷新 Git 状态" disabled={loading || !workspaceId || !active} onClick={() => { void load(); if (selection) void requestDiff(selection) }}><RefreshCw size={14} className={loading ? 'spin' : ''} /></IconButton>
      )}
    </header>
    {snapshot?.isGitRepository && <div className="git-ref">
      <span title={snapshot.branch}><GitBranch size={14} /><strong className="truncate">{snapshot.branch}</strong></span>
      {snapshot.headSha && <span title={snapshot.headSha} className="mono"><GitCommitHorizontal size={15} />{snapshot.headSha.slice(0, 8)}</span>}
    </div>}
    {mode === 'graph' ? (
      <GitGraphView workbench={workbench} workspaceId={workspaceId} active={active && mode === 'graph'} revision={revision} />
    ) : (
      <>
        <ErrorLine>{error}</ErrorLine>
        {!workspaceId && <p className="panel-empty">选择工作区以查看 Git 变更</p>}
        {loading && !snapshot && !error && <p className="panel-empty">正在读取 Git 状态…</p>}
        {snapshot && !snapshot.isGitRepository && <p className="panel-empty">当前目录未初始化 Git</p>}
        {snapshot?.isGitRepository && <>
          {snapshot.isEmptyRepo && <p className="panel-empty">此仓库尚无提交</p>}
          {!files.length && !snapshot.isEmptyRepo && <div className="panel-empty clean-git"><CircleCheck size={17} />工作区无改动</div>}
          {!!files.length && <><div className="git-total"><span>未提交的变更</span><span className="additions">+{stats.additions}</span><span className="deletions">−{stats.deletions}</span></div>
            <div className="git-files">
              <FileSection title="已暂存" entries={staged} active={selection} choose={choose} onRefresh={() => void load()} />
              <FileSection title="未暂存" entries={unstaged} active={selection} choose={choose} onRefresh={() => void load()} />
              <FileSection title="未跟踪" entries={untracked} active={selection} choose={choose} onRefresh={() => void load()} />
            </div></>}
        </>}
        {selection && <section className="diff-view" aria-label="文件差异">
          <header><span className="truncate" title={selection.file.path}>{selection.file.path}</span><IconButton label="关闭文件差异" onClick={() => setPicked(undefined)}><X size={14} /></IconButton></header>
          <ErrorLine>{diffError}</ErrorLine>
          {!diff && !diffError && <p className="panel-empty">正在读取差异…</p>}
          {diff?.isBinary ? <p className="panel-empty">二进制文件，无法显示文本差异</p> : diff && !diff.diffText ? <p className="panel-empty">无文本差异</p> : diff &&
            <div className="diff-scroll" tabIndex={0}>
              <table className="diff-table" aria-label="统一差异">
                <tbody>{parseDiff(diff.diffText).map(({ kind, line, left, right }, index) => <tr className={kind} key={index}>
                  <td className="line-number">{left}</td><td className="line-number">{right}</td><td className="line-source">{line || ' '}</td>
                </tr>)}</tbody>
              </table>
            </div>}
        </section>}
      </>
    )}
  </section>
}
