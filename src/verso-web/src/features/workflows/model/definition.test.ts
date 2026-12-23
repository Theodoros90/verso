import { describe, expect, it } from 'vitest'

import type { NodeTypeDto } from '@/lib/api/generated'

import { addNode, asDefinition, classifyPorts, connect, duplicateNode,procedurePorts, signaturePorts, moveNode, nextPosition, outputPorts, removeEdges, removeNodes, switchPorts, updateNode, type WorkflowDefinition } from './definition'

const validateType: NodeTypeDto = {
  type: 'validate',
  label: 'Validate data',
  category: 'process',
  description: '',
  inputs: [{ id: 'in', label: 'In', required: true }],
  outputs: [
    { id: 'valid', label: 'Valid', required: true },
    { id: 'invalid', label: 'Invalid', required: false },
  ],
  configSchema: {},
  defaults: { required: [], types: [] },
}

const start: WorkflowDefinition = {
  nodes: [{ id: 'trigger', type: 'api-trigger', title: 'API trigger', position: { x: 0, y: 0 }, config: {} }],
  edges: [],
}

describe('workflow definition edits', () => {
  it('adds a node with its defaults, a unique id and rounded position', () => {
    const a = addNode(start, validateType, { x: 280.4, y: 10.6 })
    const b = addNode(a.def, validateType, { x: 560, y: 0 })

    expect(a.id).toBe('validate')
    expect(b.id).toBe('validate-2')
    expect(a.def.nodes[1]).toEqual({ id: 'validate', type: 'validate', title: 'Validate data', position: { x: 280, y: 11 }, config: { required: [], types: [] } })
    // Defaults are copied, not shared.
    ;(b.def.nodes[1]!.config.required as string[]).push('x')
    expect(validateType.defaults).toEqual({ required: [], types: [] })
  })

  it('connects an output once: reconnecting the same output replaces the edge', () => {
    let d = addNode(start, validateType, { x: 280, y: 0 }).def
    d = addNode(d, validateType, { x: 560, y: 0 }).def
    d = connect(d, 'trigger', 'out', 'validate', 'in')
    d = connect(d, 'trigger', 'out', 'validate-2', 'in')

    expect(d.edges).toEqual([{ id: 'trigger-out', source: 'trigger', sourcePort: 'out', target: 'validate-2', targetPort: 'in' }])
    expect(connect(d, 'validate', 'valid', 'validate', 'in')).toBe(d) // no self-loops
  })

  it('removing a node removes its edges', () => {
    let d = addNode(start, validateType, { x: 280, y: 0 }).def
    d = connect(d, 'trigger', 'out', 'validate', 'in')

    const r = removeNodes(d, ['validate'])
    expect(r.nodes.map((n) => n.id)).toEqual(['trigger'])
    expect(r.edges).toEqual([])
    expect(removeEdges(d, ['trigger-out']).edges).toEqual([])
  })

  it('duplicates a node with a deep copy of its settings, a new id, a "copy" title and no connections', () => {
    let d = addNode(start, validateType, { x: 280, y: 0 }).def
    d = updateNode(d, 'validate', { title: 'Check invoice', config: { required: ['invoice.number'], types: [] } })
    d = connect(d, 'trigger', 'out', 'validate', 'in')

    const r = duplicateNode(d, 'validate')
    expect(r.id).toBe('validate-2')
    expect(r.def.nodes[2]).toEqual({ id: 'validate-2', type: 'validate', title: 'Check invoice copy', position: { x: 320, y: 120 }, config: { required: ['invoice.number'], types: [] } })
    expect(r.def.edges).toEqual(d.edges)
    ;(r.def.nodes[2]!.config.required as string[]).push('x')
    expect(d.nodes[1]!.config.required).toEqual(['invoice.number'])
    expect(duplicateNode(d, 'missing')).toEqual({ def: d })
  })

  it('leaves untouched parts identical (round-trip) and returns the same object for no-op moves', () => {
    const d = addNode(start, validateType, { x: 280, y: 0 }).def
    const moved = moveNode(d, 'validate', { x: 300, y: 0 })

    expect(moved.nodes[0]).toBe(d.nodes[0])
    expect(moveNode(moved, 'validate', { x: 300.2, y: 0 })).toBe(moved)
    expect(updateNode(d, 'validate', { title: 'Check invoice' }).nodes[1]!.title).toBe('Check invoice')
  })

  it('places new nodes to the right of the selected (or right-most) node', () => {
    const d = addNode(start, validateType, { x: 280, y: 40 }).def
    expect(nextPosition(d, 'trigger')).toEqual({ x: 280, y: 0 })
    expect(nextPosition(d)).toEqual({ x: 560, y: 40 })
    expect(nextPosition(asDefinition(null))).toEqual({ x: 0, y: 0 })
  })
})

describe('Switch outputs', () => {
  const branch = (id: string, label: string) => ({ id, label, compare: 'value', value: 'x' })
  const config = { field: 'a', op: 'equals', other: true, branches: [branch('email', 'Email'), branch('print', ' ')] }

  it('are the branches in order, then Other', () => {
    expect(switchPorts(config)).toEqual([
      { id: 'email', label: 'Email', required: false },
      { id: 'print', label: 'Untitled', required: false },
      { id: 'other', label: 'Other', required: false },
    ])
    expect(switchPorts({ ...config, other: false }).map((p) => p.id)).toEqual(['email', 'print'])
  })

  it('give no output to a blank, repeated or reserved id', () => {
    expect(switchPorts({ branches: [branch('a', 'A'), branch('a', 'B'), branch('other', 'C'), branch('', 'D')] }).map((p) => p.id)).toEqual(['a'])
  })

  it('come from the settings for a Switch and from the catalog for other steps', () => {
    expect(outputPorts(validateType, { type: 'switch', config }).map((p) => p.id)).toEqual(['email', 'print', 'other'])
    expect(outputPorts(validateType, { type: 'validate', config: {} }).map((p) => p.id)).toEqual(['valid', 'invalid'])
    expect(outputPorts(undefined, { type: 'unknown', config: {} })).toEqual([])
  })

  it('take their connections with them when a branch or Other is removed', () => {
    const def: WorkflowDefinition = {
      nodes: [
        { id: 'route', type: 'switch', title: 'Switch', position: { x: 0, y: 0 }, config },
        { id: 'a', type: 'validate', title: 'A', position: { x: 0, y: 0 }, config: {} },
      ],
      edges: [
        { id: 'e1', source: 'route', sourcePort: 'email', target: 'a', targetPort: 'in' },
        { id: 'e2', source: 'route', sourcePort: 'other', target: 'a', targetPort: 'in' },
        { id: 'e3', source: 'a', sourcePort: 'valid', target: 'route', targetPort: 'in' },
      ],
    }

    const noEmail = updateNode(def, 'route', { config: { ...config, branches: [branch('print', 'Print')] } })
    expect(noEmail.edges.map((e) => e.id)).toEqual(['e2', 'e3'])

    const renamed = updateNode(def, 'route', { config: { ...config, branches: [branch('email', 'Mail'), branch('print', 'P')] } })
    expect(renamed.edges.map((e) => e.id)).toEqual(['e1', 'e2', 'e3']) // a new name keeps the connection

    const noOther = updateNode(def, 'route', { config: { ...config, other: false } })
    expect(noOther.edges.map((e) => e.id)).toEqual(['e1', 'e3'])

    expect(updateNode(def, 'route', { title: 'Route' }).edges).toEqual(def.edges) // a title change touches nothing
  })
})

describe('Classify document outputs', () => {
  const config = { categories: 'invoice: a supplier invoice\nstatement\n\nother: anything else' }

  it('are one per category, then Unsure and Failed', () => {
    expect(classifyPorts(config)).toEqual([
      { id: 'invoice', label: 'invoice', required: false },
      { id: 'statement', label: 'statement', required: false },
      { id: 'other', label: 'other', required: false },
      { id: 'unsure', label: 'Unsure', required: false },
      { id: 'failed', label: 'Failed', required: false },
    ])
    expect(outputPorts(undefined, { type: 'ai-classify', config }).map((p) => p.id)).toEqual(['invoice', 'statement', 'other', 'unsure', 'failed'])
  })

  it('are only Unsure and Failed while the list is invalid', () => {
    for (const categories of ['invoice', 'invoice\nInvoice', 'invoice\nunsure', 'a\na', 'my invoice\nb', '']) {
      expect(classifyPorts({ categories }).map((p) => p.id)).toEqual(['unsure', 'failed'])
    }
    expect(classifyPorts({ categories: Array.from({ length: 13 }, (_, i) => `c${i}`).join('\n') }).map((p) => p.id)).toEqual(['unsure', 'failed'])
  })

  it('take their connections with them when a category is removed', () => {
    const def: WorkflowDefinition = {
      nodes: [
        { id: 'sort', type: 'ai-classify', title: 'Classify', position: { x: 0, y: 0 }, config },
        { id: 'a', type: 'validate', title: 'A', position: { x: 0, y: 0 }, config: {} },
      ],
      edges: [
        { id: 'e1', source: 'sort', sourcePort: 'invoice', target: 'a', targetPort: 'in' },
        { id: 'e2', source: 'sort', sourcePort: 'unsure', target: 'a', targetPort: 'in' },
      ],
    }

    expect(updateNode(def, 'sort', { config: { categories: 'statement\nother' } }).edges.map((e) => e.id)).toEqual(['e2'])
    expect(updateNode(def, 'sort', { config: { categories: 'invoice: new words\nother' } }).edges.map((e) => e.id)).toEqual(['e1', 'e2'])
  })
})
describe('Call stored procedure outputs (ADR 0039)', () => {
  it('are Found, Not found and Failed for a procedure that reads, Done and Failed for one that changes data', () => {
    expect(procedurePorts({ effect: 'reads' }).map((p) => p.id)).toEqual(['found', 'not-found', 'failed'])
    expect(procedurePorts({}).map((p) => p.id)).toEqual(['found', 'not-found', 'failed'])
    expect(procedurePorts({ effect: 'changes' })).toEqual([
      { id: 'done', label: 'Done', required: true },
      { id: 'failed', label: 'Failed', required: false },
    ])
    expect(outputPorts(undefined, { type: 'call-procedure', config: { effect: 'changes' } }).map((p) => p.id)).toEqual(['done', 'failed'])
  })

  it('switching what it does drops the connections from outputs that are gone, and keeps Failed', () => {
    const def: WorkflowDefinition = {
      nodes: [
        { id: 'sp', type: 'call-procedure', title: 'Call', position: { x: 0, y: 0 }, config: { effect: 'reads' } },
        { id: 'a', type: 'validate', title: 'A', position: { x: 0, y: 0 }, config: {} },
      ],
      edges: [
        { id: 'e1', source: 'sp', sourcePort: 'found', target: 'a', targetPort: 'in' },
        { id: 'e2', source: 'sp', sourcePort: 'not-found', target: 'a', targetPort: 'in' },
        { id: 'e3', source: 'sp', sourcePort: 'failed', target: 'a', targetPort: 'in' },
      ],
    }

    expect(updateNode(def, 'sp', { config: { effect: 'changes' } }).edges.map((e) => e.id)).toEqual(['e3'])
    expect(updateNode(def, 'sp', { config: { effect: 'reads', procedure: 'dbo.Other' } }).edges.map((e) => e.id)).toEqual(['e1', 'e2', 'e3'])
  })
})
describe('Request e-signature outputs (ADR 0042)', () => {
  it('are Signed, Not signed and Failed with a connection, Submitted and Failed without one', () => {
    expect(signaturePorts({ connection: 'docusign' }).map((p) => p.id)).toEqual(['signed', 'not-signed', 'failed'])
    expect(signaturePorts({ connection: ' ' }).map((p) => p.id)).toEqual(['submitted', 'failed'])
    expect(signaturePorts({}).map((p) => p.id)).toEqual(['submitted', 'failed'])
    expect(outputPorts(undefined, { type: 'request-signature', config: { connection: 'docusign' } })[0]).toEqual({ id: 'signed', label: 'Signed', required: true })
  })

  it('picking or clearing a connection drops the connections from outputs that are gone, and keeps Failed', () => {
    const def: WorkflowDefinition = {
      nodes: [
        { id: 's', type: 'request-signature', title: 'Sign', position: { x: 0, y: 0 }, config: { connection: '' } },
        { id: 'a', type: 'validate', title: 'A', position: { x: 0, y: 0 }, config: {} },
      ],
      edges: [
        { id: 'e1', source: 's', sourcePort: 'submitted', target: 'a', targetPort: 'in' },
        { id: 'e2', source: 's', sourcePort: 'failed', target: 'a', targetPort: 'in' },
      ],
    }

    expect(updateNode(def, 's', { config: { connection: 'docusign' } }).edges.map((e) => e.id)).toEqual(['e2'])
  })
})