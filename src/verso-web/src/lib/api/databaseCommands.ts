/** Shared database command endpoints (docs/api.md#database-commands, ADR 0052). Everyone reads; only administrators change them. */
import { request } from './client'
import type { DatabaseCommandDto, DatabaseCommandRepublishDto, SaveDatabaseCommandRequest } from './generated'

const base = '/api/v1/database-commands'

export const databaseCommandsApi = {
  list: (signal?: AbortSignal) => request<DatabaseCommandDto[]>(base, { signal }).then((r) => r.body),

  create: (body: SaveDatabaseCommandRequest) => request<DatabaseCommandDto>(base, { method: 'POST', body }).then((r) => r.body),

  /** `revision` is the one being replaced: a save over someone else's answers 409 `database_command.changed`. */
  update: (key: string, body: SaveDatabaseCommandRequest) => request<DatabaseCommandDto>(`${base}/${key}`, { method: 'PUT', body }).then((r) => r.body),

  deactivate: (key: string) => request<DatabaseCommandDto>(`${base}/${key}/deactivate`, { method: 'POST' }).then((r) => r.body),

  activate: (key: string) => request<DatabaseCommandDto>(`${base}/${key}/activate`, { method: 'POST' }).then((r) => r.body),

  /** Publishes again the workflows whose latest version still has an older copy of the command. */
  republish: (key: string) => request<DatabaseCommandRepublishDto>(`${base}/${key}/republish`, { method: 'POST' }).then((r) => r.body),
}
