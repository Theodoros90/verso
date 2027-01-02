/** Amazon S3 connection endpoints (docs/api.md#s3-connections, ADR 0099). Administrators only. The secret access key is write-only: no response has it. */
import { request } from './client'
import type { SaveS3ConnectionRequest, S3ConnectionDto, S3ConnectionOptionDto, S3ConnectionTestDto } from './generated'

const base = '/api/v1/s3-connections'

export type S3ConnectionInput = Partial<SaveS3ConnectionRequest>

export const s3ConnectionsApi = {
  list: (includeInactive = true, signal?: AbortSignal) =>
    request<S3ConnectionDto[]>(`${base}?includeInactive=${includeInactive}`, { signal }).then((r) => r.body),

  /** Key, name, reading switch and buckets of the active connections, for the Amazon S3 input (workflow authors and administrators). */
  listOptions: (signal?: AbortSignal) => request<S3ConnectionOptionDto[]>('/api/v1/s3-connection-options', { signal }).then((r) => r.body),

  create: (body: S3ConnectionInput) => request<S3ConnectionDto>(base, { method: 'POST', body }).then((r) => r.body),

  update: (id: string, body: S3ConnectionInput) => request<S3ConnectionDto>(`${base}/${id}`, { method: 'PUT', body }).then((r) => r.body),

  deactivate: (id: string) => request<S3ConnectionDto>(`${base}/${id}/deactivate`, { method: 'POST' }).then((r) => r.body),

  activate: (id: string) => request<S3ConnectionDto>(`${base}/${id}/activate`, { method: 'POST' }).then((r) => r.body),

  /** Queues "Test connection": the Worker asks each bucket for a listing of one entry (no file is read). */
  requestTest: (id: string) => request<S3ConnectionTestDto>(`${base}/${id}/tests`, { method: 'POST' }).then((r) => r.body),

  getTest: (testId: string, signal?: AbortSignal) => request<S3ConnectionTestDto>(`${base}/tests/${testId}`, { signal }).then((r) => r.body),
}
