# Sent Email Import

This folder contains the implementation of the **Sent Email Import** feature for Microsoft 365 Analytics & Insights.

## Overview

`SentEmailImporter` reads sent items from each user's mailbox via Microsoft Graph and stores one row per
message in the `SentEmails` table, with each recipient stored as a row in the `SentEmailRecipients`
join table. Optional sentiment scoring is performed via Azure AI Language (Text Analytics) when a
Cognitive Services configuration is present.

For each user with an email address in the analytics database, the importer:

1. Loads the user's `sentitems` mail folder using the Graph delta query
   (`/users/{upn}/mailFolders/sentitems/messages/delta`), up to a per-cycle bound (see *Bounded reads* below).
2. Persists the delta token via `IDeltaTokenStore` so subsequent runs only fetch new messages - only after
   the messages it covers have been saved.
3. Inserts one `SentEmails` row per message and one `SentEmailRecipients` row per distinct recipient.
4. Optionally calls Azure AI Language to compute a positive sentiment score for the message body.

Mailboxes that cannot be accessed (for example, unlicensed users or mailboxes restricted by
ApplicationAccessPolicy) are logged as warnings and skipped; the import continues for the remaining
users.

## Required Graph permissions

This feature requires an additional **application** permission beyond the base solution permissions.
Admin consent is required. Which one depends on whether sentiment scoring is on (Azure AI Language
configured):

| API   | Permission         | When                  | Reason                                                                                                   |
|-------|--------------------|-----------------------|----------------------------------------------------------------------------------------------------------|
| Graph | Mail.ReadBasic.All | Sentiment scoring off | Read the subject, sender, recipients and sent time of messages in each user's `sentitems` folder via the delta query. |
| Graph | Mail.Read          | Sentiment scoring on  | Also read message bodies, which sentiment scoring sends to Azure AI Language.                            |

Mail.Read also satisfies the import when sentiment scoring is off. The importer skips itself when its
token carries none of Mail.Read, Mail.ReadBasic, Mail.ReadBasic.All or Mail.ReadWrite.

> **Note:** these application permissions grant the runtime app registration read access to **all**
> mailboxes in the tenant. To limit which mailboxes the importer can read, restrict the grant with an
> Exchange Online application access policy (`New-ApplicationAccessPolicy -AccessRight RestrictAccess`)
> scoped to the runtime service principal. Microsoft positions
> [RBAC for Applications](https://learn.microsoft.com/exchange/permissions-exo/application-rbac) as the
> replacement for application access policies, but its grants are additive: they cannot restrict an
> Entra consent, and this build's importer looks for the Entra mail permission in its token, so an
> RBAC-only setup makes the import skip itself.

The base solution permissions (e.g. `User.Read.All`, `Reports.Read.All`, etc.) are documented in the
[Prerequisites](https://github.com/pnp/Microsoft365-Analytics-Insights/wiki/Prerequisites) wiki page.

## Configuration

The importer is invoked from the Office 365 activity importer web job when sent-email import is
enabled. Relevant settings:

- **Which mailboxes are read** – Every user in the analytics database with a mail address, within
  `UserGroupsFilter`, whether or not their account can sign in: an Exchange shared mailbox's account is
  disabled by design, and so is a leaver's whose mailbox is kept, yet both can still send mail. A user
  whose mailbox Graph can't find (HTTP 404: a deleted account, or one with no Exchange Online mailbox) is
  remembered in a no-mailbox skip list and not asked for again until the next full sweep, every
  `SentEmailNoMailboxRetryHours` (default 24; 0 checks every mailbox every cycle).
- **Time limit** – At least one Graph call is made per mailbox per cycle, so sent email runs after every other import in the
  cycle, for at most `SentEmailMaxMinutesPerCycle` minutes (default 60; 0 means no limit; a negative or non-numeric value means
  the default). When the time is up no further mailbox is started, the ones being read are finished and saved, and the next cycle
  carries on with the ones not reached before starting again at the first user. So on a tenant whose mailboxes don't all fit
  in one cycle, sent email lags by the number of cycles a full round takes. A throttling wait (`Retry-After`) that would outlast
  the limit ends the run instead of being waited for, and a request still unanswered 5 minutes after the limit is cancelled;
  neither counts as a failed mailbox. The position is one row, `SentEmailImportPosition`, in the `SentEmails` partition: the ID of
  the user the last run got to, present only while a round is part-way through. Delete it to start again at the first user.
- **Cognitive Services (optional)** – Set `CognitiveEndpoint` and `CognitiveKey` in app settings to
  enable sentiment scoring (`SentEmail.CognitiveScore`). When not configured, messages are imported
  without a sentiment score.
- **Delta tokens** – Stored per user (`SentEmails-{userPrincipalName}`) via `IDeltaTokenStore`. To
  force a full re-scan for a user, clear that user's delta token (and `SentEmailsNextPage-{userPrincipalName}`,
  if present). A token Graph rejects as expired or reset (HTTP 410, `syncStateNotFound`, or
  `Request_UnsupportedQuery`; for a saved continuation link, any 400 or 410) is discarded automatically and
  the mailbox is read again from the start.
- **Bounded reads** – One mailbox read returns at most 1,000 messages per import cycle (200 when message
  bodies are read for sentiment scoring). A first read of a large Sent Items folder therefore spreads over
  several cycles: the Graph `@odata.nextLink` it stopped at is saved under `SentEmailsNextPage-{userPrincipalName}`
  once that cycle's messages are in SQL, and the next cycle continues from it (a delta token the read began from
  is retired until the round finishes - the two keys are never set together). Ordinary incremental reads fit
  in one cycle and are unaffected.
- **Checkpoint writes** – The checkpoints of a chunk of mailboxes whose messages are saved are written in one
  Azure Table batch (`ISentEmailBatchCheckpointCommitter`; up to 100 rows per transaction) rather than one write per
  mailbox. If a batch fails, each mailbox is committed on its own, so one failure never withholds another's checkpoint.
- **Without a Storage account** – checkpoints are kept in one in-memory store for the life of the web job process
  (a `SentEmailStateDegraded` warning says so, once). Progress survives from cycle to cycle but not a restart, after which
  every mailbox is read again from the start of its sent items.
- **Quarantine** – A mailbox whose save or checkpoint write fails on 3 cycles in a row is quarantined for 24 hours: it is
  not read, its failure no longer fails the section, and a
  `SentEmailMailboxQuarantined` error names its user id. Its checkpoint is left as it was. State is one row,
  `SentEmailMailboxQuarantine`, in the `SentEmails` partition, keyed by user id; delete it to release every mailbox. If every mailbox
  in a chunk fails, that is the database or storage failing and nothing is counted against any mailbox.
- **Messages with no usable sent date** – `sent_date` is a SQL `datetime` (from 1753), so a message with no `sentDateTime`
  is skipped and counted (`skippedNoSentDate` in the chunk's log line) rather than stored with an invented date. The read does
  not ask for another date field: changing a stored delta token's `$select` is not safe.

## Logging

One `SentEmailChunk:` line per chunk of mailboxes (Warning when anything failed or was skipped): mailboxes, loaded, committed,
failed, quarantined, messages, inserted, recipients, and the milliseconds spent loading, resolving addresses, checking existing
keys, scoring, persisting and writing checkpoints. A mailbox that fails is logged on its own, by user id - never by UPN.

One `SentEmailTimeLimit:` line (Information) per run that stopped at its time limit: mailboxes read, remaining and to read, the
limit, and whether the time was up (`limitReached`) or Graph asked for a longer wait than was left (`throttledPastLimit`).
`SentEmailPositionUnavailable:` (Warning) means the state store could not read or write where the next run starts; the run goes on.

## Data model

A sent message is normalised across two tables so the message-level fields are stored once,
regardless of how many recipients the message had.

### `sent_emails` (one row per message)

| Column          | Description                                                  |
|-----------------|--------------------------------------------------------------|
| GraphMessageId  | Graph message ID (unique).                                   |
| Subject         | Message subject (truncated to 1000 characters).              |
| SentDate        | `sentDateTime` from Graph.                                   |
| FromAddressID   | FK to `EmailAddresses` for the sender.                       |
| UserID          | FK to the sending `User`.                                    |
| CognitiveScore  | Optional positive-sentiment score (0.0–1.0).                 |

### `sent_email_recipients` (one row per recipient of each message)

| Column             | Description                                          |
|--------------------|------------------------------------------------------|
| SentEmailID        | FK to `sent_emails` (cascade delete).                |
| RecipientAddressID | FK to `EmailAddresses` for the recipient.            |

A unique index on `(sent_email_id, recipient_address_id)` prevents the same recipient from being
recorded twice for the same message.

### `email_addresses`

Lookup table for sender and recipient email addresses, shared by `from_address_id` on `sent_emails`
and `recipient_address_id` on `sent_email_recipients`.

The User Scope purge removes a recipient address when deleting its last reference, in the same SQL
transaction as the recipient link. It keeps addresses still used by any message, as either sender or
recipient. This cleanup does not search for orphan addresses from earlier runs. If a mailbox import
has already looked up an address that the purge then removes, SQL rejects the stale ID; the mailbox
transaction rolls back and the unchanged checkpoint lets a later cycle replay it. A message that
arrives too late for recipient cleanup is kept, and the affected user is reported as skipped. Rerun
the purge to clear the late rows. Apply the database upgrade before using the updated purge; its
recipient-address index is built offline on editions without online builds and can block writes.

## Operational notes

- Messages already present in `SentEmails` (matched by `GraphMessageId`) are skipped, so reruns are
  idempotent.
- HTML bodies are stripped to plain text before being sent to Azure AI Language.
- Errors against an individual mailbox do not abort the overall import.
