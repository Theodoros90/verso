/** AI connection endpoints (docs/api.md#ai-connections, ADR 0087). Administrators only, except the options. The secret is write-only: no response has it. */
import { request } from './client'
import type { AiConnectionDto, AiConnectionOptionDto, AiConnectionTestDto, SaveAiConnectionRequest } from './generated'

const base = '/api/v1/ai-connections'

export type AiConnectionInput = Partial<SaveAiConnectionRequest>

export const aiConnectionsApi = {
  list: (includeInactive = true, signal?: AbortSignal) =>
    request<AiConnectionDto[]>(`${base}?includeInactive=${includeInactive}`, { signal }).then((r) => r.body),

  /** Key, name, provider, approved models and permissions of the active connections, for the AI steps and Suggest mappings (workflow authors and administrators). */
  listOptions: (signal?: AbortSignal) => request<AiConnectionOptionDto[]>('/api/v1/ai-connection-options', { signal }).then((r) => r.body),

  create: (body: AiConnectionInput) => request<AiConnectionDto>(base, { method: 'POST', body }).then((r) => r.body),

  update: (id: string, body: AiConnectionInput) => request<AiConnectionDto>(`${base}/${id}`, { method: 'PUT', body }).then((r) => r.body),

  deactivate: (id: string) => request<AiConnectionDto>(`${base}/${id}/deactivate`, { method: 'POST' }).then((r) => r.body),

  activate: (id: string) => request<AiConnectionDto>(`${base}/${id}/activate`, { method: 'POST' }).then((r) => r.body),

  /** Queues "Test connection": the Worker asks one approved model about a made-up invoice. */
  requestTest: (id: string, model: string) => request<AiConnectionTestDto>(`${base}/${id}/tests`, { method: 'POST', body: { model } }).then((r) => r.body),

  getTest: (testId: string, signal?: AbortSignal) => request<AiConnectionTestDto>(`${base}/tests/${testId}`, { signal }).then((r) => r.body),
}
