import { ChevronDown, ChevronUp, CircleCheck, CircleDot, CircleMinus, CircleX, ListChecks, LoaderCircle, Play, TriangleAlert } from 'lucide-react'
import { useEffect, useState } from 'react'
import { Link } from 'react-router'

import { StatusPill } from '@/components/StatusPill'
import { Button } from '@/components/ui/button'
import { Select } from '@/components/ui/form'
import { cn } from '@/lib/utils'
import { executionsApi } from '@/lib/api/executions'
import type { ExecutionDto, ExecutionStepDto, ExecutionSummaryDto, WorkflowIssueDto } from '@/lib/api/generated'
import { DownloadButton } from '@/features/executions/DownloadButton'
import { FINISHED_STATUSES, formatDateTime, formatDuration, runDuration, shortId, statusLabel, statusTone } from '@/features/executions/format'
import type { LiveState } from '@/features/executions/useExecutionLive'

import type { NodeRunState } from './NodeCard'

export type PanelTab = 'test' | 'validation' | 'history'

/** How each step of the test run went, by node (a step inside a loop: its most telling item). Empty before a test run. */
export function runStates(execution: ExecutionDto | null): Map<string, NodeRunState> {
  const states = new Map<string, NodeRunState>()
  if (!execution) return states
  const rank: Record<NodeRunState, number> = { succeeded: 1, waiting: 2, running: 3, failed: 4 }
  for (const s of execution.steps) {
    const state: NodeRunState | null =
      s.status === 'Succeeded' ? 'succeeded' : s.status === 'Failed' ? 'failed' : s.status === 'Running' ? 'running' : s.status === 'Waiting' ? 'waiting' : null
    if (!state) continue
    const current = states.get(s.nodeId)
    if (!current || rank[state] > rank[current]) states.set(s.nodeId, state)
  }
  return states
}

export type EdgeRunState = 'done' | 'flow' | 'failed'

/**
 * How each connection was used by the test run (prototype: traversed green, the one being followed animated cyan): a connection counts when its source
 * step left by its output (any output of a Parallel branches step, which follows both) and its target step was reached. Absent: not on the tested path.
 */
export function edgeRunStates(
  execution: ExecutionDto | null,
  edges: readonly { id: string; source: string; sourcePort: string; target: string }[],
  nodeType: (nodeId: string) => string | undefined,
): Map<string, EdgeRunState> {
  const states = new Map<string, EdgeRunState>()
  if (!execution) return states
  const left = new Map<string, Set<string>>() // node → outputs it left by
  const reached = new Map<string, Set<string>>() // node → statuses of its rows
  for (const s of execution.steps) {
    if (s.status === 'Succeeded' && s.outputPort) left.set(s.nodeId, (left.get(s.nodeId) ?? new Set()).add(s.outputPort))
    reached.set(s.nodeId, (reached.get(s.nodeId) ?? new Set()).add(s.status))
  }
  for (const e of edges) {
    const ports = left.get(e.source)
    if (!ports || !(ports.has(e.sourcePort) || nodeType(e.source) === 'parallel-branches')) continue
    const target = reached.get(e.target) ?? new Set<string>()
    if (target.has('Running') || target.has('Waiting')) states.set(e.id, 'flow')
    else if (target.has('Failed')) states.set(e.id, 'failed')
    else if (target.has('Succeeded')) states.set(e.id, 'done')
    else if (!FINISHED_STATUSES.has(execution.status)) states.set(e.id, 'flow') // the next step is about to start
  }
  return states
}

function stepMessage(s: ExecutionStepDto, portLabel: (nodeId: string, port: string) => string): string {
  switch (s.status) {
    case 'Succeeded': {
      const result = s.result as { note?: unknown; test?: unknown } | null | undefined
      if (result && result.test === true && typeof result.note === 'string') return result.note
      return s.outputPort ? `Done: left by ${portLabel(s.nodeId, s.outputPort)}` : 'Done'
    }
    case 'Failed':
      return s.error ?? 'Failed'
    case 'Running':
      return 'Running…'
    case 'Waiting':
      return 'Waiting for a person'
    case 'Skipped':
      return 'Not on the tested path'
    default:
      return 'Waiting'
  }
}

const PENDING_LOOK = { cls: 'text-ink-3', Icon: CircleDot }

const STEP_LOOK: Record<string, { cls: string; Icon: typeof CircleCheck }> = {
  Succeeded: { cls: 'text-ok', Icon: CircleCheck },
  Failed: { cls: 'text-err', Icon: CircleX },
  Running: { cls: 'text-cyan', Icon: LoaderCircle },
  Waiting: { cls: 'text-warn', Icon: CircleDot },
  Skipped: { cls: 'text-ink-3', Icon: CircleMinus },
  Pending: { cls: 'text-ink-3', Icon: CircleDot },
}

interface Props {
  open: boolean
  onOpenChange: (open: boolean) => void
  tab: PanelTab
  onTabChange: (tab: PanelTab) => void
  /** The test input as JSON text. */
  data: string
  onDataChange: (text: string) => void
  onResetData: () => void
  /** Where the default test input comes from, for the hint under it. */
  dataSource: string
  /** The inputs a test run can start at, when the workflow has several (ADR 0055); empty otherwise. */
  starts: { id: string; title: string }[]
  start: string
  onStartChange: (nodeId: string) => void
  canTest: boolean
  testDisabledReason: string | null
  starting: boolean
  onStart: () => void
  /** The test run being shown; null before the first one. */
  run: LiveState | null
  issues: WorkflowIssueDto[]
  readOnly: boolean
  validating: boolean
  nodeTitle: (nodeId: string) => string
  portLabel: (nodeId: string, port: string) => string
  onShowStep: (nodeId: string) => void
  workflowKey: string
}

/** The designer's bottom panel (prototype v14): Test run, Validation and Run history. Test runs are real runs of the draft in the Worker (ADR 0047). */
export function TestRunPanel(props: Props) {
  const { open, onOpenChange, tab, onTabChange, run, issues } = props
  const execution = run?.kind === 'ready' ? run.execution : null
  const errors = issues.filter((i) => i.severity === 'error').length

  return (
    <section
      aria-label="Test panel"
      className={cn('flex flex-none flex-col border-t border-line bg-surface transition-[height] duration-200', open ? 'h-[300px]' : 'h-[41px]')}
    >
      <div className={cn('flex min-h-10 items-center gap-1.5 pr-3 pl-1', open && 'border-b border-line')}>
        <Button variant="ghost" size="icon" aria-label={open ? 'Collapse test panel' : 'Expand test panel'} aria-expanded={open} onClick={() => onOpenChange(!open)}>
          {open ? <ChevronDown /> : <ChevronUp />}
        </Button>
        <div role="tablist" aria-label="Test panel" className="flex items-center">
          {(
            [
              ['test', 'Test run'],
              ['validation', 'Validation'],
              ['history', 'Run history'],
            ] as const
          ).map(([key, label]) => (
            <button
              key={key}
              type="button"
              role="tab"
              aria-selected={open && tab === key}
              onClick={() => {
                onTabChange(key)
                onOpenChange(true)
              }}
              className={cn(
                '-mb-px flex items-center gap-1.5 border-b-2 px-2.5 py-2.5 text-[13px]',
                open && tab === key ? 'border-cyan font-medium text-ink' : 'border-transparent text-ink-2 hover:text-ink',
              )}
            >
              {label}
              {key === 'validation' && !props.readOnly && issues.length > 0 && (
                <span className={cn('rounded-full px-1.5 text-[11px] font-medium', errors ? 'bg-err-soft text-err' : 'bg-warn-soft text-warn')}>{issues.length}</span>
              )}
            </button>
          ))}
        </div>
        <Summary run={run} />
      </div>
      {open && (
        <div className="min-h-0 flex-1 overflow-auto">
          {tab === 'test' && <TestTab {...props} execution={execution} />}
          {tab === 'validation' && <ValidationTab {...props} />}
          {tab === 'history' && <HistoryTab workflowKey={props.workflowKey} refreshKey={execution && FINISHED_STATUSES.has(execution.status) ? execution.id : ''} />}
        </div>
      )}
    </section>
  )
}

function Summary({ run }: { run: LiveState | null }) {
  const execution = run?.kind === 'ready' ? run.execution : null
  let content: React.ReactNode
  if (!run) content = <span className="text-ink-3">No test run yet</span>
  else if (!execution || !FINISHED_STATUSES.has(execution.status)) content = <StatusPill tone="run">Running test</StatusPill>
  else {
    const passed = execution.status === 'Succeeded'
    const verb = passed ? 'passed' : execution.status === 'Rejected' ? 'was rejected' : 'failed'
    content = (
      <>
        {passed ? <CircleCheck className="size-4 text-ok" aria-hidden="true" /> : <CircleX className={cn('size-4', execution.status === 'Rejected' ? 'text-warn' : 'text-err')} aria-hidden="true" />}
        Last test {verb} in {formatDuration(runDuration(execution.startedAt, execution.completedAt))}
      </>
    )
  }
  return (
    <span className="ml-auto flex items-center gap-1.5 text-[12.5px] whitespace-nowrap text-ink-2" data-testid="test-summary">
      {content}
    </span>
  )
}

function TestTab(props: Props & { execution: ExecutionDto | null }) {
  const { execution, run } = props
  const finished = execution != null && FINISHED_STATUSES.has(execution.status)
  const running = run != null && !finished
  const simulated = execution?.steps.filter((s) => (s.result as { test?: unknown } | null | undefined)?.test === true).length ?? 0

  return (
    <div className="grid h-full grid-cols-1 md:grid-cols-[minmax(0,1fr)_minmax(0,1.3fr)]">
      <div className="flex min-w-0 flex-col border-line p-3 px-4 max-md:border-b md:border-r">
        <div className="flex items-center gap-2">
          <label htmlFor="test-input" className="text-[12.5px] font-medium text-ink-2">
            Test input
          </label>
          {props.starts.length > 1 && (
            <Select
              aria-label="Start from"
              title="The input step the test run starts at"
              value={props.start}
              disabled={!props.canTest}
              onChange={(e) => props.onStartChange(e.target.value)}
              className="w-auto max-w-[180px] text-xs"
            >
              {props.starts.map((s) => (
                <option key={s.id} value={s.id}>
                  Start from: {s.title}
                </option>
              ))}
            </Select>
          )}
          <button type="button" className="ml-auto text-xs text-ink-3 hover:text-cyan-strong disabled:opacity-50" disabled={!props.canTest} onClick={props.onResetData}>
            Use {props.dataSource}
          </button>
          <Button size="sm" variant="primary" disabled={!props.canTest || props.testDisabledReason !== null || props.starting || running} title={props.testDisabledReason ?? undefined} onClick={props.onStart}>
            <Play /> {props.starting ? 'Starting…' : running ? 'Running…' : 'Run test'}
          </Button>
        </div>
        <textarea
          id="test-input"
          value={props.data}
          onChange={(e) => props.onDataChange(e.target.value)}
          readOnly={!props.canTest}
          spellCheck={false}
          className="mt-2 min-h-[120px] w-full flex-1 resize-none rounded-lg border border-line bg-surface-2 p-3 font-mono text-[11.5px] leading-[1.55] outline-none focus:border-cyan"
        />
        <p className="mt-2 text-xs text-ink-3">
          Synthetic data only. Test runs send nothing: email, SMS, uploads, deliveries, database writes, print jobs, approvals and archiving are simulated. Documents are
          rendered for real; database queries, API reads and AI steps do run.
        </p>
      </div>

      <div className="min-w-0 p-3 px-4">
        {!run ? (
          <div className="grid h-full place-items-center text-center text-[13px] text-ink-3">
            <div>
              <strong className="block font-medium text-ink-2">No test run yet</strong>
              {props.canTest ? 'Choose Run test to run this draft in the Worker with the data on the left.' : 'Test runs are for workflow authors on a draft.'}
            </div>
          </div>
        ) : run.kind === 'error' ? (
          <p role="alert" className="text-err">
            {run.message}
          </p>
        ) : !execution ? (
          <p className="text-ink-3">Starting the test…</p>
        ) : (
          <>
            <ol aria-label="Test steps">
              {execution.steps.map((s) => {
                const look = STEP_LOOK[s.status] ?? PENDING_LOOK
                return (
                  <li key={`${s.nodeId}:${s.iteration}`} className="grid grid-cols-[22px_minmax(0,1fr)_auto] items-start gap-2.5 border-b border-line py-[7px] text-[13px] last:border-b-0">
                    <look.Icon className={cn('mt-0.5 size-4', look.cls, s.status === 'Running' && 'animate-spin')} aria-label={s.status} />
                    <span className="min-w-0">
                      <button type="button" className="font-medium hover:text-cyan-strong" onClick={() => props.onShowStep(s.nodeId)}>
                        {props.nodeTitle(s.nodeId) || s.title}
                      </button>
                      {s.iteration > 0 && <span className="ml-1.5 text-xs text-ink-3">item {s.iteration}</span>}
                      <small className={cn('block text-xs', s.status === 'Failed' ? 'text-err' : 'text-ink-3')}>{stepMessage(s, props.portLabel)}</small>
                    </span>
                    <span className="font-mono text-xs text-ink-3">{s.durationMs != null ? `${s.durationMs} ms` : ''}</span>
                  </li>
                )
              })}
            </ol>
            {finished && <Outcome execution={execution} simulated={simulated} />}
          </>
        )}
      </div>
    </div>
  )
}

function Outcome({ execution, simulated }: { execution: ExecutionDto; simulated: number }) {
  const ok = execution.status === 'Succeeded'
  const ran = execution.steps.filter((s) => s.status === 'Succeeded').length
  return (
    <div
      role="status"
      className={cn(
        'mt-2.5 rounded-lg px-3 py-2.5 text-[13px]',
        ok ? 'bg-ok-soft' : execution.status === 'Rejected' ? 'bg-warn-soft' : 'bg-err-soft',
      )}
    >
      <b className={cn('flex items-center gap-1.5 font-semibold', ok ? 'text-ok' : execution.status === 'Rejected' ? 'text-warn' : 'text-err')}>
        {ok ? <CircleCheck className="size-4" aria-hidden="true" /> : <CircleX className="size-4" aria-hidden="true" />}
        {ok ? 'Test passed' : execution.status === 'Rejected' ? 'Test rejected: the data needs correcting' : 'Test failed'}
      </b>
      <p className="mt-1 text-ink-2">
        {ok
          ? `${ran} step${ran === 1 ? '' : 's'} ran${simulated ? `, ${simulated} of them simulated` : ''}. Nothing was sent, written or archived.`
          : execution.failureMessage}
      </p>
      {execution.documents.length > 0 && (
        <ul className="mt-1.5 flex flex-col gap-1">
          {execution.documents.map((d) => (
            <li key={d.id} className="flex items-center gap-2 text-[12.5px]">
              <span className="font-medium">{d.fileName}</span>
              <DownloadButton documentId={d.id} fileName={d.fileName} />
            </li>
          ))}
        </ul>
      )}
      <Link to={`/executions/${execution.id}`} className="mt-1.5 inline-block text-[12.5px] text-cyan-strong">
        Open the run {shortId(execution.id)}
      </Link>
    </div>
  )
}

function ValidationTab(props: Props) {
  if (props.readOnly) return <p className="px-4 py-3 text-[13px] text-ink-3">Published versions passed validation.</p>
  if (props.issues.length === 0)
    return (
      <div className="flex items-center gap-2.5 px-4 py-2.5 text-[13px]">
        <CircleCheck className="size-4 text-ok" aria-hidden="true" />
        {props.validating ? 'Checking…' : 'No problems found. This workflow is ready to publish.'}
      </div>
    )
  return (
    <ul aria-label="Validation issues">
      {props.issues.map((i, n) => (
        <li key={n} className="flex items-start gap-2.5 border-b border-line px-4 py-2.5 text-[13px]">
          {i.severity === 'error' ? (
            <CircleX className="mt-px size-4 flex-none text-err" aria-label="error" />
          ) : (
            <TriangleAlert className="mt-px size-4 flex-none text-warn" aria-label="warning" />
          )}
          <span className="min-w-0 flex-1">
            {i.nodeId && <span className="font-medium">{props.nodeTitle(i.nodeId)}: </span>}
            {i.message}
          </span>
          {i.nodeId && (
            <Button size="sm" variant="ghost" onClick={() => props.onShowStep(i.nodeId!)}>
              <ListChecks /> Show step
            </Button>
          )}
        </li>
      ))}
    </ul>
  )
}

function HistoryTab({ workflowKey, refreshKey }: { workflowKey: string; refreshKey: string }) {
  const [state, setState] = useState<{ kind: 'loading' } | { kind: 'error'; message: string } | { kind: 'ready'; items: ExecutionSummaryDto[] }>({ kind: 'loading' })

  useEffect(() => {
    const controller = new AbortController()
    executionsApi
      .list({ workflow: workflowKey, includeTests: true }, 1, 15, controller.signal)
      .then((page) => setState({ kind: 'ready', items: page.items }))
      .catch((e: unknown) => {
        if (e instanceof DOMException && e.name === 'AbortError') return
        setState({ kind: 'error', message: e instanceof Error ? e.message : 'Could not load the runs.' })
      })
    return () => controller.abort()
  }, [workflowKey, refreshKey])

  if (state.kind === 'loading') return <p className="px-4 py-3 text-[13px] text-ink-3">Loading runs…</p>
  if (state.kind === 'error')
    return (
      <p role="alert" className="px-4 py-3 text-[13px] text-err">
        {state.message}
      </p>
    )
  if (state.items.length === 0) return <p className="px-4 py-3 text-[13px] text-ink-3">No runs or test runs of this workflow yet.</p>
  return (
    <table className="w-full text-[13px]">
      <thead>
        <tr className="border-b border-line text-left text-xs text-ink-3">
          <th className="px-4 py-2 font-medium">Run</th>
          <th className="px-2 py-2 font-medium">Started</th>
          <th className="px-2 py-2 font-medium">Type</th>
          <th className="px-2 py-2 font-medium">Version</th>
          <th className="px-2 py-2 text-right font-medium">Duration</th>
          <th className="px-4 py-2 font-medium">Result</th>
        </tr>
      </thead>
      <tbody>
        {state.items.map((r) => (
          <tr key={r.id} className="border-b border-line last:border-b-0">
            <td className="px-4 py-1.5 font-mono">
              <Link to={`/executions/${r.id}`} className="text-cyan-strong">
                {shortId(r.id)}
              </Link>
            </td>
            <td className="px-2 py-1.5">{formatDateTime(r.submittedAt)}</td>
            <td className="px-2 py-1.5">{r.isTest ? 'Test' : 'Run'}</td>
            <td className="px-2 py-1.5">{r.isTest ? 'Draft' : `v${r.workflowVersion}`}</td>
            <td className="px-2 py-1.5 text-right font-mono text-xs">{r.completedAt ? formatDuration(runDuration(r.submittedAt, r.completedAt)) : '–'}</td>
            <td className="px-4 py-1.5">
              <StatusPill tone={statusTone(r.status)}>{statusLabel(r.status)}</StatusPill>
            </td>
          </tr>
        ))}
      </tbody>
    </table>
  )
}
