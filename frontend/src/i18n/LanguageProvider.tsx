import { useEffect, useState } from 'react'
import type { ReactNode } from 'react'
import { I18nContext, STORAGE_KEY, detectLang } from './context'
import type { Lang } from './context'
import { en } from './en'
import type { Messages } from './en'
import { tr } from './tr'

const DICTIONARIES: Record<Lang, Messages> = { en, tr }

export function LanguageProvider({ children }: { children: ReactNode }) {
  const [lang, setLangState] = useState<Lang>(detectLang)

  useEffect(() => {
    document.documentElement.lang = lang
  }, [lang])

  function setLang(next: Lang) {
    localStorage.setItem(STORAGE_KEY, next)
    setLangState(next)
  }

  return <I18nContext.Provider value={{ lang, t: DICTIONARIES[lang], setLang }}>{children}</I18nContext.Provider>
}
