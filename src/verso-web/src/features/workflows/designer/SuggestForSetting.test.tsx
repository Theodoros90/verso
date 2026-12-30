import { render, screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

import { aiConnectionsApi } from '@/lib/api/aiConnections'
import { apiConnectionsApi } from '@/lib/api/apiConnections'
import { ApiError } from '@/lib/api/client'
import type { MappingSuggestionDto } from '@/lib/api/generated'
import { mappingSuggestionsApi } from '@/lib/api/mappingSuggestions'

import { suggestTargetOf } from '../model/mappingTargets'
import { SuggestForSetting } from './SuggestForSetting'

const answer = (suggestions: { from: string; to: string }[]): MappingSuggestionDto => ({
  id: 's-1', connection: 'model-server', model: 'm-1', status: 'Succeeded', code: null, message: null,
  suggestions: suggestions.map((s) => ({ ...s, transform: 'as-is' })), dropped: 0, durationMs: 5, requestedAt: '2026-12-29T10:00:00Z', completedAt: '2026-12-29T10:00:01Z',
})

describe('SuggestForSetting', () => {
  beforeEach(() => {
    localStorage.setItem('verso.suggestMappings', JSON.stringify({ connection: 'model-server', model: 'm-1' }))
    vi.spyOn(aiConnectionsApi, 'listOptions').mockResolvedValue([])
    vi.spyOn(apiConnectionsApi, 'listOptions').mockResolvedValue([{ key: 'model-server', name: 'Model server', host: 'ai.bank.internal', allowsSending: false, allowsModifying: false, allowsReading: false }])
  })
  afterEach(() => {
    localStorage.clear()
    vi.restoreAllMocks()
  })

  const show = (type: string, config: Record<string, unknown>, sourceFields: string[]) => {
    const onChange = vi.fn()
    render(<SuggestForSetting target={suggestTargetOf(type, config)!} config={config} sourceFields={sourceFields} onChange={onChange} />)
    return onChange
  }
  const open = (user: ReturnType<typeof userEvent.setup>) => user.click(screen.getByRole('button', { name: 'Suggest mappings' }))
  const ask = (user: ReturnType<typeof userEvent.setup>) => user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Suggest' }))

  it('fills the parameters of a write, sending no SQL to the model and ticking nothing itself', async () => {
    const sql = 'INSERT INTO dbo.Invoices (No, Gross) VALUES (@invNo, @gross)'
    const names = vi.spyOn(mappingSuggestionsApi, 'sqlNames').mockResolvedValue({ names: ['invNo', 'gross'] })
    const request = vi.spyOn(mappingSuggestionsApi, 'request').mockResolvedValue(answer([{ from: 'invoice.number', to: 'invNo' }]))
    const onChange = show('write-database', { sql, parameters: 'gross = totals.gross' }, ['invoice.number', 'totals.gross'])
    const user = userEvent.setup()

    await open(user)
    expect(names).toHaveBeenCalledWith({ sql, writes: true })
    await screen.findByRole('dialog')
    await ask(user)
    expect(request).toHaveBeenCalledWith({ connection: 'model-server', model: 'm-1', target: 'parameters', sourceFields: ['invoice.number', 'totals.gross'], targetFields: ['invNo'] })

    const box = await screen.findByRole('checkbox')
    expect(box).not.toBeChecked()
    expect(screen.getByText(/A test run only simulates it/)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Add 0 mappings' })).toBeDisabled()
    await user.click(box)
    await user.click(screen.getByRole('button', { name: 'Add 1 mapping' }))
    expect(onChange).toHaveBeenCalledWith('gross = totals.gross\ninvNo = invoice.number')
  })

  it('asks for a decision about every column, and keeps the order of the headers', async () => {
    const request = vi.spyOn(mappingSuggestionsApi, 'request').mockResolvedValue(answer([{ from: 'amount', to: 'Amount' }]))
    const onChange = show('generate-csv', { list: 'rows', columns: '' }, ['name', 'amount'])
    const user = userEvent.setup()

    await open(user)
    expect(screen.getByLabelText('Fields of each item in rows')).toHaveValue('name\namount')
    await user.click(screen.getByLabelText('Columns to fill'))
    await user.paste('Customer;Amount;Branch\nAndreas Georgiou;10;Nicosia')
    expect(screen.getByText(/Only the first line is used/)).toBeInTheDocument()
    await ask(user)
    expect(request.mock.calls[0]![0].targetFields).toEqual(['Customer', 'Amount', 'Branch'])
    expect(JSON.stringify(request.mock.calls)).not.toContain('Georgiou')

    expect(await screen.findByRole('checkbox', { name: 'Amount: use amount' })).toBeChecked() // this step writes a file only
    expect(screen.getByRole('button', { name: 'Add 1 mapping' })).toBeDisabled()
    await user.selectOptions(screen.getByLabelText('Field for Customer'), 'name')
    await user.selectOptions(screen.getByLabelText('Field for Branch'), 'Leave out (later columns move left)')
    await user.click(screen.getByRole('button', { name: 'Add 2 mappings' }))
    expect(onChange).toHaveBeenCalledWith('Customer = name\nAmount = amount')
  })

  it('leaves the columns of Add rows to Excel for the author to tick', async () => {
    vi.spyOn(mappingSuggestionsApi, 'request').mockResolvedValue(answer([{ from: 'amount', to: 'Amount' }]))
    show('append-excel', { list: 'rows', columns: '' }, ['amount'])
    const user = userEvent.setup()
    await open(user)
    await user.type(screen.getByLabelText('Columns to fill'), 'Amount')
    await ask(user)
    expect(await screen.findByRole('checkbox', { name: 'Amount: use amount' })).not.toBeChecked()
    expect(screen.getByRole('button', { name: 'Add 0 mappings' })).toBeDisabled()
  })

  it("shows the server's reason when the SQL can't be read, and opens nothing", async () => {
    vi.spyOn(mappingSuggestionsApi, 'sqlNames').mockRejectedValue(new ApiError(400, { title: 'Validation failed', status: 400, errors: { sql: ['Only one SELECT is allowed.'] } } as never))
    show('query-database', { sql: 'DROP TABLE x' }, ['a'])
    await open(userEvent.setup())
    expect(await screen.findByRole('alert')).toHaveTextContent('Only one SELECT is allowed.')
    expect(screen.queryByRole('dialog')).toBeNull()
  })

  it('waits for the SQL, the list or the command', () => {
    show('query-database', { sql: '' }, [])
    expect(screen.getByRole('button', { name: 'Suggest mappings' })).toBeDisabled()
    expect(screen.getByText('Type the SQL first.')).toBeInTheDocument()
  })
})
