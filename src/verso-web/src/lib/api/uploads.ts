/** Upload endpoints of a workflow with a File upload start (docs/api.md, ADR 0023). */
import { getAccessToken, UNAUTHORIZED_EVENT } from '../auth'
import { ApiError, request, type Problem } from './client'
import type { FormFileDto, SubmissionDto, UploadSettingsDto, ZipUploadDto } from './generated'

export interface UploadResult {
  /** The run started (for a ZIP: the first of its runs). */
  submission: SubmissionDto
  /** True when the same file was uploaded before (HTTP 200, or a ZIP answered as not created): the runs are the first upload's, not new ones. */
  alreadyUploaded: boolean
  /** For a ZIP (HTTP 201, ADR 0072): one run per file inside it, in the ZIP's order. */
  zipRuns?: SubmissionDto[]
}

const path = (key: string) => `/api/v1/workflows/${encodeURIComponent(key)}`

export const uploadsApi = {
  /** `start`: the File upload step's node id (a workflow may have several, ADR 0095). */
  settings: (key: string, start: string, signal?: AbortSignal) =>
    request<UploadSettingsDto>(`${path(key)}/upload-settings?start=${encodeURIComponent(start)}`, { signal }).then((r) => r.body),

  /**
   * Sends the file as multipart/form-data with the signed-in user's bearer token. XMLHttpRequest is used because
   * fetch can't report upload progress. A refused or interrupted connection becomes an ApiError with status 0.
   */
  async upload(key: string, start: string, file: File, onProgress?: (fraction: number) => void, signal?: AbortSignal): Promise<UploadResult> {
    const token = await getAccessToken()
    const form = new FormData()
    form.append('file', file)
    return new Promise<UploadResult>((resolve, reject) => {
      const xhr = new XMLHttpRequest()
      xhr.open('POST', `${path(key)}/uploads?start=${encodeURIComponent(start)}`)
      xhr.setRequestHeader('Accept', 'application/json')
      if (token) xhr.setRequestHeader('Authorization', `Bearer ${token}`)
      xhr.upload.onprogress = (e) => {
        if (e.lengthComputable && e.total > 0) onProgress?.(e.loaded / e.total)
      }
      const aborted = () => reject(new DOMException('The upload was cancelled.', 'AbortError'))
      if (signal?.aborted) return aborted()
      signal?.addEventListener('abort', () => xhr.abort(), { once: true })
      const interrupted = () => reject(new ApiError(0, { title: 'The upload was refused or interrupted: check the file size limit and try again.' }))
      xhr.onerror = interrupted
      xhr.onabort = aborted
      xhr.ontimeout = interrupted
      xhr.onload = () => {
        if (xhr.status === 401 && token) window.dispatchEvent(new Event(UNAUTHORIZED_EVENT))
        if (xhr.status === 200 || xhr.status === 202 || xhr.status === 201) {
          try {
            if (xhr.status === 201) {
              const zip = JSON.parse(xhr.responseText) as ZipUploadDto
              const first = Array.isArray(zip.executions) ? zip.executions[0] : undefined
              if (!first) throw new Error('no runs')
              resolve({ submission: first, alreadyUploaded: !zip.created, zipRuns: zip.executions })
              return
            }
            resolve({ submission: JSON.parse(xhr.responseText) as SubmissionDto, alreadyUploaded: xhr.status === 200 })
          } catch {
            reject(new ApiError(xhr.status, { title: 'The server sent an answer Verso could not read.' }))
          }
          return
        }
        let problem: Problem = { title: `Request failed (HTTP ${xhr.status}).` }
        try {
          if (xhr.responseText) problem = JSON.parse(xhr.responseText) as Problem
        } catch {
          // keep the generic problem
        }
        reject(new ApiError(xhr.status, problem))
      }
      xhr.send(form)
    })
  },
}

/**
 * Stages a file answer of a staff form before the form is sent (ADR 0070): `field` is the file field's path, or `section.path` inside a repeating section.
 * `start` is the form's step (its node id). The answer to put under the field is the returned reference; the form's run takes the file.
 */
export async function uploadFormFile(key: string, start: string, field: string, file: File, signal?: AbortSignal): Promise<FormFileDto> {
  const token = await getAccessToken()
  const form = new FormData()
  form.append('file', file)
  const headers = new Headers({ Accept: 'application/json' })
  if (token) headers.set('Authorization', `Bearer ${token}`)
  let response: Response
  try {
    response = await fetch(`${path(key)}/form-files?field=${encodeURIComponent(field)}&start=${encodeURIComponent(start)}`, { method: 'POST', body: form, headers, signal })
  } catch (error) {
    if (error instanceof DOMException && error.name === 'AbortError') throw error
    throw new ApiError(0, { title: 'The upload was refused or interrupted: check the file size limit and try again.' })
  }
  if (response.status === 401 && token) window.dispatchEvent(new Event(UNAUTHORIZED_EVENT))
  if (response.status === 201) return (await response.json()) as FormFileDto
  let problem: Problem = { title: `Request failed (HTTP ${response.status}).` }
  try {
    const text = await response.text()
    if (text) problem = JSON.parse(text) as Problem
  } catch {
    // keep the generic problem
  }
  throw new ApiError(response.status, problem)
}
