import { useEffect, useState } from 'react'
import { useParams } from 'react-router'

import { Button } from '@/components/ui/button'
import { ApiError } from '@/lib/api/client'
import type { PublicFormDto } from '@/lib/api/generated'
import { publicFormsApi, solveChallenge } from '@/lib/api/publicForms'

import { FormFields } from '../workflows/form/FormFields'
import { type Answers, blankAnswers, formData, formProblems } from '../workflows/form/formModel'

type State = { kind: 'loading' } | { kind: 'invalid' } | { kind: 'error'; message: string } | { kind: 'form'; form: PublicFormDto } | { kind: 'sent' }

/**
 * A customer form opened from a personal one-use link (ADR 0071), outside sign-in: no navigation, nothing about the bank's workspace. Sending solves the
 * page's check in the browser first. Answers the server refuses are shown next to their fields; the link stays usable until the form is sent.
 */
export function PublicFormPage() {
  const { token = '' } = useParams()
  const [state, setState] = useState<State>({ kind: 'loading' })
  const [answers, setAnswers] = useState<Answers>({})
  const [website, setWebsite] = useState('')
  const [touched, setTouched] = useState(false)
  const [busy, setBusy] = useState(false)
  const [problem, setProblem] = useState<string | null>(null)
  const [serverProblems, setServerProblems] = useState<Record<string, string>>({})

  useEffect(() => {
    const abort = new AbortController()
    publicFormsApi
      .get(token, abort.signal)
      .then((form) => {
        setAnswers(blankAnswers(form.fields))
        setState({ kind: 'form', form })
      })
      .catch((e: unknown) => {
        if (e instanceof DOMException && e.name === 'AbortError') return
        setState(e instanceof ApiError && e.status === 404 ? { kind: 'invalid' } : { kind: 'error', message: e instanceof ApiError ? e.message : 'The form could not be loaded.' })
      })
    return () => abort.abort()
  }, [token])

  if (state.kind !== 'form') {
    return (
      <Shell>
        {state.kind === 'loading' && <p className="text-[14px] text-ink-3">Loading…</p>}
        {state.kind === 'invalid' && <p className="text-[14px]">This link is no longer valid. If you still need to answer, ask the bank for a new link.</p>}
        {state.kind === 'error' && <p role="alert" className="text-[14px] text-err">{state.message}</p>}
        {state.kind === 'sent' && (
          <div role="status">
            <h1 className="font-serif text-[22px]">Thank you</h1>
            <p className="mt-2 text-[14px]">Your answers were sent to the bank. You can close this page.</p>
          </div>
        )}
      </Shell>
    )
  }

  const { form } = state
  const problems = { ...formProblems(form.fields, answers), ...serverProblems }
  const send = async () => {
    setTouched(true)
    setServerProblems({})
    if (Object.keys(formProblems(form.fields, answers)).length > 0 || busy) return
    setBusy(true)
    setProblem(null)
    try {
      // A fresh challenge for each try: the one on the page may be older than its lifetime.
      const fresh = await publicFormsApi.get(token)
      const nonce = await solveChallenge(fresh.challenge, fresh.bits)
      await publicFormsApi.send(token, formData(form.fields, answers), fresh.challenge, nonce, website)
      setState({ kind: 'sent' })
    } catch (e) {
      if (e instanceof ApiError && e.status === 404) setState({ kind: 'invalid' })
      else if (e instanceof ApiError && e.problem.errors) {
        setServerProblems(Object.fromEntries(Object.entries(e.problem.errors).map(([k, v]) => [k.replace(/^answers\./, ''), v[0] ?? ''])))
        setProblem(e.problem.detail ?? 'Some answers need attention.')
      } else setProblem(e instanceof ApiError ? e.message : 'The form could not be sent. Try again.')
    } finally {
      setBusy(false)
    }
  }

  return (
    <Shell>
      <h1 className="font-serif text-[22px]">{form.name}</h1>
      <p className="mt-1 text-[13px] text-ink-3">This link works once, until {new Date(form.expiresAt).toLocaleDateString()}.</p>
      <form
        className="mt-5 flex flex-col gap-3.5"
        noValidate
        onSubmit={(e) => {
          e.preventDefault()
          void send()
        }}
      >
        <FormFields fields={form.fields} answers={answers} onChange={setAnswers} problems={problems} touched={touched} locked={busy} idPrefix="public-field" />
        {/* Left empty by people, who never see it. */}
        <div aria-hidden="true" className="absolute -left-[9999px] h-px w-px overflow-hidden">
          <label>
            Website
            <input type="text" name="website" tabIndex={-1} autoComplete="off" value={website} onChange={(e) => setWebsite(e.target.value)} />
          </label>
        </div>
        {problem && (
          <p role="alert" className="rounded-lg border border-err/30 bg-err-soft px-4 py-2.5 text-[13px] text-err">
            {problem}
          </p>
        )}
        <div>
          <Button type="submit" variant="primary" disabled={busy}>
            {busy ? 'Sending…' : 'Send'}
          </Button>
        </div>
      </form>
    </Shell>
  )
}

function Shell({ children }: { children: React.ReactNode }) {
  return (
    <main className="min-h-screen bg-surface-2 px-4 py-10">
      <div className="mx-auto max-w-xl rounded-xl border border-line bg-surface px-6 py-6 shadow-sm">{children}</div>
    </main>
  )
}
