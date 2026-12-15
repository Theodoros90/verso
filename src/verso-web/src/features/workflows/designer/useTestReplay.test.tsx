import { act, renderHook } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { ExecutionDto } from '@/lib/api/generated'
import type { LiveState } from '@/features/executions/useExecutionLive'
import { replaySettings, useTestReplay } from './useTestReplay'

const step = (nodeId: string, sequence: number, status: string, startedAt: string | null, outputPort: string | null = null) => ({
  nodeId, type: 'x', title: nodeId, sequence, status, outputPort, attempt: 1, startedAt, completedAt: startedAt, durationMs: startedAt ? 5 : null, error: null, result: null, iteration: 0,
})

const finished = (id = 'r1'): LiveState => ({
  kind: 'ready',
  events: [],
  execution: {
    id, status: 'Succeeded', completedAt: '2026-12-15T10:00:01Z', failureCode: null, failureMessage: null, documents: [{ id: 'd1' }],
    steps: [
      step('trigger', 1, 'Succeeded', '2026-12-15T10:00:00.000Z', 'out'),
      step('pdf', 2, 'Succeeded', '2026-12-15T10:00:00.100Z', 'success'),
      step('archive', 3, 'Succeeded', '2026-12-15T10:00:00.600Z', 'out'),
      step('review', 4, 'Skipped', null),
    ],
  } as unknown as ExecutionDto,
})

const shown = (state: LiveState | null) => {
  const e = (state as Extract<LiveState, { kind: 'ready' }>).execution
  return { status: e.status, steps: e.steps.map((s) => `${s.nodeId}:${s.status}`), documents: e.documents.length }
}

describe('useTestReplay', () => {
  beforeEach(() => {
    vi.useFakeTimers()
    replaySettings.stepMs = 500
  })
  afterEach(() => {
    vi.useRealTimers()
  })

  it('plays a finished run back one step at a time, then shows it as it is', () => {
    const run = finished()
    const { result } = renderHook(() => useTestReplay(run))
    expect(shown(result.current)).toEqual({ status: 'Running', steps: ['trigger:Running', 'pdf:Pending', 'archive:Pending', 'review:Pending'], documents: 0 })

    act(() => vi.advanceTimersByTime(500))
    expect(shown(result.current).steps).toEqual(['trigger:Succeeded', 'pdf:Running', 'archive:Pending', 'review:Pending'])

    act(() => vi.advanceTimersByTime(500))
    expect(shown(result.current).steps).toEqual(['trigger:Succeeded', 'pdf:Succeeded', 'archive:Running', 'review:Pending'])

    act(() => vi.advanceTimersByTime(500))
    expect(result.current).toBe(run)
    expect(shown(result.current)).toEqual({ status: 'Succeeded', steps: ['trigger:Succeeded', 'pdf:Succeeded', 'archive:Succeeded', 'review:Skipped'], documents: 1 })
  })

  it('starts again for a new run', () => {
    let run = finished('r1')
    const { result, rerender } = renderHook(() => useTestReplay(run))
    for (let i = 0; i < 3; i++) act(() => vi.advanceTimersByTime(500))
    expect(result.current).toBe(run)

    run = finished('r2')
    rerender()
    expect(shown(result.current).steps[0]).toBe('trigger:Running')
  })

  it('shows the run as it is when playback is off', () => {
    replaySettings.stepMs = 0
    const run = finished()
    const { result } = renderHook(() => useTestReplay(run))
    expect(result.current).toBe(run)
  })
})
