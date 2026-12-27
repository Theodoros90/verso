/** Event webhook endpoints (docs/api.md#webhooks, ADR 0083). Administrators only. The signing secret is in the answer that makes it and nowhere else. */
import { request } from './client'
import type { PageResultOfWebhookDeliveryDto, SaveWebhookRequest, WebhookDeliveryDto, WebhookDto, WebhookSecretDto } from './generated'

const base = '/api/v1/webhooks'

export const webhooksApi = {
  list: (signal?: AbortSignal) => request<WebhookDto[]>(base, { signal }).then((r) => r.body),

  create: (body: SaveWebhookRequest) => request<WebhookSecretDto>(base, { method: 'POST', body }).then((r) => r.body),

  update: (key: string, body: SaveWebhookRequest) => request<WebhookDto>(`${base}/${key}`, { method: 'PUT', body }).then((r) => r.body),

  deactivate: (key: string) => request<WebhookDto>(`${base}/${key}/deactivate`, { method: 'POST' }).then((r) => r.body),

  activate: (key: string) => request<WebhookDto>(`${base}/${key}/activate`, { method: 'POST' }).then((r) => r.body),

  /** Makes a new signing secret; the old one signs too for 24 hours. */
  replaceSecret: (key: string) => request<WebhookSecretDto>(`${base}/${key}/secret`, { method: 'POST' }).then((r) => r.body),

  endPreviousSecret: (key: string) => request<WebhookDto>(`${base}/${key}/secret/end-previous`, { method: 'POST' }).then((r) => r.body),

  /** Queues a test message with made-up values; the Worker tries it once within a few seconds. */
  test: (key: string) => request<WebhookDeliveryDto>(`${base}/${key}/test`, { method: 'POST' }).then((r) => r.body),

  deliveries: (key: string, page = 1, signal?: AbortSignal) =>
    request<PageResultOfWebhookDeliveryDto>(`${base}/${key}/deliveries?page=${page}&pageSize=25`, { signal }).then((r) => r.body),

  resend: (key: string, id: string) => request<WebhookDeliveryDto>(`${base}/${key}/deliveries/${id}/resend`, { method: 'POST' }).then((r) => r.body),
}
