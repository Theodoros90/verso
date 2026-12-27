import type { ComponentProps } from 'react'
import { useEffect, useState } from 'react'

import { Select } from '@/components/ui/form'
import { excelTemplatesApi } from '@/lib/api/excelTemplates'
import type { ExcelTemplateDto } from '@/lib/api/generated'

/**
 * The template of a Generate Excel step (ADR 0078): a dropdown of the active Excel templates, and under it the fields the chosen workbook asks for. A saved
 * key that is missing or deactivated stays selected and is marked, so a workflow doesn't silently change.
 */
export function ExcelTemplateSelect({
  value,
  onChange,
  ...rest
}: Omit<ComponentProps<typeof Select>, 'value' | 'onChange'> & { value: string; onChange: (v: string) => void }) {
  const [templates, setTemplates] = useState<ExcelTemplateDto[] | null>(null)
  const [failed, setFailed] = useState(false)
  useEffect(() => {
    const controller = new AbortController()
    excelTemplatesApi
      .list(controller.signal)
      .then((items) => setTemplates(Array.isArray(items) ? items : []))
      .catch(() => {
        if (controller.signal.aborted) return
        setFailed(true)
        setTemplates([])
      })
    return () => controller.abort()
  }, [])

  const chosen = templates?.find((t) => t.key === value)
  const choices = (templates ?? []).filter((t) => t.isActive || t.key === value)
  const fields = [...new Set(chosen?.sheets.flatMap((s) => s.placeholders) ?? [])]
  return (
    <div className="flex flex-col gap-1">
      <Select {...rest} value={value} onChange={(e) => onChange(e.target.value)}>
        {!value && (
          <option value="">
            {templates === null ? 'Loading…' : choices.length > 0 || failed ? 'Choose a template…' : 'No Excel templates yet. An administrator can add one in Configuration, Excel templates.'}
          </option>
        )}
        {value && !chosen && <option value={value}>{templates === null || failed ? value : `Unknown template (${value})`}</option>}
        {choices.map((t) => (
          <option key={t.key} value={t.key}>
            {t.name}
            {t.isActive ? '' : ', deactivated'}
          </option>
        ))}
      </Select>
      {failed && (
        <p role="alert" className="text-xs text-err">
          The Excel templates could not be loaded.
        </p>
      )}
      {fields.length > 0 && (
        <p className="text-xs text-ink-3">
          Fields it needs: <span className="font-mono break-words">{fields.join(', ')}</span>
        </p>
      )}
    </div>
  )
}
