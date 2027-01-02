import { useMutation, useQuery } from '@tanstack/react-query'
import { createSignal, deleteSignal, getSignals, updateSignal } from '../api/signals'
import type { SignalRequest } from '../api/signals'
import type { Signal } from '../types'
import { useListChange, withSaved } from './useListChange'

const SIGNALS_KEY = ['signals']

export function useSignals() {
  return useQuery({ queryKey: SIGNALS_KEY, queryFn: getSignals })
}

export function useCreateSignal() {
  const onMutate = useListChange<Signal>(SIGNALS_KEY)
  return useMutation({
    mutationFn: (request: SignalRequest) => createSignal(request),
    onMutate,
    onSuccess: (saved, _, changeList) => changeList((signals) => withSaved(signals, saved)),
  })
}

export function useUpdateSignal() {
  const onMutate = useListChange<Signal>(SIGNALS_KEY)
  return useMutation({
    mutationFn: ({ id, request }: { id: number; request: SignalRequest }) => updateSignal(id, request),
    onMutate,
    onSuccess: (saved, _, changeList) => changeList((signals) => withSaved(signals, saved)),
  })
}

export function useDeleteSignal() {
  const onMutate = useListChange<Signal>(SIGNALS_KEY)
  return useMutation({
    mutationFn: (id: number) => deleteSignal(id),
    onMutate,
    onSuccess: (_, id, changeList) => changeList((signals) => signals.filter((signal) => signal.id !== id)),
  })
}
