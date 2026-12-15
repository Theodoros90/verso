import { Handle, Position, type Node, type NodeProps } from '@xyflow/react'
import { Archive, ArrowLeftRight, CalendarClock, Circle, CloudDownload, Clock, CopyCheck, Database, DatabaseZap, ClipboardList, FileBraces, FileCode, Files, FilePenLine, Folders, FileSignature, FileText, LayoutTemplate, FolderInput, FolderSync, GitBranch, GitFork, GitMerge, Inbox, Merge, Mail, MessageSquareText, MousePointerClick, PencilLine, PenLine, Printer, Repeat, ScanEye, ScanText, Send, Server, Shuffle, ShieldCheck, Search, Split, SquareFunction, TableProperties, Tags, Upload, UserCheck, Webhook, type LucideIcon } from 'lucide-react'

import { cn } from '@/lib/utils'
import type { NodeTypeDto, WorkflowIssueDto } from '@/lib/api/generated'

import { outputPorts, switchPorts, type DefNode, type DefEdge } from '../model/definition'

export const CATEGORY_COLORS: Record<string, string> = {
  input: 'var(--cat-input)',
  process: 'var(--cat-process)',
  logic: 'var(--cat-logic)',
  doc: 'var(--cat-doc)',
  ai: 'var(--cat-ai)',
  output: 'var(--cat-output)',
}

export const CATEGORY_LABELS: Record<string, string> = {
  input: 'Input',
  process: 'Processing',
  logic: 'Logic',
  doc: 'Document',
  ai: 'AI assistance',
  output: 'Output',
}

export const NODE_ICONS: Record<string, LucideIcon> = {
  'api-trigger': Webhook,
  'erp-connector': Database,
  'file-upload': Upload,
  'sftp-folder': FolderInput,
  'email-inbox': Inbox,
  'database-query': DatabaseZap,
  'query-database': TableProperties,
  'write-database': PencilLine,
  'call-procedure': SquareFunction,
  'fetch-api': CloudDownload,
  'send-sms': MessageSquareText,
  'form-submission': ClipboardList,
  'scheduled-trigger': CalendarClock,
  'manual-trigger': MousePointerClick,
  'folder-input': FolderSync,
  parse: FileCode,
  'map-fields': ArrowLeftRight,
  transform: Shuffle,
  'lookup-enrich': Search,
  'deduplicate': CopyCheck,
  'merge-data': Merge,
  approval: UserCheck,
  'if-else': GitBranch,
  switch: Split,
  'for-each': Repeat,
  'parallel-branches': GitFork,
  'wait-branches': GitMerge,
  'wait-event': Clock,
  validate: ShieldCheck,
  'generate-pdf': FileText,
  'generate-docx': FilePenLine,
  'generate-email': LayoutTemplate,
  'combine-pdfs': Files,
  'assemble-pack': Folders,
  'send-email': Mail,
  'print-queue': Printer,
  'upload-sftp': Server,
  'write-metadata': FileBraces,
  'deliver-api': Send,
  'request-signature': FileSignature,
  archive: Archive,
  'ai-extract': ScanText,
  'ai-classify': Tags,
  'human-review': ScanEye,
  'ai-draft': PenLine,
}

/** The one-line summary of a Classify document step: its model and how many categories it sorts into (ADR 0028). */
export function classifySummary(config: Record<string, unknown>): string {
  const model = typeof config.model === 'string' && config.model.trim() ? config.model.trim() : '(no model)'
  const categories = typeof config.categories === 'string' ? config.categories.split('\n').filter((l) => l.trim()).length : 0
  return `classify: ${model} · ${categories} categor${categories === 1 ? 'y' : 'ies'}`
}

/** The one-line summary of an Extract fields step: its model and how many fields it asks for (ADR 0027). */
export function extractSummary(config: Record<string, unknown>): string {
  const model = typeof config.model === 'string' && config.model.trim() ? config.model.trim() : '(no model)'
  const fields = typeof config.fields === 'string' ? config.fields.split('\n').filter((l) => l.trim()).length : 0
  return `extract: ${model} · ${fields} field${fields === 1 ? '' : 's'}`
}

/** An output's name on the card and on its connection. An If / else step lets its author rename the Yes and No paths, a For each its loop and empty paths. */
export function portLabel(node: DefNode, portId: string, fallback: string): string {
  if (node.type === 'switch') return switchPorts(node.config).find((p) => p.id === portId)?.label ?? fallback
  if (node.type === 'if-else' || node.type === 'for-each') {
    const custom = node.config[`${portId}Label`]
    if (typeof custom === 'string' && custom.trim()) return custom.trim()
  }
  return fallback
}

/** The one-line summary of a Fetch from API step: its connection and path (a long path is shortened). */
function fetchSummary(config: Record<string, unknown>): string {
  const connection = typeof config.connection === 'string' && config.connection ? config.connection : '(no connection)'
  const path = typeof config.path === 'string' ? config.path.trim() : ''
  if (!path) return `fetch: ${connection}`
  return `fetch: ${connection} ${path.length > 40 ? `${path.slice(0, 39)}…` : path}`
}

export type NodeStatus = 'configured' | 'warning' | 'error'

export function nodeStatus(issues: WorkflowIssueDto[]): NodeStatus {
  if (issues.some((i) => i.severity === 'error')) return 'error'
  if (issues.length > 0) return 'warning'
  return 'configured'
}

export interface NodeCardData extends Record<string, unknown> {
  node: DefNode
  nodeType?: NodeTypeDto
  issues: WorkflowIssueDto[]
  /** Edges from this node, to mark connected outputs. */
  outgoing: DefEdge[]
}

export type VersoFlowNode = Node<NodeCardData, 'verso'>

const STATUS_TEXT: Record<NodeStatus, string> = { configured: 'Configured', warning: 'Check', error: 'Needs attention' }

/** Node card (prototype: category stripe, icon, title, status; typed output ports on the right). */
export function NodeCard({ data, selected }: NodeProps<VersoFlowNode>) {
  const { node, nodeType, issues, outgoing } = data
  const Icon = NODE_ICONS[node.type] ?? Circle
  const color = CATEGORY_COLORS[nodeType?.category ?? 'logic'] ?? 'var(--cat-logic)'
  const status = nodeType ? nodeStatus(issues) : 'error'
  const errors = issues.filter((i) => i.severity === 'error').length
  const outputs = outputPorts(nodeType, node)

  return (
    <div
      className={cn(
        'w-[220px] rounded-[10px] border bg-surface text-ink shadow-[0_1px_2px_rgba(19,32,43,.08)]',
        selected ? 'border-cyan ring-2 ring-cyan/30' : status === 'error' ? 'border-err/60' : 'border-line',
      )}
      aria-label={`${node.title}, ${nodeType?.label ?? node.type}: ${STATUS_TEXT[status]}${errors ? `, ${errors} error${errors === 1 ? '' : 's'}` : ''}`}
    >
      <div className="flex items-center gap-2 rounded-t-[10px] border-b border-line px-2.5 py-2" style={{ boxShadow: `inset 3px 0 0 ${color}` }}>
        <span className="grid size-6 flex-none place-items-center rounded-md" style={{ background: `color-mix(in srgb, ${color} 14%, transparent)`, color }}>
          <Icon className="size-3.5" strokeWidth={2} aria-hidden="true" />
        </span>
        <div className="min-w-0 flex-1">
          <div className="truncate text-[13px] leading-tight font-semibold">{node.title || nodeType?.label || node.type}</div>
          <div className="truncate text-[11px] text-ink-3">{nodeType?.label ?? `Unknown type '${node.type}'`}</div>
        </div>
      </div>
      <div className="flex items-center gap-1.5 px-2.5 py-1.5 text-[11.5px]">
        <span
          className={cn(
            'inline-flex items-center gap-1 rounded-full px-1.5 py-px font-medium',
            status === 'configured' && 'bg-ok-soft text-ok',
            status === 'warning' && 'bg-warn-soft text-warn',
            status === 'error' && 'bg-err-soft text-err',
          )}
        >
          <span aria-hidden="true" className="size-1.5 rounded-full bg-current" />
          {STATUS_TEXT[status]}
          {errors > 1 ? ` (${errors})` : ''}
        </span>
      </div>
      {node.type === 'query-database' && (
        <div className="truncate px-2.5 pb-1.5 font-mono text-[11px] text-ink-3">
          query: {typeof node.config.connection === 'string' && node.config.connection ? node.config.connection : '(no connection)'} → {typeof node.config.resultName === 'string' && node.config.resultName ? node.config.resultName : '?'}
        </div>
      )}
      {node.type === 'fetch-api' && (
        <div className="truncate px-2.5 pb-1.5 font-mono text-[11px] text-ink-3">{fetchSummary(node.config)}</div>
      )}
      {node.type === 'ai-extract' && (
        <div className="flex items-center gap-1.5 px-2.5 pb-1.5">
          <span className="inline-flex items-center rounded-full bg-surface-2 px-1.5 py-px text-[11px] font-medium text-ink-2">Checked by Verso</span>
          <span className="min-w-0 flex-1 truncate font-mono text-[11px] text-ink-3">{extractSummary(node.config)}</span>
        </div>
      )}
      {node.type === 'ai-draft' && (
        <div className="flex items-center gap-1.5 px-2.5 pb-1.5">
          <span className="inline-flex items-center rounded-full bg-warn-soft px-1.5 py-px text-[11px] font-medium text-warn">Reviewed by a person</span>
          <span className="min-w-0 flex-1 truncate font-mono text-[11px] text-ink-3">
            draft: {typeof node.config.model === 'string' && node.config.model.trim() ? node.config.model.trim() : '(no model)'}
          </span>
        </div>
      )}
      {node.type === 'ai-classify' && (
        <div className="flex items-center gap-1.5 px-2.5 pb-1.5">
          <span className="inline-flex items-center rounded-full bg-surface-2 px-1.5 py-px text-[11px] font-medium text-ink-2">Checked by Verso</span>
          <span className="min-w-0 flex-1 truncate font-mono text-[11px] text-ink-3">{classifySummary(node.config)}</span>
        </div>
      )}
      {node.type === 'write-database' && (
        <div className="flex items-center gap-1.5 px-2.5 pb-1.5">
          <span className="inline-flex items-center rounded-full bg-warn-soft px-1.5 py-px text-[11px] font-medium text-warn">Changes data</span>
          <span className="min-w-0 flex-1 truncate font-mono text-[11px] text-ink-3">
            write: {typeof node.config.connection === 'string' && node.config.connection ? node.config.connection : '(no connection)'}
          </span>
        </div>
      )}
      {node.type === 'send-sms' && (
        <div className="flex items-center gap-1.5 px-2.5 pb-1.5">
          <span className="inline-flex items-center rounded-full bg-warn-soft px-1.5 py-px text-[11px] font-medium text-warn">Sends a message</span>
          <span className="min-w-0 flex-1 truncate font-mono text-[11px] text-ink-3">
            sms: {typeof node.config.connection === 'string' && node.config.connection ? node.config.connection : '(no connection)'}
          </span>
        </div>
      )}
      {outputs.length > 0 && (
        <div className="flex flex-col border-t border-line py-1">
          {outputs.map((p) => {
            const connected = outgoing.some((e) => e.sourcePort === p.id)
            return (
              <div key={p.id} className="relative flex h-6 items-center justify-end pr-3.5 text-[11px] text-ink-2">
                <span className={cn(!connected && p.required && 'text-err')}>{portLabel(node, p.id, p.label)}</span>
                <Handle
                  type="source"
                  position={Position.Right}
                  id={p.id}
                  aria-label={`${node.title}: output ${p.label}`}
                  className={cn('!size-2.5 !border-2 !bg-surface', connected ? '!border-cyan' : p.required ? '!border-err' : '!border-line-strong')}
                  style={{ top: '50%' }}
                />
              </div>
            )
          })}
        </div>
      )}
      {(nodeType?.inputs ?? []).map((p) => (
        <Handle
          key={p.id}
          type="target"
          position={Position.Left}
          id={p.id}
          aria-label={`${node.title}: input`}
          className="!size-2.5 !border-2 !border-line-strong !bg-surface"
          style={{ top: 22 }}
        />
      ))}
    </div>
  )
}
