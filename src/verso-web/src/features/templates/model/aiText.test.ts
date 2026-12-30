import { describe, expect, it } from 'vitest'

import { insertText, markText, sizeProblem, usedFields } from './aiText'
import { DEFAULT_PAGE_SETTINGS, type Layout } from './layout'
import { validateDesign } from './validate'

const FIELDS = ['customer.name', 'invoice.total', 'invoice.dueDate']
/** The problems found, as `tone:text`. */
const found = (text: string, description = '') =>
  markText(text, FIELDS, description).filter((s) => s.tone !== 'plain' && s.tone !== 'field').map((s) => `${s.tone}:${s.text}`)

const page = DEFAULT_PAGE_SETTINGS

describe('markText', () => {
  it('keeps every character, and marks ticked fields', () => {
    const text = 'Dear {{customer.name}}, pay {{ invoice.total | money }} by {{invoice.dueDate|date}}. [X] 5 {'
    expect(markText(text, FIELDS, '').map((s) => s.text).join('')).toBe(text)
    expect(markText(text, FIELDS, '').filter((s) => s.tone === 'field')).toHaveLength(3)
  })

  it('blocks fields that were not ticked, unknown formats and broken fields', () => {
    expect(found('{{customer.iban}}')).toEqual(['block:{{customer.iban}}'])
    expect(found('{{invoice.total|euro}}')).toEqual(['block:{{invoice.total|euro}}'])
    expect(found('Dear {customer.name},')).toEqual(['block:{customer.name}'])
    expect(found('Dear {{customer.name,')).toEqual(['block:{{'])
  })

  it('blocks placeholders', () => {
    expect(found('Regards, [Your Name]')).toEqual(['block:[Your Name]'])
    expect(found('Με εκτίμηση, [Όνομα]')).toEqual(['block:[Όνομα]'])
    expect(found('Signed ____')).toEqual(['block:____'])
    expect(found('Call XXXX')).toEqual(['block:XXXX'])
  })

  it('marks numbers, dates and contact details the author did not type', () => {
    expect(found('Pay within 7 days.')).toEqual(['check:7'])
    expect(found('Pay within seven days.')).toEqual(['check:seven'])
    expect(found('Πληρώστε σε δέκα ημέρες.')).toEqual(['check:δέκα'])
    expect(found('By 10/12/2026, with 8.5% interest.')).toEqual(['check:10/12/2026', 'check:8.5%'])
    expect(found('Call +357 22 123 456.')).toEqual(['check:+357 22 123 456'])
    expect(found('Write to help@bank.example or see www.bank.example/pay.')).toEqual(['check:help@bank.example', 'check:www.bank.example/pay'])
    expect(found('See mybank.com.cy, please.')).toEqual(['check:mybank.com.cy'])
  })

  it('accepts what the author typed, but not a part of it', () => {
    expect(found('Pay within 7 days or call 22123456.', 'They have 7 days. Phone: 22 123456')).toEqual([])
    expect(found('Pay within 7 days.', 'They have 17 days.')).toEqual(['check:7'])
    expect(found('Write to HELP@bank.example.', 'Use help@bank.example')).toEqual([])
    expect(found('Within ten days.', 'often')).toEqual(['check:ten'])
  })

  it('marks HTML and Markdown, and leaves ordinary text alone', () => {
    expect(found('<b>Pay</b> **now**')).toEqual(['check:<b>', 'check:</b>', 'check:**', 'check:**'])
    expect(found('One of our colleagues (in Nicosia) will help. If a < b, e.g. often.')).toEqual([])
  })
})

describe('insertText', () => {
  const pieces = [{ kind: 'heading' as const, text: 'Reminder' }, { kind: 'paragraph' as const, text: 'Dear {{customer.name}}' }]
  const schema = { type: 'object', properties: { customer: { type: 'object', properties: { name: { type: 'string' } } } } }

  it('adds text elements in order after the given place', () => {
    const layout: Layout = { layoutSchemaVersion: 1, body: { blocks: [{ id: 'a', type: 'text', props: { text: 'A' } }, { id: 'b', type: 'text', props: { text: 'B' } }] } }
    const result = insertText(layout, page, pieces, { index: 1 })
    const blocks = result.layout.body!.blocks
    expect(blocks.map((b) => (b.props as { text: string }).text)).toEqual(['A', 'Reminder', 'Dear {{customer.name}}', 'B'])
    expect(blocks[1]).toMatchObject({ id: result.id, type: 'text', spaceBeforeMm: 4, props: { style: { bold: true } } })
    expect(blocks[2]!.props).not.toHaveProperty('style')
    expect(layout.body!.blocks).toHaveLength(2)
    expect(validateDesign(result.layout, DEFAULT_PAGE_SETTINGS, schema)).toEqual([])
  })

  it('changes an email’s subject only when asked', () => {
    const layout: Layout = { layoutSchemaVersion: 1, email: { subject: 'Old', previewText: 'Old preview' }, body: { blocks: [] } }
    expect(insertText(layout, page, pieces).layout.email).toEqual({ subject: 'Old', previewText: 'Old preview' })
    const result = insertText(layout, page, pieces, { subject: 'New' })
    expect(result.layout.email).toEqual({ subject: 'New', previewText: 'Old preview' })
    expect(result.layout.body!.blocks.map((b) => b.spaceBeforeMm)).toEqual([undefined, 4])
  })

  it('knows the limits and the fields used', () => {
    const full: Layout = { layoutSchemaVersion: 1, email: { subject: 's' }, body: { blocks: Array.from({ length: 99 }, (_, i) => ({ id: `b${i}`, type: 'divider' as const, props: {} })) } }
    expect(sizeProblem(full, pieces)).toMatch(/more than 100 blocks/)
    expect(sizeProblem(full, pieces.slice(1))).toBeUndefined()
    expect([...usedFields(['{{a}} {{b|date}}', '{{a}}'])]).toEqual(['a', 'b'])
  })
})
