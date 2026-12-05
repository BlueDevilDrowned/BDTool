import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { Copy, GitBranch, GitCommitHorizontal, GitMerge, RefreshCw, Tag, X } from 'lucide-react'
import type {
  WorkbenchGitBranch, WorkbenchGitCommit, WorkbenchGitCommitDetail, WorkbenchGitGraph,
} from '../types/workbench'
import type { Workbench } from '../store/workbenchStore'
import { errorText } from '../lib/api'
import { copyText } from '../lib/clipboard'
import { parseDiff } from '../lib/gitDiff'
import { relativeTime } from '../lib/time'
import { useContextMenu } from './ContextMenu'
import { ErrorLine, IconButton } from './ui'

export const GRAPH_LANE_COLORS = [
  'var(--brand)',
  'var(--ready)',
  '#60A5FA',
  '#D9A84E',
  '#A78BFA',
  '#F472B6',
] as const

export interface GitGraphNode {
  commit: WorkbenchGitCommit
  row: number
  lane: number
  colorIndex: number
}

export interface GitGraphEdge {
  fromRow: number
  fromLane: number
  toRow: number
  toLane: number
  colorIndex: number
  isMerge: boolean
}

export interface GitGraphStub {
  fromRow: number
  fromLane: number
  colorIndex: number
}

export interface GitGraphLayout {
  nodes: GitGraphNode[]
  edges: GitGraphEdge[]
  stubs: GitGraphStub[]
  laneCount: number
}

export function buildGitGraphLayout(commits: WorkbenchGitCommit[]): GitGraphLayout {
  const rowBySha = new Map<string, number>()
  commits.forEach((c, index) => rowBySha.set(c.sha, index))

  const activeLanes: Array<string | null> = []
  const nodes: GitGraphNode[] = []
  const laneBySha = new Map<string, number>()
  let maxLane = 0

  for (let row = 0; row < commits.length; row++) {
    const commit = commits[row]!
    let lane = activeLanes.indexOf(commit.sha)
    if (lane < 0) {
      const free = activeLanes.indexOf(null)
      if (free >= 0) {
        lane = free
        activeLanes[lane] = commit.sha
      } else {
        lane = activeLanes.length
        activeLanes.push(commit.sha)
      }
    }

    // Converge any duplicate lanes expecting this commit into the primary lane
    for (let i = 0; i < activeLanes.length; i++) {
      if (i !== lane && activeLanes[i] === commit.sha) {
        activeLanes[i] = null
      }
    }

    maxLane = Math.max(maxLane, lane)
    laneBySha.set(commit.sha, lane)
    nodes.push({
      commit,
      row,
      lane,
      colorIndex: lane % GRAPH_LANE_COLORS.length,
    })

    // Assign parent expectations for subsequent rows
    const parents = commit.parentShas ?? []
    if (parents.length === 0) {
      activeLanes[lane] = null
    } else {
      const firstParent = parents[0]!
      const existingFirst = activeLanes.indexOf(firstParent)
      if (existingFirst >= 0 && existingFirst !== lane) {
        activeLanes[lane] = null
      } else {
        activeLanes[lane] = firstParent
      }

      for (let pIdx = 1; pIdx < parents.length; pIdx++) {
        const parentSha = parents[pIdx]!
        if (activeLanes.includes(parentSha)) continue
        const free = activeLanes.indexOf(null)
        if (free >= 0) {
          activeLanes[free] = parentSha
          maxLane = Math.max(maxLane, free)
        } else {
          activeLanes.push(parentSha)
          maxLane = Math.max(maxLane, activeLanes.length - 1)
        }
      }
    }

    while (activeLanes.length > 0 && activeLanes[activeLanes.length - 1] === null) {
      activeLanes.pop()
    }
  }

  const edges: GitGraphEdge[] = []
  const stubs: GitGraphStub[] = []

  for (const node of nodes) {
    const parents = node.commit.parentShas ?? []
    parents.forEach((parentSha, idx) => {
      const targetRow = rowBySha.get(parentSha)
      if (targetRow === undefined) {
        stubs.push({ fromRow: node.row, fromLane: node.lane, colorIndex: node.colorIndex })
        return
      }
      const targetLane = laneBySha.get(parentSha) ?? node.lane
      const colorIndex = (idx === 0 ? node.lane : targetLane) % GRAPH_LANE_COLORS.length
      edges.push({
        fromRow: node.row,
        fromLane: node.lane,
        toRow: targetRow,
        toLane: targetLane,
        colorIndex,
        isMerge: idx > 0,
      })
    })
  }

  return { nodes, edges, stubs, laneCount: Math.max(1, maxLane + 1) }
}

const ROW_HEIGHT = 44
const LANE_STEP = 14
const LANE_PAD = 10

function laneX(lane: number) {
  return LANE_PAD + lane * LANE_STEP
}

function rowY(row: number) {
  return row * ROW_HEIGHT + ROW_HEIGHT / 2
}

function edgePath(edge: GitGraphEdge) {
  const x1 = laneX(edge.fromLane)
  const y1 = rowY(edge.fromRow)
  const x2 = laneX(edge.toLane)
  const y2 = rowY(edge.toRow)
  if (x1 === x2) return `M ${x1} ${y1} L ${x2} ${y2}`
  const bend = Math.min(20, Math.abs(y2 - y1) * 0.45)
  return `M ${x1} ${y1} C ${x1} ${y1 + bend}, ${x2} ${y2 - bend}, ${x2} ${y2}`
}

export default function GitGraphView({
  workbench,
  workspaceId,
  active,
  revision,
}: {
  workbench: Workbench
  workspaceId: string
  active: boolean
  revision: number
}) {
  const [scope, setScope] = useState<'all' | 'current'>('all')
  const [showRemoteBranches, setShowRemoteBranches] = useState(false)
  const [graph, setGraph] = useState<WorkbenchGitGraph>()
  const [loading, setLoading] = useState(false)
  const [error, setError] = useState('')
  const [selectedSha, setSelectedSha] = useState('')
  const [detail, setDetail] = useState<WorkbenchGitCommitDetail>()
  const [detailLoading, setDetailLoading] = useState(false)
  const [detailError, setDetailError] = useState('')
  const graphVersion = useRef(0)
  const detailVersion = useRef(0)
  const { openContextMenu } = useContextMenu()

  const loadGraph = useCallback(async () => {
    if (!workspaceId || !active) return
    const version = ++graphVersion.current
    setLoading(true)
    setError('')
    try {
      const res = await workbench.api.gitGraph(workspaceId, scope, 80)
      if (version === graphVersion.current) setGraph(res)
    } catch (failure) {
      if (version === graphVersion.current) setError(errorText(failure))
    } finally {
      if (version === graphVersion.current) setLoading(false)
    }
  }, [workspaceId, active, scope, workbench])

  const loadDetail = useCallback(async (sha: string) => {
    const version = ++detailVersion.current
    setSelectedSha(sha)
    setDetail(undefined)
    setDetailError('')
    setDetailLoading(true)
    try {
      const res = await workbench.api.gitCommit(workspaceId, sha)
      if (version === detailVersion.current) setDetail(res)
    } catch (failure) {
      if (version === detailVersion.current) setDetailError(errorText(failure))
    } finally {
      if (version === detailVersion.current) setDetailLoading(false)
    }
  }, [workspaceId, workbench])

  useEffect(() => {
    setSelectedSha('')
    setDetail(undefined)
    void loadGraph()
    return () => { graphVersion.current++ }
  }, [loadGraph, revision, workspaceId])

  const commits = useMemo(() => graph?.commits ?? [], [graph])
  const layout = useMemo(() => buildGitGraphLayout(commits), [commits])
  const branches = useMemo(() => graph?.branches ?? [], [graph])
  const visibleBranches = useMemo(
    () => (showRemoteBranches ? branches : branches.filter((b) => !b.isRemote)),
    [branches, showRemoteBranches],
  )
  const remoteCount = useMemo(() => branches.filter((b) => b.isRemote).length, [branches])
  const svgWidth = Math.min(140, layout.laneCount * LANE_STEP + LANE_PAD * 2)
  const svgHeight = Math.max(ROW_HEIGHT, layout.nodes.length * ROW_HEIGHT)

  function selectBranch(branch: WorkbenchGitBranch) {
    if (!branch.tipSha) return
    const matching = commits.find((c) => c.sha === branch.tipSha)
    if (matching) {
      void loadDetail(matching.sha)
      document.getElementById(`git-commit-${matching.sha}`)?.scrollIntoView({ block: 'nearest' })
    } else {
      void loadDetail(branch.tipSha)
    }
  }

  return (
    <div className="git-graph-container">
      <div className="git-graph-toolbar">
        <div className="segmented git-scope-tabs" role="group" aria-label="分支显示范围">
          <button type="button" aria-pressed={scope === 'all'} onClick={() => setScope('all')}>全部分支</button>
          <button type="button" aria-pressed={scope === 'current'} onClick={() => setScope('current')}>当前分支</button>
        </div>
        <div className="bdtool-actions">
          {remoteCount > 0 && (
            <button
              type="button"
              className={`bdtool-chip ${showRemoteBranches ? 'selected' : ''}`}
              onClick={() => setShowRemoteBranches((prev) => !prev)}
            >
              远程 ({remoteCount})
            </button>
          )}
          <IconButton label="刷新 Git 分支图" disabled={loading || !workspaceId || !active} onClick={() => void loadGraph()}>
            <RefreshCw size={13} className={loading ? 'spin' : undefined} />
          </IconButton>
        </div>
      </div>

      <ErrorLine>{error}</ErrorLine>
      {!workspaceId && <p className="panel-empty">选择工作区以查看 Git 分支图</p>}
      {loading && !graph && !error && <p className="panel-empty">正在加载分支与提交历史…</p>}
      {graph && !graph.isGitRepository && <p className="panel-empty">当前目录未初始化 Git</p>}
      {graph?.isGitRepository && graph.unbornHead && <p className="panel-empty">此仓库尚无提交记录</p>}

      {graph?.isGitRepository && !graph.unbornHead && (
        <>
          {visibleBranches.length > 0 && (
            <div className="git-branch-strip" aria-label="分支列表">
              {visibleBranches.map((branch) => (
                <button
                  key={branch.fullName}
                  type="button"
                  className={`git-branch-pill ${branch.isCurrent ? 'current' : ''} ${branch.isRemote ? 'remote' : ''}`}
                  title={`${branch.name}${branch.upstream ? ` → ${branch.upstream}` : ''}${branch.trackSummary ? ` (${branch.trackSummary})` : ''}`}
                  onClick={() => selectBranch(branch)}
                >
                  <GitBranch size={11} />
                  <span className="truncate">{branch.name}</span>
                  {branch.trackSummary && <small className="git-track-tag">{branch.trackSummary}</small>}
                </button>
              ))}
            </div>
          )}

          {layout.nodes.length === 0 ? (
            <p className="panel-empty">暂无提交历史</p>
          ) : (
            <div className="git-graph-scroll" role="list" aria-label="Git 提交分支图">
              <div className="git-graph-canvas" style={{ minHeight: `${svgHeight}px` }}>
                <svg
                  className="git-graph-svg"
                  width={svgWidth}
                  height={svgHeight}
                  viewBox={`0 0 ${svgWidth} ${svgHeight}`}
                  aria-hidden="true"
                >
                  {layout.edges.map((edge, idx) => (
                    <path
                      key={`${edge.fromRow}-${edge.toRow}-${idx}`}
                      d={edgePath(edge)}
                      fill="none"
                      stroke={GRAPH_LANE_COLORS[edge.colorIndex]}
                      strokeWidth={edge.isMerge ? 1.6 : 2}
                      strokeOpacity={edge.isMerge ? 0.78 : 0.92}
                      strokeDasharray={edge.isMerge ? '3 2' : undefined}
                    />
                  ))}
                  {layout.stubs.map((stub, idx) => {
                    const x = laneX(stub.fromLane)
                    const y = rowY(stub.fromRow)
                    return (
                      <line
                        key={`stub-${idx}`}
                        x1={x}
                        y1={y}
                        x2={x}
                        y2={Math.min(svgHeight, y + 18)}
                        stroke={GRAPH_LANE_COLORS[stub.colorIndex]}
                        strokeWidth={1.6}
                        strokeDasharray="2 3"
                        strokeOpacity={0.65}
                      />
                    )
                  })}
                  {layout.nodes.map((node) => {
                    const cx = laneX(node.lane)
                    const cy = rowY(node.row)
                    const color = GRAPH_LANE_COLORS[node.colorIndex]
                    const isHead = node.commit.sha === graph.headSha || node.commit.refs.some((r) => r.kind === 'head')
                    const isMerge = (node.commit.parentShas?.length ?? 0) > 1
                    const selected = node.commit.sha === selectedSha
                    return (
                      <g key={node.commit.sha}>
                        {(isHead || selected) && (
                          <circle cx={cx} cy={cy} r={6.5} fill="none" stroke={color} strokeWidth={1.4} strokeOpacity={0.85} />
                        )}
                        <circle
                          cx={cx}
                          cy={cy}
                          r={isMerge ? 4.4 : 3.8}
                          fill={isMerge ? 'var(--canvas)' : color}
                          stroke={color}
                          strokeWidth={isMerge ? 2 : 1.2}
                        />
                      </g>
                    )
                  })}
                </svg>

                <div className="git-graph-rows" style={{ paddingLeft: `${svgWidth + 4}px` }}>
                  {layout.nodes.map(({ commit }) => {
                    const selected = commit.sha === selectedSha
                    return (
                      <button
                        key={commit.sha}
                        id={`git-commit-${commit.sha}`}
                        type="button"
                        role="listitem"
                        className={`git-graph-row ${selected ? 'selected' : ''}`}
                        style={{ height: `${ROW_HEIGHT}px` }}
                        onClick={() => void loadDetail(commit.sha)}
                        onContextMenu={(event) => openContextMenu(event, [
                          { id: 'gc-inspect', label: '查看提交变更详情', icon: <GitCommitHorizontal size={13} />, onSelect: () => void loadDetail(commit.sha) },
                          { id: 'gc-copy-sha', label: '复制完整 SHA', icon: <Copy size={13} />, onSelect: () => { void copyText(commit.sha).catch(() => {}) } },
                          { id: 'gc-copy-msg', label: '复制提交说明', icon: <Copy size={13} />, onSelect: () => { void copyText(commit.subject).catch(() => {}) } },
                        ])}
                      >
                        <div className="git-graph-row-top">
                          {commit.refs.map((refTag, i) => (
                            <span key={`${refTag.kind}:${refTag.name}:${i}`} className={`git-ref-badge kind-${refTag.kind}`}>
                              {refTag.kind === 'tag' && <Tag size={9} />}
                              {refTag.kind === 'head' && 'HEAD → '}
                              {refTag.name}
                            </span>
                          ))}
                          <span className="git-commit-subject truncate" title={commit.subject}>
                            {(commit.parentShas?.length ?? 0) > 1 && <GitMerge size={11} className="git-merge-icon" />}
                            {commit.subject}
                          </span>
                        </div>
                        <div className="git-graph-row-meta">
                          <span className="mono">{commit.shortSha}</span>
                          <span className="truncate">{commit.authorName}</span>
                          <span>{relativeTime(commit.authoredAt)}</span>
                        </div>
                      </button>
                    )
                  })}
                </div>
              </div>
            </div>
          )}
        </>
      )}

      {selectedSha && (
        <section className="diff-view git-commit-detail" aria-label="提交详情">
          <header>
            <span className="truncate mono" title={selectedSha}>提交 {selectedSha.slice(0, 8)}</span>
            <IconButton label="关闭提交详情" onClick={() => { setSelectedSha(''); setDetail(undefined) }}><X size={14} /></IconButton>
          </header>
          <ErrorLine>{detailError}</ErrorLine>
          {detailLoading && !detail && !detailError && <p className="panel-empty">正在加载提交详情…</p>}
          {detail && (
            <div className="git-commit-detail-body">
              <div className="git-commit-summary">
                <strong>{detail.subject}</strong>
                {detail.body && <pre className="git-commit-body">{detail.body}</pre>}
                <small className="muted">
                  {detail.authorName} · {relativeTime(detail.authoredAt)}
                  {detail.parentShas.length > 0 && (
                    <> · 父提交 {detail.parentShas.map((p) => (
                      <button key={p} type="button" className="text-button mono" onClick={() => void loadDetail(p)}>
                        {p.slice(0, 7)}
                      </button>
                    ))}</>
                  )}
                </small>
              </div>
              {detail.files.length > 0 && (
                <div className="git-commit-files">
                  {detail.files.map((f) => (
                    <div key={f.path} className="git-commit-file-row">
                      <span className="git-file-status">{f.status}</span>
                      <span className="truncate mono" title={f.path}>{f.path}</span>
                      {!f.binary && <span className="additions">+{f.additions}</span>}
                      {!f.binary && <span className="deletions">−{f.deletions}</span>}
                      {f.binary && <small className="muted">bin</small>}
                    </div>
                  ))}
                </div>
              )}
              {detail.diffText && (
                <div className="diff-scroll" tabIndex={0}>
                  <table className="diff-table" aria-label="提交差异">
                    <tbody>
                      {parseDiff(detail.diffText).map(({ kind, line, left, right }, index) => (
                        <tr className={kind} key={index}>
                          <td className="line-number">{left}</td>
                          <td className="line-number">{right}</td>
                          <td className="line-source">{line || ' '}</td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                </div>
              )}
            </div>
          )}
        </section>
      )}
    </div>
  )
}
