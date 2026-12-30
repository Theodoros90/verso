/**
 * Workflow definition (plan §4) and pure edits on it. The definition is stored exactly as edited, so untouched
 * nodes and edges keep their identity and content (reload round-trips exactly). React Flow is only a view of it.
 */
import type { NodeTypeDto } from '@/lib/api/generated'

import { canConnect } from './loops'

export interface DefNode {
  id: string
  type: string
  title: string
  position: { x: number; y: number }
  config: Record<string, unknown>
}

export interface DefEdge {
  id: string
  source: string
  sourcePort: string
  target: string
  targetPort: string
}

export interface WorkflowDefinition {
  nodes: DefNode[]
  edges: DefEdge[]
}

export function asDefinition(value: unknown): WorkflowDefinition {
  const v = value as Partial<WorkflowDefinition> | null
  return { nodes: Array.isArray(v?.nodes) ? v.nodes : [], edges: Array.isArray(v?.edges) ? v.edges : [] }
}

function uniqueId(taken: Set<string>, base: string): string {
  const stem = base.replace(/[^A-Za-z0-9_-]/g, '-').slice(0, 56) || 'node'
  if (!taken.has(stem)) return stem
  for (let n = 2; ; n++) if (!taken.has(`${stem}-${n}`)) return `${stem}-${n}`
}

const round = (v: number) => Math.round(v)

/** A step's title, numbered when an input step already has it ("Folder input 2"): a workflow may start with several of a kind (ADR 0095), and people choose between them by title. */
function newTitle(def: WorkflowDefinition, type: NodeTypeDto): string {
  if (type.category !== 'input') return type.label
  const taken = new Set(def.nodes.map((n) => n.title))
  let title = type.label
  for (let i = 2; taken.has(title); i++) title = `${type.label} ${i}`
  return title
}

/** Adds a node of a catalog type with its default settings. */
export function addNode(def: WorkflowDefinition, type: NodeTypeDto, position: { x: number; y: number }): { def: WorkflowDefinition; id: string } {
  const id = uniqueId(new Set(def.nodes.map((n) => n.id)), type.type)
  const node: DefNode = {
    id,
    type: type.type,
    title: newTitle(def, type),
    position: { x: round(position.x), y: round(position.y) },
    config: structuredClone((type.defaults ?? {}) as Record<string, unknown>),
  }
  return { def: { ...def, nodes: [...def.nodes, node] }, id }
}

/**
 * Copies a node with its settings (deep copy), titled "… copy", a little below and right of the original, with no connections.
 * Unknown id: the definition comes back unchanged with id undefined.
 */
export function duplicateNode(def: WorkflowDefinition, id: string): { def: WorkflowDefinition; id?: string } {
  const source = def.nodes.find((n) => n.id === id)
  if (!source) return { def }
  const newId = uniqueId(new Set(def.nodes.map((n) => n.id)), source.type)
  const title = `${source.title} copy`.slice(0, 100)
  const node: DefNode = {
    id: newId,
    type: source.type,
    title,
    position: { x: round(source.position.x + 40), y: round(source.position.y + 120) },
    config: structuredClone(source.config),
  }
  return { def: { ...def, nodes: [...def.nodes, node] }, id: newId }
}

export function moveNode(def: WorkflowDefinition, id: string, position: { x: number; y: number }): WorkflowDefinition {
  const x = round(position.x)
  const y = round(position.y)
  let changed = false
  const nodes = def.nodes.map((n) => {
    if (n.id !== id || (n.position.x === x && n.position.y === y)) return n
    changed = true
    return { ...n, position: { x, y } }
  })
  return changed ? { ...def, nodes } : def
}

export function removeNodes(def: WorkflowDefinition, ids: string[]): WorkflowDefinition {
  if (ids.length === 0) return def
  const set = new Set(ids)
  return { nodes: def.nodes.filter((n) => !set.has(n.id)), edges: def.edges.filter((e) => !set.has(e.source) && !set.has(e.target)) }
}

export function removeEdges(def: WorkflowDefinition, ids: string[]): WorkflowDefinition {
  if (ids.length === 0) return def
  const set = new Set(ids)
  return { ...def, edges: def.edges.filter((e) => !set.has(e.id)) }
}

/**
 * Connects an output to an input. An output leads to one next step, so an existing edge from it is replaced. A connection that
 * breaks the loop rules (see loops.ts) is refused: the definition comes back unchanged.
 */
export function connect(def: WorkflowDefinition, source: string, sourcePort: string, target: string, targetPort: string): WorkflowDefinition {
  if (source === target || !canConnect(def, source, sourcePort, target, targetPort).ok) return def
  const kept = def.edges.filter((e) => !(e.source === source && e.sourcePort === sourcePort))
  const id = uniqueId(new Set(kept.map((e) => e.id)), `${source}-${sourcePort}`)
  return { ...def, edges: [...kept, { id, source, sourcePort, target, targetPort }] }
}

export interface OutputPort {
  id: string
  label: string
  required: boolean
}

/**
 * A Switch's outputs are its branches (then "Other" when on), so they come from its settings; the catalog lists none.
 * Mirrors Switch.Ports on the server: a blank, repeated or reserved ("other") id gives no output.
 */
export function switchPorts(config: Record<string, unknown>): OutputPort[] {
  const ports: OutputPort[] = []
  const branches = Array.isArray(config.branches) ? (config.branches as Record<string, unknown>[]) : []
  for (const b of branches) {
    const id = typeof b?.id === 'string' ? b.id.trim() : ''
    if (id && id !== 'other' && !ports.some((p) => p.id === id)) {
      const label = typeof b.label === 'string' ? b.label.trim() : ''
      ports.push({ id, label: label || 'Untitled', required: false })
    }
  }
  if (config.other === true) ports.push({ id: 'other', label: 'Other', required: false })
  return ports
}

const CATEGORY_KEY = /^[a-z][a-z0-9-]{0,29}$/

/**
 * A Classify document step's outputs (ADR 0028): one per category line (`key` or `key: description`), then Unsure and Failed.
 * Mirrors ClassifyDocumentStep.Ports on the server: a list that does not parse (a bad or repeated key, a reserved name, fewer than 2 or more than 12)
 * gives only Unsure and Failed, and the settings show the error.
 */
export function classifyPorts(config: Record<string, unknown>): OutputPort[] {
  const fixed: OutputPort[] = [
    { id: 'unsure', label: 'Unsure', required: false },
    { id: 'failed', label: 'Failed', required: false },
  ]
  const text = typeof config.categories === 'string' ? config.categories : ''
  const keys: string[] = []
  for (const raw of text.split('\n')) {
    const line = raw.trim()
    if (!line) continue
    const colon = line.indexOf(':')
    const key = (colon < 0 ? line : line.slice(0, colon)).trim()
    if (!CATEGORY_KEY.test(key) || key === 'unsure' || key === 'failed' || keys.includes(key)) return fixed
    keys.push(key)
  }
  if (keys.length < 2 || keys.length > 12) return fixed
  return [...keys.map((k) => ({ id: k, label: k, required: false })), ...fixed]
}

/**
 * A Call stored procedure step's outputs (ADR 0039), from what it does: one that only reads leaves by Found, Not found or Failed; one that changes data by Done or
 * Failed. Mirrors StoredProcedureStep.Ports on the server.
 */
export function procedurePorts(config: Record<string, unknown>): OutputPort[] {
  return config.effect === 'changes'
    ? [
        { id: 'done', label: 'Done', required: true },
        { id: 'failed', label: 'Failed', required: false },
      ]
    : [
        { id: 'found', label: 'Found', required: true },
        { id: 'not-found', label: 'Not found', required: false },
        { id: 'failed', label: 'Failed', required: false },
      ]
}

/**
 * A Request e-signature step's outputs (ADR 0042): with a connection it waits for the signers and leaves by Signed, Not signed or Failed; without one it
 * is simulated and leaves by Submitted or Failed. Mirrors RequestSignatureStep.Ports on the server.
 */
export function signaturePorts(config: Record<string, unknown>): OutputPort[] {
  return typeof config.connection === 'string' && config.connection.trim() !== ''
    ? [
        { id: 'signed', label: 'Signed', required: true },
        { id: 'not-signed', label: 'Not signed', required: false },
        { id: 'failed', label: 'Failed', required: false },
      ]
    : [
        { id: 'submitted', label: 'Submitted', required: true },
        { id: 'failed', label: 'Failed', required: false },
      ]
}

/** The outputs that come from a node's settings (Switch, Classify document, Call stored procedure, Request e-signature); undefined for the others. */
function settingPorts(node: Pick<DefNode, 'type' | 'config'>): OutputPort[] | undefined {
  if (node.type === 'switch') return switchPorts(node.config)
  if (node.type === 'ai-classify') return classifyPorts(node.config)
  if (node.type === 'call-procedure') return procedurePorts(node.config)
  if (node.type === 'request-signature') return signaturePorts(node.config)
  return undefined
}

/** The outputs of one node: the catalog's, except for a Switch, a Classify document, a Call stored procedure and a Request e-signature step, whose outputs come from their settings. */
export function outputPorts(nodeType: NodeTypeDto | undefined, node: Pick<DefNode, 'type' | 'config'>): OutputPort[] {
  return settingPorts(node) ?? nodeType?.outputs ?? []
}

/** Changes a node. Connections from an output that no longer exists (a removed Switch branch or category, "Other" turned off, a procedure's effect changed, an e-signature connection picked or cleared) go with it. */
export function updateNode(def: WorkflowDefinition, id: string, patch: Partial<Pick<DefNode, 'title' | 'config'>>): WorkflowDefinition {
  const nodes = def.nodes.map((n) => (n.id === id ? { ...n, ...patch } : n))
  const updated = nodes.find((n) => n.id === id)
  const fromSettings = patch.config && updated ? settingPorts(updated) : undefined
  if (!fromSettings) return { ...def, nodes }
  const ports = new Set(fromSettings.map((p) => p.id))
  return { nodes, edges: def.edges.filter((e) => e.source !== id || ports.has(e.sourcePort)) }
}

/** Position for a new node: right of the selected (or right-most) node, else the origin. */
export function nextPosition(def: WorkflowDefinition, afterId?: string): { x: number; y: number } {
  const anchor = def.nodes.find((n) => n.id === afterId) ?? [...def.nodes].sort((a, b) => b.position.x - a.position.x)[0]
  return anchor ? { x: anchor.position.x + 280, y: anchor.position.y } : { x: 0, y: 0 }
}
