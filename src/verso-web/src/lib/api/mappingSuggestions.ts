/** Suggest mappings endpoints (docs/api.md#mapping-suggestions, ADR 0031). Workflow authors and administrators. Field names only, never values. */
import { request } from './client'
import type { MappingSuggestionDto, RequestMappingSuggestionsRequest } from './generated'

const base = '/api/v1/mapping-suggestions'

export const mappingSuggestionsApi = {
  /** Queues the Worker's model call; answers Queued. */
  request: (body: RequestMappingSuggestionsRequest) => request<MappingSuggestionDto>(base, { method: 'POST', body }).then((r) => r.body),

  get: (id: string, signal?: AbortSignal) => request<MappingSuggestionDto>(`${base}/${id}`, { signal }).then((r) => r.body),
}
