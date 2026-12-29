import { describe, expect, it } from 'vitest'

import { applyPairs, otherColumns, parseTargetNames, suggestTargetOf, unfilledNames } from './mappingTargets'

describe('parseTargetNames', () => {
  it('reads the header line of a file and never the data rows pasted with it', () => {
    const parsed = parseTargetNames('\uFEFFCustomer;"Name; full";Όνομα;Amount, EUR\r\nC-1;Andreas Georgiou;Α;12,50', 'columns')
    expect(parsed).toEqual({ names: ['Customer', 'Name; full', 'Όνομα', 'Amount, EUR'], problem: undefined, firstLineOnly: true })
    expect(JSON.stringify(parsed)).not.toContain('Georgiou')
  })

  it('reads one name per line, and takes the @ off a parameter', () => {
    expect(parseTargetNames(' @invNo \n\ngross', 'parameters').names).toEqual(['invNo', 'gross'])
    expect(parseTargetNames('First name\nAmount', 'columns')).toMatchObject({ names: ['First name', 'Amount'], firstLineOnly: false })
    expect(parseTargetNames('items[0].id', 'form-fields').problem).toBeUndefined()
  })

  it('refuses names the setting could not hold', () => {
    expect(parseTargetNames('a = b', 'columns').problem).toContain("can't be used")
    expect(parseTargetNames('customer.id', 'parameters').problem).toContain("can't be used")
    expect(parseTargetNames('Amount\namount', 'columns').problem).toContain('twice')
    expect(parseTargetNames('a;;b', 'columns').problem).toContain('no name')
    expect(parseTargetNames(Array.from({ length: 21 }, (_, i) => `p${i}`).join('\n'), 'parameters').problem).toBe('At most 20 names.')
  })
})

describe('applyPairs', () => {
  it('fills a started line, adds the rest and keeps lines that have a source', () => {
    const setting = 'id = customer.id\ngross ='
    expect(unfilledNames(setting, ['id', 'gross', 'date'], 'parameters')).toEqual(['gross', 'date'])
    expect(
      applyPairs(setting, 'parameters', ['gross', 'date'], [
        { from: 'totals.gross', to: 'gross' },
        { from: 'invoice.date', to: 'date' },
      ]),
    ).toBe('id = customer.id\ngross = totals.gross\ndate = invoice.date')
  })

  it('writes form fields as pieces', () => {
    expect(applyPairs('type = INVOICE', 'form-fields', ['customer'], [{ from: 'customer.id', to: 'customer' }])).toBe('type = INVOICE\ncustomer = {{customer.id}}')
  })

  it('puts columns in the order of the headers, keeps an existing line as it is, and leaves other columns at the end', () => {
    const setting = 'Extra = note\namount = total | number'
    const names = ['Customer', 'Amount', 'City']
    expect(applyPairs(setting, 'columns', names, [{ from: 'city', to: 'City' }, { from: 'name', to: 'Customer' }])).toBe(
      'Customer = name\namount = total | number\nCity = city\nExtra = note',
    )
    expect(otherColumns(setting, names)).toEqual(['Extra'])
  })
})

describe('suggestTargetOf', () => {
  it('marks the steps that write or send, and says what is missing first', () => {
    expect(suggestTargetOf('query-database', { sql: 'SELECT 1' })).toMatchObject({ changes: false, blocked: undefined })
    expect(suggestTargetOf('write-database', { sql: ' ' })).toMatchObject({ changes: true, blocked: 'Type the SQL first.' })
    expect(suggestTargetOf('call-procedure', { effect: 'changes' })?.changes).toBe(true)
    expect(suggestTargetOf('call-procedure', { effect: 'reads' })?.changes).toBe(false)
    expect(suggestTargetOf('append-excel', { list: 'rows' })).toMatchObject({ kind: 'columns', changes: true, blocked: undefined })
    expect(suggestTargetOf('generate-csv', {})?.blocked).toContain('list first')
    expect(suggestTargetOf('deliver-api', {})?.changes).toBe(true)
    expect(suggestTargetOf('map-fields', {})).toBeUndefined()
  })
})
