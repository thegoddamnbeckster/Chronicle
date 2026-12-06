import client from './client'

export interface RecordStateCount { pluginId: string; state: string; count: number }
export interface RecordGroupFailure { pluginId: string; groupKey: string; lastError: string | null }
export interface RecordsSummary {
  records: RecordStateCount[]
  groups: RecordStateCount[]
  failedGroups: RecordGroupFailure[]
}

/** What each plugin's record job holds, by state (administrators only). */
export async function getRecordsSummary(): Promise<RecordsSummary> {
  const { data } = await client.get('/records/summary')
  return data.data
}

/** Puts a plugin's failed records back in the queue; returns how many. */
export async function retryFailedRecords(pluginId: string): Promise<number> {
  const { data } = await client.post(`/records/${encodeURIComponent(pluginId)}/retry-failed`)
  return data.data.requeued
}
