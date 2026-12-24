/**
 * Customer form endpoints (ADR 0071, docs/api.md#customer-forms): no sign-in, so no token is ever sent. The link's token is the only credential.
 */
import { ApiError, type Problem } from './client'
import type { PublicFormDto } from './generated'

const path = (token: string) => `/api/v1/public/forms/${encodeURIComponent(token)}`

async function problemOf(response: Response): Promise<ApiError> {
  let problem: Problem = { title: `Request failed (HTTP ${response.status}).` }
  try {
    const text = await response.text()
    if (text) problem = JSON.parse(text) as Problem
  } catch {
    // keep the generic problem
  }
  return new ApiError(response.status, problem)
}

async function call(url: string, init: RequestInit): Promise<Response> {
  try {
    return await fetch(url, { ...init, credentials: 'omit', referrerPolicy: 'no-referrer', headers: { Accept: 'application/json', ...(init.headers ?? {}) } })
  } catch (error) {
    if (error instanceof DOMException && error.name === 'AbortError') throw error
    throw new ApiError(0, { title: 'The bank could not be reached. Check your connection and try again.' })
  }
}

export const publicFormsApi = {
  get: async (token: string, signal?: AbortSignal): Promise<PublicFormDto> => {
    const response = await call(path(token), { signal })
    if (!response.ok) throw await problemOf(response)
    return (await response.json()) as PublicFormDto
  },

  send: async (token: string, answers: Record<string, unknown>, challenge: string, nonce: string, website: string): Promise<void> => {
    const response = await call(path(token), {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ answers, challenge, nonce, website: website || null }),
    })
    if (response.status !== 202) throw await problemOf(response)
  },
}

/** The browser's proof of work: a nonce whose SHA-256 of `challenge:nonce` starts with `bits` zero bits (checked again by the server). */
export async function solveChallenge(challenge: string, bits: number, signal?: AbortSignal): Promise<string> {
  const encoder = new TextEncoder()
  for (let i = 0; ; i++) {
    if (signal?.aborted) throw new DOMException('Cancelled.', 'AbortError')
    const nonce = i.toString(36)
    const hash = new Uint8Array(await crypto.subtle.digest('SHA-256', encoder.encode(`${challenge}:${nonce}`)))
    if (leadingZeroBits(hash, bits)) return nonce
  }
}

function leadingZeroBits(hash: Uint8Array, bits: number): boolean {
  for (let i = 0; i < bits; i++) if ((hash[i >> 3]! & (0x80 >> (i & 7))) !== 0) return false
  return true
}
