import { render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

import { aiConnectionsApi } from '@/lib/api/aiConnections'
import { apiConnectionsApi } from '@/lib/api/apiConnections'
import type { MappingSuggestionDto } from '@/lib/api/generated'
import { mappingSuggestionsApi } from '@/lib/api/mappingSuggestions'

import { applySuggestions } from './MapFieldsSettings'
import { parseSourceFields, SuggestMappingsDialog } from './SuggestMappingsDialog'

const dto = (over: Partial<MappingSuggestionDto>): MappingSuggestionDto => ({
  id: 's-1',
  connection: 'model-server',
  model: 'qwen2.5:7b-instruct',
  status: 'Queued',
  code: null,
  message: null,
  suggestions: [],
  dropped: null,
  durationMs: null,
  requestedAt: '2026-12-03T10:00:00Z',
  completedAt: null,
  ...over,
})

describe('parseSourceFields', () => {
  it('reads one path per line, and only the field names of a pasted JSON sample', () => {
    expect(parseSourceFields(' inv_no \n\ncust.nm\ninv_no\nnot a path')).toEqual({ fields: ['inv_no', 'cust.nm'], invalid: ['not a path'] })
    const { fields } = parseSourceFields('{ "inv_no": "INV-1", "cust": { "nm": "Andreas Georgiou" }, "amt": 12.5 }')
    expect(fields).toEqual(['inv_no', 'cust.nm', 'amt'])
    expect(JSON.stringify(fields)).not.toContain('Georgiou') // values never leave the browser
  })

  it('reads the item fields of a list from the record, the list itself or one item', () => {
    for (const sample of ['{ "id": 1, "rows": [ { "nm": "A", "amt": 1 } ] }', '[ { "nm": "A", "amt": 1 } ]', '{ "nm": "A", "amt": 1 }']) {
      expect(parseSourceFields(sample, 'rows')).toEqual({ fields: ['nm', 'amt'], invalid: [] })
    }
  })
})

describe('applySuggestions', () => {
  it('fills a started row with no source, adds the rest and leaves complete rows alone', () => {
    const rows = [
      { from: 'x', to: 'invoice.number', transform: 'as-is' },
      { from: '', to: 'customer.name', transform: 'as-is' },
    ]
    expect(
      applySuggestions(rows, [
        { from: 'cust.nm', to: 'customer.name', transform: 'trim' },
        { from: 'amt', to: 'invoice.total', transform: 'number' },
      ]),
    ).toEqual([
      { from: 'x', to: 'invoice.number', transform: 'as-is' },
      { from: 'cust.nm', to: 'customer.name', transform: 'trim' },
      { from: 'amt', to: 'invoice.total', transform: 'number' },
    ])
    expect(rows[1]?.from).toBe('') // the input is not changed
  })
})

describe('SuggestMappingsDialog', () => {
  beforeEach(() => {
    localStorage.clear()
    vi.spyOn(aiConnectionsApi, 'listOptions').mockResolvedValue([])
    vi.spyOn(apiConnectionsApi, 'listOptions').mockResolvedValue([{ key: 'model-server', name: 'Model server', host: 'ai.bank.internal', allowsSending: false, allowsModifying: false, allowsReading: false }])
  })
  afterEach(() => vi.restoreAllMocks())

  const renderDialog = (onAccept = vi.fn()) => {
    render(
      <SuggestMappingsDialog
        open
        onOpenChange={vi.fn()}
        sourceFields={['inv_no', 'cust.nm']}
        targetFields={['invoice.number', 'customer.name']}
        transformLabels={{ 'as-is': 'As is', trim: 'Trim' }}
        onAccept={onAccept}
        pollMs={0}
      />,
    )
    return onAccept
  }

  it('sends the names, polls until the Worker answers, and adds only the ticked suggestions', async () => {
    const request = vi.spyOn(mappingSuggestionsApi, 'request').mockResolvedValue(dto({}))
    vi.spyOn(mappingSuggestionsApi, 'get')
      .mockResolvedValueOnce(dto({ status: 'Running' }))
      .mockResolvedValueOnce(
        dto({
          status: 'Succeeded',
          dropped: 1,
          suggestions: [
            { from: 'inv_no', to: 'invoice.number', transform: 'trim' },
            { from: 'cust.nm', to: 'customer.name', transform: 'as-is' },
          ],
        }),
      )
    const onAccept = renderDialog()
    const user = userEvent.setup()

    expect(screen.getByLabelText('Source fields')).toHaveValue('inv_no\ncust.nm')
    await screen.findByRole('option', { name: 'Model server (ai.bank.internal), older setup' })
    expect(screen.getByRole('button', { name: /Suggest/ })).toBeDisabled() // no connection or model yet
    await user.selectOptions(screen.getByLabelText('AI connection'), 'model-server')
    await user.type(screen.getByLabelText('Model'), 'qwen2.5:7b-instruct')
    await user.click(screen.getByRole('button', { name: /Suggest/ }))

    expect(request).toHaveBeenCalledWith({
      connection: 'model-server',
      model: 'qwen2.5:7b-instruct',
      sourceFields: ['inv_no', 'cust.nm'],
      targetFields: ['invoice.number', 'customer.name'],
      target: 'map-fields',
    })
    const list = await screen.findByRole('list', { name: 'Suggested mappings' })
    expect(list).toHaveTextContent('inv_no')
    expect(list).toHaveTextContent('Trim')
    expect(screen.getByText(/set aside 1 suggestion/)).toBeInTheDocument()

    await user.click(screen.getAllByRole('checkbox')[1]!)
    await user.click(screen.getByRole('button', { name: 'Add 1 mapping' }))
    expect(onAccept).toHaveBeenCalledWith([{ from: 'inv_no', to: 'invoice.number', transform: 'trim' }], ['invoice.number', 'customer.name'])
    expect(JSON.parse(localStorage.getItem('verso.suggestMappings') ?? '{}')).toEqual({ connection: 'model-server', model: 'qwen2.5:7b-instruct' })
  })

  it("shows Verso's message when the model call failed, and keeps the form", async () => {
    localStorage.setItem('verso.suggestMappings', JSON.stringify({ connection: 'model-server', model: 'llama3' }))
    vi.spyOn(mappingSuggestionsApi, 'request').mockResolvedValue(
      dto({ status: 'Failed', code: 'ai.bad_answer', message: 'The model did not answer with the JSON object the step asked for.' }),
    )
    const onAccept = renderDialog()
    const user = userEvent.setup()

    await screen.findByRole('option', { name: 'Model server (ai.bank.internal), older setup' })
    expect(screen.getByLabelText('Model')).toHaveValue('llama3') // remembered
    await user.click(screen.getByRole('button', { name: /Suggest/ }))

    expect(await screen.findByRole('alert')).toHaveTextContent('did not answer with the JSON object')
    expect(screen.getByLabelText('Source fields')).toBeInTheDocument()
    expect(onAccept).not.toHaveBeenCalled()
  })

  it('refuses lines that are not field paths before anything is sent', async () => {
    localStorage.setItem('verso.suggestMappings', JSON.stringify({ connection: 'model-server', model: 'llama3' }))
    const request = vi.spyOn(mappingSuggestionsApi, 'request')
    renderDialog()
    const user = userEvent.setup()

    await screen.findByRole('option', { name: 'Model server (ai.bank.internal), older setup' })
    await user.type(screen.getByLabelText('Source fields'), '\nDROP TABLE x;')
    expect(screen.getByText(/Not a field path: DROP TABLE x;/)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /Suggest/ })).toBeDisabled()
    await waitFor(() => expect(request).not.toHaveBeenCalled())
  })
})
