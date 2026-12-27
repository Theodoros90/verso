import {
  ArrowLeftRight,
  Braces,
  CalendarClock,
  DatabaseZap,
  FileSpreadsheet,
  Image as ImageIcon,
  type LucideIcon,
  Plug,
  Settings,
  Tags,
  Variable,
  Webhook,
  X,
} from 'lucide-react'
import { Dialog as D } from 'radix-ui'
import { type KeyboardEvent, useRef, useState } from 'react'

import { Button } from '@/components/ui/button'
import { cn } from '@/lib/utils'

import { CategoriesPanel } from '../categories/CategoriesPanel'
import { ConnectionsPanel } from '../connections/ConnectionsPanel'
import { VariablesPanel } from '../variables/VariablesPanel'
import { DatabaseCommandsPanel } from './DatabaseCommandsPanel'
import { ExcelTemplatesPanel } from './ExcelTemplatesPanel'
import { FormatsPanel } from './FormatsPanel'
import { ScriptLibraryPanel } from './ScriptLibraryPanel'
import { SharedImagesPanel } from './SharedImagesPanel'
import { TransferPanel } from './TransferPanel'
import { WebhooksPanel } from './WebhooksPanel'

export type ConfigurationTab = 'categories' | 'formats' | 'images' | 'excel' | 'scripts' | 'commands' | 'connections' | 'webhooks' | 'variables' | 'transfer'

type TabDef = { id: ConfigurationTab; label: string; icon: LucideIcon }

// Sections are listed down the left side in groups, so the list can grow without crowding a row of tabs.
// Document categories come first and open by default.
const GROUPS: { label: string; tabs: TabDef[] }[] = [
  {
    label: 'Documents',
    tabs: [
      { id: 'categories', label: 'Document categories', icon: Tags },
      { id: 'formats', label: 'Formats', icon: CalendarClock },
      { id: 'images', label: 'Shared images', icon: ImageIcon },
      { id: 'excel', label: 'Excel templates', icon: FileSpreadsheet },
    ],
  },
  {
    label: 'Workflows',
    tabs: [
      { id: 'scripts', label: 'JavaScript functions', icon: Braces },
      { id: 'commands', label: 'Database commands', icon: DatabaseZap },
      { id: 'connections', label: 'Connections', icon: Plug },
      { id: 'webhooks', label: 'Webhooks', icon: Webhook },
      { id: 'variables', label: 'Global variables', icon: Variable },
    ],
  },
  {
    label: 'Environment',
    tabs: [{ id: 'transfer', label: 'Export / import', icon: ArrowLeftRight }],
  },
]

const TABS: TabDef[] = GROUPS.flatMap((g) => g.tabs)

/**
 * The gear in the top bar (design reference v14): one drawer for Connections, Global variables and moving
 * the configuration between environments (export / import).
 */
export function ConfigurationDrawer({ open, onOpenChange }: { open: boolean; onOpenChange: (open: boolean) => void }) {
  const [tab, setTab] = useState<ConfigurationTab>('categories')
  const tabRefs = useRef(new Map<ConfigurationTab, HTMLButtonElement>())

  // Arrow keys move between sections (WAI-ARIA tabs pattern); Home / End jump to the first / last.
  function onTabKeyDown(e: KeyboardEvent<HTMLButtonElement>) {
    const i = TABS.findIndex((t) => t.id === tab)
    let next: number | null = null
    if (e.key === 'ArrowDown' || e.key === 'ArrowRight') next = (i + 1) % TABS.length
    else if (e.key === 'ArrowUp' || e.key === 'ArrowLeft') next = (i - 1 + TABS.length) % TABS.length
    else if (e.key === 'Home') next = 0
    else if (e.key === 'End') next = TABS.length - 1
    if (next === null) return
    e.preventDefault()
    const id = TABS[next]!.id
    setTab(id)
    tabRefs.current.get(id)?.focus()
  }

  return (
    <D.Root open={open} onOpenChange={onOpenChange}>
      <D.Portal>
        <D.Overlay className="fixed inset-0 z-40 bg-black/35" />
        <D.Content className="fixed inset-y-0 right-0 z-40 flex w-full max-w-[980px] flex-col border-l border-line bg-background shadow-xl">
          <div className="flex items-start gap-3 border-b border-line bg-surface px-5 py-4">
            <Settings className="mt-0.5 size-5 text-ink-2" aria-hidden="true" />
            <div className="min-w-0 flex-1">
              <D.Title className="text-[15px] font-semibold">Configuration</D.Title>
              <D.Description className="mt-0.5 text-[13px] text-ink-2">Settings shared by every template and workflow, and moving them between environments.</D.Description>
            </div>
            <D.Close asChild>
              <Button variant="ghost" size="icon" aria-label="Close configuration" className="-mt-1 -mr-2">
                <X />
              </Button>
            </D.Close>
          </div>

          <div className="flex min-h-0 flex-1 flex-col sm:flex-row">
            <div
              role="tablist"
              aria-label="Configuration sections"
              aria-orientation="vertical"
              className="flex shrink-0 gap-0.5 overflow-auto border-b border-line bg-surface px-2.5 py-2 sm:w-[220px] sm:flex-col sm:border-r sm:border-b-0 sm:py-1.5"
            >
              {GROUPS.map((group) => (
                <div key={group.label} role="presentation" className="flex shrink-0 gap-0.5 sm:flex-col">
                  <div role="presentation" className="hidden px-2.5 pt-3.5 pb-1.5 text-xs text-ink-3 sm:block">
                    {group.label}
                  </div>
                  {group.tabs.map((t) => {
                    const selected = tab === t.id
                    return (
                      <button
                        key={t.id}
                        ref={(el) => {
                          if (el) tabRefs.current.set(t.id, el)
                          else tabRefs.current.delete(t.id)
                        }}
                        type="button"
                        role="tab"
                        id={`cfg-tab-${t.id}`}
                        aria-selected={selected}
                        aria-controls={`cfg-panel-${t.id}`}
                        tabIndex={selected ? 0 : -1}
                        onClick={() => setTab(t.id)}
                        onKeyDown={onTabKeyDown}
                        className={cn(
                          'flex items-center gap-2.5 rounded-[7px] px-2.5 py-2 text-left text-[13.5px] font-medium whitespace-nowrap text-ink-2',
                          'hover:bg-surface-2 hover:text-ink focus-visible:outline-2 focus-visible:outline-offset-[-2px] focus-visible:outline-cyan',
                          selected && 'bg-cyan-soft text-cyan-strong hover:bg-cyan-soft hover:text-cyan-strong [&_svg]:text-cyan',
                        )}
                      >
                        <t.icon className="size-4 shrink-0" strokeWidth={1.75} aria-hidden="true" />
                        {t.label}
                      </button>
                    )
                  })}
                </div>
              ))}
            </div>

            <div
              role="tabpanel"
              id={`cfg-panel-${tab}`}
              aria-labelledby={`cfg-tab-${tab}`}
              className="flex min-h-0 min-w-0 flex-1 flex-col"
            >
              <div className="min-h-0 flex-1 overflow-auto">
                {tab === 'categories' && <CategoriesPanel />}
                {tab === 'formats' && <FormatsPanel />}
                {tab === 'images' && <SharedImagesPanel />}
                {tab === 'excel' && <ExcelTemplatesPanel />}
                {tab === 'scripts' && <ScriptLibraryPanel />}
                {tab === 'commands' && <DatabaseCommandsPanel />}
                {tab === 'connections' && <ConnectionsPanel />}
                {tab === 'webhooks' && <WebhooksPanel />}
                {tab === 'variables' && <VariablesPanel />}
                {tab === 'transfer' && <TransferPanel />}
              </div>
            </div>
          </div>
        </D.Content>
      </D.Portal>
    </D.Root>
  )
}
