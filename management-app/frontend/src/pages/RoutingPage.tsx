import { useEffect, useState } from 'react'
import { ApiError, routingApi } from '@/services/api'
import type { RoutingCategory, RoutingMode, RoutingProfile } from '@/types'
import ui from '@/styles/ui.module.css'
import styles from './RoutingPage.module.css'

const empty = (): RoutingProfile => ({ id: '', name: '', mode: 'disabled', destinations: { domains: [], ips: [], countries: [], categories: [] }, always_block: [] })
const modes: RoutingMode[] = ['disabled', 'blocklist', 'whitelist']
const message = (error: unknown) => error instanceof ApiError ? error.body?.error ?? error.message : 'Could not complete routing operation.'
const lines = (value: string) => value.split(/\r?\n/).map(s => s.trim()).filter(Boolean)

function CategoryPicker({ title, items, selected, onChange }: { title: string; items: RoutingCategory[]; selected: string[]; onChange: (value: string[]) => void }) {
  const [query, setQuery] = useState('')
  const needle = query.toLowerCase()
  const visible = items.filter(c => (c.name + ' ' + c.source + ' ' + c.file).toLowerCase().includes(needle))
  return <fieldset className={styles.picker}>
    <legend>{title}</legend>
    <input className={ui.input} type="search" aria-label={'Search ' + title} placeholder="Search categories" value={query} onChange={e => setQuery(e.target.value)} />
    <div className={styles.options}>{visible.map(c => <label key={c.id} className={styles.option}>
      <input type="checkbox" checked={selected.includes(c.id)} onChange={e => onChange(e.target.checked ? [...selected, c.id] : selected.filter(id => id !== c.id))} />
      <span>{c.name}<small className={ui.muted}>{c.source} · {c.file}</small></span>
    </label>)}</div>
  </fieldset>
}

export function RoutingPage() {
  const [profiles, setProfiles] = useState<RoutingProfile[]>([])
  const [categories, setCategories] = useState<RoutingCategory[]>([])
  const [loaded, setLoaded] = useState(false)
  const [error, setError] = useState('')
  const [draft, setDraft] = useState<RoutingProfile | null>(null)
  const [domains, setDomains] = useState('')
  const [ips, setIps] = useState('')
  const [busy, setBusy] = useState(false)
  async function reload() {
    const [p, c] = await Promise.all([routingApi.profiles(), routingApi.categories()])
    setProfiles(p); setCategories(c); setLoaded(true)
  }
  useEffect(() => {
    let active = true
    Promise.all([routingApi.profiles(), routingApi.categories()]).then(([p, c]) => {
      if (active) { setProfiles(p); setCategories(c); setLoaded(true) }
    }).catch(e => { if (active) setError(message(e)) })
    return () => { active = false }
  }, [])
  function open(p: RoutingProfile) {
    setDraft(p); setDomains(p.destinations.domains.join('\n')); setIps(p.destinations.ips.join('\n')); setError('')
  }
  async function save() {
    if (!draft) return
    const p = { ...draft, destinations: { ...draft.destinations, domains: lines(domains), ips: lines(ips) } }
    if (p.mode === 'whitelist' && !Object.values(p.destinations).some(a => a.length) && !confirm('Empty whitelist blocks all destinations. Save anyway?')) return
    setBusy(true); setError('')
    try {
      if (p.id) await routingApi.update(p); else await routingApi.create(p)
      await reload(); setDraft(null)
    } catch (e) { setError(message(e)) }
    finally { setBusy(false) }
  }
  async function remove(id: string) {
    if (!confirm('Delete this routing profile?')) return
    setBusy(true); setError('')
    try { await routingApi.remove(id); await reload() }
    catch (e) { setError(message(e)) }
    finally { setBusy(false) }
  }
  return <div className={ui.page}>
    <div className={ui.pageHeader}><div><h1 className={ui.pageTitle}>Routing</h1><p className={ui.pageSubtitle}>Server-side destination policies</p></div>
      {loaded && <button className={ui.btnPrimary} disabled={busy} onClick={() => open(empty())}>New profile</button>}
    </div>
    {!draft && error && <p role="alert" className={ui.alertError}>{error}</p>}
    {!loaded && !error && <p className={ui.state}>Loading routing profiles…</p>}
    {loaded && <div className={ui.tablePanel}><table className={ui.table}><thead><tr><th>Name</th><th>Mode</th><th>Actions</th></tr></thead>
      <tbody>{profiles.map(p => <tr key={p.id}><td>{p.name}</td><td>{p.mode}</td><td><div className={ui.cellActions}>
        <button className={ui.btn} disabled={busy} onClick={() => open(p)}>Edit</button>
        {p.id !== 'default' && <button className={ui.btnDanger} disabled={busy} onClick={() => void remove(p.id)}>Delete</button>}
      </div></td></tr>)}</tbody></table></div>}
    {draft && <div className={ui.overlay} role="presentation" onClick={() => { if (!busy) setDraft(null) }}>
      <form className={ui.modal} role="dialog" aria-modal="true" aria-labelledby="routing-title" onClick={e => e.stopPropagation()} onSubmit={e => { e.preventDefault(); void save() }}>
        <div className={ui.modalHeader}><h2 id="routing-title" className={ui.modalTitle}>{draft.id ? 'Edit routing profile' : 'New routing profile'}</h2></div>
        <div className={ui.modalBody}>
          <label className={ui.field}>Name<input className={ui.input} required maxLength={100} disabled={draft.id === 'default' || busy} value={draft.name} onChange={e => setDraft({ ...draft, name: e.target.value })} /></label>
          <div className={ui.segmented} role="group" aria-label="Destination mode">{modes.map(mode => <button type="button" key={mode} className={ui.segment + (draft.mode === mode ? ' ' + ui.segmentActive : '')} aria-pressed={draft.mode === mode} onClick={() => setDraft({ ...draft, mode })}>{mode}</button>)}</div>
          {draft.mode !== 'disabled' && <>
            <CategoryPicker title="Categories" items={categories.filter(c => !c.country)} selected={draft.destinations.categories} onChange={value => setDraft({ ...draft, destinations: { ...draft.destinations, categories: value } })} />
            <CategoryPicker title="Countries" items={categories.filter(c => c.country)} selected={draft.destinations.countries} onChange={value => setDraft({ ...draft, destinations: { ...draft.destinations, countries: value } })} />
            <label className={ui.field}>Custom domains (one per line)<textarea rows={4} className={ui.input} value={domains} onChange={e => setDomains(e.target.value)} /></label>
            <label className={ui.field}>IP / CIDR (one per line)<textarea rows={4} className={ui.input} value={ips} onChange={e => setIps(e.target.value)} /></label>
            {draft.mode === 'whitelist' && !draft.destinations.categories.length && !draft.destinations.countries.length && !lines(domains).length && !lines(ips).length && <p className={ui.alertWarning}>Empty whitelist blocks all destinations.</p>}
          </>}
          <CategoryPicker title="Always block" items={categories.filter(c => !c.country)} selected={draft.always_block} onChange={value => setDraft({ ...draft, always_block: value })} />
          {error && <p role="alert" className={ui.alertError}>{error}</p>}
        </div>
        <div className={ui.modalFooter}><button type="button" className={ui.btn} disabled={busy} onClick={() => setDraft(null)}>Cancel</button><button type="submit" className={ui.btnPrimary} disabled={busy}>{busy ? 'Applying…' : 'Save'}</button></div>
      </form>
    </div>}
  </div>
}
