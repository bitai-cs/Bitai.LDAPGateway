# Pending tasks (outside the RabbitMQ plan)

Items found during the RabbitMQ spikes that need follow-up by the development team. They are NOT part of
`plan.md` scope; the plan only references them.

## PT-1 – Review how `Bitai.LDAPHelper` changes a password (`MustChangeAtNextLogon`)

**Status:** open · **Found:** 2026-12-04 (spike S2/S2b) · **Priority:** to be assigned by the owner

**What was observed** (test Samba AD at 10.0.0.200, through the gateway's own code path:
`BitaiLdapHelperProvider.SetMsAdUserPasswordAsync` -> `AccountManager.SetMsADUserAccountPassword` with the Novell adapter):

| Case | Result |
|---|---|
| `mustChangeAtNextLogon=false` | One LDAP write (`uSNChanged` +1); `pwdLastSet` = time of the change. As expected. |
| `mustChangeAtNextLogon=true` | **Two writes** (`uSNChanged` +2) and the final `pwdLastSet` is **a timestamp, not 0**. Same on accounts with and without `DONT_EXPIRE_PASSWORD`. |
| Direct raw LDAP `replace pwdLastSet=0` on the same account/server | Accepted and persisted (`pwdLastSet = 0`). |
| `mustChangeAtNextLogon=true` called twice in a row | Second call = one write (the account does not stay in "must change" state). |

**Why it matters:** with the helper, the "user must change the password at next logon" flag does not appear to take effect on this server,
although the API reports success. Either the helper's implementation is wrong/incomplete, or Samba reacts differently from Microsoft AD.

**To do**
1. Read the `Bitai.LDAPHelper` source of `AccountManager.SetMsADUserAccountPassword`: which attributes it writes, in which order, and how it encodes `pwdLastSet`
   (0 vs -1) for the must-change case. Identify the second write.
2. Reproduce on a **Microsoft AD** (not only Samba) to decide whether it is a helper bug or a Samba difference.
3. Check whether the two writes can leave a partial state if the process crashes between them (password changed, flag not applied).
4. Decide the fix (helper change / gateway workaround) and add a functional test that asserts `pwdLastSet = 0` after `mustChangeAtNextLogon=true`.
5. If the behaviour is confirmed, document it in the API docs for `SetMsAdUserPassword`.

**Reproduction:** `spikes/Bitai.LDAPGateway.Spikes` -> `dotnet run -- --s2` and `dotnet run -- --s2raw` (credentials in user-secrets).

**Relation to the RabbitMQ plan:** because of this, the plan does NOT verify orphan `AccountPasswordChanged` intents (decision S2b); they are
published unverified with `Origin=Reconciled`, `Verified=false`. Re-open that decision only if this task shows a reliable observable effect.

## PT-2 – Bind account format for the Novell adapter

**Status:** open (documentation) · **Found:** 2026-12-04

Through the Novell adapter the profile `BindAccountName` works as `DOMAIN\user` (`BITAIVA\test.user`) but `user@domain` returns *Invalid Credentials*,
while a raw LDAPS bind accepts the UPN. Document the required format in the profile configuration docs / validator message.

## PT-3 – Samba vs Microsoft AD

**Status:** open · Spike S2/S2b results come from Samba AD (accepted for now). Repeat the password and `pwdLastSet` checks on a Microsoft AD before production.

## PT-4 – context-mode plugin

**Status:** done 2026-12-04 – updated 2.2.4 -> 2.2.6 (the `context.db` v9/v7 schema mismatch). Takes effect after restarting Claude Code.
