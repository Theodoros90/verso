import { render, screen } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

import { aiConnectionsApi } from '@/lib/api/aiConnections'
import { apiConnectionsApi } from '@/lib/api/apiConnections'

import { AiConnectionSelect, AiModelSelect, countSchemaProperties } from './AiConnectionSelect'

const models = [{ name: 'gpt-main', label: 'Main', kind: 'standard' }]

describe('AiConnectionSelect and AiModelSelect', () => {
  beforeEach(() => {
    vi.spyOn(aiConnectionsApi, 'listOptions').mockResolvedValue([
      { key: 'bank-llm', name: 'Bank LLM', provider: 'self-hosted', models: [{ name: 'qwen', label: '', kind: 'standard' }], allWorkflows: true, workflowIds: [], allowsMappings: true, allowsPrompts: true, allowsPictures: true, allowsChecks: true },
      { key: 'azure-eu', name: 'Azure EU', provider: 'azure-openai', models, allWorkflows: false, workflowIds: ['w-1'], allowsMappings: false, allowsPrompts: false, allowsPictures: false, allowsChecks: false },
      { key: 'claude', name: 'Claude', provider: 'anthropic', models: [{ name: 'small', label: '', kind: 'reasoning', largeForms: false }, { name: 'large', label: '', kind: 'reasoning', largeForms: true, pictures: true }], allWorkflows: false, workflowIds: ['w-1'], allowsMappings: false, allowsPrompts: false, allowsPictures: true, allowsChecks: true },
    ])
    vi.spyOn(apiConnectionsApi, 'listOptions').mockResolvedValue([{ key: 'old', name: 'Old server', host: 'ai.bank.internal', allowsSending: false, allowsModifying: false, allowsReading: false }])
  })
  afterEach(() => vi.restoreAllMocks())

  it('lists AI connections first and marks the cloud and the older setup', async () => {
    render(<AiConnectionSelect aria-label="AI" value="bank-llm" onChange={vi.fn()} workflowId="w-1" />)
    await screen.findByRole('option', { name: 'Azure EU (Azure OpenAI, cloud)' })
    expect(screen.getAllByRole('option').map((o) => o.textContent)).toEqual([
      'Choose a connection…', 'Bank LLM (Custom OpenAI-compatible API)', 'Azure EU (Azure OpenAI, cloud)', 'Claude (Anthropic (Claude), cloud)', 'Old server (ai.bank.internal), older setup',
    ])
    expect(screen.queryByText(/outside the bank/)).not.toBeInTheDocument()
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
  })

  it('says when text leaves the bank and warns when the workflow is not on the list', async () => {
    const view = render(<AiConnectionSelect aria-label="AI" value="azure-eu" onChange={vi.fn()} workflowId="w-1" />)
    expect(await screen.findByText(/goes to Azure OpenAI, outside the bank, without masking/)).toBeInTheDocument()
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
    view.rerender(<AiConnectionSelect aria-label="AI" value="azure-eu" onChange={vi.fn()} workflowId="w-2" />)
    expect(screen.getByRole('alert')).toHaveTextContent('does not allow this workflow')
    view.rerender(<AiConnectionSelect aria-label="AI" value="azure-eu" onChange={vi.fn()} forMappings />)
    expect(screen.getByRole('alert')).toHaveTextContent('does not allow Suggest mappings')
  })

  it('warns about more fields than a cloud provider takes, counting the columns of lists', async () => {
    const list = `lines: list(${Array.from({ length: 20 }, (_, i) => `c${i}: text`).join(', ')}) required`
    expect(countSchemaProperties(`a: text\n\n${list}`)).toBe(22)
    const fields = Array.from({ length: 5 }, () => list).join('\n')
    render(<AiConnectionSelect aria-label="AI" value="azure-eu" onChange={vi.fn()} workflowId="w-1" fields={fields} />)
    expect(await screen.findByRole('alert')).toHaveTextContent('more than 100 fields')
  })

  it('warns earlier for a Claude model that is not marked as accepting large forms', async () => {
    const fields = Array.from({ length: 17 }, (_, i) => `f${i}: text`).join('\n')
    const view = render(<AiConnectionSelect aria-label="AI" value="claude" onChange={vi.fn()} workflowId="w-1" fields={fields} model="small" />)
    expect(await screen.findByRole('alert')).toHaveTextContent('more than 16 fields')
    view.rerender(<AiConnectionSelect aria-label="AI" value="claude" onChange={vi.fn()} workflowId="w-1" fields={fields} model="large" />)
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
  })

  it('offers no cloud connection to Redact data, and refuses one that is already chosen (ADR 0094)', async () => {
    const { rerender } = render(<AiConnectionSelect aria-label="AI" value="" onChange={vi.fn()} workflowId="w-1" localOnly />)
    expect(await screen.findByRole('option', { name: /Bank LLM/ })).toBeInTheDocument()
    expect(screen.queryByRole('option', { name: /Azure EU/ })).not.toBeInTheDocument()
    rerender(<AiConnectionSelect aria-label="AI" value="azure-eu" onChange={vi.fn()} workflowId="w-1" localOnly />)
    expect(await screen.findByRole('alert')).toHaveTextContent('never uses a cloud AI provider')
  })

  it('warns when the connection does not allow Check data with AI (ADR 0091)', async () => {
    render(<AiConnectionSelect aria-label="AI" value="azure-eu" onChange={vi.fn()} workflowId="w-1" forChecks />)
    expect(await screen.findByRole('alert')).toHaveTextContent('does not allow Check data with AI')
    expect(screen.getByText(/The data this step checks goes to Azure OpenAI/)).toBeInTheDocument()
  })

  it('warns when the connection or the model can not be sent page pictures (ADR 0090)', async () => {
    const view = render(<AiConnectionSelect aria-label="AI" value="azure-eu" onChange={vi.fn()} workflowId="w-1" withPictures model="gpt-main" />)
    expect(await screen.findByRole('alert')).toHaveTextContent('does not allow page pictures')
    expect(screen.getByText(/pictures of scanned pages go to Azure OpenAI/)).toBeInTheDocument()
    view.rerender(<AiConnectionSelect aria-label="AI" value="claude" onChange={vi.fn()} workflowId="w-1" withPictures model="small" />)
    expect(screen.getByRole('alert')).toHaveTextContent('not marked as reading pictures')
    view.rerender(<AiConnectionSelect aria-label="AI" value="old" onChange={vi.fn()} workflowId="w-1" withPictures model="m" />)
    expect(screen.getByRole('alert')).toHaveTextContent('older setup')
    view.rerender(<AiConnectionSelect aria-label="AI" value="claude" onChange={vi.fn()} workflowId="w-1" withPictures model="large" />)
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
  })

  it('offers the approved models only, and typing for the older setup', async () => {
    const view = render(<AiModelSelect aria-label="Model" connection="azure-eu" value="gpt-old" onChange={vi.fn()} />)
    expect(await screen.findByRole('option', { name: 'gpt-old (not approved)' })).toBeInTheDocument()
    expect(screen.getByRole('option', { name: 'Main (gpt-main)' })).toBeInTheDocument()
    view.rerender(<AiModelSelect aria-label="Model" connection="old" value="llama3" onChange={vi.fn()} />)
    expect(screen.getByRole('textbox', { name: 'Model' })).toHaveValue('llama3')
  })
})
