import { createContext, useContext } from 'react'
import type { Messages } from './en'

export type Lang = 'en' | 'tr'

export const STORAGE_KEY = 'logharbor-lang'

/** localStorage choice wins; otherwise a Turkish browser gets tr, everyone else en. */
export function detectLang(): Lang {
  const stored = localStorage.getItem(STORAGE_KEY)
  if (stored === 'en' || stored === 'tr') return stored
  return navigator.language.toLowerCase().startsWith('tr') ? 'tr' : 'en'
}

interface I18nValue {
  lang: Lang
  t: Messages
  setLang: (lang: Lang) => void
}

export const I18nContext = createContext<I18nValue | null>(null)

export function useI18n(): I18nValue {
  const value = useContext(I18nContext)
  if (!value) throw new Error('useI18n must be used inside LanguageProvider')
  return value
}
