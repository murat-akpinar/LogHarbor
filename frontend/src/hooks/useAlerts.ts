import { useMutation, useQuery } from '@tanstack/react-query'
import { acknowledgeAlert, createAlert, deleteAlert, getAlerts, resumeAlert, updateAlert } from '../api/alerts'
import type { AlertRequest } from '../api/alerts'
import type { AlertRule } from '../types'
import { useListChange, withSaved } from './useListChange'

const ALERTS_KEY = ['alerts']

/** Polled at the rate the server evaluates rules: the dashboard's alarm state is read from
 *  these rows, and a state that only refreshed on navigation would be a state nobody sees. */
export function useAlerts() {
  return useQuery({ queryKey: ALERTS_KEY, queryFn: getAlerts, refetchInterval: 60_000 })
}

export function useCreateAlert() {
  const onMutate = useListChange<AlertRule>(ALERTS_KEY)
  return useMutation({
    mutationFn: (request: AlertRequest) => createAlert(request),
    onMutate,
    onSuccess: (saved, _, changeList) => changeList((alerts) => withSaved(alerts, saved)),
  })
}

export function useUpdateAlert() {
  const onMutate = useListChange<AlertRule>(ALERTS_KEY)
  return useMutation({
    mutationFn: ({ id, request }: { id: number; request: AlertRequest }) => updateAlert(id, request),
    onMutate,
    onSuccess: (saved, _, changeList) => changeList((alerts) => withSaved(alerts, saved)),
  })
}

export function useDeleteAlert() {
  const onMutate = useListChange<AlertRule>(ALERTS_KEY)
  return useMutation({
    mutationFn: (id: number) => deleteAlert(id),
    onMutate,
    onSuccess: (_, id, changeList) => changeList((alerts) => alerts.filter((alert) => alert.id !== id)),
  })
}

/** Silences a firing rule for a while, or lifts the silence (minutes null). */
export function useAcknowledgeAlert() {
  const onMutate = useListChange<AlertRule>(ALERTS_KEY)
  return useMutation({
    mutationFn: ({ id, minutes }: { id: number; minutes: number | null }) =>
      minutes === null ? resumeAlert(id) : acknowledgeAlert(id, minutes),
    onMutate,
    onSuccess: (saved, _, changeList) => changeList((alerts) => withSaved(alerts, saved)),
  })
}
