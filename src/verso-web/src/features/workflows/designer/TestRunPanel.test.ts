import { describe, expect, it } from 'vitest'
import type { ExecutionDto } from '@/lib/api/generated'
import { edgeRunStates } from './TestRunPanel'

const run = (status: string, steps: { nodeId: string; status: string; outputPort?: string | null }[]) =>
  ({ status, steps: steps.map((s) => ({ outputPort: null, ...s })) }) as unknown as ExecutionDto

const edges = [
  { id: 'a-b', source: 'a', sourcePort: 'valid', target: 'b' },
  { id: 'a-x', source: 'a', sourcePort: 'invalid', target: 'x' },
  { id: 'b-c', source: 'b', sourcePort: 'out', target: 'c' },
  { id: 'p-1', source: 'p', sourcePort: 'a', target: 'q' },
  { id: 'p-2', source: 'p', sourcePort: 'b', target: 'r' },
]
const types: Record<string, string> = { p: 'parallel-branches' }
const typeOf = (id: string) => types[id]

describe('edgeRunStates', () => {
  it('is empty without a run', () => {
    expect(edgeRunStates(null, edges, typeOf).size).toBe(0)
  })

  it('marks the travelled connections done and leaves the other outputs alone', () => {
    const states = edgeRunStates(run('Succeeded', [{ nodeId: 'a', status: 'Succeeded', outputPort: 'valid' }, { nodeId: 'b', status: 'Succeeded', outputPort: 'out' }, { nodeId: 'c', status: 'Succeeded', outputPort: 'out' }]), edges, typeOf)
    expect(states.get('a-b')).toBe('done')
    expect(states.get('b-c')).toBe('done')
    expect(states.has('a-x')).toBe(false)
  })

  it('shows the connection into a running step as flowing and into a failed one as failed', () => {
    expect(edgeRunStates(run('Running', [{ nodeId: 'a', status: 'Succeeded', outputPort: 'valid' }, { nodeId: 'b', status: 'Running' }]), edges, typeOf).get('a-b')).toBe('flow')
    expect(edgeRunStates(run('Failed', [{ nodeId: 'a', status: 'Succeeded', outputPort: 'valid' }, { nodeId: 'b', status: 'Failed' }]), edges, typeOf).get('a-b')).toBe('failed')
  })

  it('flows toward the next step before it starts, but not once the run is over', () => {
    expect(edgeRunStates(run('Running', [{ nodeId: 'a', status: 'Succeeded', outputPort: 'valid' }]), edges, typeOf).get('a-b')).toBe('flow')
    expect(edgeRunStates(run('Rejected', [{ nodeId: 'a', status: 'Succeeded', outputPort: 'valid' }]), edges, typeOf).has('a-b')).toBe(false)
  })

  it('follows both outputs of Parallel branches', () => {
    const states = edgeRunStates(run('Succeeded', [{ nodeId: 'p', status: 'Succeeded', outputPort: 'a' }, { nodeId: 'q', status: 'Succeeded', outputPort: 'out' }, { nodeId: 'r', status: 'Succeeded', outputPort: 'out' }]), edges, typeOf)
    expect(states.get('p-1')).toBe('done')
    expect(states.get('p-2')).toBe('done')
  })
})
