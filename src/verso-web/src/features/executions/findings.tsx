/** A problem Check data with AI found (ADR 0091): by one of the author's exact rules, or suggested by the model. */
export interface DataFinding {
  field: string
  otherField?: string | null
  kind: string
  source: string
  explanation: string
  /** False when the model named a field the checked data doesn't have. */
  fieldKnown?: boolean
}

const KINDS: Record<string, string> = { missing: 'Missing', invalid: 'Wrong format', inconsistent: 'Inconsistent', implausible: 'Looks wrong' }

/** All findings, those of the exact rules first (the order Verso keeps them in). Rows count from 1 here, as in the review's tables. */
export function FindingList({ label, findings }: { label: string; findings: DataFinding[] }) {
  return (
    <ul aria-label={label} className="m-0 mt-1 flex list-none flex-col gap-1 p-0 text-xs text-ink">
      {findings.map((f, i) => (
        <li key={i}>
          <span className="font-mono">{rowsFromOne(f.field) || 'no field named'}</span>
          {f.otherField && <> and <span className="font-mono">{rowsFromOne(f.otherField)}</span></>}
          {f.fieldKnown === false && <span className="text-ink-3"> (not a field of the data)</span>}: {KINDS[f.kind] ?? f.kind}. {f.explanation}{' '}
          <span className="text-ink-3">{f.source === 'rule' ? 'Exact rule' : 'Suggested by AI: may be wrong'}</span>
        </li>
      ))}
    </ul>
  )
}

/** lines[0].amount → lines row 1 amount, as the review's tables number their rows. */
function rowsFromOne(field: string): string {
  return field.replace(/\[(\d+)\]\.?/g, (_, n: string) => ` row ${Number(n) + 1} `).trim()
}

/** The note for each value of the reviewed group, by the name its box has there: total, lines, lines[0] or lines[0].amount. */
export function findingsByField(findings: DataFinding[], group: string): Map<string, string> {
  const marks = new Map<string, string>()
  const add = (field: string | null | undefined, f: DataFinding) => {
    if (!field?.startsWith(`${group}.`)) return
    const key = field.slice(group.length + 1)
    const note = `${KINDS[f.kind] ?? f.kind}${f.source === 'rule' ? '' : ' (AI, may be wrong)'}`
    const before = marks.get(key)
    if (before === undefined) marks.set(key, note)
    else if (!before.split('; ').includes(note)) marks.set(key, `${before}; ${note}`)
  }
  for (const f of findings) {
    add(f.field, f)
    add(f.otherField, f)
  }
  return marks
}
