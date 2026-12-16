import { useEffect, useState } from 'react'
import { routingApi } from '@/services/api'
import type { RoutingOption } from '@/types'

export function useRoutingOptions() {
  const [options, setOptions] = useState<RoutingOption[] | null>(null)
  useEffect(() => {
    let active = true
    routingApi.options().then(value => { if (active && Array.isArray(value)) setOptions(value) }).catch(() => undefined)
    return () => { active = false }
  }, [])
  return options
}
