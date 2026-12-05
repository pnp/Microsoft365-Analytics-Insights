# Copilot AI Interaction History Import

Optional, opt-in import of Microsoft 365 Copilot interaction history via Microsoft Graph:

```
GET /copilot/users/{userId}/interactionHistory/getAllEnterpriseInteractions
```

## Why this exists

We already have two Copilot data sources, and neither can describe the *shape* of a conversation:

| Source | What it gives us | What it can't tell us |
|---|---|---|
| Audit.General feed (`copilot_chats`) | Accessed resources, agent, app host, opaque message sizes | Which prompt produced which response; how long Copilot took |
| Graph Copilot usage reports | Per-user prompt **counts** aggregated over 7/28/90/180 days | Anything per-turn; anything intraday |

The interaction-history endpoint adds turn-level structure. The single most valuable field is `requestId`,
which pairs a user prompt with the Copilot response it produced - that is what makes **response latency**,
true turn counts and prompt-to-response ratios possible at all.

`sessionId` is the same identifier the audit feed stores as `copilot_chats.thread_id`, so interaction shape
joins back to the audit-derived accessed resources for the same conversation.

## What we store - and what we deliberately don't

**The Graph payload contains the user's literal prompt and Copilot's literal answer.** That is the most
sensitive data this product can see, so the importer reads each body, derives statistics from it, and throws
it away. There is no column anywhere in this feature capable of holding a message body.

Stored for every interaction (no cognitive services needed):

| Column | Source | New? |
|---|---|---|
| `request_id` | `requestId` | Yes - enables turn pairing |
| `response_latency_ms` | derived from the prompt/response pair | Yes |
| `conversation_type_id` | `conversationType` (`appchat` / `bizchat`) | Yes |
| `app_class_id` | `appClass`, e.g. `...Copilot.Excel` | Finer than the audit feed's `app_host` |
| `device_id` | `from.device` (desktop / web / mobile) | Yes |
| `locale_id` | `locale` | Yes |
| `body_char_count`, `body_word_count` | measured from the body, then discarded | Yes - audit only has an opaque size |
| `attachment_count`, `link_count`, `mention_count`, `context_count` | collection lengths | Yes |
| `interaction_type_id` | `userPrompt` / `aiResponse` | Authoritative per turn |
| `created_utc` | `createdDateTime` | Per-turn timestamps |

Stored **only when cognitive services are configured** and the matching analysis is switched on (see
[Azure AI Language: what enrichment costs, and its brakes](#azure-ai-language-what-enrichment-costs-and-its-brakes)),
and **only for user prompts**:

| Column | Notes |
|---|---|
| `sentiment_score` | Positive-sentiment confidence 0.0-1.0, same scale as the sent-email import |
| `language_id` | Detected language, in the shared `languages` lookup |
| `copilot_interaction_keywords` | Extracted key phrases, in the shared `keywords` lookup |

Copilot responses are never scored: they are model output rather than a signal about the user, they are much
longer than prompts (so they would dominate the per-character cognitive bill), and the question this feature
answers is "what were our people asking for, and how did they feel about it".

## The cost problem, and the brakes

`getAllEnterpriseInteractions` has **no tenant-wide form and no delta form**. It is one HTTP call per user.
At this product's stated design target of ~200,000 users that would be 200,000 Graph calls per import cycle,
which is a non-starter as an always-on import.

These brakes apply, in order:

1. **The feature toggle and the permission.** `ImportTaskSettings.CopilotInteractionHistory` is off by
   default, and the import needs `AiEnterpriseInteraction.Read.All`, which the installer does not grant.
   **These two are the real controls: to stop this import, turn the workload off or withhold the
   permission.**
2. **Group scope — optional.** `UserGroupsFilter` narrows the import to one or more Entra ID groups.
   Recommended for a pilot, but **not required**; without it every enabled user is eligible, still bounded by
   the ceiling below. When it *is* set, scope is resolved **group-first**: the matching groups are listed once
   and their members paged, then looked up in the users table. The obvious alternative - asking "is this user
   in the group?" for each user - is one Graph call per *tenant* user, so it would spend 200,000 calls just
   deciding who to import. Group-first is O(groups + members) instead, and it pages membership properly rather
   than reading only the first page of a user's `memberOf`.
3. **A per-cycle ceiling.** `CopilotInteractionHistoryMaxUsersPerCycle` (default 500). Users are taken
   least-recently-run first, so a scope larger than the cap is still fully covered - just round-robin over
   consecutive cycles. **With the group filter optional, this is the brake that bounds an unnarrowed run.**
4. **A per-user back-off.** Users who return nothing twice in a row (almost always because they lack the
   `M365_COPILOT_BUSINESS_CHAT` service plan) are skipped for `CopilotInteractionHistoryEmptyUserBackOffHours`
   (default 72). The back-off always expires, so a newly-licensed user is picked up again.
5. **A scope for this import only — optional.** `CopilotInteractionHistoryGroupsFilter` names Entra ID groups
   (same syntax as `UserGroupsFilter`) that narrow **only this import**. It is resolved group-first in the same
   way, and when `UserGroupsFilter` is set too, only users in both are taken. Blank or only spaces means unset:
   the import is scoped as it was before the setting existed. A value that can't narrow - one that names no group
   (`; ;`) or matches every group (`*`, `Pilot;*`) - **imports nobody** that cycle: no group is resolved, Graph is
   not called, and a warning naming the setting and its value is logged and recorded as the run's error. It is
   never read as "everyone", because the setting only exists to narrow. (`UserGroupsFilter`'s own `*` keeps its
   meaning of "unscoped".) `CopilotInteractionHistoryCopilotLicensedOnly` (default off) takes only users whose
   **last-imported licence assignment includes a Microsoft 365 Copilot SKU**. It doesn't check that the
   Graph-grounded chat service plan is enabled within that SKU, so a user whose plan has been disabled is still
   read, returns nothing and falls into the per-user back-off. The seat test is an `EXISTS` on
   `user_license_type_lookups`, answered by its unique `(license_type_id, user_id)` index, so it adds no scan at
   directory scale. With no licence data yet, no Copilot seat among the tenant's licence types, or nobody holding
   one, it imports nobody and logs a warning naming the setting and the reason, rather than silently doing nothing.

### Azure AI Language: what enrichment costs, and its brakes

Azure AI Language bills **per text record, per operation**: one record for every started 1,000 characters of
every document sent, separately for language detection, sentiment analysis and key phrase extraction
([pricing](https://azure.microsoft.com/pricing/details/language/),
[data limits](https://learn.microsoft.com/en-us/azure/ai-services/language-service/concepts/data-limits)).
A 1,800-character prompt sent to all three costs 2 + 2 + 2 = 6 records. These settings bound what is sent:

| Brake | Setting | Default | What it does |
|---|---|---|---|
| Analysis switches | `CopilotInteractionSentimentEnabled`, `CopilotInteractionKeyPhrasesEnabled`, `CopilotInteractionLanguageDetectionEnabled` | all on | Each operation can be switched off on its own; an operation that is off is never called. With all three off nothing is sent, no cognitive configuration is needed, and interaction statistics still import. Independent of every other Copilot setting. |
| Language | `CopilotInteractionCognitiveDefaultLanguage` | `en` | Sentiment and key phrases are analysed in the language detection found for each prompt (`TextDocumentInput.Language`), not in English for everything. The default is used when detection is off, failed, or found no language. A prompt in a language the service does not support for an operation gets no result from that operation only (a key-phrase rejection can sit beside a valid sentiment score), is counted, and is **not retried**: the rejection does not make the importer resend the text to that operation or send it again in the default language (a retry is billed and gets the same answer). Like any result, the rejection is remembered with the cycle's other results (see Duplicates), so a repeat of the same text in the same language isn't sent while the cycle still remembers it. |
| Cut | `CopilotInteractionCognitiveMaxChars` | `1000` | Runs of spaces are collapsed (to one space, or one line break) and the ends trimmed, then a prompt is cut to this many characters before it is sent: at the default, one text record per operation. The cut ends on a whole word when there is a space in the back half of the allowance; otherwise (a pasted URL, a language written without spaces) it is a hard cut at the limit, or one UTF-16 code unit earlier so that a surrogate pair (an emoji, for example) is not split. Held at 5,000 at most, inside the service's 5,120-character document limit. |
| Scoring window | `CopilotInteractionCognitiveMaxDaysBack` | `7` | Only prompts from the last N days are analysed. Older ones (a new user's 30-day backfill, a user who was deferred or backed off) still import their statistics, unscored. 0 analyses everything. |
| Trivial prompts | `CopilotInteractionCognitiveMinWords` | `3` | Prompts of fewer than N words ("thanks", "ok", "yes please", a thumbs-up) are not sent. In Chinese, Japanese, Thai and other scripts written without spaces, each letter or digit counts as a word, so a short real question is still analysed while a run of punctuation (`・・・`, `。。。`) is not. 0 sends every prompt. |
| Duplicates | (always on) | | A text already analysed this cycle (compared after trimming, collapsing whitespace, Unicode normalisation and ignoring case, in the same language) is not sent again: its results are copied to every prompt with that text. Texts are remembered by hash, never by text, up to 20,000 a cycle (past that, a repeat is found only within the same chunk of users), and forgotten at the end of the cycle. A text whose call failed can be sent again when it comes up later in the cycle. |
| Budget | `CopilotInteractionCognitiveMaxPromptsPerCycle` | `0` (unlimited) | Once a run has submitted this many prompts, the remaining due users are left for this import's next eligible run with their watermarks untouched, so they go first then. The cadence gate counts elapsed time from this import's last successful run, not WebJob loops, so that run is normally the first WebJob loop once `CopilotInteractionHistoryIntervalHours` (24 hours by default) has passed since that success. It is the next loop instead when the interval is 0, when `ForceGraphMetadataImport=true`, or when the budget-stopped run itself ended with an error (an unsuccessful run writes no stamp, and this import has no failure back-off). The budget is a soft cap on prompts submitted, checked before each chunk of 25 users, so a run can overshoot it by one chunk's prompts. It counts prompts actually sent, after the filters above, and applies only while at least one analysis is on. The users are deferred rather than imported unscored because the next run starts after the watermark: prompts imported now would never be scored. |

**Deferral can lose a new user's oldest history.** A user never imported before gets their first window, the
`CopilotInteractionHistoryMaxDaysBackOnFirstRun` days (30 by default) before the run that first loads them, only
when a run reaches them. A user deferred run after run therefore loses the oldest days of that window, and nothing
goes back for them; their recent prompts can also age out of the scoring window and import unscored. While people
are being onboarded, raise `CopilotInteractionCognitiveMaxPromptsPerCycle` or
`CopilotInteractionHistoryMaxDaysBackOnFirstRun`, or narrow the group and add people in batches.

**A worked example, with synthetic numbers.** 2,000 people in scope send 20 prompts a day each: 40,000
prompts. Their average prompt is about 1,500 characters (pasted text is common), so it bills 2 records per
operation.

| | Prompts sent | Records per prompt per operation | Operations | Text records a day |
|---|---|---|---|---|
| Before these settings | 40,000 | 2 | 3 | 240,000 |
| Defaults: 30% trivial skipped | 28,000 | 2 | 3 | 168,000 |
| ... and 10% of the rest duplicates | 25,200 | 2 | 3 | 151,200 |
| ... and cut to 1,000 characters | 25,200 | 1 | 3 | 75,600 |
| ... and key phrases switched off | 25,200 | 1 | 2 | 50,400 |

The scoring window matters most when people are added: a new user's first run reads 30 days of history, about
600 prompts in this example, of which only the last 7 days' 140 are analysed. Adding all 2,000 at once would
otherwise send 1.2 million prompts on the first night. The budget then limits what any one run submits, not what it bills:
with `CopilotInteractionCognitiveMaxPromptsPerCycle` at 10,000, a run calls no further users once it has
submitted 10,000 prompts, and the chunk that crossed it can take it past. What those prompts cost depends on
their length and the operations on: read the estimate on the finish line below, and multiply the records by
your tier's price on the pricing page.

Every run's finish line reports what was spent and saved (no new columns are stored):
`Copilot interaction history import finished in 312s: ... 1850 saved, 640 prompt(s) submitted for analysis. Azure AI Language:
410 skipped as trivial, 95 deduplicated, 120 outside the scoring window, 3 unsupported language, 1920 estimated
text record(s) submitted; budget reached; 75 due user(s) deferred.` This run had a much lower budget than the
example above, `CopilotInteractionCognitiveMaxPromptsPerCycle` at 600: the chunk that crossed it took the run
to 640, and the 75 due users left were deferred. The 640 prompts of at most 1,000 characters each went to all
three operations: 640 x 1 x 3 = 1,920 records. "Submitted for analysis" counts the prompts sent to the
service, including any whose call then failed, so it is not the number of sentiment scores saved, and a
deduplicated prompt is not counted again. The records are counted as each call is made, so
the figure is an estimate of what was submitted, not the bill: it counts characters as .NET does (UTF-16 units)
where the service counts text elements, it includes calls that then failed (which are not usually billed), and
it counts each call once, so a retry the Azure SDK makes after a lost response can add charges it doesn't show.

**The service is asked not to keep the text.** By default Azure AI Language logs the text it is sent for 48
hours to troubleshoot issues. Every call this import makes, and the language calls made for Teams messages, page
comments and sent email, sets `DisableServiceLogs`
([reference](https://learn.microsoft.com/en-us/dotnet/api/azure.ai.textanalytics.textanalyticsrequestoptions.disableservicelogs)).
When a call fails, only its HTTP status and error code (or the exception's type) are logged, never the exception
message, which can quote the service's response.

### How the user selection scales without a filter

Because running unnarrowed is a normal configuration rather than an escape hatch, the unnarrowed path does the
whole selection **in SQL** - joined to the watermarks, back-off filtered, ordered least-recently-run first and
`TOP`-capped - so a cycle materialises at most `CopilotInteractionHistoryMaxUsersPerCycle` users however large
the directory is. Only the narrowed path fetches users by UPN in chunks, which is safe because a group's
membership is small by definition.

On top of that the import is **incremental**: each user has a watermark, so a steady-state cycle only asks for
interactions created since the last successful run. The whole section is additionally cadence-gated by
`CopilotInteractionHistoryIntervalHours` (default 24; 0 runs it every WebJob loop), counted from its last
successful run, so by default it normally runs once a day. A run that ends with an error writes no stamp, so
the next loop runs it again, and `ForceGraphMetadataImport=true` skips the gate. A single user is also capped
at 50 pages per cycle, so one very heavy user cannot consume the whole run.

### How the watermark moves, and why it matters

After a **complete** read of a window, the watermark advances to the **end of the queried window** - not to
the newest interaction returned. That distinction is load-bearing. The next window starts slightly *before*
the watermark (see below), so using the newest interaction would hand that same interaction back every cycle;
it would look like a fresh non-empty success, rewrite the identical watermark, and the user would be queried
for ever without ever reaching the empty back-off - a standing cost that returns no new data.

The watermark is **not** advanced when a read was incomplete:

| Outcome | Watermark | Rationale |
|---|---|---|
| Complete read | end of window | Everything up to that instant has been seen |
| Page failure / HTTP error | unchanged | The window is retried in full; advancing would skip unread data |
| Stopped at the page cap | newest interaction Graph returned | The rest resumes next cycle |
| User not available (no licence) | unchanged | Nothing was read; back-off applies |

At the page cap the watermark comes from what Graph **returned**, before already-stored rows are filtered out.
A capped read whose rows were saved but whose watermark update then failed is re-read in full next cycle, and
every row of it de-duplicates away; taking the watermark from the filtered rows left it with nowhere to go, so
that user re-read the same capped pages every cycle, for ever. And if the whole capped read sat inside the
overlap behind the watermark (more interactions in those 5 minutes than one cycle can read), the next window
starts one second before the newest interaction read instead of re-applying the overlap - otherwise the same
capped rows would come back every cycle. It never starts later than the read's own time less the overlap,
though: an interaction created in the last 5 minutes before a read may not be visible to it yet, so moving past
that point (a capped read soon after the previous cycle) would skip late arrivals for good.

### Why the query window overlaps

Graph only supports `$filter` on `createdDateTime` as a **range**, and the comparison is a strict `gt`. If the
window started exactly on the watermark, a second interaction created in the same second would be skipped
forever. The window therefore starts `WatermarkOverlapSeconds` (5 minutes) before the watermark, which also
acts as a safety lag for late-arriving interactions and clock skew between the producing services.

Anything re-read by that overlap is discarded by an existence check on
`(session_id, graph_interaction_id)` **before** it reaches cognitive services or the database - so the overlap
costs neither a duplicate row nor a repeat Azure AI Language charge, and the prompt is not sent out again.

### Paging is all-or-nothing

This importer does not use the shared paging helper, which swallows a mid-paging HTTP failure and returns the
pages it managed to collect. For most importers that is the right behaviour. Here it would be silent data
loss: a truncated list would look like a complete window and the watermark would move past interactions that
were never read. Any page failure fails the whole user instead, leaving the watermark untouched.

The same loop also exists so that **the response body is never logged**. The shared client logs the raw body
on an HTTP or deserialisation error; for this endpoint that body is a page of real prompts and answers. Errors
here are reduced to a status code, Graph error code and page number before they are logged or written to
`copilot_interaction_user_watermarks.last_error`.

## Required Graph permission

| API | Permission | Type | Granted by the installer? |
|---|---|---|---|
| Graph | `AiEnterpriseInteraction.Read.All` | **Application** | **No** - needs explicit admin consent |

There is no delegated form of this permission. Because it is not part of the base consent, "the admin hasn't
consented yet" is the single most likely reason for this import to do nothing, so the importer checks the
access token's `roles` claim up front and logs one clear warning rather than emitting a 403 per user, every
cycle.

Data is only returned for users licensed with the **`M365_COPILOT_BUSINESS_CHAT`** service plan.
**Copilot Studio agents are excluded by the API itself** - those conversations will never appear here.

## Configuration

| Setting | Default | Purpose |
|---|---|---|
| `ImportJobSettings` -> `CopilotInteractionHistory` | off | Master toggle (installer checkbox) |
| `UserGroupsFilter` | none | Entra ID group display names, `;`-separated, `*` wildcards. **Optional** - narrows the import; without it every enabled user is eligible. |
| `CopilotInteractionHistoryMaxUsersPerCycle` | `500` | Hard ceiling on Graph calls per cycle |
| `CopilotInteractionHistoryIntervalHours` | `24` | Minimum gap between runs; 0 = every cycle |
| `CopilotInteractionHistoryMaxDaysBackOnFirstRun` | `30` | Backfill window for a newly in-scope user |
| `CopilotInteractionHistoryEmptyUserBackOffHours` | `72` | Back-off for users returning nothing; 0 disables |
| `CognitiveEndpoint` / `CognitiveKey` | none | Enables sentiment, language and key phrases. Optional. |
| `CopilotInteractionSentimentEnabled` | `true` | Sentiment analysis of prompts. Off: never called. |
| `CopilotInteractionKeyPhrasesEnabled` | `true` | Key phrase extraction from prompts. Off: never called. |
| `CopilotInteractionLanguageDetectionEnabled` | `true` | Language detection of prompts. Off: prompts are analysed in the default language and no language is stored. |
| `CopilotInteractionCognitiveDefaultLanguage` | `en` | Language used when detection is off, failed or found none |
| `CopilotInteractionCognitiveMaxChars` | `1000` | Characters sent per prompt (one text record per operation at the default); capped at 5,000 |
| `CopilotInteractionCognitiveMinWords` | `3` | Prompts with fewer words are not analysed; 0 analyses all |
| `CopilotInteractionCognitiveMaxDaysBack` | `7` | Only prompts this recent are analysed; 0 = no limit. Statistics import either way. |
| `CopilotInteractionCognitiveMaxPromptsPerCycle` | `0` | Prompts submitted for analysis per import run before the remaining users are deferred (soft); 0 = unlimited |
| `CopilotInteractionHistoryGroupsFilter` | none | Entra ID groups that narrow this import only; intersected with `UserGroupsFilter`. Blank = unset. A value that names no group or matches every group (`; ;`, `*`, `Pilot;*`) imports nobody, with a warning. |
| `CopilotInteractionHistoryCopilotLicensedOnly` | `false` | Only users whose last-imported licence assignment includes a Microsoft 365 Copilot SKU (the chat service plan inside it is not checked) |

These are App Service application settings (or `appSettings` keys); the installer does not set them.

## Data model

| Table | Contents |
|---|---|
| `copilot_interactions` | One row per turn. Statistics only. |
| `copilot_interaction_sessions` | One row per Copilot thread **per user**; `session_ref` joins to `copilot_chats.thread_id` |
| `copilot_interaction_app_classes` / `_conversation_types` / `_types` / `_locales` / `_devices` | Lookups |
| `copilot_interaction_keywords` | Key phrases per prompt, linked to the shared `keywords` table |
| `copilot_interaction_user_watermarks` | Per-user incremental state and back-off list |
| `copilot_interaction_import_log` | Per-run diagnostics: users in scope / called / skipped / failed, rows read and saved, prompts submitted for analysis |

Two index choices are deliberate:

* `copilot_interaction_sessions` is unique on **(`user_id`, `session_ref`)**, not on `session_ref` alone. A
  Copilot thread can be shared - a Teams meeting session appears in more than one participant's history - so a
  global unique constraint would make the second pilot user's insert collide and abort the batch. A separate
  non-unique index on `session_ref` keeps the join back to `copilot_chats.thread_id` a seek.
* `copilot_interactions` is unique on **(`session_id`, `graph_interaction_id`)**. The Graph interaction id is
  only unique within a session, and this key is what makes the overlapping query window idempotent.

`copilot_interactions.user_id` is denormalised from the session so per-user reporting doesn't need a join. It
is intentionally a **non-cascading** foreign key: users already reach interactions via
`users -> copilot_interaction_sessions -> copilot_interactions`, and adding a second cascade path to the same
table is something SQL Server rejects outright.

## Retention

These rows describe how individual people used Copilot, turn by turn. No prompt or response text is stored,
but it is still personal usage data and should not be kept forever.

* `src/Clean Old Data Data.sql` ages out interactions, their key phrases, now-empty sessions and the import
  log, then removes any keyword left referenced by nothing (an extracted key phrase can amount to a whole
  short prompt, so it must not outlive the interaction it came from). Watermarks are deliberately **not**
  cleaned - they hold no interaction data, and deleting them would make the next run re-scan every user's
  full backfill window.
* `src/Clean Data By User StoredProc.sql` (`CleanDataByUser`) deletes a single user's interactions, sessions,
  key-phrase links and watermark explicitly, in leaf-to-parent order, and then removes orphaned keywords.

## Known limitations / deferred

* **Response latency is only computed within an import batch.** If a prompt and its response land in
  different windows, that turn gets no latency rather than a wrong one. Pairing across batches would need a
  lookup of persisted prompts by `requestId`; the index exists for it.
* **No distributed lock.** The cadence gate assumes a single web-job instance. If the importer is ever scaled
  out, two instances could both pass the gate; a lease (an Azure Table row claimed with an ETag, or `sp_getapplock`) would be needed.
* **No reports yet.** The data is imported and queryable, but no Reports API endpoint or UI page has been
  added for it.
* **Duplicate prompts are only found within a cycle.** A text analysed yesterday is analysed again today. The
  shared `CognitiveCache` table-storage partition the Teams import uses was not reused: its one-day expiry is
  shorter than this import's daily cadence, it holds Teams-shaped results, it would add a storage read per prompt,
  and keeping key phrases there would need its own privacy review.

## Operational notes

* Failures are per-user and never abort the run; the affected user simply keeps its old watermark and is
  retried next cycle.
* A user who returns a terminal error (404/403 - no licence, no such user, blocked by policy) is put on the
  back-off list rather than counted as a failure.
* Graph URLs are not logged at error level: they contain the user's UPN or object id, and this path can fire
  once per user in the pilot group.
* `copilot_interaction_import_log` is the first place to look when judging how much of a cycle this import
  consumed and how many of its calls were productive.
