import { test, expect } from '@playwright/test'
import { openAs, SUPER_ADMIN } from './helpers'

test.use({ serviceWorkers: 'block' })

const categories = [
  { id: 'xtls:geoip-full:ir', name: 'ir', source: 'XTLS', file: 'geoip-full.dat', country: true },
  { id: 'xtls:geoip-full:in-cn@ctcc', name: 'in-cn@ctcc', source: 'XTLS', file: 'geoip-full.dat', country: true },
  { id: 'chocolate4u:geosite:telegram', name: 'telegram', source: 'Chocolate4U', file: 'geosite.dat', country: false },
  { id: 'chocolate4u:security:malware', name: 'malware', source: 'Chocolate4U', file: 'security.dat', country: false },
]

test('routing editor explains policies and preserves API destination buckets', async ({ page }) => {
  let saved: unknown
  const profile = { id: 'default', name: 'Default', mode: 'disabled', destinations: { domains: [], ips: [], countries: [], categories: [] }, always_block: [] }
  await page.route('**/api/v1/routing/**', async route => {
    const url = route.request().url()
    if (route.request().method() === 'POST') {
      saved = route.request().postDataJSON()
      await route.fulfill({ status: 204 })
    } else if (url.endsWith('/categories')) await route.fulfill({ json: categories })
    else if (url.endsWith('/options')) await route.fulfill({ json: [{ id: 'default', name: 'Default' }] })
    else await route.fulfill({ json: [profile] })
  })
  await openAs(page, SUPER_ADMIN, '/routing')
  await page.getByRole('button', { name: 'New profile' }).click()
  const dialog = page.getByRole('dialog')
  await dialog.getByLabel('Profile name').fill('Work')
  await dialog.getByRole('radio', { name: /Block selected destinations/ }).check()
  const picker = dialog.getByRole('group', { name: /Destination categories/ }).filter({ has: dialog.getByRole('searchbox', { name: 'Search Destination categories' }) })
  await picker.getByRole('button', { name: 'Countries', exact: true }).click()
  await picker.getByRole('checkbox', { name: /Iran/ }).check()
  await picker.getByRole('button', { name: 'Network & protocols' }).click()
  await picker.getByRole('checkbox', { name: /China Telecom/ }).check()
  await picker.getByRole('searchbox').fill('telegram')
  await picker.getByRole('checkbox', { name: /Telegram/ }).check()
  await picker.getByRole('button', { name: 'Remove Iran from Destination categories' }).click()
  await dialog.getByRole('searchbox', { name: 'Search Always blocked categories' }).fill('malware')
  await dialog.getByRole('checkbox', { name: /Malware/ }).check()
  await expect(dialog.getByRole('region', { name: 'Policy summary' })).toContainText('Block 2 selected destination entries')
  await dialog.getByRole('button', { name: 'Save', exact: true }).click()
  await expect(dialog).toHaveCount(0)
  expect(saved).toMatchObject({ name: 'Work', mode: 'blocklist', destinations: { countries: ['xtls:geoip-full:in-cn@ctcc'], categories: ['chocolate4u:geosite:telegram'] }, always_block: ['chocolate4u:security:malware'] })
})
