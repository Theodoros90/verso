/** Shared JavaScript functions endpoints (docs/api.md#shared-javascript-functions, ADR 0051; several named files, ADR 0054). Types come from the generated OpenAPI file. */
import { request } from './client'
import type { ScriptLibraryDto, ScriptLibraryRepublishDto, UpdateScriptLibraryRequest } from './generated'

const base = '/api/v1/script-library'

export const scriptLibraryApi = {
  get: (signal?: AbortSignal) => request<ScriptLibraryDto>(base, { signal }).then((r) => r.body),

  /** Administrators only. `revision` is the one being replaced: a save over someone else's answers 409 `script_library.changed`. */
  update: (body: UpdateScriptLibraryRequest) => request<ScriptLibraryDto>(base, { method: 'PUT', body }).then((r) => r.body),

  /** Administrators only: publishes again the workflows whose JavaScript rules still use another revision. */
  republish: () => request<ScriptLibraryRepublishDto>(`${base}/republish`, { method: 'POST' }).then((r) => r.body),
}

// The functions shown next to a Run JavaScript rule in the designer, fetched once while the page is open.
let declared: Promise<string[]> | null = null

/** The shared functions' signatures from every file, such as `riskBand(amount)`; empty when none or when they can't be read. */
export function sharedFunctionNames(): Promise<string[]> {
  declared ??= scriptLibraryApi
    .get()
    .then((l) => (Array.isArray(l?.files) ? l.files : []).flatMap((f) => declaredFunctions(typeof f?.script === 'string' ? f.script : '')))
    .catch(() => {
      declared = null
      return []
    })
  return declared
}

/** Forgets the cached functions (after an administrator saves new ones). */
export function forgetSharedFunctionNames() {
  declared = null
}

/** The names of the functions a library declares (`function name(…)`, `const name = (…) =>`), for hints in the designer. */
export function declaredFunctions(script: string): string[] {
  const names = new Set<string>()
  for (const m of script.matchAll(/^\s*(?:async\s+)?function\s*\*?\s*([A-Za-z_$][\w$]*)\s*\(([^)]*)\)/gm)) names.add(`${m[1]}(${m[2]!.replace(/\s+/g, ' ').trim()})`)
  for (const m of script.matchAll(/^\s*(?:const|let|var)\s+([A-Za-z_$][\w$]*)\s*=\s*(?:async\s*)?(?:function\b[^(]*\(([^)]*)\)|\(([^)]*)\)\s*=>|([A-Za-z_$][\w$]*)\s*=>)/gm))
    names.add(`${m[1]}(${(m[2] ?? m[3] ?? m[4] ?? '').replace(/\s+/g, ' ').trim()})`)
  return [...names]
}
