/** Write with AI endpoints (docs/api.md#template-texts, ADR 0093). Template authors and administrators. Field names and types only, never values. */
import { request } from './client'
import type { RequestTemplateTextRequest, TemplateTextDto, TemplateTextOptionDto } from './generated'

const base = '/api/v1/template-text-requests'

export const templateTextsApi = {
  /** The active AI connections that allow Write with AI. */
  options: (signal?: AbortSignal) => request<TemplateTextOptionDto[]>('/api/v1/template-text-options', { signal }).then((r) => r.body),

  /** Queues the Worker's model call; answers Queued. */
  request: (body: RequestTemplateTextRequest) => request<TemplateTextDto>(base, { method: 'POST', body }).then((r) => r.body),

  get: (id: string, signal?: AbortSignal) => request<TemplateTextDto>(`${base}/${id}`, { signal }).then((r) => r.body),
}
