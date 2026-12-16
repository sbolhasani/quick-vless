import { useEffect, useMemo, useState } from 'react'
import { ApiError, routingApi } from '@/services/api'
import type { RoutingCategory, RoutingMode, RoutingProfile } from '@/types'
import ui from '@/styles/ui.module.css'
import styles from './RoutingPage.module.css'
import { categoryDetail, groups, policies, presentation, type CategoryGroup } from './routingPresentation'

const empty = (): RoutingProfile => ({ id: '', name: '', mode: 'disabled', destinations: { domains: [], ips: [], countries: [], categories: [] }, always_block: [] })
const modes: RoutingMode[] = ['disabled', 'blocklist', 'whitelist']
const message = (error: unknown) => error instanceof ApiError ? error.body?.error ?? error.message : 'Could not complete routing operation.'
const lines = (value: string) => value.split(/\r?\n/).map(s => s.trim()).filter(Boolean)

function CategoryPicker({ title, items, selected, onChange, disabled }: { title: string; items: RoutingCategory[]; selected: string[]; onChange: (value: string[]) => void; disabled: boolean }) {
  const [query, setQuery] = useState('')
  const [group, setGroup] = useState<CategoryGroup>('Apps & services')
  const entries = useMemo(() => items.map(c => ({ ...c, ...presentation(c), detail: categoryDetail(c) }))
    .sort((a, b) => a.label.localeCompare(b.label) || a.id.localeCompare(b.id)), [items])
  const byId = new Map(entries.map(c => [c.id, c]))
  const availableGroups = groups.filter(g => entries.some(c => c.group === g))
  const activeGroup = availableGroups.includes(group) ? group : availableGroups[0]
  const needle = query.trim().toLowerCase()
  const visible = entries.filter(c => needle
    ? (c.label + ' ' + c.name + ' ' + c.source + ' ' + c.file + ' ' + c.group).toLowerCase().includes(needle)
    : c.group === activeGroup)
  const chosen = new Set(selected)
  return <fieldset className={styles.picker} disabled={disabled}>
    <legend>{title} <span className={styles.count}>{selected.length} selected</span></legend>
    {selected.length > 0 && <div className={styles.chips} aria-label={title + ' selections'}>
      {selected.map(id => {
        const c = byId.get(id)
        return <button type="button" key={id} className={styles.chip}
          aria-label={'Remove ' + (c?.label ?? id) + ' from ' + title}
          title={c ? c.detail + ' · ' + c.name : id}
          onClick={() => onChange(selected.filter(x => x !== id))}>
          {c?.label ?? id}{c && <small>{c.detail}</small>} <span aria-hidden="true">×</span>
        </button>
      })}
    </div>}
    <input className={ui.input} type="search" aria-label={'Search ' + title} placeholder="Search by name, country or technical tag" value={query} onChange={e => setQuery(e.target.value)} />
    {!needle && <div className={styles.groupTabs} role="group" aria-label={title + ' groups'}>
      {availableGroups.map(g => <button type="button" key={g}
        className={ui.btn + (activeGroup === g ? ' ' + styles.activeGroup : '')}
        aria-pressed={activeGroup === g} onClick={() => setGroup(g)}>{g}</button>)}
    </div>}
    <div className={styles.options}>
      {visible.length === 0 && <p className={ui.muted}>No matching destinations. Try another group or search.</p>}
      {visible.map(c => <label key={c.id} className={styles.option} title={c.file + ' · ' + c.name}>
        <input type="checkbox" checked={chosen.has(c.id)} onChange={e => onChange(e.target.checked ? [...selected, c.id] : selected.filter(id => id !== c.id))} />
        <span><strong>{c.label}</strong><small className={ui.muted}>{c.detail} · {c.name}</small></span>
      </label>)}
    </div>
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
  const allSelected = draft ? [...draft.destinations.categories, ...draft.destinations.countries] : []
  const destinationCount = allSelected.length + lines(domains).length + lines(ips).length
  const categoryById = new Map(categories.map(c => [c.id, c]))
  const summarize = (ids: string[], extra: string[] = []) => {
    const labels = [...ids.map(id => { const c = categoryById.get(id); return c ? presentation(c).label : id }), ...extra]
    return labels.slice(0, 5).join(', ') + (labels.length > 5 ? ' and ' + (labels.length - 5) + ' more' : '')
  }
  function changeDestinations(ids: string[]) {
    setDraft(p => {
      if (!p) return p
      const countryIds = new Set(categories.filter(c => c.country).map(c => c.id))
      // The API's country flag also covers XTLS network categories. Keep its storage contract.
      return { ...p, destinations: { ...p.destinations,
        countries: ids.filter(id => countryIds.has(id) || (!categories.some(c => c.id === id) && p.destinations.countries.includes(id))),
        categories: ids.filter(id => !countryIds.has(id) && (categories.some(c => c.id === id) || !p.destinations.countries.includes(id))),
      } }
    })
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
    <div className={ui.pageHeader}><div><h1 className={ui.pageTitle}>Routing</h1><p className={ui.pageSubtitle}>Control which destinations users assigned to a profile can reach.</p></div>
      {loaded && <button className={ui.btnPrimary} disabled={busy} onClick={() => open(empty())}>New profile</button>}
    </div>
    {!draft && error && <p role="alert" className={ui.alertError}>{error}</p>}
    {!loaded && !error && <p className={ui.state}>Loading routing profiles…</p>}
    {loaded && <div className={ui.tablePanel}><table className={ui.table}><thead><tr><th>Name</th><th>Mode</th><th>Actions</th></tr></thead>
      <tbody>{profiles.map(p => <tr key={p.id}><td>{p.name}</td><td>{policies[p.mode].title}{p.always_block.length > 0 && <small className={styles.tableDetail}>{p.always_block.length} always blocked</small>}</td><td><div className={ui.cellActions}>
        <button className={ui.btn} disabled={busy} onClick={() => open(p)}>Edit</button>
        {p.id !== 'default' && <button className={ui.btnDanger} disabled={busy} onClick={() => void remove(p.id)}>Delete</button>}
      </div></td></tr>)}</tbody></table></div>}
    {draft && <div className={ui.overlay} role="presentation" onClick={() => { if (!busy) setDraft(null) }}>
      <form className={ui.modal + " " + styles.editor} role="dialog" aria-modal="true" aria-labelledby="routing-title" onClick={e => e.stopPropagation()} onSubmit={e => { e.preventDefault(); void save() }}>
        <div className={ui.modalHeader}><h2 id="routing-title" className={ui.modalTitle}>{draft.id ? 'Edit routing profile' : 'New routing profile'}</h2></div>
        <div className={ui.modalBody}>
          <label className={ui.field}>Profile name<input className={ui.input} required maxLength={100} placeholder="e.g. Work access" disabled={draft.id === 'default' || busy} value={draft.name} onChange={e => setDraft({ ...draft, name: e.target.value })} /></label>
          <fieldset className={styles.policy} disabled={busy}>
            <legend>Access policy</legend>
            {modes.map(mode => <label key={mode} className={styles.policyOption + (draft.mode === mode ? ' ' + styles.policySelected : '')}>
              <input type="radio" name="routing-mode" checked={draft.mode === mode} onChange={() => setDraft({ ...draft, mode })} />
              <span><strong>{policies[mode].title}</strong><small>{policies[mode].description}</small></span>
            </label>)}
          </fieldset>
          {draft.mode !== 'disabled' && <section className={styles.section}>
            <h3>{draft.mode === 'whitelist' ? 'Allowed destinations' : 'Blocked destinations'}</h3>
            <p className={styles.hint}>Select countries, services or categories. A match in any selected destination is enough.</p>
            <CategoryPicker title="Destination categories" items={categories} selected={allSelected} onChange={changeDestinations} disabled={busy} />
            <details className={styles.custom}>
              <summary>Custom domains & IP addresses {lines(domains).length + lines(ips).length > 0 && <span className={styles.count}>{lines(domains).length + lines(ips).length} entered</span>}</summary>
              <div className={styles.customFields}>
                <label className={ui.field}>Domains (one per line)<textarea rows={3} className={ui.input} placeholder={'example.com\nexample.org'} disabled={busy} value={domains} onChange={e => setDomains(e.target.value)} /><span className={ui.fieldHint}>Includes subdomains. Enter hostnames, not URLs.</span></label>
                <label className={ui.field}>IP addresses or CIDR ranges (one per line)<textarea rows={3} className={ui.input} placeholder={'203.0.113.10\n198.51.100.0/24'} disabled={busy} value={ips} onChange={e => setIps(e.target.value)} /></label>
              </div>
            </details>
            {draft.mode === 'whitelist' && destinationCount === 0 && <p className={ui.alertWarning}>No destinations selected. This policy blocks all traffic.</p>}
          </section>}
          <section className={styles.section}>
            <h3>Always blocked</h3>
            <p className={styles.hint}>These rules take priority over the access policy, even when all destinations are allowed.</p>
            <CategoryPicker title="Always blocked categories" items={categories.filter(c => !c.country)} selected={draft.always_block} onChange={value => setDraft({ ...draft, always_block: value })} disabled={busy} />
          </section>
          <section className={styles.summary} aria-label="Policy summary">
            <h3>Policy summary</h3>
            <p>{draft.mode === 'disabled' ? 'Allow all destinations.' : draft.mode === 'blocklist'
              ? 'Block ' + destinationCount + ' selected destination entries; allow everything else.'
              : 'Allow only ' + destinationCount + ' selected destination entries; block everything else.'}</p>
            {draft.mode !== 'disabled' && destinationCount > 0 && <p>{summarize(allSelected, [...lines(domains), ...lines(ips)])}</p>}
            <p>{draft.always_block.length ? 'Always block ' + draft.always_block.length + ' selected categories, even if allowed above.' : 'No additional always-blocked categories.'}</p>
            {draft.always_block.length > 0 && <p>{summarize(draft.always_block)}</p>}
          </section>
          {error && <p role="alert" className={ui.alertError}>{error}</p>}
        </div>
        <div className={ui.modalFooter}><button type="button" className={ui.btn} disabled={busy} onClick={() => setDraft(null)}>Cancel</button><button type="submit" className={ui.btnPrimary} disabled={busy}>{busy ? 'Applying…' : 'Save'}</button></div>
      </form>
    </div>}
  </div>
}
