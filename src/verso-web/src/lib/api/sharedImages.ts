/** Shared images endpoints (docs/api.md#shared-images, ADR 0050). Types come from the generated OpenAPI file. */
import { useEffect, useState } from 'react'

import { request } from './client'
import type { CreateSharedImageRequest, SharedImageDto, SharedImageRepublishDto, SharedImageSummaryDto, UpdateSharedImageRequest } from './generated'

const base = '/api/v1/shared-images'

export const sharedImagesApi = {
  list: (signal?: AbortSignal) => request<SharedImageSummaryDto[]>(base, { signal }).then((r) => r.body),

  /** The current picture, or with `revision` the one a published version froze. */
  get: (key: string, revision?: string, signal?: AbortSignal) =>
    request<SharedImageDto>(`${base}/${encodeURIComponent(key)}${revision ? `?revision=${encodeURIComponent(revision)}` : ''}`, { signal }).then((r) => r.body),

  /** Administrators only. */
  create: (body: CreateSharedImageRequest) => request<SharedImageDto>(base, { method: 'POST', body }).then((r) => r.body),

  /** Administrators only. A `dataUri` uploads a new picture; null keeps the current one. */
  update: (key: string, body: UpdateSharedImageRequest) => request<SharedImageDto>(`${base}/${encodeURIComponent(key)}`, { method: 'PUT', body }).then((r) => r.body),

  /** Administrators only: publishes again the templates still on an older picture. */
  republish: (key: string) => request<SharedImageRepublishDto>(`${base}/${encodeURIComponent(key)}/republish`, { method: 'POST' }).then((r) => r.body),
}

// Pictures shown on the designer canvas, fetched once per key and revision while the page is open.
const pictures = new Map<string, Promise<string | null>>()

/** Forgets the cached current picture of a key (after an administrator replaces it). */
export function forgetSharedImage(key: string) {
  pictures.delete(`${key}@`)
}

/** The picture of a shared image as a `data:` URI; `undefined` while loading, `null` when there is no such image. */
export function useSharedImage(key: string | undefined, revision?: string): string | null | undefined {
  const [picture, setPicture] = useState<{ id: string; uri: string | null }>()
  const id = key ? `${key}@${revision ?? ''}` : ''
  useEffect(() => {
    if (!key) return
    let cached = pictures.get(id)
    if (!cached) {
      cached = sharedImagesApi.get(key, revision).then(
        (i) => i.dataUri,
        () => null,
      )
      pictures.set(id, cached)
    }
    let live = true
    void cached.then((uri) => live && setPicture({ id, uri }))
    return () => {
      live = false
    }
  }, [id, key, revision])
  if (!key) return null
  return picture?.id === id ? picture.uri : undefined
}
