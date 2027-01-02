import { useState } from 'react'
import type { ChangeEvent } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { deleteLdapCertificate, getLdapCertificates, uploadLdapCertificate } from '../../api/settings'
import { useI18n } from '../../i18n'
import { watchEntry } from '../../hooks/useListChange'
import { formatTimestamp } from '../../lib/dates'
import { displayName } from '../../lib/serviceMap'
import type { LdapCertificate as StoredCertificate } from '../../types'
import { Button } from '../ui/Button'
import { ErrorState, Skeleton } from '../ui/States'

const CERTIFICATE_KEY = ['settings', 'ldap-certificate']
const ERROR_ID = 'ldap-certificate-error'

// The server's own limit. Checked here only to answer sooner; the server decides.
const MAX_KILOBYTES = 64

function StoredCertificateRow({ certificate }: { certificate: StoredCertificate }) {
  const { t, lang } = useI18n()
  const expired = new Date(certificate.notAfter).getTime() < Date.now()
  const date = formatTimestamp(certificate.notAfter, lang)
  return (
    <li className="text-xs text-fg-muted">
      <p className="text-sm wrap-anywhere text-fg">{certificate.subject}</p>
      <p className={expired ? 'font-medium text-level-error' : ''}>
        {expired ? t.settings.ldapCertificateExpired(date) : t.settings.ldapCertificateExpires(date)}
      </p>
      <p>
        {t.settings.ldapCertificateFingerprint}{' '}
        <span className="font-mono break-all">{certificate.sha256}</span>
      </p>
    </li>
  )
}

/**
 * The CA certificate the directory is checked against. Outside the settings form because it is
 * stored by its own request: inside, "Save directory settings" would seem to include it.
 *
 * The chosen file belongs to the card, whose Test button tries it before it is uploaded.
 */
export function LdapCertificate({
  file,
  onFileChange,
  onStoredChange,
  disabled,
}: {
  file: File | null
  onFileChange: (file: File | null) => void
  /** Called after an upload or a deletion. */
  onStoredChange: () => void
  disabled: boolean
}) {
  const { t } = useI18n()
  const queryClient = useQueryClient()
  const stored = useQuery({ queryKey: CERTIFICATE_KEY, queryFn: getLdapCertificates })
  const [tooLarge, setTooLarge] = useState<string | null>(null)

  /** An answer still on its way describes what was stored before, and must not overwrite this. */
  async function showStored(certificates: StoredCertificate[], isSameEntry: () => boolean) {
    onStoredChange()
    await queryClient.cancelQueries({ queryKey: CERTIFICATE_KEY })
    if (isSameEntry()) queryClient.setQueryData(CERTIFICATE_KEY, { certificates })
    else void queryClient.invalidateQueries({ queryKey: CERTIFICATE_KEY })
  }

  const onMutate = () => watchEntry(queryClient, CERTIFICATE_KEY)
  const upload = useMutation({
    mutationFn: uploadLdapCertificate,
    onMutate,
    onSuccess: async (saved, _, isSameEntry) => {
      await showStored(saved.certificates, isSameEntry)
      onFileChange(null)
    },
  })
  const remove = useMutation({
    mutationFn: deleteLdapCertificate,
    onMutate,
    onSuccess: (_, _sent, isSameEntry) => showStored([], isSameEntry),
  })
  const busy = upload.isPending || remove.isPending

  function choose(next: File | null) {
    upload.reset()
    remove.reset()
    const oversized = next !== null && next.size > MAX_KILOBYTES * 1024
    setTooLarge(oversized ? displayName(next.name) : null)
    onFileChange(oversized ? null : next)
  }

  function handleChoice(event: ChangeEvent<HTMLInputElement>) {
    const next = event.target.files?.[0]
    if (next) choose(next)
    // the browser reports no change when the same file is picked again, such as one just corrected
    event.target.value = ''
  }

  function handleUpload(chosen: File) {
    // asks unless it is known that nothing is stored: one that cannot be read is replaced too
    const nothingStored = stored.isSuccess && certificates.length === 0
    if (!nothingStored && !window.confirm(t.settings.ldapCertificateReplaceConfirm)) return
    upload.mutate(chosen)
  }

  function handleDelete() {
    if (!window.confirm(t.settings.ldapCertificateDeleteConfirm)) return
    upload.reset()
    setTooLarge(null)
    remove.mutate()
  }

  const certificates = stored.data?.certificates ?? []
  const failure = tooLarge !== null
    ? t.settings.ldapCertificateTooLarge(tooLarge, MAX_KILOBYTES)
    : (upload.error ?? remove.error)?.message

  return (
    <div className="flex flex-col gap-3 border-t border-border pt-3">
      <div>
        <p className="text-sm font-medium text-fg">{t.settings.ldapCertificateTitle}</p>
        <p className="mt-1 text-xs text-fg-muted">{t.settings.ldapCertificateHint}</p>
      </div>

      {stored.isPending && <Skeleton className="h-13 w-full" />}
      {stored.error && <ErrorState message={stored.error.message} onRetry={() => stored.refetch()} />}
      {stored.isSuccess && certificates.length === 0 && (
        <p className="text-xs text-fg-muted">{t.settings.ldapCertificateNone}</p>
      )}
      {stored.isSuccess && certificates.length > 0 && (
        <ul className="flex flex-col gap-3">
          {certificates.map((certificate) => (
            <StoredCertificateRow key={certificate.sha256} certificate={certificate} />
          ))}
        </ul>
      )}

      <div className="flex flex-wrap items-center gap-2">
        {/* the browser's own file field speaks the browser's language and forgets the name once it
            is cleared, so the input is hidden from sight only and its label is the button */}
        <label className="relative rounded-lg border border-border-strong bg-surface px-3 py-1.5 text-sm font-medium text-fg transition-all duration-200 hover:bg-surface-hover has-focus-visible:ring-2 has-focus-visible:ring-accent/40 has-disabled:opacity-50">
          {t.settings.ldapCertificateChoose}
          <input
            type="file"
            accept=".pem,.crt,.cer"
            onChange={handleChoice}
            disabled={disabled || busy}
            aria-describedby={failure ? ERROR_ID : undefined}
            className="sr-only"
          />
        </label>
        {file && (
          <>
            <Button onClick={() => handleUpload(file)} disabled={disabled || busy}>
              {upload.isPending ? t.settings.ldapCertificateUploading : t.settings.ldapCertificateUpload}
            </Button>
            <Button variant="ghost" onClick={() => choose(null)} disabled={busy}>
              {t.common.cancel}
            </Button>
          </>
        )}
        {/* also when the stored one cannot be read: deleting it is a way out of that */}
        {(certificates.length > 0 || stored.error) && (
          <Button variant="danger" onClick={handleDelete} disabled={busy}>
            {t.settings.ldapCertificateDelete}
          </Button>
        )}
      </div>

      <div role="status" className="text-xs wrap-anywhere empty:hidden">
        {file && !disabled && (
          <span className="text-level-warning">{t.settings.ldapCertificateUnsaved(displayName(file.name))}</span>
        )}
        {upload.isSuccess && !file && <span className="text-accent">{t.settings.ldapCertificateUploaded}</span>}
      </div>
      {failure && (
        <p id={ERROR_ID} role="alert" className="text-xs wrap-anywhere text-level-error">
          {failure}
        </p>
      )}
    </div>
  )
}
