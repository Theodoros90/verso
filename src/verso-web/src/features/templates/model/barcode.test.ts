import { describe, expect, it } from 'vitest'

import { bindingsOf } from './bindings'
import { ALLOWED_TYPES, DEFAULT_PAGE_SETTINGS, type Layout } from './layout'
import { addElement, defaultContent } from './ops'
import { validateDesign } from './validate'

const page = DEFAULT_PAGE_SETTINGS
const schema = {
  type: 'object',
  properties: { invoice: { type: 'object', properties: { number: { type: 'string' } } } },
}

const bodyWith = (props: Record<string, unknown>): Layout => ({
  layoutSchemaVersion: 1,
  body: { blocks: [{ id: 'bc', type: 'barcode', props } as never] },
})

describe('barcode element', () => {
  it('is allowed in every region', () => {
    for (const region of ['header', 'body', 'footer'] as const) expect(ALLOWED_TYPES[region]).toContain('barcode')
  })

  it('starts as a Code 128 with the dragged data field as its value', () => {
    expect(defaultContent('barcode', 'invoice.number')).toEqual({
      type: 'barcode',
      props: { format: 'code128', value: '{{invoice.number}}' },
    })
    const { layout } = addElement({ layoutSchemaVersion: 1 }, page, 'header', 'barcode', { at: { xMm: 1, yMm: 1 } })
    expect(layout.header!.elements[0]).toMatchObject({ type: 'barcode', widthMm: 50, heightMm: 15 })
  })

  it('binds every {{token}} in its value as a data path, including {{page}}', () => {
    const element = bodyWith({ format: 'qr', value: 'pay {{invoice.number}} {{page}}' }).body!.blocks[0]!
    expect(bindingsOf(element).map((b) => b.path)).toEqual(['invoice.number', 'page'])
  })

  it('is valid with a value, and reports an unmapped field', () => {
    expect(validateDesign(bodyWith({ format: 'code128', value: '{{invoice.number}}' }), page, schema)).toEqual([])
    const issues = validateDesign(bodyWith({ format: 'code128', value: '{{invoice.nope}}' }), page, schema)
    expect(issues.map((i) => i.code)).toEqual(['binding.unmapped'])
  })

  it.each([
    [{ format: 'qr', value: '' }, 'barcode.value'],
    [{ format: 'pdf417', value: 'x' }, 'barcode.format'],
    [{ format: 'qr', value: 'x'.repeat(501) }, 'barcode.length'],
    [{ format: 'qr', value: '{{1bad}}' }, 'token.malformed'],
    [{ format: 'qr', value: 'x', color: 'red' }, 'color'],
    [{ format: 'qr', value: 'x', level: 'z' }, 'barcode.level'],
    [{ format: 'qr', value: 'x', widthMm: 1 }, 'barcode.size'],
  ])('rejects %j with %s', (props, code) => {
    expect(validateDesign(bodyWith(props), page, { type: 'object' }).map((i) => i.code)).toContain(code)
  })
})
