import { useEffect, useMemo, useState } from 'react'
import type { ExecutionDto, ExecutionStepDto } from '@/lib/api/generated'
import type { LiveState } from '@/features/executions/useExecutionLive'

/** Time each step is shown running when a test run is played back; 0 shows the run as it is (tests set it). */
export const replaySettings = { stepMs: 650 }

/**
 * A test run usually finishes in well under a second, before the designer has even read it once, so the canvas would jump straight to the end. This plays
 * the recorded run back on screen (ADR 0047): the steps that ran, in the order they started, each shown Running for a moment, then as it really ended;
 * the run itself reads as running until the playback reaches its end. Nothing is invented: only what the run recorded is shown, later than it happened.
 * A run still going is followed live once the playback has caught up.
 */
export function useTestReplay(run: LiveState | null): LiveState | null {
  const execution = run?.kind === 'ready' ? run.execution : null
  const ran = useMemo(() => (execution ? ranInOrder(execution.steps) : []), [execution])
  const [cursor, setCursor] = useState({ id: '', shown: 0 })
  const id = execution?.id ?? ''
  const shown = cursor.id === id ? cursor.shown : 0
  const enabled = replaySettings.stepMs > 0

  useEffect(() => {
    if (!enabled || !id || shown >= ran.length) return
    const timer = window.setTimeout(() => setCursor({ id, shown: shown + 1 }), replaySettings.stepMs)
    return () => window.clearTimeout(timer)
  }, [enabled, id, shown, ran.length])

  return useMemo(() => {
    if (!run || run.kind !== 'ready' || !enabled || shown >= ran.length) return run
    return { ...run, execution: playedBack(run.execution, ran, shown) }
  }, [run, enabled, ran, shown])
}

/** The steps that started, in the order they started (sequence breaks ties). */
function ranInOrder(steps: ExecutionStepDto[]): ExecutionStepDto[] {
  return steps
    .filter((s) => s.startedAt != null)
    .slice()
    .sort((a, b) => (a.startedAt! < b.startedAt! ? -1 : a.startedAt! > b.startedAt! ? 1 : a.sequence - b.sequence))
}

/** The run as it looked when step number <code>shown</code> (0-based, of those that ran) had just started. */
function playedBack(execution: ExecutionDto, ran: ExecutionStepDto[], shown: number): ExecutionDto {
  const done = new Set(ran.slice(0, shown))
  const current = ran[shown]
  return {
    ...execution,
    status: 'Running',
    completedAt: null,
    failureCode: null,
    failureMessage: null,
    documents: [],
    steps: execution.steps.map((s) =>
      done.has(s)
        ? s
        : s === current
          ? { ...s, status: 'Running', outputPort: null, completedAt: null, durationMs: null, error: null, result: null }
          : { ...s, status: 'Pending', outputPort: null, startedAt: null, completedAt: null, durationMs: null, error: null, result: null },
    ),
  }
}
