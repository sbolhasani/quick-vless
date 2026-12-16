import type { RoutingCategory, RoutingMode } from '@/types'

export const policies: Record<RoutingMode, { title: string; description: string }> = {
  disabled: { title: 'Allow all destinations', description: 'Allow all traffic except the Always blocked rules.' },
  blocklist: { title: 'Block selected destinations', description: 'Allow everything except selected destinations and Always blocked rules.' },
  whitelist: { title: 'Allow only selected destinations', description: 'Block everything else. Always blocked rules still take priority.' },
}

export const groups = ['Countries', 'Apps & services', 'Content & security', 'Network & protocols', 'Other categories'] as const
export type CategoryGroup = typeof groups[number]

const countryNames = new Intl.DisplayNames(['en'], { type: 'region', fallback: 'none' })
const names: Record<string, string> = {
  'category-ads-all': 'Advertising & trackers', ads: 'Advertising', malware: 'Malware',
  phishing: 'Phishing', cryptominers: 'Cryptocurrency mining', nsfw: 'Adult content',
  bittorrent: 'BitTorrent', private: 'Private IP addresses', doh: 'DNS over HTTPS',
  'geolocation-!cn': 'Domains outside China', 'category-ir': 'Iranian domains',
  'in-cn': 'China regional direct-access list', 'in-ir': 'Iran regional direct-access list',
  'in-ru': 'Russia regional direct-access list', 'in-cn@ctcc': 'China Telecom',
  'in-cn@cucc': 'China Unicom', 'in-cn@cmcc': 'China Mobile',
  'blacklist-ir': 'Iran regional blocklist', 'blacklist-ru': 'Russia regional blocklist',
  youtube: 'YouTube', github: 'GitHub', whatsapp: 'WhatsApp', tiktok: 'TikTok',
  cloudflare: 'Cloudflare', cloudfront: 'CloudFront', openai: 'OpenAI',
  telegram: 'Telegram', instagram: 'Instagram', facebook: 'Facebook',
  'category-social-media': 'Social media', social: 'Social media',
  'category-games': 'Games', 'category-ai': 'AI services', 'category-ai-chat': 'AI chat services',
  'category-porn': 'Adult content', 'category-malware': 'Malware', 'category-phishing': 'Phishing',
  sanctioned: 'Sanctioned services', anycast: 'Anycast networks', tor: 'Tor exit nodes',
}

export function presentation(c: RoutingCategory): { label: string; group: CategoryGroup } {
  const tag = c.name.toLowerCase()
  const isIp = c.file.startsWith('geoip') || c.file === 'security-ip.dat'
  const country = isIp && /^[a-z]{2}$/.test(tag) ? countryNames.of(tag.toUpperCase()) : undefined
  if (country) return { label: country, group: 'Countries' }
  const label = names[tag] ?? tag.replace(/[-_]/g, ' ').replace(/\b[a-z]/g, ch => ch.toUpperCase())
  if (c.file === 'security.dat' || c.file === 'security-ip.dat' ||
      /(?:^|[-_])ads(?:$|[-_])|malware|phishing|cryptominer|porn|nsfw|adult|tracker|sanction/.test(tag))
    return { label, group: 'Content & security' }
  if (/^(?:telegram|twitter|facebook|google|netflix|instagram|whatsapp|youtube|tiktok|github|microsoft|amazon|bing|openai)$/.test(tag))
    return { label, group: 'Apps & services' }
  if (isIp || c.source === 'Xray Core' || /^(?:category-)?(?:cdn|network|dns|proxy|vpn|speedtest|ntp)|^private$/.test(tag))
    return { label, group: 'Network & protocols' }
  if (/^(?:geo(?:location)?-|tld-)|!/.test(tag)) return { label, group: 'Other categories' }
  return { label, group: 'Apps & services' }
}

export function categoryDetail(c: RoutingCategory): string {
  return c.source === 'Xray Core' ? 'Protocol detection' : c.source + ' · ' + (c.file.includes('site') || c.file === 'security.dat' ? 'Domains' : 'IP addresses')
}
