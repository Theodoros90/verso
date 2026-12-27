import { describe, expect, it } from 'vitest'

import { emailBindings, fromEmailLayout, isEmailLayout, linkProblem, textOn, toApiLayout, withTheme } from './email'
import { DEFAULT_PAGE_SETTINGS, type FlowBlock, type Layout } from './layout'
import { addElement } from './ops'
import { validateDesign } from './validate'

const api = {
  emailSchemaVersion: 1,
  subject: 'Invoice {{invoice.number}}',
  previewText: 'Due {{invoice.dueDate | date}}',
  theme: { accent: '#1A3442', darkMode: false },
  blocks: [{ id: 'b1', type: 'button', props: { label: 'Pay', link: 'https://pay.example.com/{{invoice.number}}' } }] as FlowBlock[],
}
const schema = { type: 'object', properties: { invoice: { type: 'object', properties: { number: { type: 'string' }, dueDate: { type: 'string' } } } } }
const check = (layout: Layout) => validateDesign(layout, DEFAULT_PAGE_SETTINGS, schema).map((i) => i.code)

describe('email layout', () => {
  it('is saved exactly as it was loaded', () => {
    expect(isEmailLayout(api)).toBe(true)
    expect(toApiLayout(fromEmailLayout(api))).toEqual(api)
  })

  it('leaves a page layout alone', () => {
    const page: Layout = { layoutSchemaVersion: 1, body: { blocks: [] } }
    expect(isEmailLayout(page)).toBe(false)
    expect(toApiLayout(page)).toBe(page)
  })

  it('drops a theme value that is cleared', () => {
    expect(withTheme(fromEmailLayout(api), { accent: undefined }).email?.theme).toEqual({ darkMode: false })
  })

  it('finds the fields of the subject and the preview text', () => {
    expect(emailBindings(api).map((b) => [b.field, b.path])).toEqual([
      ['subject', 'invoice.number'],
      ['previewText', 'invoice.dueDate'],
    ])
  })
})

describe('linkProblem', () => {
  it.each(['https://www.example.com/account', 'https://pay.example.com/{{invoice.number}}', 'https://example.com?ref={{a.b}}', 'mailto:help@example.com', '{{formLink.url}}'])('accepts %s', (link) => {
    expect(linkProblem(link)).toBeUndefined()
  })

  it.each(['', 'https://', 'www.example.com', 'javascript:alert(1)', 'https://{{host}}/pay', 'https://bank.example{{x}}/', 'https://user@{{host}}/', '{{a}}{{b}}', 'https://example.com/a b', `https://example.com/${'a'.repeat(500)}`])(
    'refuses %s',
    (link) => {
      expect(linkProblem(link)).toBeTruthy()
    },
  )
})

describe('checking an email', () => {
  it('finds nothing wrong in a good one', () => {
    expect(check(fromEmailLayout(api))).toEqual([])
  })

  it('reports subject, language and unknown fields without naming a block', () => {
    const bad = fromEmailLayout({ ...api, subject: ' ', previewText: '{{invoice.nope}}', theme: { language: 'English!' } })
    expect(check(bad)).toEqual(expect.arrayContaining(['email.subject', 'binding.unmapped', 'email.language']))
  })

  it('needs a description and a width for a picture, and a label and link for a button', () => {
    const bad = fromEmailLayout({
      ...api,
      blocks: [
        { id: 'i', type: 'image', props: { shared: 'logo', widthPx: 600 } },
        { id: 'b', type: 'button', props: { label: '', link: 'https://{{invoice.number}}/' } },
      ] as FlowBlock[],
    })
    expect(check(bad)).toEqual(expect.arrayContaining(['image.alt', 'image.width', 'button.label', 'link.invalid']))
  })
})

it('puts readable text on a button', () => {
  expect(textOn('#1A3442')).toBe('#FFFFFF')
  expect(textOn('#FFE08A')).toBe('#1A2630')
})

it('starts a new block a little below the one above it', () => {
  const layout = fromEmailLayout(api)
  const added = addElement(layout, DEFAULT_PAGE_SETTINGS, 'body', 'divider')
  expect(added.layout.body?.blocks.at(-1)).toMatchObject({ type: 'divider', spaceBeforeMm: 4 })
  const first = addElement(layout, DEFAULT_PAGE_SETTINGS, 'body', 'divider', { index: 0 })
  expect(first.layout.body?.blocks[0]).not.toHaveProperty('spaceBeforeMm')
  const page = addElement({ layoutSchemaVersion: 1, body: { blocks: api.blocks } }, DEFAULT_PAGE_SETTINGS, 'body', 'divider')
  expect(page.layout.body?.blocks.at(-1)).not.toHaveProperty('spaceBeforeMm')
})
