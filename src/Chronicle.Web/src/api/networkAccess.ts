import client from './client'
import type { ApiResponse } from '@/types'

export interface NetworkAccessInput {
  allowed: string[]
  blocked: string[]
  proxies: string[]
}

export interface NetworkAccess extends NetworkAccessInput {
  yourAddress: string | null
  localNetworks: string[]
  /** True when Security:NetworkAccessDisabled switches the rules off. */
  disabled: boolean
}

export async function getNetworkAccess(): Promise<NetworkAccess> {
  const { data } = await client.get<ApiResponse<NetworkAccess>>('/settings/network-access')
  return data.data!
}

export async function saveNetworkAccess(input: NetworkAccessInput): Promise<NetworkAccess> {
  const { data } = await client.put<ApiResponse<NetworkAccess>>('/settings/network-access', input)
  return data.data!
}
