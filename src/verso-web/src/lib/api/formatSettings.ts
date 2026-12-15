/** Format settings endpoints (docs/api.md#format-settings, ADR 0049). Types come from the generated OpenAPI file. */
import { request } from './client'
import type { FormatSettingsDto, UpdateFormatSettingsRequest } from './generated'

const base = '/api/v1/format-settings'

export const formatSettingsApi = {
  get: (signal?: AbortSignal) => request<FormatSettingsDto>(base, { signal }).then((r) => r.body),

  /** Administrators only. */
  update: (body: UpdateFormatSettingsRequest) => request<FormatSettingsDto>(base, { method: 'PUT', body }).then((r) => r.body),
}
