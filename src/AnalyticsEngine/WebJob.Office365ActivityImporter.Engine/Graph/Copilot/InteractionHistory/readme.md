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
sensitive data this product can see, so by default the importer reads each body, derives statistics from it,
and throws it away. No table this import writes outside the `conversation_content` schema can hold a message
body. Keeping the full text, or a model-written summary of each response, is a separate opt-in with a role, an
access audit and a retention period of its own, and both are off by default: see
[Conversation content](#conversation-content).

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
the next loop runs it again, and `ForceGraphMetadataImport=true` skips the gate. The first window is capped at
50 pages per user. A capped window allows at most four progressively smaller date ranges (50 more pages
in total); an uncapped window makes no additional requests.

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
| Page cap; an older range was read in full | advances only within confirmed coverage | The remainder stays eligible next cycle |
| Page cap; no older range could be read in full | unchanged | The read failed, not empty; nothing is saved |
| User not available (no licence) | unchanged | Nothing was read; back-off applies |

When Graph still has another page at the cap, even apparently sorted pages cannot prove what came before the
newest timestamp. The importer discards those pages and asks for a smaller range with the same starting time,
using the documented `createdDateTime` range filter. Only a range that finishes paging without an error
contributes interactions and progress; even a completely read empty range moves the cursor without counting
as an empty user's window. A range too dense for all the bounded attempts leaves the watermark unchanged.
The cutoff is exclusive, so the following request still includes that second. If reapplying the whole overlap
would repeat the same capped window, the importer starts later only within the confirmed range and never after
the read time less the five-minute late-arrival allowance.

### Why the query window overlaps

Graph only supports `$filter` on `createdDateTime` as a **range**, and the comparison is a strict `gt`. If the
window started exactly on the watermark, a second interaction created in the same second would be skipped
forever. The window therefore starts `WatermarkOverlapSeconds` (5 minutes) before the watermark, which also
acts as a safety lag for late-arriving interactions and clock skew between the producing services. It starts another
4 ms earlier still: the watermark column is a `datetime`, which keeps steps of 1/300 s (about 3.33 ms) and rounds to
the nearest, possibly upwards, so without that allowance the next window could start a fraction of a second after the
point the previous read reached.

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

## Conversation content

Everything above keeps statistics only. **Conversation content** is the opt-in exception: the full text of prompts
and responses, and a short model-written summary of each response, kept in the reporting database in a schema of its
own (`conversation_content`). Reading it needs a role of its own, in the portal and in SQL. Reads through the portal
or the read procedure are recorded without their text; database administrators are trusted and can read around that
(see [How the database enforces it](#how-the-database-enforces-it)). Content can no longer be read after a retention
period, 30 days by default, and is then deleted in batches. The two kinds are switched on separately, and
**both are off by default**:

| Kind | Switch | What is kept |
|---|---|---|
| Prompts and responses | `ConversationContentFullCaptureEnabled` | The whole message as Graph returned it, **not** cut to the length the analysis above uses |
| Response summaries | `ConversationContentSummariesEnabled` | At most 1,000 characters per response, written by an Azure OpenAI deployment you choose for this purpose |

Summaries don't need full capture, so an organisation can keep summaries without the text they summarise. Prompts,
responses and summaries are all conversation content: the same role, audit, retention and purge apply to each.

### What is captured, and what isn't

* **Forward only.** A message is kept only if it was *created* at or after the moment the importer recorded the
  switch as on (`full_capture_since_utc` and `summaries_since_utc` in `conversation_content.capture_state`). The
  database enforces this. The importer applies it again before any text is sent to the summary model. That moment
  is taken only after any batch still being stored has finished, and is kept to a ten-millionth of a second, not
  rounded to the second. The importer and the database both compare it with the creation time Graph gave, to the
  same precision: `copilot_interactions.created_utc` is a `datetime`, which SQL Server keeps to 1/300 of a second,
  so the importer sends Graph's time with each body and summary rather than letting the database use the rounded
  one, which within about 2 ms of the switch can fall on the other side of it. Nothing is backfilled: not the
  first-run lookback, not the overlap window, not responses imported before
  summaries were switched on. Switching off and on again starts a new period, so messages created while it was off
  are never kept.
* **The original, in its own format.** A body is stored as Graph sent it, flagged as text, HTML or an *envelope*. A
  Microsoft 365 Copilot Chat response's `body` can be nothing but an `<attachment id="…"></attachment>` marker,
  with the answer in that attachment's inline `content`: an Adaptive Card, as a JSON string. Storing the body alone
  would keep only the marker. So a message whose body holds marker syntax, or that has an attachment with inline
  content, is stored as a versioned JSON envelope of the body, every attachment that has inline content and, in
  `references`, the ids (never the names or URLs) of the attachments that have none. An attachment that is only a
  link (`contentUrl`) is never fetched.
* **Shown as text, never as HTML.** The portal and the summary model get a plain-text rendering: HTML converted to
  text, and each marker that names an inline attachment replaced by its text, once, at its first marker. A marker
  that names a reference attachment is dropped. Anything else that looks like a marker is text the person typed,
  and is kept. A text body keeps its spacing and indentation, such as code pasted into a prompt: only its line
  endings and blank ends change. Direct SQL readers get the stored original (`body_format` 1 text, 2 HTML, 3
  envelope).
* **Compressed, not truncated.** The importer gzips each body (UTF-16LE) before it leaves the process.
  `CAST(DECOMPRESS(body) AS nvarchar(max))` reads it back in SQL.
* **Same scope as the import.** Content is captured only for the interactions this import reads, so only for the
  users in its scope (content has no scope of its own), and never for Copilot Studio agents, which the API
  excludes.
* **Summaries are bounded.** Plain chat completion with no tools, temperature 0, the first 12,000 characters of the
  response in, at most 200 tokens out, and at most `ConversationContentSummariesMaxPerCycle` responses within
  `ConversationContentSummariesBudgetSeconds` per cycle.
  * For a response with nothing to summarise (its text is empty, so no model is called, or the model finds nothing
    to summarise in it), or that the summary deployment refuses (its content filter, on the text sent or on the
    summary written from it, or the model declining), the importer tries to store an outcome saying so: a summary
    row without text. Once that row is stored, the response isn't offered again for a summary.
  * For a response that wasn't attempted (the cap, the time budget, or a summaries switch the importer couldn't
    confirm was still on), or whose summary failed or couldn't be stored, the importer tries to record a summary gap
    (below), and a response with a recorded summary gap isn't offered again for a summary either.
  * Summaries switched off during the cycle are different. Once the database shows it, when asked before a set's
    model calls or by refusing to store a set's results, the importer stops summarising for the rest of the cycle.
    From then on no gap is recorded for results not stored or responses not summarised, and no reads are recorded
    for that chunk or any after it (*How each person's record grows*, below).
  * Only a response with neither a summary row (a summary, or an outcome without text) nor a recorded summary gap,
    for example because recording its gap failed too, is offered again for a summary, and only if the import reads
    it again (*Messages read again are checked first*, below). There is no backfill.
  * The summary is untrusted model output: it is stored and shown as text only.

### Switching it on

Set these in the installer's config file, in its `ConversationContent` object; the wizard has no page for them. The
installer writes them as App Service application settings, and the config file is the source of truth: a switch
turned on directly on the App Service is turned off again by the next installer run whose config has it off.
These are deliberately not a portal setting: keeping everyone's conversations is a decision for whoever deploys
the solution, not something any portal administrator can switch on.

| Setting | Default | Purpose |
|---|---|---|
| `ConversationContentFullCaptureEnabled` | `false` | Keep the full text of prompts and responses |
| `ConversationContentRetentionDays` | `30` | 1-3650. One retention for bodies and summaries |
| `ConversationContentAuditRetentionDays` | `365` | 0 (keep for ever) or 30-3650. How long the access audit is kept |
| `ConversationContentSummariesEnabled` | `false` | Summarise each new response |
| `FoundryResponseSummaryEndpoint` | none | `https://<name>.openai.azure.com/` or `https://<name>.cognitiveservices.azure.com/` |
| `FoundryResponseSummaryDeployment` | none | The model deployment that writes summaries |
| `ConversationContentSummariesMaxPerCycle` | `1000` | 0-100000. Responses summarised per cycle |

The summary model has its own endpoint, deployment and key. It **never falls back** to the prompt-categorisation
model; with no valid endpoint and deployment, summaries are logged as misconfigured and recorded as off. The installer
writes the endpoint and deployment above from its config file, and clears them when summaries are off. The key and
the two time budgets below are App Service settings only. The installer never writes them, so they survive an
installer run:

| Setting | Default | Purpose |
|---|---|---|
| `FoundryResponseSummaryKey` | none | Optional. Without a working key (none set, or one the resource refuses), the importer signs in as the solution's app registration, which then needs **Cognitive Services OpenAI User** on that resource. The installer assigns that role only on the Azure OpenAI resource it deploys for prompt categorisation, when that is selected; on any other resource, assign it yourself. |
| `ConversationContentSummariesBudgetSeconds` | `600` | 30-7200. Time budget for summarising, per cycle |
| `ConversationContentExpiryBudgetSeconds` | automatic | 10-3600. A fixed time budget for deleting expired content, per cycle. Leave it unset for the automatic budget (below) |

**Choose a model that accepts the request.** The importer sends Chat Completions requests (`api-version=2024-10-21`)
with `temperature` 0 and `max_tokens` 200. Most reasoning models (the o-series and GPT-5) reject those parameters
([Microsoft Learn](https://learn.microsoft.com/azure/foundry/openai/how-to/reasoning)). A request rejected for its
parameters is a failed call, like any other failure apart from a refusal: the importer tries to record a summary
gap, and a response with a recorded summary gap isn't retried, so fixing the model later doesn't summarise those
responses. A refusal (above), including a 400 from the content filter on the text sent, isn't a failed call: the
importer tries to store its outcome instead. Only a response with neither a summary row nor a recorded summary gap
is offered again for a summary, and only if the import reads it again (*Messages read again are checked first*,
below).
Prompt categorisation sends the same two parameters, so the models the installer
recommends for it accept them: gpt-4o-mini 2024-07-18, gpt-4o 2024-08-06 or 2024-11-20, and gpt-4.1, gpt-4.1-mini or
gpt-4.1-nano 2025-04-14. Before switching summaries on, send one request of that shape with synthetic text from the
App Service, signed in as summaries will be (the key, or a token for the solution's app registration), and check that
it returns a summary.

An invalid value is logged as a warning, and its default is used instead.

**The automatic expiry budget** is a tenth of the time since the previous cycle's expiry, at least 2 minutes (all the
first cycle after a restart gets) and at most an hour: a 4-hour cycle gets 24 minutes. Expiry deleted about 3,400 rows
a second on the synthetic benchmark. Projected from that rate, a tenth of every day deletes about 30 million rows, 2.5
to 3.7 times what 200,000 users writing 20 prompts a day store, and cycles up to 10 hours apart get at least that.
Further apart, the hour cap limits it: one cycle a day deletes about 12 million rows, 1.0 to 1.6 times that volume, so
on such a tenant watch the maintenance line's `Content overdue by`. These are projections, not measured daily
throughput. A fixed 2 minutes deletes about 400,000 rows a cycle, which falls behind once cycles are hours apart, so
content would be kept past its retention period. Set the budget only to cap how long expiry may hold up a cycle, and
watch for `stopped at its time budget with more to delete` if you do.

Summarising sends response text to that Azure OpenAI resource. Make sure it's one your organisation controls, in
the region you need, with your content-filter and data-handling policy. Treat it as part of your data-protection
impact assessment.

### Who can read it

**In the portal**, the *Copilot conversations* page (Insights) needs the **`Portal.ConversationContent`** app role.
Define it on the solution's runtime app registration, next to `Portal.Administration` and `Portal.SeePII`, and
assign it only to the people approved to read conversations.
* **Switching role checks off opens it.** `EnforcePortalRoles=false`, the setting that lets every signed-in user see
  everything, includes conversation text and names. The portal then warns about it on this page as well as in
  Administration. Keep role checks on wherever conversation content is kept.
* **Names need See PII as well.** Without `Portal.SeePII`, people are shown as pseudonymous
  labels (16 hex characters, which change when the web app restarts), and the page browses by date range only, with
  no person search.
* **Trusted readers need no justification.** There is no reason or case-reference field and no new conversation-access
  logging. Historical access-audit rows are preserved under their existing expiry policy.
* **Search any retained period.** The old 92-day search-window cap is removed; configured content retention still applies.
  An optional app filter combines with the date range, person and keyword. Opening a result reads the whole retained
  thread, not just messages from the selected app.
* Search filters travel in the request body, never the URL. Responses are sent with `Cache-Control: no-store`.
* The global filter bar doesn't narrow conversation content: a search covers its own filters.
  What is captured at all is decided by the import's user scope.

**In SQL**, a DBA adds the person to the **`conversation_content_reader`** database role:

```sql
ALTER ROLE conversation_content_reader ADD MEMBER [someone@contoso.com];
```

They read through the governed procedure, from SSMS or sqlcmd:

```sql
DECLARE @more bit, @retained_from datetime2(7), @resume_created datetime, @resume_id bigint;
EXEC conversation_content.read_conversations
    @from_utc = '2024-01-01', @to_utc = '2027-01-01',
    @user_id = 42,                     -- optional: dbo.users.id
    @kinds = 7,                        -- add up: 1 prompts, 2 responses, 4 summaries
    @max_rows = 200,                   -- 1-1000
    @more_available = @more OUTPUT,
    @retained_from_utc = @retained_from OUTPUT,
    @resume_after_created_utc = @resume_created OUTPUT, @resume_after_interaction_id = @resume_id OUTPUT;
```

* **Paging.** Rows come oldest first, one per message. While `@more_available` is 1, pass the page's
  `@resume_after_created_utc` and `@resume_after_interaction_id` as `@after_created_utc` and `@after_interaction_id`
  for the next page. They are the last message the page kept, which is normally its last row. Expiry or a purge can
  delete content while the page is read, and the page then comes back shorter, or even empty, with more still to
  read, so page from these outputs, not from the last row. A page can end between a prompt and its response, and
  stops early at about 16 MB of text.
* **An empty page before `@retained_from_utc` proves nothing.** That output is the content floor in force once the
  rows were read: the later of the retention cutoff and the content-loss bound, the point before which content may
  already have been deleted (for example after retention was shortened, or set to 0 to clear all content). The bound
  moves first and expiry then deletes in batches, so older rows can still be there for a while: it bounds what is
  covered, it doesn't prove that everything before it is gone. Expiry can run between any status check and the read,
  so the portal classifies each search against the later of the status's floor and this one, and never calls a
  period with no rows "no activity" when part of it falls before the floor.
* **By person, date range and app.** `list_threads` additionally accepts optional `@app`, the raw name from
  `dbo.copilot_interaction_app_classes`. App filtering consumes the existing bounded scan budget, so a rare app may
  return an empty page with more still to search. Reading by agent isn't
  in this release: content can only be tied to an agent through its conversation thread, which can mix several
  agents' turns, and that read's cost grew with the agent's activity rather than with the page. See
  [#966](https://github.com/pnp/Microsoft365-Analytics-Insights/issues/966).
* **Not inside a transaction.** The procedure refuses to run in one (error 51110, and the caller's transaction is
  left as it was), preserving committed-state retention reads.
* **Power BI isn't supported for reading content** in this release. Aggregate reporting is unaffected.
  * Any export or Power BI import of content is a copy outside the solution's retention controls.

**Check a grant works.** Membership is checked with `IS_MEMBER`, which supports Entra groups except one: the group
that is the server's Microsoft Entra administrator
([IS_MEMBER](https://learn.microsoft.com/sql/t-sql/functions/is-member-transact-sql)). Anything other than a yes is
refused, so a grant that doesn't work fails closed. After granting, have the person, or a member of the group, run
`EXEC conversation_content.get_content_status;`. It returns `caller_is_reader = 1` when the grant works. Someone the
grant hasn't reached gets error 229 (`The EXECUTE permission was denied on the object 'get_content_status'`), or
51161 if they can run procedures some other way, such as a database-wide `GRANT EXECUTE`. A group change can need a
new connection.

`conversation_content_auditor` reads historical access records (`read_access_audit`), not content. The analytics service
identity is a member of **`conversation_content_service`**, which stores, expires and, for the portal, reads
content. `db_datawriter` is not enough.
* **With Microsoft Entra authentication**, the installer adds the App Service's managed identity to that role each
  time it runs, with its other database roles. The database upgrade creates the role but adds no one to it.
* **So a schema-only upgrade leaves the identity out of the role** until the installer runs again. That is the
  control panel's **File > Upgrade Database Schema**, or running the migration's `.manual.sql` script yourself.
  Until the identity is added, nothing is captured or expired, and the portal can't read content:
  * The importer logs `the capture policy could not be recorded and expired content was not deleted this cycle
    (service-role-missing)` every cycle and, when a switch is on, `nothing is captured this cycle because the
    content store could not be read (no-content-role)`. Both lines end with the fix.
  * The *Copilot conversations* page says that the portal's database identity is not a member of
    `conversation_content_service`.
  * In SQL, the procedures refuse the identity with error 51131 when the cycle records its policy, and 51161 at the
    status check that comes before each capture and each portal read. Capture and portal reads stop there, so
    51101 (storing text) and 51111 (a content read) appear only if those procedures are called directly.

  Fix it before you switch capture on: re-run the installer, or have a database owner run `ALTER ROLE
  conversation_content_service ADD MEMBER [contoso-analytics-web];` with your App Service's name.
* **With SQL authentication**, there is nothing to add. The App Service connects with the server's administrator
  login, which the installer puts in its connection string. That login is the database's `dbo`, which the
  procedures accept as a database owner. If you have replaced it with a less privileged login, add that login's
  database user to the role instead, unless it's a `db_owner` member.

### How the database enforces it

* **Readers can't query the tables.** `DENY SELECT, INSERT, UPDATE, DELETE ON SCHEMA::conversation_content TO
  public`. A DENY overrides the database-wide `SELECT` that `db_datareader` gives, so people who report straight
  from the database see none of it ([DENY](https://learn.microsoft.com/sql/t-sql/statements/deny-transact-sql)).
* **The procedures are the only way in.** The schema is owned by `conversation_content_owner`, a user without login,
  so its procedures reach its tables through an ownership chain
  ([ownership chains](https://learn.microsoft.com/sql/relational-databases/tutorial-ownership-chains-and-context-switching)).
  A view or procedure someone creates in `dbo` has a different owner, so the chain breaks and the DENY applies.
* **No cost per query.** There is no row-level security, so other queries pay no predicate. Aggregate queries over
  `copilot_interactions` never touch the content tables.
* **Proven on LocalDB** with synthetic principals. Tests pin it:
  * `db_datareader`, report readers, `db_ddladmin`, `db_securityadmin`, the auditor role and `db_owner` members
    are all refused a direct `SELECT` on every content table;
  * readers read through the procedures, without creating access-audit rows after the read upgrade;
  * a `db_datawriter`-only identity can't store, expire or read for the portal;
  * a read inside a transaction is refused;
  * cascading deletes still work for an identity that is denied the tables.

**Administrators are trusted, and can lift these controls.** That is how SQL Server works, not something this
schema can prevent:

| Who | What they can do |
|---|---|
| `dbo`, the Azure SQL server admin, the Microsoft Entra admin and, on SQL Server or Azure SQL Managed Instance, members of the `sysadmin` server role | Read the tables directly: a DENY doesn't apply to the database owner, and permissions can't be denied to `sysadmin` members. |
| On SQL Server or Azure SQL Managed Instance, `securityadmin` server-role members and logins granted `CONTROL SERVER` | Raise their own rights to the equivalent of `sysadmin`, and then read the tables. Microsoft says to treat both as equivalent to `sysadmin` ([server-level roles](https://learn.microsoft.com/sql/relational-databases/security/authentication-access/server-level-roles)). |
| `db_owner` and `db_securityadmin` members | Lift the table DENY or change reader-role membership. |
| `db_ddladmin` members | Change objects in the protected schema and invalidate historic access records. Do not grant this role to the App Service's managed identity. |

Where this matters, enable [Azure SQL auditing](https://learn.microsoft.com/azure/azure-sql/database/auditing-overview).
It records administrators' activity, including schema and permission changes, outside the database.
* With SQL authentication, the portal and importers connect with the installer's SQL login, as `dbo`. The portal
  still reads only through the governed procedures, but the database can't enforce anything against that login. A less
  privileged login that replaces it needs `conversation_content_service` unless it's a `db_owner` member, and the
  table above says what its other roles would let it do.
* With Microsoft Entra authentication, the App Service identity's staging grants are `CREATE TABLE` and
  `ALTER ON SCHEMA::dbo`. The installer removes the verified identity's direct `db_ddladmin` membership. For a
  schema-only upgrade, rerun deployment or ask the database administrator to make the equivalent coordinated grant
  change. Review any separately assigned administrative roles as well: the installer does not remove inherited grants.
* The installer's "additional database users" are made `db_owner`. For people who report from the database but
  must not see content, grant `db_datareader` instead.

### Historical access audit

After `202612161230001_SimplifyConversationReads`, `read_conversations`, `list_threads` and `read_thread` no longer
write `conversation_content.read_audit`. Legacy reason, case and asserted-viewer parameters remain accepted but are
ignored; the legacy `@audit_id` output is always NULL. The upgrade preserves existing records and the existing
auditor role and expiry policy. Enable Azure SQL auditing separately if your organisation requires access logging.

Older versions recorded the following, without message text:
* **Who:** `original_login` and `database_user`, as SQL Server knows them. For a portal read, those are the
  service's identity, and the signed-in person's UPN and object ID are recorded as asserted by the service.
  `client_app` and `client_host` are recorded too, but the client sets them.
* **When:** `requested_utc`, and `materialized_utc` once the rows were materialised. If the latter is empty,
  materialisation has not been recorded: the read may still be running, or it failed before recording it.
* **Why:** a reason code and an optional case reference.
* **Scope:** the user, date range and kinds asked for, and the page boundary: the cursor in and out.
* **How much:** `rows_materialized` and `content_items_materialized`.

* **Reading the audit.** Members of `conversation_content_auditor` call
  `EXEC conversation_content.read_access_audit @from_utc = ..., @to_utc = ..., @max_rows = 1000;`. There is no
  portal viewer in this release (issue #963).
* **Kept for** `ConversationContentAuditRetentionDays` (365 days by default, 0 for ever). A user purge keeps the
  audit rows about that person. They identify the person whose content was read only by a numeric user id, but
  they also keep the reader's asserted UPN and object ID, `original_login`, `database_user`, `client_app`,
  `client_host` and the case reference for the audit retention, including when the reader is the purged person.

### Retention, expiry and switching off

* **Expiry runs every cycle, whatever the import is doing.** It runs before the Graph import, outside every import
  gate, so content still expires when the interaction import is off or failing. The stage:
  1. records the configured policy;
  2. deletes content past `ConversationContentRetentionDays` in batches of 2,000, oldest first, each batch its own
     short transaction, within the expiry budget (automatic unless `ConversationContentExpiryBudgetSeconds` is set);
  3. deletes access-audit rows past their own retention the same way, unless `ConversationContentAuditRetentionDays`
     is 0, which keeps them for ever.

  What's left over is picked up next cycle. The two deletions fail separately: content that can't be expired this
  cycle doesn't stop the access audit expiring, and the maintenance line says which one failed. Unless the access
  audit is kept for ever, the budget never skips its first batch of a cycle's expiry: it is tried even when content
  used the whole budget. So the budget is soft: a cycle can overrun it by one content batch and one audit batch. Each
  batch's SQL command has a 300-second (5-minute) time-out, which doesn't count connecting and signing in to SQL, nor
  the policy and status calls around expiry.
* **Settings take effect when the stage records them.** The database enforces the policy recorded in
  `conversation_content.capture_state`, not the importer's settings: reads apply its retention period, and every
  storing batch re-checks its switches. Step 1 records it from those settings, and steps 2 and 3 run only once it is
  recorded. So a changed switch or retention period takes effect when a cycle's stage records it, and its maintenance
  line, logged only after the policy is recorded, confirms it (`full capture off`, `retention 30 day(s)`). The
  importer adds checks of its own before a cycle's capture starts: it captures a kind of content only when its
  settings switch it on (and, for summaries, name a valid model) **and** the database records it as on. If an
  upgraded database can't record the policy, the stage logs
  `the capture policy could not be recorded and expired content was not deleted this cycle ({class})` instead. The
  database commits the policy before it answers, so if only the answer was lost, the new policy is already in force:
  check the recorded policy on the portal's conversation content page or in `conversation_content.capture_state`. If
  it wasn't recorded, the policy recorded before stays in force until a later cycle records the new one.
* **Reads apply retention too.** Each read of a page applies the retention period recorded when that read starts: it
  never returns content older than that, even before expiry has deleted it. So once a shorter retention is recorded,
  reads that start after it no longer return the older content, nor content past retention that an expiry that has
  fallen behind hasn't deleted yet. A read already running when the shorter period is recorded can still return text
  that the new period excludes.
* **Expiry is remembered.** Each `expire_content` call first raises the content-loss bound
  (`capture_state.content_lost_before_utc`, which only moves forward) to its cutoff and then deletes in batches, so
  the bound marks where content may already have been deleted, not where deletion has finished. The status reports
  content as retained only
  from the later of that point and the retention cut-off (`retained_from_utc`). So raising the retention period
  after a shorter one has deleted content, or after deleting everything, never makes the deleted period look
  complete: it reads as expired, not as having no activity.
* **Switching full capture off stops capture once it is recorded.** Each storing batch re-checks the switch inside
  its own transaction, so once the stage has recorded it (`full capture off`), no batch stores any more text, even in
  a run that was already going. What is already stored is kept, and can still be read by the conversation-content
  role, until it expires. The portal says so, rather than implying that nothing is left to read.
* **Switching summaries off stops model calls from the next set of calls after it is recorded.** Before each set of
  summary calls, the importer asks the database whether summaries are still on, and calls no model unless it says
  so. A chunk (up to 25 people) has up to two sets: its new responses, then the responses of messages it read again
  that still lack a summary. If the database can't be asked, the importer tries to record that set's responses as a
  gap, and the next set, in the same chunk or a later one, asks again.
  A set that has already asked can go on making its calls, within the cycle's call cap and time budget: that is the
  importer's own check. The database's check is on storing: while summaries are recorded as off, it refuses to store
  them, so the summaries of those calls are not kept and no gap is recorded for them, and the first refused store
  stops the importer's summary calls for the rest of the cycle (*Summaries are bounded*, above).
  The database also answers with the time summaries were last switched on. If they were switched off and on again
  during the cycle, no response created before that time is sent to the model, even one the cycle had already read:
  the cycle line counts them as "created before summaries were last switched on", and they are not a gap, because
  summaries never covered them.
* **Deleting everything now.** As `dbo`, a `db_owner` member or a member of `conversation_content_service`:

  ```sql
  DECLARE @more bit = 1;
  WHILE @more = 1 EXEC conversation_content.expire_content @retention_days = 0, @batch_size = 2000, @more_remaining = @more OUTPUT;
  ```

  The schema and the access audit stay. Deleting doesn't switch capture off: while full capture or summaries are on,
  the importer can store content again straight after.
* **Rolling back.** The migration's `Down()` deliberately drops nothing. A build without conversation content, such as
  any stable release before the first that includes PR #968, ignores the schema and doesn't expire content. So before
  you roll back to one, delete the content with the command above, and make sure nothing stores more before that
  build is deployed. Either stop the Office 365 importer WebJob, wait until it has stopped, and keep it stopped until
  that build is deployed; or switch full capture and summaries off, wait for a cycle's maintenance line to say
  `full capture off` and `summaries off` (or for `full_capture_enabled` and `summaries_enabled` to be 0 in
  `conversation_content.capture_state`), and keep them off. Then delete the content. A build that has conversation
  content keeps expiring it, so rolling back to one needs none of this.
* **The upgrade needs a brief schema lock** on `dbo.copilot_interactions` and on
  `dbo.copilot_interaction_user_watermarks`, to link the new tables to them. For the first 10 seconds it takes a lock
  only if it is free, retrying every 100 ms; after that each lock request waits at most a second, with a second's pause
  between attempts. An attempt can wait more than once: it adds the keys in up to two transactions, first the two to
  `copilot_interactions`, then the one to the watermarks, and each waits for its own locks. That limits each lock
  request in an attempt, not how long other queries wait: while a request waits, later queries on that table queue
  behind it, and once it has the lock they wait until that transaction commits or rolls back, normally a moment,
  because the new tables are empty. It never holds the lock on one table while it waits for the other. Its check for
  the keys still missing sets no lock time-out of its own: the first check uses the session's (none by default), and
  the checks after a failed attempt wait without limit, so another session's unfinished schema change, such as a
  second upgrade run at the same time, can hold it up. A manual run in a session that has set a `LOCK_TIMEOUT` can
  stop before the step's first attempt, while SQL Server compiles the step or at that first check, with a plain 1222
  (`Lock request time out period exceeded`) and no `[51150]`. Unless all three keys exist by the time the check after
  that step runs (another session can finish adding them), that check then stops the script with `NOT stamped`. It
  says that it `could not check that conversation content is linked` when it records an error reading the keys, such
  as the same lock time-out: run the script again in a session without one (`SELECT @@LOCK_TIMEOUT` returns -1). Run
  the manual script with no command time-out either: don't pass `sqlcmd -t`, and leave SSMS's *Execution time-out* at
  0 (both have none by default). A client's time-out, or a cancel, ends a step that is waiting for a lock without an
  error the script can catch. When the check after the step records no result, as when the client ends it too, the
  script stops with `NOT stamped - the check that conversation content is linked ... did not finish`. After either
  message, act on the first error before it, if there is one other than a client's time-out or cancel, and wait until
  any other session's change that held up the check has finished. Then run the script again in a new session, with no
  lock time-out and no command time-out.
  30 seconds is the step's retry budget, not a limit on how long the upgrade takes. It is checked each time an
  attempt fails in a way the step retries: a deadlock (1205), a lock time-out (1222), or 1750, which a lock time-out
  raises and so does a key that can't be created. Past it, the step stops with an error that starts
  `AddCopilotConversationContent [51150]: NOT finished`, followed by SQL Server's own errors, which say why.
  `[51150]` is a marker in the message, not an error number: SQL Server reports error 50000, and the installer logs
  `outcome=Failed ... sqlError=50000`. If the errors show lock contention (`Lock request time out period exceeded`,
  or a deadlock), stop the Office 365 importer WebJob, let long queries finish, run the upgrade again (what it already
  created is kept), then start the importer. If they show anything else, such as 1785 (a key that would cause cycles
  or multiple cascade paths), fix that first.
  None of these paths creates any procedure after that step while a key is missing. The step and the check find each
  key by its name and table only: a key of the right name that has been disabled, or changed so that it doesn't
  cascade, counts as there, so the rest of the upgrade runs, and `validate_install` then refuses to record it unless an
  enabled, cascading key that maps the same column to the same table and column exists, whatever its name.
  `sqlcmd -b` stops the manual
  script at the first batch that fails with an error from SQL Server, with exit code 1, but not at its own `-t`
  time-out: that prints `Timeout expired`, runs the next batch and can exit with 0. In a client that carries on past
  a failed batch (SSMS, or `sqlcmd` without `-b`), the check after the step then reports `NOT stamped` and stops the
  script, unless it confirms that all three keys exist by then (another session can finish adding them): the run
  then carries on with the rest of the upgrade. After a plain 1222 or a client's time-out, later batches can repeat
  the error, but once the check has stopped the script, none of the upgrade's later steps runs: SQL Server only
  compiles them. Judge a manual run by its first error and its exit code: a run that
  finished ends with `stamped __MigrationHistory.` or `__MigrationHistory is already stamped; nothing to do.`, in
  output that shows informational messages (both are severity 0, which the ODBC `sqlcmd` hides at `-m 1` or any
  higher level; then look for the migration's row in `__MigrationHistory`, though a row an earlier run wrote stays
  after a failed re-run, and `already stamped` says only that the row exists, not that this run's batches succeeded).
  Until the upgrade is recorded in `__MigrationHistory`, the importer records, captures and
  expires nothing (it logs `... has not been upgraded to a version with the conversation_content schema, or that
  upgrade has not finished ...` when a switch is on) and the portal reports the store as not installed. After a
  schema-only upgrade of a deployment that uses Microsoft Entra authentication, also add the App Service's identity
  to `conversation_content_service` (see [Who can read it](#who-can-read-it)).

* **The upgrade to 64-bit IDs** (`202612221200001_WidenCopilotInteractionIds`) changes `dbo.copilot_interactions.id`
  and every column, table type and procedure that holds the same ID from `int` to `bigint`. It adds, removes and
  renumbers no row. It rebuilds indexes, so its time grows with the number of interactions: 1 million took
  15 minutes on an S2 Azure SQL database and 2.5 minutes on P2, both limited by how fast the tier may write its log. For
  most of that time the interaction tables can't be written to, and for part of it they can't be read.
  * The installer stops the web-jobs and the portal first. For a manual run, stop them yourself, and start the
    matching new version afterwards: older importers and portals can't read 64-bit IDs.
  * It works outside a transaction and can be interrupted at any point. What it still has to create is kept in
    `dbo.copilot_interaction_id_upgrade`, so a second run carries on from there. Don't drop that table or the
    `TR_..._id_upgrade` triggers by hand: the upgrade removes them when it finishes.
  * Until it finishes, writes to the interaction tables fail with 51232, which names the upgrade. This stops an older
    importer from adding rows to a half-upgraded database.
  * 51230 means that it found something it could not put back exactly as it was, such as a custom foreign key or a
    schema-bound view, or that the database has no room for the upgrade. The message says which, and nothing has been
    changed. 51100 means that the identity lacks CONTROL; nothing has been changed then either. The installer checks
    for all of these before it pauses or stops anything.
  * While it runs, it reports how far it is (`The upgrade is about N% done`). When one step takes longer than 2 minutes,
    the installer also logs `MigrationHeartbeat`, with the session that the step is waiting for, if there is one.
  * Any other error, most often a full log or a database at its size limit: fix that and run the upgrade again.
  * `Down()` returns to `int`, and refuses with 51233 once an ID is too large for one.

### User purge

Both content tables reference `dbo.copilot_interactions` with `ON DELETE CASCADE`. So everything that deletes a
person's interactions deletes their conversation content too: the user-scope purge, `CleanDataByUser`, and
`Clean Old Data Data.sql`. This works for the service identity even though it is denied the tables, because
cascading deletes aren't permission-checked on the referencing table. Access-audit rows are kept, as above, with
the reader's identity and case reference, even when the reader is the purged person.

The record of how far a person has been read (`user_reads`) references their watermark
(`dbo.copilot_interaction_user_watermarks`) with `ON DELETE CASCADE`, and the watermark references `dbo.users` the
same way. The user-scope purge and `CleanDataByUser` both delete the watermark, so the record goes with it. A record
can't outlive the person's watermark. The purge deletes the watermark before the conversations, so an import running
meanwhile could start a new record in between that vouches for conversations the purge then deletes; while a purge
may be running, the import only extends records that exist (see *How each person's record grows*, below).

### What stays outside the governed tables

The role governs the **full text**. The derived analytics described above stay in the ordinary reporting tables,
readable by anyone with `db_datareader`: sentiment, language, key phrases, prompt categories, and the character and
word counts. The importer drops a phrase when it matches a contiguous span covering at least 80% of the text sent
to Azure AI Language, after normalising case, whitespace and Unicode. Shorter phrases can still contain sensitive
text, and this does not rewrite phrases already stored. To stop extracting new phrases, set
`CopilotInteractionKeyPhrasesEnabled=false`; sentiment and language detection are separate switches.

### Telling "not captured" from "no activity"

Before the portal says a period had no activity, it checks that the period's text was fully covered: full-text
capture was on, the period is inside retention, no gap in the captured text was recorded, and everyone the answer is
about was read, with capture on and without a break, across the whole period. Response summaries don't decide it: a
summary gap makes only the summaries partial.
* `capture_state` records the switches and when they changed, and the period over which everyone in scope is known
  to have been read (`covered_from_utc` to `last_cycle_utc`). That alone doesn't make the period complete: a gap
  recorded in it (`capture_gaps`, next) makes that kind of content partial for it.
* `user_reads` records, for each person, the period over which the importer has read their conversations while
  capture was on (`read_from_utc` to `read_to_utc`): one row per person, with no text and no message times.
* `capture_gaps` records, by time range and without any text, the messages that couldn't be stored, and the
  summaries that weren't attempted or failed.
* `get_content_status` reports all three, with how far behind expiry is. Given `@user_id`, it also returns that
  person's period.

**How each person's record grows.** Once a chunk of people (25) has been read and their watermarks saved, the
import records how far each of them has now been read:
* From the start of the window it asked Graph for, to the end of that window less the 5-minute overlap the import
  keeps for messages Graph shows late. A page-capped read counts at most to the second before the end of the
  completely read older range. Nothing is recorded when that point
  is before the window's start. Consecutive records chain: the next window starts the overlap and 4 ms before the
  watermark as the database stores it (above), which is never after the point just recorded.
* If the window starts inside the person's recorded period, the period is extended. If it starts after it, something
  in between was read without capture, or not read at all, so the period starts again from that window.
* Nothing is recorded for a person whose read failed, who has no Copilot licence or wasn't found, or who wasn't read
  this cycle (past the per-cycle cap, backed off or deferred). Their record stays as it was.
* Nothing is recorded for a whole chunk if anything in it went unaccounted for (a message neither stored nor recorded
  as a gap), and nothing for any chunk once a switch has been turned off during the cycle. A person's next recorded
  read then starts their record again if its window begins after the record's end, the usual case once their
  watermark has moved on, and extends it if the window still reaches the record, as when a page-capped read left the
  watermark where it was. A chunk that falls short for any other reason doesn't hold back the chunks after it.
* **Messages read again are checked first.** The window overlaps the previous one, so the import reads some messages
  it has already saved, and drops them as duplicates. Before it records the chunk's reads, it asks the database which
  of those duplicates lack content they should have: their text while full capture is on, or a summary while
  summaries are on, for a message created since that switch was turned on and still inside retention, with no gap
  of that kind recorded for it. That check, `find_uncaptured`, takes message ids with their exact Graph creation time
  (`graph_created_utc`) and returns ids with two flags, never content; the import sends at most 5,000 ids a call. It
  applies capture's eligibility (each kind's switch and epoch, and retention) plus the content-loss bound
  (`content_lost_before_utc`, above: the point before which content may already have been deleted), so it never
  asks for content a clear-all or a shortened retention removed. It stores that text, and summarises those responses,
  through the normal paths, under the same
  switches, summary cap and memory cap. Duplicates that already have their content cost one query for each 5,000 of
  a chunk's duplicates (usually one a chunk), which reads no gap history at all, and no store or model call; the gap
  history is checked only for messages that lack content. The cycle's content line counts
  what came back (`messages read again: ... bodies and ... summaries restored`). If the database can't be asked, the
  import logs `could not check whether ... message(s) read again have their content`, and if it reports content this
  cycle can't offer again, the chunk is treated as unaccounted for. Either way that chunk's reads aren't recorded, and
  no pass is recorded for everyone.
* Nothing is recorded until the watermark that ends the read has been saved. If it can't be saved, the window is
  read again the next time that person is read.
* **While a user scope purge may be running, records are only extended.** The purge deletes a person's watermark, and
  their record with it, before it deletes their conversations, so a record started in between would vouch for
  conversations the purge then deletes. So a chunk read while a purge may have run never starts or restarts a
  record; it only extends records that exist and whose end its window reaches. The database does this by itself
  while the purge holds its SQL lock (`AnalyticsInsights.UserScopePurge`). The import asks for it when the purge's
  marker in Azure Table storage shows a purge running, or one that ended after the chunk started or up to 5 minutes
  before (an allowance for the web app's and the importer's clocks differing), and when it can't read the marker or
  doesn't recognise its value. A clear answer covers only that chunk: each later chunk is checked again, unless the
  check has failed this cycle (below), and one the marker clears is recorded as usual. After the database answers a
  chunk's write that asked it only to extend, the import logs `a user scope purge may have run while this cycle was
  reading`, at most once a cycle, even when that write extended no one; a chunk whose reads aren't offered at all,
  or whose write fails, logs nothing about it. When the check itself fails (any error, or no answer
  within 30 seconds), it logs the Warning `could not check whether a user scope purge is running` once a cycle, and
  the rest of the cycle only extends, without checking again; the next cycle checks again. So the Warning can
  appear without the Information line, and both can appear for the same chunk. The database also only extends by
  itself while the purge holds its SQL lock, and that alone logs neither line: people it leaves unrecorded are
  counted in the cycle's `read records: ... withheld`, beside the Information line
  `the database did not record how far some people have been read`. Anyone left unrecorded is counted as withheld,
  and no pass is recorded for everyone that cycle. The chunk saved their watermarks before it checked, and nothing
  retries the record it couldn't make: a later read records only the window it reads itself, which starts 5 minutes
  before the saved watermark and so can overlap this one. Until a recorded read covers this cycle's window, a
  search for them over it can't report it as having no activity: it reports it as not read or not imported yet,
  unless an earlier coverage reason applies, such as capture being off or the content having expired.
  Without a Storage connection the purge keeps no marker, so only its SQL lock guards. A purge that starts, deletes
  a record and releases its lock in the moment between the import's check and its write isn't caught; a purge is
  dozens of steps, so that is very unlikely.
* A read is recorded only if at least one capture switch (full capture or summaries) is on in the database, and both
  switches there match what the importer captured with. So an organisation that keeps summaries without full text
  still gets read records, and the same "not read" and "not imported yet" answers; but with full text off an empty
  search never says no activity, because only the captured text decides it (above).
* The cycle's content line counts them (`read records: ... people recorded, ... withheld`). If the database can't
  or won't record them, the import logs `how far ... people have been read could not be recorded` or `the database
  did not record how far some people have been read`, and no pass is recorded for everyone that cycle (below).

**A search for one person** rests on that person's record alone. Depending on the store, the portal's role, the
switches and the dates searched, it can also give other reasons, instead of these or as well
(`ConversationContentCoverage.Evaluate`):
* With no record, the answer is "not read" (`personNotRead`), never no activity: the person is outside the import's
  scope, has no Copilot licence, hasn't been reached yet or has been purged while the database still knows them, or
  no read of them has been recorded (read only while capture was off, or withheld or not recorded, as above). A
  person the database no longer knows, for example because a purge deleted their user row too (below), isn't
  searched at all: once the store is installed and the portal's identity has the service role, the portal answers
  that it can't find them (`conversationUserNotFound`); until then it gives the store's or the role's refusal
  instead (`conversationContentNotInstalled` or `conversationServiceRoleMissing`).
* The part of the period before their record starts is "earlier than the importer has read" (`beforeRead`), and the
  part after it ends is "not imported yet" (`pendingImport`).
* It doesn't wait for a pass that reads everyone, which a large tenant may rarely get (below).

**A search across everyone** rests on the latest pass that read everyone in scope. Only the interaction import
records one, by calling `record_capture_pass`, and only after a pass where nobody was past the per-cycle cap
(`CopilotInteractionHistoryMaxUsersPerCycle`), backed off, deferred by the prompt-scoring budget, failed, cut
short by the page cap or answered "not available" by Graph (for example no Copilot licence, an access policy that
blocks them, or no such user), every message the pass couldn't keep was recorded as a gap, and every read was
recorded. It sets:
* `last_cycle_utc` to the pass's start, less the 5-minute overlap. It only moves forward.
* `covered_from_utc` to the latest start among the records of the people the pass read, so everyone it read was read
  without a break from `covered_from_utc` to `last_cycle_utc`. Each pass replaces it.

Nothing else moves them:
* The maintenance stage records the switches at the start of every cycle, before the import has read anything, so
  it never moves them.
* A pass that ran with other switches than the database records changes nothing. For example, summaries switched on
  in settings with no summary model configured.

Nothing outside those two bounds is reported as no activity. A period before `covered_from_utc` is "earlier than
the importer has read" (`beforeRead`), and anything after `last_cycle_utc`, and every period until the first such
pass, is "not imported for everyone in scope yet" (`pendingImport`). Either way, something can rule the period out
first and give its own reason instead, as for one person: the store, the portal's role or the recorded switches, or
a period that ends before its kind was switched on or before the content floor (`retained_from_utc`)
(`ConversationContentCoverage.Evaluate`).

In a large tenant that can be most of the time. With more people in scope than
`CopilotInteractionHistoryMaxUsersPerCycle` (500 by default), or with people the import backs off because they
haven't used Copilot lately, no single pass reads everyone, so recent periods stay "not imported for everyone in
scope yet". Content that was kept is still shown. Only the "no activity" answer is held back, because it would be a
claim about people nobody has read yet. A search for one person isn't held back this way.

The same goes for a tenant whose scope includes people Graph answers "not available" for, typically people without
a Copilot licence when `CopilotInteractionHistoryCopilotLicensedOnly` is off, or people an access policy blocks.
Each cycle either asks Graph for them and gets that answer, or skips them while they are backed off, and either way
no pass is recorded for everyone. That fails safe, and a search for one person who was read still gets its own
answer. Having no history isn't what blocks a pass: a successful read that finds nothing is recorded like any other,
though repeated empty reads back a person off, as above.

**"Everyone" means everyone the import reads.** A person outside its scope (`UserGroupsFilter`,
`CopilotInteractionHistoryGroupsFilter`, `CopilotInteractionHistoryCopilotLicensedOnly`) is never read, so "no
activity" across everyone says nothing about them. A search for that person rests on their own record, so with none
it never answers no activity: it answers "not read" unless something rules the period out first, as above. Leaving
the scope doesn't delete a record they already have; a user purge or `CleanDataByUser` does (below).

**Deleting interactions outside expiry.**
* A user purge and `CleanDataByUser` delete the person's watermark, and their record goes with it (see
  [User purge](#user-purge)), so until a later read of them is recorded, a search for them never answers no
  activity: it answers "not read" unless something rules the period out first, as above. `CleanDataByUser` also
  deletes their user row, and so does the user-scope purge unless something still refers to it, such as an audit
  event. A search for a person the database no longer knows is refused as not found (`conversationUserNotFound`)
  instead, once the store and role checks pass (above).
* `Clean Old Data Data.sql` deletes interactions, and their content with them, but leaves watermarks and records
  alone. If its horizon is shorter than `ConversationContentRetentionDays`, it deletes content that is still within
  its retention, and a period it emptied can read as no activity. That applies whenever content is kept, whatever
  the switches say now, because content captured earlier stays until it expires. Keep its horizon at least as long
  as the retention. Its default is one calendar month before the server's local time (`GETDATE()`), which can be as
  short as 28 days, while interactions are dated in UTC. So with the default 30-day retention set `@archiveDateMax`
  to `dateadd(day, -30, GETUTCDATE())` or earlier.

Three cases leave no gap record:
* If the importer stops between saving interactions and storing their bodies, those messages are imported without
  content. The chunk's watermarks are saved only after its content, so those people's next read, whenever it comes,
  reads those messages again if Graph still returns them, and before it records anyone as read the import offers
  again each kind of content they lack, where they are still eligible for it and no gap of that kind covers them
  (*Messages read again are checked first*, above). The normal switches, caps and failures apply, so this is not a
  guarantee.
* If capture is on but can't start for a cycle, because the content store couldn't be read or the importer's
  identity has lost `conversation_content_service`, that cycle's messages are imported without content. The log
  says so (`nothing is captured this cycle`). No gap row is written, but no read is recorded either, though
  importing them can still move their watermarks on. Only a later read of the person that is recorded, in a cycle
  where capture starts, can extend or restart the record. That read starts at their watermark less the 5-minute
  overlap, and the messages in it that were saved before are checked in the same way. If its window begins after the
  end of their read record, the usual case once their watermark has moved on, the record starts again and the period
  in between is never reported as complete; otherwise the read extends the record.
* If capture is running but content is let go without a gap, for example because storing stopped part-way
  (`storing this chunk's content stopped early`), a check of messages read again failed
  (`could not check whether {n} message(s) read again have their content`) or the gap itself couldn't be recorded
  (`a capture gap of {n} item(s) could not be recorded`), the read records of that chunk's people, up to 25, aren't
  recorded that cycle and no pass is recorded. Their watermarks are saved as usual, so they can move on, and a later
  recorded read of one of them then works as in the case above. When a switch is turned off during the cycle
  (`full capture was switched off during this cycle` or `response summaries were switched off during this cycle`),
  that kind of content is let go without a gap from then on, and no reads are recorded for that chunk or any after
  it that cycle.

### Scale and sizing

These figures come from the release's performance gate: synthetic Contoso data at 1 million and 5 million
interactions, with content for the newest 30 days, on SQL Server 2025 Express (LocalDB) on an 8-vCPU VM shared with
other builds. Real prompts and responses compress differently, so treat them as a guide.
* **Size.** Each stored message (a prompt or a response) takes 958.5 bytes, and each summary 637.5 bytes, including
  row overhead and the `created_utc` index. With both switches on, that is 1,277 bytes per retained interaction
  (every message kept, and a summary for each response): 1.28 GB per million interactions. The figures per row were
  the same at 1 million and 5 million.
* **Rows stay in-row.** Text is stored compressed in the row unless it compresses to more than 8,000 bytes, as 0.49%
  of responses did. Kept out of row instead, it measured 8% larger, with 4.7 times the log to insert it and 16 times
  the reads for a page of results. Uncompressed, it measured 3.6 times the size.
* **Log.** Storing content writes about 1,170 bytes of log per message, plus about 12 KB per call, and expiry about
  1,000–1,060 bytes per row it deletes.
* **Aggregate queries over `copilot_interactions` are unchanged**, because the content is in other tables.
* **Memory is capped per chunk.** The importer holds the compressed text it captures for one chunk of people, and
  ends the chunk early once that reaches 64 MB. The cap is checked before each person starts loading, and a person
  who has started is captured in full, so a chunk can end above it, by a bounded amount. At most 4 people load at
  once, and the import keeps at most 5,000 messages (50 pages of 100) per person per cycle. A capped attempt
  discards its pages before trying a smaller range. So a chunk holds at most
  64 MB plus the compressed text of 4 × 5,000 messages. That is less than the uncompressed Graph pages the import
  already holds for the same people while it reads them.
* **Capture gaps: what was measured, and what is estimated.** Once the cycle's summary cap
  (`ConversationContentSummariesMaxPerCycle`) or time budget (`ConversationContentSummariesBudgetSeconds`) starts
  leaving responses unsummarised, the importer tries to write a "not attempted" row to `capture_gaps` for each set
  of responses it leaves unsummarised: a chunk's new responses (25 people a chunk), and its responses read again that
  still lack a summary (only those with neither a summary row, including an outcome without text, nor a recorded
  summary gap). That is at most one attempt per set that has any, in the first chunk where either limit leaves a
  response unsummarised and in each chunk after it, and a row exists only if it was stored. Rows expire with the
  content. So routine rows number at most (chunks a cycle, from the first one either limit cuts short) × (cycles
  within the retention period) for new responses alone, and at most twice that. At the defaults (up to 500 people a
  cycle, one cycle a day, 30 days) that is about 20 rows a day and 600 retained for new responses alone, and at most
  twice that.
  These figures are derived from the code, not measured, and real counts can be higher: a chunk that stops early at
  the memory cap adds a chunk, up to one per person (500 a cycle) in the worst case; a summaries switch the importer
  couldn't confirm and model failures each add at most one row per set of responses (two a chunk), and storage
  failures one per failed batch; and more cycles a day (a shorter interval, or a run that errored and runs again) add
  their own rows. `get_content_status` reads the gaps through an index that holds every column it needs,
  so its cost grows with the gap rows from the period's start onwards. Measured: 16–20 logical reads with 0–65 gap
  rows; for the procedure's text at round 2 (before the loss bound; not re-measured), over 92 days with no gap rows,
  10 reads for everyone and 13 for one person;
  and 3,102 reads (41 ms) for a 365-day period with 210,000 synthetic gaps. No run of it measured 600 rows. Past the
  defaults (a much higher user cap with long retention), see issue #970. The re-read check (`find_uncaptured`,
  above) reads `capture_gaps` only for messages that lack content. Measured on synthetic data with 25 and 5,000
  messages a call: no gap reads at all when every message has its content, at 600 and at 240,000 gap rows; when some
  lack it, one pass over the gaps newer than the oldest of them, 4–10 reads at 600 rows and 52–2,084 reads (at most
  203 ms) at 240,000.
* **Plan for it.** 10,000 people sending 20 prompts a day, kept 30 days, is 12 million stored messages and 6 million
  summaries: about 15 GB (12 million × 1,277 bytes). At the design's upper bound, 200,000 people at the same rate,
  it is about 307 GB. Size the database for your volume.
* **Id range.** `copilot_interactions.id` is a `bigint`, and the content tables key on it, so it does not run out in
  practice. Before the `202612221200001_WidenCopilotInteractionIds` upgrade it was an `int`, which runs out in about a
  year and a half at 4 million interactions a day (issue #964). The Health page shows how much of the range is used,
  whichever type the column has.

## Retention

These rows describe how individual people used Copilot, turn by turn. They hold no prompt or response text (that
is [conversation content](#conversation-content), which has its own, much shorter retention), but they are still
personal usage data and should not be kept forever.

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
