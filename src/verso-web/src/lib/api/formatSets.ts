/** Format set endpoints (docs/api.md#format-sets, ADR 0053). Everyone reads; only administrators change them. */
import { request } from './client'
import type { FormatSetDto, SaveFormatSetRequest } from './generated'

const base = '/api/v1/format-sets'

export const formatSetsApi = {
  list: (signal?: AbortSignal) => request<FormatSetDto[]>(base, { signal }).then((r) => r.body),

  create: (body: SaveFormatSetRequest) => request<FormatSetDto>(base, { method: 'POST', body }).then((r) => r.body),

  update: (key: string, body: SaveFormatSetRequest) => request<FormatSetDto>(`${base}/${key}`, { method: 'PUT', body }).then((r) => r.body),

  setDefault: (key: string) => request<FormatSetDto>(`${base}/${key}/default`, { method: 'POST' }).then((r) => r.body),

  deactivate: (key: string) => request<FormatSetDto>(`${base}/${key}/deactivate`, { method: 'POST' }).then((r) => r.body),

  activate: (key: string) => request<FormatSetDto>(`${base}/${key}/activate`, { method: 'POST' }).then((r) => r.body),
}
