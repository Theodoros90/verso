/** Suggest mappings endpoints (docs/api.md#mapping-suggestions, ADR 0031). Workflow authors and administrators. Field names only, never values. */
import { request } from './client'
import type { MappingSuggestionDto, MappingTargetNamesDto, RequestMappingSuggestionsRequest, SqlMappingTargetsRequest } from './generated'

const base = '/api/v1/mapping-suggestions'

export const mappingSuggestionsApi = {
  /** Queues the Worker's model call; answers Queued. */
  request: (body: RequestMappingSuggestionsRequest) => request<MappingSuggestionDto>(base, { method: 'POST', body }).then((r) => r.body),

  /** The `@names` of a step's SQL (ADR 0092), read by the check the server uses at publish. 400 with `errors.sql` when that check refuses the SQL. */
  sqlNames: (body: SqlMappingTargetsRequest) => request<MappingTargetNamesDto>('/api/v1/mapping-targets/sql', { method: 'POST', body }).then((r) => r.body),

  get: (id: string, signal?: AbortSignal) => request<MappingSuggestionDto>(`${base}/${id}`, { signal }).then((r) => r.body),
}
