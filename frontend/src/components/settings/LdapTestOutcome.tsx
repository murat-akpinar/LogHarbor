import { useI18n } from '../../i18n'
import type { LdapServerTest, LdapTestOutcome as Outcome, LdapTestResult } from '../../types'

function ServerOutcome({ outcome, withheld = false, insecure }: {
  outcome: Outcome
  withheld?: boolean
  insecure: boolean
}) {
  const { t } = useI18n()
  return (
    <>
      {withheld ? (
        <p className="text-fg">{t.settings.ldapTestWithheld}</p>
      ) : (
        <p className={outcome.succeeded ? 'text-accent' : 'text-level-warning'}>
          {outcome.succeeded
            ? t.settings.ldapTestOk(outcome.role ?? '')
            : outcome.bound
              ? t.settings.ldapTestNoRole
              : t.settings.ldapTestFailed}
        </p>
      )}
      {(outcome.bound || withheld) && !outcome.certificateVerified && !insecure && (
        <p className="mt-2 text-level-warning">{t.settings.ldapTestUnverified}</p>
      )}
      {outcome.nestedGroupsProblem && (
        <p className="mt-2 break-words text-level-warning">
          {t.settings.ldapTestNestedGroupsProblem(outcome.nestedGroupsProblem)}
        </p>
      )}
      {outcome.groups.length > 0 && (
        <ul className="mt-2 space-y-0.5 font-mono text-fg-muted">
          {outcome.groups.map((group, index) => (
            // two names can be the same once the server has cleaned them
            <li key={index} className="truncate">
              {group}
            </li>
          ))}
        </ul>
      )}
      {outcome.groupsOmitted > 0 && (
        <p className="mt-2 text-fg-muted">{t.settings.ldapTestGroupsOmitted(outcome.groupsOmitted)}</p>
      )}
      {outcome.detail && !withheld && <p className="mt-2 wrap-anywhere text-fg-subtle">{outcome.detail}</p>}
    </>
  )
}

const BOX = 'rounded-lg border border-border bg-surface-inset p-3 text-xs'

/** What the Test button found: one answer, or one for each server so that a broken spare shows. */
export function LdapTestOutcome({ result, insecure }: { result: LdapTestResult; insecure: boolean }) {
  if (!result.servers) {
    return (
      <div className={`mt-3 ${BOX}`}>
        <ServerOutcome outcome={result} insecure={insecure} />
      </div>
    )
  }
  return (
    <ul className="mt-3 flex flex-col gap-2">
      {result.servers.map((server: LdapServerTest) => (
        <li key={server.host} aria-label={server.host} className={BOX}>
          <p className="mb-1 font-medium wrap-anywhere text-fg">{server.host}</p>
          <ServerOutcome outcome={server} withheld={server.passwordWithheld} insecure={insecure} />
        </li>
      ))}
    </ul>
  )
}
