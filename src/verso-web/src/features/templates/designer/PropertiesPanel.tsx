import {
  AlignCenter,
  AlignLeft,
  AlignRight,
  ArrowDown,
  ArrowUp,
  BetweenHorizontalStart,
  Bold,
  Braces,
  Copy,
  Italic,
  Link2,
  Plus,
  Settings2,
  TableCellsMerge,
  TableCellsSplit,
  Trash2,
  X,
} from 'lucide-react'
import { useEffect, useId, useState, type ReactNode } from 'react'

import { Button } from '@/components/ui/button'
import { Field, Input, Kbd, Segmented, Select, Switch, Textarea } from '@/components/ui/form'
import type { SharedImageSummaryDto } from '@/lib/api/generated'
import { sharedImagesApi } from '@/lib/api/sharedImages'
import { cn } from '@/lib/utils'

import {
  asPageVisibility,
  BARCODE_FORMATS,
  DEFAULT_GRID_BORDER_COLOR,
  FILTERS,
  isPositioned,
  MAX_GRID_COLUMNS,
  MAX_GRID_ROWS,
  MAX_REGION_HEIGHT_MM,
  PAGE_VISIBILITIES,
  QR_LEVELS,
  REGION_LABELS,
  TYPE_LABELS,
  type Align,
  type BarcodeFormat,
  type Filter,
  type FontFamily,
  type QrLevel,
  type GridBorders,
  type GridCell,
  type GridProps,
  type Layout,
  type LayoutElement,
  type PageSettings,
  type PageVisibility,
  type PositionedElement,
  type Region,
  type TableColumn,
  type TextStyle,
} from '../model/layout'
import {
  columnOfCell,
  findElement,
  gridInsertColumn,
  gridInsertRow,
  gridMergeRight,
  gridRemoveColumn,
  gridRemoveRow,
  gridSetCell,
  gridSplitCell,
  isValidId,
  renameElement,
  setShowWhen,
  setBandHeight,
  setBandShowOn,
  updatePlacement,
  updateProps,
  updateStyle,
} from '../model/ops'
import { arrayPaths, rowFields, scalarPaths, type SchemaField } from '../model/schema'
import type { DesignIssue } from '../model/validate'
import type { Draft, Selection } from './designerState'
import { getPayload, hasPayload } from './dnd'
import { DEFAULT_ACCENT, DEFAULT_BACKGROUND, DEFAULT_RULE, DEFAULT_TEXT, MAX_EMAIL_IMAGE_PX, MIN_EMAIL_IMAGE_PX, withEmail, withTheme } from '../model/email'
import { ShowWhenEditor } from './ShowWhenEditor'
import { Section, TYPE_ICONS } from './SidePanel'

type EditOpts = { key?: string; select?: Selection }

export interface PropertiesProps {
  draft: Draft
  selection: Selection
  issues: DesignIssue[]
  fields: SchemaField[]
  readOnly: boolean
  templateName: string
  templateKey: string
  edit: (fn: (d: Draft) => Draft, opts?: EditOpts) => void
  editLayout: (fn: (l: Layout) => Layout, opts?: EditOpts) => void
  onDuplicate: (id: string) => void
  onDelete: (id: string) => void
  onReorder: (id: string, delta: number) => void
  onAddBand: (region: 'header' | 'footer') => void
  onRemoveBand: (region: 'header' | 'footer') => void
}

const FILTER_LABELS: Record<Filter, string> = {
  // How each is written comes from Configuration, Formats (ADR 0049), frozen when the template is published.
  money: 'Money',
  number: 'Number',
  date: 'Date',
  time: 'Time',
  datetime: 'Date and time',
  year: 'Year',
  month: 'Month (2 digits)',
  day: 'Day (2 digits)',
  upper: 'UPPER CASE',
  lower: 'lower case',
}

export function PropertiesPanel(props: PropertiesProps) {
  const { selection, draft } = props
  if (selection?.kind === 'element') {
    const found = findElement(draft.layout, selection.id)
    if (found) return <ElementProperties {...props} element={found.element} region={found.region} index={found.index} />
  }
  if (draft.layout.email) return <EmailSettingsPanel {...props} />
  if (selection?.kind === 'region') return <RegionProperties {...props} region={selection.region} />
  return <TemplateSettings {...props} />
}

/** One-line text that may hold data fields, with a list to insert one (an email's subject, preview text, button text and links). */
function TokenInput({
  id,
  label,
  value,
  fields,
  readOnly,
  invalid,
  hint,
  onChange,
}: {
  id: string
  label: string
  value: string
  fields: SchemaField[]
  readOnly: boolean
  invalid?: boolean
  hint?: string
  onChange: (text: string) => void
}) {
  const [cursor, setCursor] = useState<number | null>(null)
  const options = scalarPaths(fields)
  return (
    <Field label={label} htmlFor={id} hint={hint}>
      <div className="flex flex-col gap-1.5">
        <Input
          id={id}
          value={value}
          disabled={readOnly}
          aria-invalid={invalid}
          className="font-mono text-[12.5px]"
          onChange={(e) => {
            setCursor(e.target.selectionStart)
            onChange(e.target.value)
          }}
          onSelect={(e) => setCursor((e.target as HTMLInputElement).selectionStart)}
        />
        {!readOnly && (
          <Select
            aria-label={`Insert data field in ${label.toLowerCase()}`}
            value=""
            disabled={options.length === 0}
            onChange={(e) => {
              const at = cursor ?? value.length
              if (e.target.value) onChange(`${value.slice(0, at)}{{${e.target.value}}}${value.slice(at)}`)
            }}
          >
            <option value="">Insert data field…</option>
            {options.map((f) => (
              <option key={f.path} value={f.path}>
                {f.path}
              </option>
            ))}
          </Select>
        )}
      </div>
    </Field>
  )
}

/** Subject, preview text and look of an email template (ADR 0079), shown while no block is selected. */
function EmailSettingsPanel(props: PropertiesProps) {
  const { draft, readOnly, fields, issues, editLayout } = props
  const email = draft.layout.email!
  const theme = email.theme ?? {}
  const mine = issues.filter((i) => !i.elementId)
  const has = (field: string) => mine.some((i) => i.field === field && i.severity === 'error')
  const [language, setLanguage] = useState(theme.language ?? '')
  useEffect(() => setLanguage(theme.language ?? ''), [theme.language])
  const commitLanguage = () => {
    const next = language.trim() || undefined
    if (next !== theme.language) editLayout((l) => withTheme(l, { language: next }))
  }
  return (
    <>
      <IssueList issues={mine} />
      <Section title="Email" icon={Settings2}>
        <div className="flex flex-col gap-2.5">
          <div className="grid grid-cols-2 gap-2">
            <Field label="Name">
              <Input value={props.templateName} readOnly aria-readonly className="bg-surface-2" />
            </Field>
            <Field label="Key">
              <Input value={props.templateKey} readOnly aria-readonly className="bg-surface-2 font-mono" />
            </Field>
          </div>
          <TokenInput
            id="email-subject"
            label="Subject"
            value={email.subject}
            fields={fields}
            readOnly={readOnly}
            invalid={has('subject')}
            onChange={(subject) => editLayout((l) => withEmail(l, { subject }), { key: 'email:subject' })}
          />
          <TokenInput
            id="email-preview-text"
            label="Preview text"
            value={email.previewText ?? ''}
            fields={fields}
            readOnly={readOnly}
            invalid={has('previewText')}
            hint="The short line mail programs show next to the subject."
            onChange={(previewText) => editLayout((l) => withEmail(l, { previewText }), { key: 'email:previewText' })}
          />
        </div>
      </Section>
      <Section title="Look">
        <div className="flex flex-col gap-2.5">
          <Field label="Accent color" hint="The line on top and the buttons.">
            <ColorInput label="Accent color" value={theme.accent} placeholder={DEFAULT_ACCENT} disabled={readOnly} onChange={(accent) => editLayout((l) => withTheme(l, { accent }))} />
          </Field>
          <Field label="Background color">
            <ColorInput label="Background color" value={theme.background} placeholder={DEFAULT_BACKGROUND} disabled={readOnly} onChange={(background) => editLayout((l) => withTheme(l, { background }))} />
          </Field>
          <Field label="Font" htmlFor="email-font">
            <Select id="email-font" value={theme.font ?? 'sans'} disabled={readOnly} onChange={(e) => editLayout((l) => withTheme(l, { font: e.target.value as FontFamily }))}>
              <option value="sans">Sans (Segoe UI, Arial)</option>
              <option value="serif">Serif (Georgia)</option>
              <option value="mono">Mono (Consolas)</option>
            </Select>
          </Field>
          <Field label="Language" htmlFor="email-language" hint="A code such as en or el-CY, used by screen readers and translation.">
            <Input
              id="email-language"
              value={language}
              placeholder="en"
              disabled={readOnly}
              aria-invalid={has('language')}
              onChange={(e) => setLanguage(e.target.value)}
              onBlur={commitLanguage}
              onKeyDown={(e) => {
                if (e.key === 'Enter') commitLanguage()
              }}
            />
          </Field>
          <Switch label="Support dark mode" checked={theme.darkMode ?? true} disabled={readOnly} onCheckedChange={(darkMode) => editLayout((l) => withTheme(l, { darkMode }))} />
          <p className="text-xs text-ink-3">In dark mode, text without its own color and the background change. Colors you choose stay as they are.</p>
        </div>
      </Section>
    </>
  )
}

/* ---------- small inputs ---------- */

/** Number input that commits on blur or Enter (one undo step), and reverts invalid input. */
function NumberInput({
  value,
  onCommit,
  min,
  max,
  step = 0.5,
  label,
  optional,
  disabled,
  id,
}: {
  value: number | undefined
  onCommit: (v: number | undefined) => void
  min: number
  max: number
  step?: number
  label: string
  optional?: boolean
  disabled?: boolean
  id?: string
}) {
  const [text, setText] = useState(value === undefined ? '' : String(value))
  useEffect(() => setText(value === undefined ? '' : String(value)), [value])
  const commit = () => {
    if (text.trim() === '') {
      if (optional) onCommit(undefined)
      else setText(value === undefined ? '' : String(value))
      return
    }
    const n = Number(text)
    if (!Number.isFinite(n)) return setText(value === undefined ? '' : String(value))
    const clamped = Math.min(max, Math.max(min, n))
    setText(String(clamped))
    if (clamped !== value) onCommit(clamped)
  }
  return (
    <Input
      id={id}
      type="number"
      inputMode="decimal"
      aria-label={id ? undefined : label}
      min={min}
      max={max}
      step={step}
      value={text}
      disabled={disabled}
      onChange={(e) => setText(e.target.value)}
      onBlur={commit}
      onKeyDown={(e) => {
        if (e.key === 'Enter') commit()
      }}
    />
  )
}

const HEX = /^#[0-9A-Fa-f]{6}$/

function ColorInput({ value, onChange, label, placeholder, disabled }: { value: string | undefined; onChange: (v: string | undefined) => void; label: string; placeholder: string; disabled?: boolean }) {
  const [text, setText] = useState(value ?? '')
  useEffect(() => setText(value ?? ''), [value])
  const commit = (t: string) => {
    const v = t.trim()
    if (v === '') onChange(undefined)
    else if (HEX.test(v)) onChange(v.toUpperCase())
    else setText(value ?? '')
  }
  return (
    <div className="flex items-center gap-1.5">
      <input
        type="color"
        aria-label={`${label} picker`}
        value={HEX.test(text) ? text : placeholder}
        disabled={disabled}
        onChange={(e) => {
          setText(e.target.value.toUpperCase())
          onChange(e.target.value.toUpperCase())
        }}
        className="h-[34px] w-9 flex-none cursor-pointer rounded-[7px] border border-line-strong bg-surface p-0.5"
      />
      <Input
        aria-label={label}
        value={text}
        placeholder={placeholder}
        disabled={disabled}
        className="font-mono text-[12.5px]"
        onChange={(e) => setText(e.target.value)}
        onBlur={() => commit(text)}
        onKeyDown={(e) => {
          if (e.key === 'Enter') commit(text)
        }}
      />
    </div>
  )
}

/** Binding box from the design reference (.bind-drop): shows the path, accepts a dragged field, and offers a list to choose from. */
export function BindingPicker({
  label,
  value,
  options,
  onChange,
  invalid,
  disabled,
  placeholder = 'Drop a field here',
  relativeTo,
}: {
  label: string
  value: string
  options: SchemaField[]
  onChange: (path: string) => void
  invalid?: boolean
  disabled?: boolean
  placeholder?: string
  /** For table columns: dragged absolute paths under this array become row-relative. */
  relativeTo?: string
}) {
  const id = useId()
  const [over, setOver] = useState(false)
  const known = options.some((o) => o.path === value)
  return (
    <div className="flex flex-col gap-1.5">
      <div
        className={cn(
          'flex min-h-[34px] items-center gap-1.5 rounded-[7px] border border-dashed border-line-strong px-2.5 py-1.5 font-mono text-xs text-ink-2',
          value && !invalid && 'border-solid border-transparent bg-cyan-soft text-cyan-strong',
          value && invalid && 'border-solid border-transparent bg-err-soft text-err',
          over && 'border-dashed border-magenta bg-magenta-soft',
        )}
        onDragOver={(e) => {
          if (disabled || !hasPayload(e)) return
          e.preventDefault()
          setOver(true)
        }}
        onDragLeave={() => setOver(false)}
        onDrop={(e) => {
          setOver(false)
          const p = getPayload(e)
          if (!p || p.kind !== 'field' || disabled) return
          e.preventDefault()
          let path = p.path
          if (relativeTo) {
            if (!path.startsWith(`${relativeTo}.`)) return
            path = path.slice(relativeTo.length + 1)
          }
          onChange(path)
        }}
      >
        {value ? (
          <>
            <Braces className="size-3.5 flex-none" aria-hidden="true" />
            <span className="min-w-0 flex-1 truncate">{value}</span>
            {invalid && <span className="font-sans text-[11px]">unmapped</span>}
            {!disabled && (
              <button type="button" aria-label={`Clear ${label}`} className="rounded p-0.5 hover:bg-black/5" onClick={() => onChange('')}>
                <X className="size-3.5" />
              </button>
            )}
          </>
        ) : (
          <span className="text-ink-3">{placeholder}</span>
        )}
      </div>
      <Select id={id} aria-label={label} value={known ? value : ''} disabled={disabled || options.length === 0} onChange={(e) => onChange(e.target.value)}>
        <option value="">{options.length === 0 ? 'No fields in the data model' : 'Choose a field…'}</option>
        {options.map((o) => (
          <option key={o.path} value={o.path}>
            {o.path} ({o.kind})
          </option>
        ))}
      </Select>
    </div>
  )
}

function IssueList({ issues }: { issues: DesignIssue[] }) {
  if (issues.length === 0) return null
  return (
    <ul className="mx-3.5 mt-3 flex flex-col gap-1" aria-label="Problems with this element">
      {issues.map((i, n) => (
        <li key={n} className={cn('rounded-md px-2.5 py-1.5 text-[12.5px]', i.severity === 'error' ? 'bg-err-soft text-err' : 'bg-warn-soft text-warn')}>
          {i.message}
        </li>
      ))}
    </ul>
  )
}

/* ---------- panels ---------- */

function TemplateSettings(props: PropertiesProps) {
  const { draft, readOnly, edit } = props
  const page = draft.pageSettings
  const setPage = (fn: (p: PageSettings) => PageSettings) => edit((d) => ({ ...d, pageSettings: fn(d.pageSettings) }))
  const margins = ['top', 'right', 'bottom', 'left'] as const
  return (
    <>
      <Section title="Template settings" icon={Settings2}>
        <div className="grid grid-cols-2 gap-2">
          <Field label="Name" className="col-span-2">
            <Input value={props.templateName} readOnly aria-readonly className="bg-surface-2" />
          </Field>
          <Field label="Key">
            <Input value={props.templateKey} readOnly aria-readonly className="bg-surface-2 font-mono" />
          </Field>
          <Field label="Page" htmlFor="page-orientation">
            <Select
              id="page-orientation"
              value={page.orientation}
              disabled={readOnly}
              onChange={(e) => setPage((p) => ({ ...p, orientation: e.target.value as PageSettings['orientation'] }))}
            >
              <option value="portrait">A4 portrait</option>
              <option value="landscape">A4 landscape</option>
            </Select>
          </Field>
          {margins.map((m) => (
            <Field key={m} label={`Margin ${m} (mm)`} htmlFor={`margin-${m}`}>
              <NumberInput
                id={`margin-${m}`}
                label={`Margin ${m}`}
                value={page.marginsMm[m]}
                min={0}
                max={50}
                disabled={readOnly}
                onCommit={(v) => setPage((p) => ({ ...p, marginsMm: { ...p.marginsMm, [m]: v ?? 0 } }))}
              />
            </Field>
          ))}
        </div>
      </Section>
      <BandSettings {...props} region="header" />
      <BandSettings {...props} region="footer" />
      <Section title="Keyboard">
        <dl className="grid grid-cols-[auto_1fr] items-center gap-x-3 gap-y-1.5 text-[12.5px] text-ink-2">
          <dt><Kbd>Tab</Kbd></dt><dd>Move between elements</dd>
          <dt><Kbd>↑</Kbd> <Kbd>↓</Kbd></dt><dd>Select in the element list</dd>
          <dt><Kbd>Arrows</Kbd></dt><dd>Move a header/footer element 1 mm (<Kbd>Shift</Kbd> 5 mm)</dd>
          <dt><Kbd>Alt</Kbd>+<Kbd>↑↓</Kbd></dt><dd>Move a body block up or down</dd>
          <dt><Kbd>Del</Kbd></dt><dd>Delete the element</dd>
          <dt><Kbd>Ctrl</Kbd>+<Kbd>D</Kbd></dt><dd>Duplicate</dd>
          <dt><Kbd>Ctrl</Kbd>+<Kbd>Z</Kbd></dt><dd>Undo (<Kbd>Ctrl</Kbd>+<Kbd>Y</Kbd> redo)</dd>
          <dt><Kbd>Ctrl</Kbd>+<Kbd>S</Kbd></dt><dd>Save draft</dd>
          <dt><Kbd>Esc</Kbd></dt><dd>Clear the selection</dd>
        </dl>
      </Section>
    </>
  )
}

function BandSettings(props: PropertiesProps & { region: 'header' | 'footer' }) {
  const { region, draft, readOnly, editLayout } = props
  const band = draft.layout[region]
  return (
    <Section title={`${REGION_LABELS[region]} band`}>
      {band ? (
        <>
        <div className="flex items-end gap-2">
          <Field label="Height (mm)" htmlFor={`${region}-height`} className="flex-1" hint={band.showOn && band.showOn !== 'all' ? 'The space is kept on every page.' : 'Repeats on every page.'}>
            <NumberInput
              id={`${region}-height`}
              label={`${REGION_LABELS[region]} height`}
              value={band.heightMm}
              min={0}
              max={MAX_REGION_HEIGHT_MM}
              disabled={readOnly}
              onCommit={(v) => editLayout((l) => setBandHeight(l, region, v ?? 0))}
            />
          </Field>
          {!readOnly && (
            <Button variant="ghost" size="sm" className="mb-6 text-err" onClick={() => props.onRemoveBand(region)}>
              Remove
            </Button>
          )}
        </div>
        <Field
          label="Show on"
          htmlFor={`${region}-show-on`}
          className="mt-3"
          hint="Which pages of the PDF and Word file get this band. The designer and HTML preview show it once; Preview (PDF) shows the real pages."
        >
          <Select id={`${region}-show-on`} value={asPageVisibility(band.showOn)} disabled={readOnly} onChange={(e) => editLayout((l) => setBandShowOn(l, region, e.target.value as PageVisibility))}>
            {PAGE_VISIBILITIES.map((p) => (
              <option key={p.value} value={p.value}>
                {p.label}
              </option>
            ))}
          </Select>
        </Field>
        </>
      ) : (
        <div className="flex items-center gap-2 text-[12.5px] text-ink-3">
          No {region}.
          {!readOnly && (
            <Button size="sm" className="ml-auto" onClick={() => props.onAddBand(region)}>
              <Plus /> Add {region}
            </Button>
          )}
        </div>
      )}
    </Section>
  )
}

function RegionProperties(props: PropertiesProps & { region: Region }) {
  if (props.region === 'body')
    return (
      <Section title="Body">
        <p className="text-[12.5px] text-ink-2">
          Body blocks stack top to bottom across the content width and flow onto further pages. A repeating table breaks between rows and repeats its headings.
        </p>
        <p className="mt-2 text-[12.5px] text-ink-3">Reorder blocks by dragging them, or with Alt+↑/↓.</p>
      </Section>
    )
  return <BandSettings {...props} region={props.region} />
}

function ElementProperties(props: PropertiesProps & { element: LayoutElement; region: Region; index: number }) {
  const { element: e, region, readOnly, editLayout, issues, fields, draft } = props
  const Icon = TYPE_ICONS[e.type]
  const mine = issues.filter((i) => i.elementId === e.id)
  const has = (field: string) => mine.some((i) => i.field === field && i.severity === 'error')
  const k = (name: string) => `${e.id}:${name}`
  const setProps = (patch: Record<string, unknown>, key?: string) => editLayout((l) => updateProps(l, e.id, patch), { key })
  const setStyle = (patch: Record<string, unknown>, key?: string) => editLayout((l) => updateStyle(l, e.id, patch), { key })
  const count = region === 'body' ? (draft.layout.body?.blocks.length ?? 0) : (draft.layout[region]?.elements.length ?? 0)

  return (
    <>
      <div className="flex items-center gap-2 border-b border-line px-3.5 py-3">
        <Icon className="size-4 text-ink-2" strokeWidth={1.75} aria-hidden="true" />
        <h3 className="text-[13px] font-semibold">{TYPE_LABELS[e.type]}</h3>
        {!draft.layout.email && <span className="ml-auto text-xs text-ink-3">in {REGION_LABELS[region].toLowerCase()}</span>}
      </div>
      <IssueList issues={mine} />

      <Section title="Placement">
        <div className="grid grid-cols-2 gap-2">
          <IdField element={e} readOnly={readOnly} invalid={has('id')} layout={draft.layout} editLayout={editLayout} />
          {region !== 'body' ? (
            (['xMm', 'yMm', 'widthMm', 'heightMm'] as const).map((f) => (
              <Field key={f} label={{ xMm: 'X (mm)', yMm: 'Y (mm)', widthMm: 'Width (mm)', heightMm: 'Height (mm)' }[f]} htmlFor={k(f)}>
                <NumberInput
                  id={k(f)}
                  label={f}
                  value={(e as PositionedElement)[f]}
                  min={f === 'widthMm' || f === 'heightMm' ? 0.1 : 0}
                  max={420}
                  disabled={readOnly}
                  onCommit={(v) => editLayout((l) => updatePlacement(l, e.id, { [f]: v ?? 0 }))}
                />
              </Field>
            ))
          ) : (
            <Field label="Space before (mm)" htmlFor={k('space')} className="col-span-2">
              <NumberInput
                id={k('space')}
                label="Space before"
                value={(e as { spaceBeforeMm?: number }).spaceBeforeMm}
                min={0}
                max={100}
                optional
                disabled={readOnly}
                onCommit={(v) => editLayout((l) => updatePlacement(l, e.id, { spaceBeforeMm: v }))}
              />
            </Field>
          )}
        </div>
      </Section>

      <ShowWhenEditor
        key={e.id}
        condition={e.showWhen}
        fields={fields}
        readOnly={readOnly}
        invalid={has('showWhen')}
        onChange={(next, key) => editLayout((l) => setShowWhen(l, e.id, next), { key: key && k(key) })}
      />

      {e.type === 'field' && (
        <Section title="Data binding" icon={Link2}>
          <div className="flex flex-col gap-2.5">
            <BindingPicker
              label="Data field"
              value={e.props.binding}
              options={scalarPaths(fields)}
              invalid={has('binding')}
              disabled={readOnly}
              onChange={(binding) => setProps({ binding })}
            />
            <Field label="Label" htmlFor={k('label')} hint="Shown before the value, e.g. Invoice no.">
              <Input id={k('label')} value={e.props.label ?? ''} disabled={readOnly} onChange={(ev) => setProps({ label: ev.target.value || undefined }, k('label'))} />
            </Field>
            <FilterSelect id={k('filter')} value={e.props.filter} disabled={readOnly} onChange={(filter) => setProps({ filter })} />
          </div>
        </Section>
      )}

      {e.type === 'text' && <TextContent element={e} fields={fields} readOnly={readOnly} invalid={has('text')} setProps={setProps} k={k} />}

      {e.type === 'table' && <TableProperties element={e} fields={fields} readOnly={readOnly} has={has} setProps={setProps} k={k} />}

      {e.type === 'grid' && <GridProperties key={e.id} element={e} fields={fields} readOnly={readOnly} has={has} setProps={setProps} k={k} />}

      {(e.type === 'text' || e.type === 'field' || e.type === 'table' || e.type === 'grid') && (
        <TypographySection title={e.type === 'grid' ? 'Typography (all cells)' : undefined} style={e.props.style} email={!!draft.layout.email} readOnly={readOnly} setStyle={setStyle} k={k} />
      )}

      {e.type === 'divider' && (
        <Section title="Line">
          <div className="grid grid-cols-2 gap-2">
            <Field label="Thickness (pt)" htmlFor={k('thick')}>
              <NumberInput id={k('thick')} label="Thickness" value={e.props.thicknessPt} min={0.25} max={6} step={0.25} optional disabled={readOnly} onCommit={(v) => setProps({ thicknessPt: v })} />
            </Field>
            <Field label="Color" className="col-span-2">
              <ColorInput label="Line color" value={e.props.color} placeholder={draft.layout.email ? DEFAULT_RULE : '#1A232C'} disabled={readOnly} onChange={(color) => setProps({ color })} />
            </Field>
          </div>
        </Section>
      )}

      {e.type === 'box' && (
        <Section title="Box">
          <div className="flex flex-col gap-2">
            <Field label="Border color">
              <ColorInput label="Border color" value={e.props.borderColor} placeholder="#C4CDD6" disabled={readOnly} onChange={(borderColor) => setProps({ borderColor })} />
            </Field>
            <Field label="Fill (empty = none)">
              <ColorInput label="Fill color" value={e.props.fill} placeholder="#F8FAFB" disabled={readOnly} onChange={(fill) => setProps({ fill })} />
            </Field>
            <Field label="Corner radius (mm)" htmlFor={k('radius')}>
              <NumberInput id={k('radius')} label="Corner radius" value={e.props.radiusMm} min={0} max={20} optional disabled={readOnly} onCommit={(v) => setProps({ radiusMm: v })} />
            </Field>
          </div>
        </Section>
      )}

      {e.type === 'button' && (
        <Section title="Button">
          <div className="flex flex-col gap-2.5">
            <TokenInput id={k('label')} label="Button text" value={e.props.label} fields={fields} readOnly={readOnly} invalid={has('label')} onChange={(label) => setProps({ label }, k('label'))} />
            <LinkInput id={k('link')} value={e.props.link} fields={fields} readOnly={readOnly} invalid={has('link')} onChange={(link) => setProps({ link }, k('link'))} />
            <Field label="Button color">
              <ColorInput label="Button color" value={e.props.color} placeholder={draft.layout.email?.theme?.accent ?? DEFAULT_ACCENT} disabled={readOnly} onChange={(color) => setProps({ color })} />
            </Field>
            <SideField value={e.props.align} readOnly={readOnly} onChange={(align) => setProps({ align })} />
          </div>
        </Section>
      )}

      {e.type === 'image' && draft.layout.email && (
        <Section title="Size and link">
          <div className="flex flex-col gap-2.5">
            <Field label="Width (pixels)" htmlFor={k('width')} hint={`The message is ${MAX_EMAIL_IMAGE_PX} pixels wide inside its margins.`}>
              <NumberInput id={k('width')} label="Width" value={e.props.widthPx} min={MIN_EMAIL_IMAGE_PX} max={MAX_EMAIL_IMAGE_PX} step={1} disabled={readOnly} onCommit={(v) => setProps({ widthPx: v === undefined ? undefined : Math.round(v) })} />
            </Field>
            <SideField value={e.props.align} readOnly={readOnly} onChange={(align) => setProps({ align })} />
            <LinkInput id={k('link')} label="Link (optional)" value={e.props.link ?? ''} fields={fields} readOnly={readOnly} invalid={has('link')} onChange={(link) => setProps({ link: link || undefined }, k('link'))} />
          </div>
        </Section>
      )}

      {e.type === 'image' && <ImageProperties element={e} email={!!draft.layout.email} altInvalid={has('alt')} readOnly={readOnly} invalid={has('src')} sharedInvalid={has('shared')} setProps={setProps} k={k} />}

      {e.type === 'barcode' && <BarcodeProperties element={e} fields={fields} readOnly={readOnly} has={has} setProps={setProps} k={k} />}

      {e.type === 'signature' && (
        <Section title="Signature">
          <Field label="Caption" htmlFor={k('sig')}>
            <Input id={k('sig')} value={e.props.label ?? ''} placeholder="Authorised signatory" disabled={readOnly} onChange={(ev) => setProps({ label: ev.target.value || undefined }, k('sig'))} />
          </Field>
        </Section>
      )}

      {!readOnly && (
        <div className="flex flex-wrap gap-1.5 px-3.5 py-3.5">
          <Button size="sm" onClick={() => props.onReorder(e.id, -1)} disabled={props.index === 0} aria-label={region === 'body' ? 'Move up' : 'Send backward'}>
            <ArrowUp /> {region === 'body' ? 'Up' : 'Back'}
          </Button>
          <Button size="sm" onClick={() => props.onReorder(e.id, 1)} disabled={props.index === count - 1} aria-label={region === 'body' ? 'Move down' : 'Bring forward'}>
            <ArrowDown /> {region === 'body' ? 'Down' : 'Forward'}
          </Button>
          <Button size="sm" onClick={() => props.onDuplicate(e.id)}>
            <Copy /> Duplicate
          </Button>
          <Button size="sm" variant="ghost" className="text-err" onClick={() => props.onDelete(e.id)}>
            <Trash2 /> Delete
          </Button>
        </div>
      )}
    </>
  )
}

function LinkInput({ label = 'Link', ...props }: { id: string; label?: string; value: string; fields: SchemaField[]; readOnly: boolean; invalid: boolean; onChange: (link: string) => void }) {
  return <TokenInput {...props} label={label} hint="An address starting with https:// (fields only after the server name), or one field alone such as {{payment.url}}." />
}

function SideField({ value, readOnly, onChange }: { value: Align | undefined; readOnly: boolean; onChange: (align: Align | undefined) => void }) {
  return (
    <Field label="Position">
      <Segmented<Align> label="Position" value={value ?? 'left'} onChange={(a) => !readOnly && onChange(a === 'left' ? undefined : a)} options={ALIGN_OPTIONS} />
    </Field>
  )
}

function IdField({ element, readOnly, invalid, layout, editLayout }: { element: LayoutElement; readOnly: boolean; invalid: boolean; layout: Layout; editLayout: PropertiesProps['editLayout'] }) {
  const [text, setText] = useState(element.id)
  const [error, setError] = useState<string>()
  useEffect(() => {
    setText(element.id)
    setError(undefined)
  }, [element.id])
  const commit = () => {
    if (text === element.id) return
    if (!isValidId(text)) return setError('Use 1–64 letters, digits, - or _.')
    if (findElement(layout, text)) return setError('Another element has this name.')
    setError(undefined)
    editLayout((l) => renameElement(l, element.id, text), { select: { kind: 'element', id: text } })
  }
  return (
    <Field label="Name" htmlFor="element-id" className="col-span-2" error={error}>
      <Input
        id="element-id"
        value={text}
        disabled={readOnly}
        aria-invalid={invalid || !!error}
        className="font-mono text-[12.5px]"
        onChange={(e) => setText(e.target.value)}
        onBlur={commit}
        onKeyDown={(e) => {
          if (e.key === 'Enter') commit()
        }}
      />
    </Field>
  )
}

function FilterSelect({ id, value, onChange, disabled, label = 'Format' }: { id: string; value: Filter | undefined; onChange: (f: Filter | undefined) => void; disabled?: boolean; label?: string }) {
  return (
    <Field label={label} htmlFor={id}>
      <Select id={id} value={value ?? ''} disabled={disabled} onChange={(e) => onChange((e.target.value || undefined) as Filter | undefined)}>
        <option value="">As is</option>
        {FILTERS.map((f) => (
          <option key={f} value={f}>
            {FILTER_LABELS[f]}
          </option>
        ))}
      </Select>
    </Field>
  )
}

function TextContent({
  element,
  fields,
  readOnly,
  invalid,
  setProps,
  k,
}: {
  element: Extract<LayoutElement, { type: 'text' }>
  fields: SchemaField[]
  readOnly: boolean
  invalid: boolean
  setProps: (patch: Record<string, unknown>, key?: string) => void
  k: (n: string) => string
}) {
  const [cursor, setCursor] = useState<number | null>(null)
  const text = element.props.text ?? ''
  // Header and footer text (positioned elements) can also show the page number and the page count.
  const inBand = isPositioned(element)
  const insert = (path: string) => {
    if (!path) return
    const at = cursor ?? text.length
    setProps({ text: `${text.slice(0, at)}{{${path}}}${text.slice(at)}` })
  }
  return (
    <Section title="Content">
      <div className="flex flex-col gap-2">
        <Field label="Text" htmlFor={k('text')} hint={inBand ? 'Line breaks are kept. Use {{page}} and {{pages}} for page numbers, or insert data as {{path}}.' : 'Line breaks are kept. Insert data as {{path}} or {{path|money}}.'}>
          <Textarea
            id={k('text')}
            value={text}
            disabled={readOnly}
            aria-invalid={invalid}
            className="min-h-24 font-mono text-[12.5px]"
            onChange={(e) => {
              setCursor(e.target.selectionStart)
              setProps({ text: e.target.value }, k('text'))
            }}
            onSelect={(e) => setCursor((e.target as HTMLTextAreaElement).selectionStart)}
          />
        </Field>
        {!readOnly && (
          <Select aria-label="Insert data field" value="" onChange={(e) => insert(e.target.value)} disabled={scalarPaths(fields).length === 0 && !inBand}>
            <option value="">Insert data field…</option>
            {inBand && (
              <optgroup label="Page numbers">
                <option value="page">Page number</option>
                <option value="pages">Total pages</option>
              </optgroup>
            )}
            {scalarPaths(fields).map((f) => (
              <option key={f.path} value={f.path}>
                {f.path}
              </option>
            ))}
          </Select>
        )}
      </div>
    </Section>
  )
}

function BarcodeProperties({
  element,
  fields,
  readOnly,
  has,
  setProps,
  k,
}: {
  element: Extract<LayoutElement, { type: 'barcode' }>
  fields: SchemaField[]
  readOnly: boolean
  has: (f: string) => boolean
  setProps: (patch: Record<string, unknown>, key?: string) => void
  k: (n: string) => string
}) {
  const { format, value, showText, color, level, widthMm, heightMm } = element.props
  const linear = format !== 'qr'
  const inBody = !isPositioned(element)
  const hint = BARCODE_FORMATS.find((f) => f.value === format)?.hint
  return (
    <Section title="Barcode">
      <div className="flex flex-col gap-2">
        <Field label="Type" htmlFor={k('format')} hint={hint}>
          <Select id={k('format')} value={format} disabled={readOnly} onChange={(ev) => setProps({ format: ev.target.value as BarcodeFormat })}>
            {BARCODE_FORMATS.map((f) => (
              <option key={f.value} value={f.value}>
                {f.label}
              </option>
            ))}
          </Select>
        </Field>
        <Field
          label="Value"
          htmlFor={k('value')}
          error={has('value') ? 'Enter a value of up to 500 characters; fields are written {{path}}.' : undefined}
          hint="Type text and insert fields as {{path}}, e.g. {{invoice.number}}. A value this type can't carry stops the document, it is never changed."
        >
          <Input
            id={k('value')}
            value={value ?? ''}
            disabled={readOnly}
            aria-invalid={has('value')}
            className="font-mono text-[12.5px]"
            onChange={(ev) => setProps({ value: ev.target.value }, k('value'))}
          />
        </Field>
        {!readOnly && (
          <Select aria-label="Insert data field" value="" onChange={(ev) => ev.target.value && setProps({ value: `${value ?? ''}{{${ev.target.value}}}` })} disabled={scalarPaths(fields).length === 0}>
            <option value="">Insert data field…</option>
            {scalarPaths(fields).map((f) => (
              <option key={f.path} value={f.path}>
                {f.path}
              </option>
            ))}
          </Select>
        )}
        {format === 'qr' && (
          <Field label="Error correction" htmlFor={k('level')} hint="Higher levels survive more damage but make a bigger code.">
            <Select id={k('level')} value={level ?? 'm'} disabled={readOnly} onChange={(ev) => setProps({ level: ev.target.value === 'm' ? undefined : (ev.target.value as QrLevel) })}>
              {QR_LEVELS.map((l) => (
                <option key={l.value} value={l.value}>
                  {l.label}
                </option>
              ))}
            </Select>
          </Field>
        )}
        <label className="flex items-center gap-2 text-[13px]">
          <input
            type="checkbox"
            checked={showText ?? linear}
            disabled={readOnly}
            onChange={(ev) => setProps({ showText: ev.target.checked === linear ? undefined : ev.target.checked })}
          />
          Print the value under the code
        </label>
        <Field label="Color" error={has('color') ? 'Use a hex color like #000000.' : undefined}>
          <ColorInput label="Barcode color" value={color} placeholder="#000000" disabled={readOnly} onChange={(c) => setProps({ color: c })} />
        </Field>
        {inBody && (
          <div className="grid grid-cols-2 gap-2">
            <Field label="Width (mm)" htmlFor={k('bw')} error={has('widthMm') ? '5–200 mm.' : undefined}>
              <NumberInput id={k('bw')} label="Barcode width" value={widthMm} min={5} max={200} optional disabled={readOnly} onCommit={(v) => setProps({ widthMm: v })} />
            </Field>
            <Field label="Height (mm)" htmlFor={k('bh')} error={has('heightMm') ? '5–200 mm.' : undefined}>
              <NumberInput id={k('bh')} label="Barcode height" value={heightMm} min={5} max={200} optional disabled={readOnly} onCommit={(v) => setProps({ heightMm: v })} />
            </Field>
            <p className="col-span-2 text-[11.5px] text-ink-3">Empty = {linear ? '60 × 15 mm' : '28 × 28 mm'}. In a header or footer the code fills the element's box.</p>
          </div>
        )}
      </div>
    </Section>
  )
}

function TableProperties({
  element,
  fields,
  readOnly,
  has,
  setProps,
  k,
}: {
  element: Extract<LayoutElement, { type: 'table' }>
  fields: SchemaField[]
  readOnly: boolean
  has: (f: string) => boolean
  setProps: (patch: Record<string, unknown>, key?: string) => void
  k: (n: string) => string
}) {
  const { binding, columns, emptyText } = element.props
  const rows = binding ? rowFields(fields, binding) : []
  const setColumns = (next: TableColumn[], key?: string) => setProps({ columns: next }, key)
  const setColumn = (i: number, patch: Partial<TableColumn>, key?: string) =>
    setColumns(
      columns.map((c, n) => {
        if (n !== i) return c
        const next: Record<string, unknown> = { ...c }
        for (const [pk, v] of Object.entries(patch)) {
          if (v === undefined) delete next[pk]
          else next[pk] = v
        }
        return next as unknown as TableColumn
      }),
      key,
    )
  const move = (i: number, d: number) => {
    const next = [...columns]
    const [c] = next.splice(i, 1)
    next.splice(i + d, 0, c!)
    setColumns(next)
  }
  const total = columns.reduce((s, c) => s + (c.widthPct ?? 0), 0)

  return (
    <>
      <Section title="Data binding" icon={Link2}>
        <BindingPicker
          label="Repeat over list"
          value={binding}
          options={arrayPaths(fields)}
          invalid={has('binding')}
          disabled={readOnly}
          placeholder="Drop a list here"
          onChange={(b) => setProps({ binding: b })}
        />
        <Field label="Text when the list is empty" htmlFor={k('empty')} className="mt-2.5">
          <Input id={k('empty')} value={emptyText ?? ''} disabled={readOnly} onChange={(e) => setProps({ emptyText: e.target.value || undefined }, k('empty'))} />
        </Field>
      </Section>
      <Section title={`Columns (${columns.length})`} note={total > 0 ? `${total}% set` : undefined}>
        {has('columns') && <p className="mb-2 text-xs text-err">Fix the column problems listed above.</p>}
        <ol className="flex flex-col gap-2.5">
          {columns.map((c, i) => (
            <li key={i} className="rounded-lg border border-line bg-surface-2 p-2.5" aria-label={`Column ${i + 1}`}>
              <div className="mb-2 flex items-center gap-1">
                <span className="text-xs font-semibold text-ink-2">Column {i + 1}</span>
                {!readOnly && (
                  <span className="ml-auto flex">
                    <Button variant="ghost" size="sm" className="px-1.5" aria-label={`Move column ${i + 1} left`} disabled={i === 0} onClick={() => move(i, -1)}>
                      <ArrowUp />
                    </Button>
                    <Button variant="ghost" size="sm" className="px-1.5" aria-label={`Move column ${i + 1} right`} disabled={i === columns.length - 1} onClick={() => move(i, 1)}>
                      <ArrowDown />
                    </Button>
                    <Button variant="ghost" size="sm" className="px-1.5 text-err" aria-label={`Remove column ${i + 1}`} disabled={columns.length === 1} onClick={() => setColumns(columns.filter((_, n) => n !== i))}>
                      <Trash2 />
                    </Button>
                  </span>
                )}
              </div>
              <div className="grid grid-cols-2 gap-2">
                <Field label="Heading" htmlFor={k(`col${i}h`)} className="col-span-2">
                  <Input id={k(`col${i}h`)} value={c.header} disabled={readOnly} onChange={(e) => setColumn(i, { header: e.target.value }, k(`col${i}h`))} />
                </Field>
                <div className="col-span-2">
                  <BindingPicker
                    label={`Column ${i + 1} field`}
                    value={c.binding}
                    options={rows}
                    relativeTo={binding}
                    disabled={readOnly || !binding}
                    invalid={!!c.binding && !rows.some((r) => r.path === c.binding)}
                    placeholder={binding ? 'Drop a row field here' : 'Choose the list first'}
                    onChange={(b) => setColumn(i, { binding: b })}
                  />
                </div>
                <FilterSelect id={k(`col${i}f`)} value={c.filter} disabled={readOnly} onChange={(filter) => setColumn(i, { filter })} />
                <Field label="Width (%)" htmlFor={k(`col${i}w`)}>
                  <NumberInput id={k(`col${i}w`)} label="Width" value={c.widthPct} min={1} max={100} step={1} optional disabled={readOnly} onCommit={(v) => setColumn(i, { widthPct: v })} />
                </Field>
                <div className="col-span-2">
                  <Segmented<Align>
                    label={`Column ${i + 1} alignment`}
                    value={c.align ?? 'left'}
                    onChange={(a) => !readOnly && setColumn(i, { align: a === 'left' ? undefined : a })}
                    options={ALIGN_OPTIONS}
                  />
                </div>
              </div>
            </li>
          ))}
        </ol>
        {!readOnly && (
          <Button size="sm" className="mt-2.5 w-full" onClick={() => setColumns([...columns, { header: 'Column', binding: '' }])}>
            <Plus /> Add column
          </Button>
        )}
      </Section>
    </>
  )
}

/** Editor of a fixed table (ADR 0037): columns and borders, then one selected cell at a time. */
function GridProperties({
  element,
  fields,
  readOnly,
  has,
  setProps,
  k,
}: {
  element: Extract<LayoutElement, { type: 'grid' }>
  fields: SchemaField[]
  readOnly: boolean
  has: (f: string) => boolean
  setProps: (patch: Record<string, unknown>, key?: string) => void
  k: (n: string) => string
}) {
  const p = element.props
  const [at, setAt] = useState({ row: 0, cell: 0 })
  const [cursor, setCursor] = useState<number | null>(null)
  const row = Math.min(at.row, p.rows.length - 1)
  const cellIndex = Math.min(at.cell, (p.rows[row]?.cells.length ?? 1) - 1)
  const cell = p.rows[row]?.cells[cellIndex]
  const apply = (next: GridProps, key?: string) =>
    setProps({ columns: next.columns, rows: next.rows }, key)
  const setCell = (patch: Partial<Record<keyof GridCell, unknown>>, key?: string) => apply(gridSetCell(p, row, cellIndex, patch), key)
  const setCellStyle = (patch: Partial<TextStyle>) => {
    const style: Record<string, unknown> = { ...(cell?.style ?? {}) }
    for (const [sk, v] of Object.entries(patch)) {
      if (v === undefined) delete style[sk]
      else style[sk] = v
    }
    setCell({ style: Object.keys(style).length ? style : undefined })
  }
  const insert = (path: string) => {
    if (!path || !cell) return
    const at = cursor ?? cell.text.length
    setCell({ text: `${cell.text.slice(0, at)}{{${path}}}${cell.text.slice(at)}` })
  }
  const column = cell ? columnOfCell(p.rows[row]!, cellIndex) : 0
  const total = p.columns.reduce((s, c) => s + (c.widthPct ?? 0), 0)
  const effective = { ...p.style, ...cell?.style }

  return (
    <>
      <Section title={`Columns (${p.columns.length})`} note={total > 0 ? `${total}% set` : undefined}>
        {has('columns') && <p className="mb-2 text-xs text-err">Fix the column problems listed above.</p>}
        <ol className="grid grid-cols-2 gap-2">
          {p.columns.map((c, i) => (
            <li key={i} aria-label={`Column ${i + 1}`} className="flex items-end gap-1">
              <Field label={`Column ${i + 1} width (%)`} htmlFor={k(`gcol${i}`)} className="min-w-0 flex-1">
                <NumberInput
                  id={k(`gcol${i}`)}
                  label={`Column ${i + 1} width`}
                  value={c.widthPct}
                  min={1}
                  max={100}
                  step={1}
                  optional
                  disabled={readOnly}
                  onCommit={(v) => apply({ ...p, columns: p.columns.map((x, n) => (n === i ? (v === undefined ? {} : { widthPct: v }) : x)) })}
                />
              </Field>
              {!readOnly && (
                <Button variant="ghost" size="sm" className="px-1.5 text-err" aria-label={`Remove column ${i + 1}`} disabled={p.columns.length === 1} onClick={() => apply(gridRemoveColumn(p, i))}>
                  <Trash2 />
                </Button>
              )}
            </li>
          ))}
        </ol>
        {!readOnly && (
          <Button size="sm" className="mt-2.5 w-full" disabled={p.columns.length >= MAX_GRID_COLUMNS} onClick={() => apply(gridInsertColumn(p, p.columns.length))}>
            <Plus /> Add column
          </Button>
        )}
        <div className="mt-3 grid grid-cols-2 gap-2">
          <Field label="Borders" htmlFor={k('gborders')}>
            <Select id={k('gborders')} value={p.borders ?? 'all'} disabled={readOnly} onChange={(e) => setProps({ borders: e.target.value === 'all' ? undefined : (e.target.value as GridBorders) })}>
              <option value="all">All lines</option>
              <option value="rows">Between rows</option>
              <option value="none">None</option>
            </Select>
          </Field>
          <Field label="Border color" className="col-span-2">
            <ColorInput label="Border color" value={p.borderColor} placeholder={DEFAULT_GRID_BORDER_COLOR} disabled={readOnly} onChange={(borderColor) => setProps({ borderColor })} />
          </Field>
        </div>
      </Section>

      <Section title={`Cells (${p.rows.length} rows)`}>
        {has('rows') && <p className="mb-2 text-xs text-err">Fix the cell problems listed above.</p>}
        <p className="mb-1.5 text-xs text-ink-3">Choose a cell to edit it.</p>
        <table className="mb-3 w-full table-fixed border-collapse text-[11px]" aria-label="Cells">
          <tbody>
            {p.rows.map((r, ri) => (
              <tr key={ri}>
                {r.cells.map((c, ci) => (
                  <td key={ci} colSpan={c.span && c.span > 1 ? c.span : undefined} className="p-0">
                    <button
                      type="button"
                      aria-label={`Row ${ri + 1}, cell ${ci + 1}`}
                      aria-pressed={ri === row && ci === cellIndex}
                      onClick={() => setAt({ row: ri, cell: ci })}
                      className={cn(
                        'block h-6 w-full truncate border px-1 text-left',
                        ri === row && ci === cellIndex ? 'border-cyan bg-cyan-soft text-cyan-strong' : 'border-line hover:bg-surface-2',
                      )}
                      style={c.fill && !(ri === row && ci === cellIndex) ? { background: c.fill, color: c.style?.color } : undefined}
                    >
                      {c.text || ' '}
                    </button>
                  </td>
                ))}
              </tr>
            ))}
          </tbody>
        </table>

        {cell && (
          <div className="flex flex-col gap-2 rounded-lg border border-line bg-surface-2 p-2.5" aria-label="Selected cell">
            <div className="text-xs font-semibold text-ink-2">
              Row {row + 1}, column {column + 1}
              {(cell.span ?? 1) > 1 ? `–${column + (cell.span ?? 1)}` : ''}
            </div>
            <Field label="Text" htmlFor={k('gtext')} hint="Line breaks are kept. Insert data as {{path}}.">
              <Textarea
                id={k('gtext')}
                value={cell.text}
                disabled={readOnly}
                className="min-h-16 font-mono text-[12.5px]"
                onChange={(e) => {
                  setCursor(e.target.selectionStart)
                  setCell({ text: e.target.value }, k(`gtext${row}-${cellIndex}`))
                }}
                onSelect={(e) => setCursor((e.target as HTMLTextAreaElement).selectionStart)}
              />
            </Field>
            {!readOnly && (
              <Select aria-label="Insert data field into the cell" value="" onChange={(e) => insert(e.target.value)} disabled={scalarPaths(fields).length === 0}>
                <option value="">Insert data field…</option>
                {scalarPaths(fields).map((f) => (
                  <option key={f.path} value={f.path}>
                    {f.path}
                  </option>
                ))}
              </Select>
            )}
            <div className="flex flex-wrap items-center gap-2">
              <ToggleButton label="Bold cell" pressed={!!effective.bold} disabled={readOnly} onChange={(v) => setCellStyle({ bold: v === !!p.style?.bold ? undefined : v })}>
                <Bold />
              </ToggleButton>
              <ToggleButton label="Italic cell" pressed={!!effective.italic} disabled={readOnly} onChange={(v) => setCellStyle({ italic: v === !!p.style?.italic ? undefined : v })}>
                <Italic />
              </ToggleButton>
              <Segmented<Align>
                label="Cell alignment"
                value={effective.align ?? 'left'}
                onChange={(a) => !readOnly && setCellStyle({ align: a === (p.style?.align ?? 'left') ? undefined : a })}
                options={ALIGN_OPTIONS}
              />
            </div>
            <Field label="Text color (empty = table's)">
              <ColorInput label="Cell text color" value={cell.style?.color} placeholder={p.style?.color ?? '#1A232C'} disabled={readOnly} onChange={(color) => setCellStyle({ color })} />
            </Field>
            <Field label="Shading (empty = none)">
              <ColorInput label="Cell shading" value={cell.fill} placeholder="#F2F4F6" disabled={readOnly} onChange={(fill) => setCell({ fill })} />
            </Field>
            {!readOnly && (
              <div className="flex flex-wrap gap-1.5">
                <Button size="sm" disabled={cellIndex >= (p.rows[row]?.cells.length ?? 0) - 1} onClick={() => apply(gridMergeRight(p, row, cellIndex))}>
                  <TableCellsMerge /> Merge right
                </Button>
                <Button size="sm" disabled={(cell.span ?? 1) <= 1} onClick={() => apply(gridSplitCell(p, row, cellIndex))}>
                  <TableCellsSplit /> Split
                </Button>
                <Button size="sm" disabled={p.rows.length >= MAX_GRID_ROWS} onClick={() => apply(gridInsertRow(p, row))}>
                  <BetweenHorizontalStart /> Row above
                </Button>
                <Button size="sm" disabled={p.rows.length >= MAX_GRID_ROWS} onClick={() => { apply(gridInsertRow(p, row + 1)); setAt({ row: row + 1, cell: 0 }) }}>
                  <Plus /> Row below
                </Button>
                <Button size="sm" variant="ghost" className="text-err" disabled={p.rows.length <= 1} onClick={() => apply(gridRemoveRow(p, row))}>
                  <Trash2 /> Remove row
                </Button>
              </div>
            )}
          </div>
        )}
      </Section>
    </>
  )
}

const ALIGN_OPTIONS = [
  { value: 'left' as const, label: 'Align left', icon: <AlignLeft /> },
  { value: 'center' as const, label: 'Align center', icon: <AlignCenter /> },
  { value: 'right' as const, label: 'Align right', icon: <AlignRight /> },
]

function TypographySection({
  title = 'Typography',
  style,
  email,
  readOnly,
  setStyle,
  k,
}: {
  title?: string
  style: TextStyle | undefined
  /** In an email (ADR 0079) text without its own font has the email's font. */
  email: boolean
  readOnly: boolean
  setStyle: (patch: Record<string, unknown>, key?: string) => void
  k: (n: string) => string
}) {
  return (
    <Section title={title}>
      <div className="grid grid-cols-2 gap-2">
        <Field label="Size (pt)" htmlFor={k('size')}>
          <NumberInput id={k('size')} label="Font size" value={style?.fontSizePt} min={5} max={48} step={0.5} optional disabled={readOnly} onCommit={(v) => setStyle({ fontSizePt: v })} />
        </Field>
        <Field label="Font" htmlFor={k('font')}>
          <Select
            id={k('font')}
            value={style?.font ?? (email ? '' : 'sans')}
            disabled={readOnly}
            onChange={(e) => setStyle({ font: e.target.value === (email ? '' : 'sans') ? undefined : e.target.value })}
          >
            {email && <option value="">The email's font</option>}
            <option value="sans">Sans</option>
            <option value="serif">Serif</option>
            <option value="mono">Mono</option>
          </Select>
        </Field>
        <div className="col-span-2 flex flex-wrap items-center gap-2">
          <ToggleButton label="Bold" pressed={!!style?.bold} disabled={readOnly} onChange={(v) => setStyle({ bold: v || undefined })}>
            <Bold />
          </ToggleButton>
          <ToggleButton label="Italic" pressed={!!style?.italic} disabled={readOnly} onChange={(v) => setStyle({ italic: v || undefined })}>
            <Italic />
          </ToggleButton>
          <Segmented<Align>
            label="Alignment"
            value={style?.align ?? 'left'}
            onChange={(a) => !readOnly && setStyle({ align: a === 'left' ? undefined : a })}
            options={ALIGN_OPTIONS}
          />
        </div>
        <Field label="Color" className="col-span-2">
          <ColorInput label="Text color" value={style?.color} placeholder={email ? DEFAULT_TEXT : '#1A232C'} disabled={readOnly} onChange={(color) => setStyle({ color })} />
        </Field>
      </div>
    </Section>
  )
}

function ToggleButton({ label, pressed, onChange, disabled, children }: { label: string; pressed: boolean; onChange: (v: boolean) => void; disabled?: boolean; children: ReactNode }) {
  return (
    <button
      type="button"
      aria-label={label}
      title={label}
      aria-pressed={pressed}
      disabled={disabled}
      onClick={() => onChange(!pressed)}
      className={cn(
        'grid size-[30px] place-items-center rounded-md border border-line-strong text-ink-2 [&_svg]:size-4',
        pressed ? 'border-cyan bg-cyan-soft text-cyan-strong' : 'bg-surface hover:bg-surface-2',
      )}
    >
      {children}
    </button>
  )
}

function ImageProperties({
  element,
  email,
  altInvalid,
  readOnly,
  invalid,
  sharedInvalid,
  setProps,
  k,
}: {
  element: Extract<LayoutElement, { type: 'image' }>
  /** An email's picture (ADR 0079) needs a description and has no fit: its width is set and its height follows. */
  email: boolean
  altInvalid: boolean
  readOnly: boolean
  invalid: boolean
  sharedInvalid: boolean
  setProps: (patch: Record<string, unknown>, key?: string) => void
  k: (n: string) => string
}) {
  const [error, setError] = useState<string>()
  const isShared = element.props.shared !== undefined
  // Shared images (ADR 0050): the administrators' list, loaded when this panel opens.
  const [shared, setShared] = useState<SharedImageSummaryDto[] | 'error'>()
  useEffect(() => {
    const controller = new AbortController()
    sharedImagesApi.list(controller.signal).then(setShared, (e: unknown) => {
      if (!(e instanceof DOMException && e.name === 'AbortError')) setShared('error')
    })
    return () => controller.abort()
  }, [])
  const choices = Array.isArray(shared) ? shared : []
  const unknownKey = isShared && Array.isArray(shared) && element.props.shared && !choices.some((s) => s.key === element.props.shared)
  const onFile = (file: File) => {
    if (file.type !== 'image/png' && file.type !== 'image/jpeg') return setError('Choose a PNG or JPEG file.')
    if (file.size > 500 * 1024) return setError('The image is larger than 500 KB.')
    const reader = new FileReader()
    reader.onload = () => {
      setError(undefined)
      setProps({ src: String(reader.result) })
    }
    reader.onerror = () => setError('Could not read the file.')
    reader.readAsDataURL(file)
  }
  return (
    <Section title="Image">
      <div className="flex flex-col gap-2">
        <Field label="Picture" htmlFor={k('source')}>
          <Select
            id={k('source')}
            value={isShared ? 'shared' : 'upload'}
            disabled={readOnly}
            onChange={(e) =>
              e.target.value === 'shared'
                ? setProps({ src: undefined, shared: choices[0]?.key ?? '' })
                : setProps({ shared: undefined, src: '' })
            }
          >
            <option value="upload">Upload a picture for this template</option>
            <option value="shared">Use a shared image</option>
          </Select>
        </Field>
        {isShared ? (
          <Field
            label="Shared image"
            htmlFor={k('shared')}
            error={
              shared === 'error'
                ? 'Could not load the shared images.'
                : unknownKey
                  ? `There is no shared image '${element.props.shared}'. Publishing will fail until an administrator adds it.`
                  : sharedInvalid || (Array.isArray(shared) && choices.length === 0)
                    ? 'Choose a shared image. Administrators add them in Configuration, Shared images.'
                    : undefined
            }
            hint="Kept by administrators. Publishing keeps the picture of that moment; a new picture reaches this template when it is published again."
          >
            <Select id={k('shared')} value={element.props.shared ?? ''} disabled={readOnly} onChange={(e) => setProps({ shared: e.target.value })}>
              {!choices.some((s) => s.key === element.props.shared) && <option value={element.props.shared ?? ''}>{element.props.shared || 'Choose…'}</option>}
              {choices.map((s) => (
                <option key={s.key} value={s.key}>
                  {s.name} ({s.key})
                </option>
              ))}
            </Select>
          </Field>
        ) : (
          <Field label="File (PNG or JPEG, up to 500 KB)" htmlFor={k('file')} error={error ?? (invalid ? 'Choose a PNG or JPEG image.' : undefined)} hint="Embedded in the template; external links aren't allowed.">
            <Input id={k('file')} type="file" accept="image/png,image/jpeg" disabled={readOnly} onChange={(e) => e.target.files?.[0] && onFile(e.target.files[0])} />
          </Field>
        )}
        <Field label="Alternative text" htmlFor={k('alt')} hint={email ? 'Shown while the picture is hidden, as many mail programs do at first.' : undefined}>
          <Input id={k('alt')} value={element.props.alt ?? ''} disabled={readOnly} aria-invalid={altInvalid} onChange={(e) => setProps({ alt: e.target.value || undefined }, k('alt'))} />
        </Field>
        {!email && <Field label="Fit" htmlFor={k('fit')}>
          <Select id={k('fit')} value={element.props.fit ?? 'contain'} disabled={readOnly} onChange={(e) => setProps({ fit: e.target.value === 'contain' ? undefined : e.target.value })}>
            <option value="contain">Contain (whole image)</option>
            <option value="cover">Cover (fill, may crop)</option>
          </Select>
        </Field>}
      </div>
    </Section>
  )
}
