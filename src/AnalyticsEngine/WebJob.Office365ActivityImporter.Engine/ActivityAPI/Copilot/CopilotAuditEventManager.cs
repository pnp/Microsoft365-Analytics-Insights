using Common.Entities;
using DataUtils;
using DataUtils.Sql;
using DataUtils.Sql.Inserts;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using Microsoft.Data.SqlClient;
using System.Linq;
using System.Threading.Tasks;
using WebJob.Office365ActivityImporter.Engine;
using WebJob.Office365ActivityImporter.Engine.ActivityAPI.Copilot;
using WebJob.Office365ActivityImporter.Engine.Entities.Serialisation;
using CostEstimate = WebJob.Office365ActivityImporter.Engine.ActivityAPI.Copilot.CostEstimate;

namespace ActivityImporter.Engine.ActivityAPI.Copilot
{
    /// <summary>
    /// Saves copilot event metadata to SQL (staging tables first, then merged via supplied scripts).
    /// Responsibilities:
    /// - Adapt raw audit events into staging entities (files / meetings / chat-only)
    /// - Accumulate batches for high-speed bulk insert
    /// - Provide per-event and batch-level logging
    /// </summary>
    public class CopilotAuditEventManager : IDisposable
    {
        private readonly ICopilotMetadataLoader _copilotEventAdaptor;
        private readonly ILogger _logger;
        private readonly bool _resolveResourceMetadata;
        private readonly ICopilotStagingWriter _stagingWriter;
        private readonly Func<Guid, Task> _enqueueEnrichmentRetry;

        // Batch-level totals (across all processed events since last commit)
        private int _totalMeetingsCount;
        private int _totalFilesCount;
        private int _totalChatOnlyCount;

        // Interactions staged without their file/meeting details because Graph failed transiently. Inside the save
        // lock every lookup is made once; see GraphFileMetadataLoader.GetSpoFileInfo for where retries happen.
        private int _totalUnenrichedAfterTransientFailure;

        // Of those, the ones with no durable retry queue to recover them (no Storage connection string).
        private int _totalUnenrichedWithoutDurableRetry;

        // Optional values staged in a form that fits their column (see WithMessageIdsThatFit / WithModelNamesThatFit),
        // reported once per batch at commit: by length, never by value.
        private int _totalOverWidthMessageIds;
        private int _longestOverWidthMessageId;
        private int _totalOverWidthModelNames;
        private int _longestOverWidthModelName;

        // The run-scoped loader's in-lock lookup counters when this batch started, so the commit can report the batch's share.
        private CopilotLookupStats _inLockStatsAtBatchStart;

        /// <summary>
        /// Interactions staged since the last commit without their file or meeting details because Microsoft Graph
        /// failed transiently (throttling, a server error or a timeout).
        /// </summary>
        public int UnenrichedAfterTransientFailureCount => _totalUnenrichedAfterTransientFailure;

        /// <summary>
        /// Production entry point: builds the SQL staging writer from a connection string. Kept as a thin
        /// overload so SaveSession.Init() and every other existing call site is unchanged. See issue #367.
        /// </summary>
        public CopilotAuditEventManager(string connectionString, ICopilotMetadataLoader copilotEventAdaptor, ILogger logger, bool resolveResourceMetadata = true,
            Func<Guid, Task> enqueueEnrichmentRetry = null)
            : this(BuildSqlStagingWriter(connectionString, copilotEventAdaptor, logger), copilotEventAdaptor, logger, resolveResourceMetadata, enqueueEnrichmentRetry)
        {
        }

        /// <summary>
        /// Validates in the original order - connection string, then adaptor, then logger - before building
        /// the writer. A constructor initialiser runs before the constructor body, so without this the
        /// writer's own logger check would fire first and change the ParamName reported when more than one
        /// argument is null.
        /// </summary>
        private static ICopilotStagingWriter BuildSqlStagingWriter(string connectionString, ICopilotMetadataLoader copilotEventAdaptor, ILogger logger)
        {
            if (string.IsNullOrEmpty(connectionString)) throw new ArgumentException($"'{nameof(connectionString)}' cannot be null or empty.", nameof(connectionString));
            if (copilotEventAdaptor == null) throw new ArgumentNullException(nameof(copilotEventAdaptor));
            if (logger == null) throw new ArgumentNullException(nameof(logger));

            return new SqlCopilotStagingWriter(connectionString, logger);
        }

        /// <summary>
        /// Testable entry point: the adaptation rules run against any <see cref="ICopilotStagingWriter"/>,
        /// so the context-priority order, agent-metadata-only mode and the null-record guard can all be
        /// asserted with no database.
        /// </summary>
        internal CopilotAuditEventManager(ICopilotStagingWriter stagingWriter, ICopilotMetadataLoader copilotEventAdaptor, ILogger logger, bool resolveResourceMetadata = true,
            Func<Guid, Task> enqueueEnrichmentRetry = null)
        {
            _stagingWriter = stagingWriter ?? throw new ArgumentNullException(nameof(stagingWriter));
            _copilotEventAdaptor = copilotEventAdaptor ?? throw new ArgumentNullException(nameof(copilotEventAdaptor));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _resolveResourceMetadata = resolveResourceMetadata;
            _enqueueEnrichmentRetry = enqueueEnrichmentRetry;
            _inLockStatsAtBatchStart = (copilotEventAdaptor as GraphFileMetadataLoader)?.InLockStats;
        }

        /// <summary>
        /// Adapts a single Copilot audit record into staging entities. Does NOT commit to SQL.
        /// </summary>
        public async Task SaveSingleCopilotEventToSqlStaging(CopilotAuditLogContent auditRecord, CommonAuditEvent baseOfficeEvent)
        {
            if (auditRecord == null || baseOfficeEvent == null)
            {
                _logger.LogWarning("CopilotAuditEventManager received null auditRecord or baseOfficeEvent.");
                return;
            }

            // Agent-metadata-only mode: when resource resolution is disabled, stage every interaction as a
            // chat-only record - which still carries the agent id/name/type, cost, messages and accessed
            // resources - and skip all file/meeting Graph resolution. This removes the serial, network-bound
            // Graph calls from the save path for tenants that only want Copilot agent-level reporting.
            if (!_resolveResourceMetadata)
            {
                AddChatOnly(auditRecord, baseOfficeEvent);
                _totalChatOnlyCount++;
                _logger.LogTrace($"Event {baseOfficeEvent.Id}: staged agent metadata only (Copilot resource resolution disabled).");
                return;
            }

            // Per-event counts (for logging only)
            int eventMeetings = 0, eventFiles = 0, eventChats = 0;

            var contexts = auditRecord.CopilotEventData?.Contexts;
            if (contexts != null && contexts.Count > 0)
            {
                // NOTE: per the Copilot schema (https://learn.microsoft.com/office/office-365-management-api/copilot-schema)
                // Contexts is an unordered collection. Current behaviour: the first meeting OR file context
                // ends iteration; chat contexts are additive but only the first is staged. This is intentional
                // and verified by CopilotEventManagerMeetingContextTakesPriorityOverChat /
                // CopilotEventManagerFileContextBreaksBeforeChat tests. If product semantics ever require
                // capturing trailing chat contexts after a meeting/file, those tests must be updated together
                // with this loop.
                //
                // Note this loop only decides which SINGLE context gets RESOLVED (Graph lookup) into
                // copilot_event_files / copilot_event_meetings. Every context - including the ones skipped
                // here - is staged verbatim via contexts_json and lands in dbo.copilot_event_contexts, so
                // the unordered-collection caveat above no longer means data is lost.
                foreach (var context in contexts)
                {
                    // Only one meeting OR file per event is relevant; chat contexts are additive.
                    if (context.Type == ActivityImportConstants.COPILOT_CONTEXT_TYPE_TEAMS_MEETING)
                    {
                        if (eventMeetings == 0) // safeguard against multiple meeting contexts
                        {
                            if (await TryAddMeetingAsync(context.Id, auditRecord, baseOfficeEvent))
                            {
                                eventMeetings++; _totalMeetingsCount++;
                            }
                            else if (eventMeetings == 0 && eventFiles == 0 && eventChats == 0)
                            {
                                AddChatOnly(auditRecord, baseOfficeEvent);
                                eventChats++; _totalChatOnlyCount++;
                            }
                        }
                        break; // meeting ends further processing for meeting/file
                    }
                    else if (context.Type == ActivityImportConstants.COPILOT_CONTEXT_TYPE_TEAMS_CHAT)
                    {
                        if (eventChats == 0) // safeguard against multiple chat contexts for the same event
                        {
                            AddChatOnly(auditRecord, baseOfficeEvent);
                            eventChats++; _totalChatOnlyCount++;
                        }
                    }
                    else
                    {
                        if (eventFiles == 0) // only capture first file-relevant context
                        {
                            if (await TryAddFileAsync(context.Id, auditRecord, baseOfficeEvent))
                            {
                                eventFiles++; _totalFilesCount++;
                            }
                            else if (eventMeetings == 0 && eventFiles == 0 && eventChats == 0)
                            {
                                AddChatOnly(auditRecord, baseOfficeEvent);
                                eventChats++; _totalChatOnlyCount++;
                            }
                        }
                        break; // after first file we break out (matching prior behaviour)
                    }
                }
            }
            else
            {
                // No context => treat as chat-only interaction.
                AddChatOnly(auditRecord, baseOfficeEvent);
                eventChats++; _totalChatOnlyCount++;
            }

            if (eventMeetings > 0 || eventFiles > 0 || eventChats > 0)
            {
                _logger.LogDebug($"Event {baseOfficeEvent.Id}: staged {eventChats} chat(s), {eventMeetings} meeting(s), {eventFiles} file(s).");
            }
            else
            {
                _logger.LogTrace($"Event {baseOfficeEvent.Id}: no copilot metadata to stage (host '{auditRecord.CopilotEventData?.AppHost}')");
            }
        }

        private async Task<bool> TryAddMeetingAsync(string contextId, CopilotAuditLogContent auditRecord, CommonAuditEvent baseOfficeEvent)
        {
            try
            {
                string userGuid;
                if (_copilotEventAdaptor is GraphFileMetadataLoader boundedLoader)
                {
                    // Bounded and made once inside the save lock, like the meeting lookup below. A user Graph can't read is
                    // remembered for the run, so it costs one call, not one per meeting interaction.
                    userGuid = await boundedLoader.GetUserIdFromUpnSingleAttempt(baseOfficeEvent.User.UserPrincipalName);
                    if (userGuid == null)
                    {
                        _logger.LogDebug($"Event {baseOfficeEvent.Id}: its user could not be read from Microsoft Graph; staging the Copilot interaction without meeting enrichment.");
                        return false;
                    }
                }
                else
                {
                    userGuid = await _copilotEventAdaptor.GetUserIdFromUpn(baseOfficeEvent.User.UserPrincipalName);
                }
                var meetingId = StringUtils.GetOnlineMeetingId(contextId, userGuid);
                // Bounded and made once inside the save lock, like the file lookup below.
                var meetingInfo = _copilotEventAdaptor is GraphFileMetadataLoader graphLoader
                    ? await graphLoader.GetMeetingInfoSingleAttempt(meetingId, userGuid)
                    : await _copilotEventAdaptor.GetMeetingInfo(meetingId, userGuid);

                var row = new TeamsCopilotLogTempEntity
                {
                    MeetingId = meetingId,
                    MeetingCreatedUTC = meetingInfo?.CreatedUTC,
                    // online_meetings.name is nvarchar(100); the merge trims too, but can't avoid splitting a surrogate pair.
                    MeetingName = AuditStagingText.TrimToLength(meetingInfo?.Subject, AuditStagingText.MeetingNameMaxLength),
                };
                PopulateCommonStagingFields(row, auditRecord, baseOfficeEvent);
                _stagingWriter.StageTeams(row);
                return true; // staged regardless of meetingInfo retrieval success
            }
            catch (Exception ex)
            {
                await QueueTransientFailureAsync(baseOfficeEvent.Id, ex);
                LogOptionalEnrichmentFailure(ex, $"Failed to resolve optional meeting metadata for event {baseOfficeEvent.Id} context {contextId}; staging the Copilot interaction without meeting enrichment.");
                return false;
            }
        }

        private async Task<bool> TryAddFileAsync(string contextId, CopilotAuditLogContent auditRecord, CommonAuditEvent baseOfficeEvent)
        {
            try
            {
                // Skip the Graph lookup for contexts that can never resolve to a SharePoint/OneDrive file
                // (local drive paths like C:\..., UNC \\server\share, the "DataAgent" sentinel). On one large
                // customer's export these accounted for a chunk of the "No file info found" warnings - each a doomed
                // Graph round-trip (network + throttling risk) that always returned nothing. We still stage the row
                // exactly as a null lookup would (so reporting is unchanged), just without the call. Any other
                // context (URL, opaque id, or empty) is resolved exactly as before.
                SpoDocumentFileInfo spFileInfo = null;
                if (ShouldSkipGraphFileLookup(contextId))
                {
                    _logger.LogTrace($"Skipping Graph file lookup for non-SharePoint copilot context id {contextId} (event {baseOfficeEvent.Id})");
                }
                else
                {
                    // One attempt, and no waiting: this runs inside the save's SQL lock. Retrying with back-off is the
                    // prewarm's job, outside the lock, through the same run-scoped loader's GetSpoFileInfo.
                    spFileInfo = _copilotEventAdaptor is GraphFileMetadataLoader graphLoader
                        ? await graphLoader.GetSpoFileInfoSingleAttempt(contextId, baseOfficeEvent.User.UserPrincipalName)
                        : await _copilotEventAdaptor.GetSpoFileInfo(contextId, baseOfficeEvent.User.UserPrincipalName);
                    if (spFileInfo == null)
                    {
                        // Expected and high-volume: many copilot contexts (e.g. securitycopilot.microsoft.com
                        // hosts) are not resolvable SharePoint files, so Graph legitimately returns nothing.
                        // These were ~thousands of warnings per cycle; log at Debug so they don't drown real
                        // warnings. The row is still staged exactly as a null lookup (reporting unchanged).
                        _logger.LogDebug($"No file info found for copilot context type with id {contextId} (event {baseOfficeEvent.Id})");
                    }
                }

                var row = new SPCopilotLogTempEntity
                {
                    FileExtension = spFileInfo?.Extension,
                    // event_file_names.file_name is nvarchar(250): one longer name used to fail the merge for the
                    // whole batch, on every retry.
                    FileName = AuditStagingText.TrimToLength(spFileInfo?.Filename, AuditStagingText.FileNameMaxLength),
                    // Keep the SharePoint URL within the urls.full_url column width (nvarchar(850)):
                    // strip the volatile xsdata token, else reduce to the page path. See issue #122.
                    Url = StringUtils.EnsureUrlWithinLength(spFileInfo?.Url, Common.Entities.Url.FullUrlMaxLength),
                    UrlBase = spFileInfo?.SiteUrl,
                };
                PopulateCommonStagingFields(row, auditRecord, baseOfficeEvent);
                _stagingWriter.StageSharePoint(row);
                return true; // staged regardless
            }
            catch (Exception ex)
            {
                await QueueTransientFailureAsync(baseOfficeEvent.Id, ex);
                LogOptionalEnrichmentFailure(ex, $"Failed to resolve optional file metadata for event {baseOfficeEvent.Id} context {contextId}; staging the Copilot interaction without file enrichment.");
                return false;
            }
        }

        /// <summary>
        /// A transient failure is counted in the batch's one enrichment line at commit, so per event it is Debug only; any
        /// other failure stays a Warning with its exception.
        /// </summary>
        private void LogOptionalEnrichmentFailure(Exception ex, string message)
        {
            if (IsTransientEnrichmentFailure(ex))
                _logger.LogDebug(message + $" ({ex.GetType().Name})");
            else
                _logger.LogWarning(ex, message);
        }

        private async Task QueueTransientFailureAsync(Guid eventId, Exception ex)
        {
            if (IsTransientEnrichmentFailure(ex))
            {
                _totalUnenrichedAfterTransientFailure++;
                if (_enqueueEnrichmentRetry == null)
                {
                    // No Storage, so no durable queue. Failing here used to abandon the whole batch's metadata pass before
                    // any commit ran; the next cycle then de-duplicated the already-merged audit rows and checkpointed the
                    // blob, so the batch's Copilot, DLP, Power Platform and SharePoint metadata were lost for good. Save
                    // the interaction chat-only instead (the caller does), and say so once per batch at commit.
                    _totalUnenrichedWithoutDurableRetry++;
                    return;
                }
                // A storage failure deliberately escapes the optional-enrichment catch: the source blob must not
                // be acknowledged until there is either durable enrichment or durable work to recover it.
                await _enqueueEnrichmentRetry(eventId);
            }
        }

        /// <summary>
        /// Graph throttling or a server error, a request that failed to connect, or one that ran out of time: a failure
        /// that says nothing about the file or meeting, so an interaction saved without its details is worth counting.
        /// </summary>
        internal static bool IsTransientEnrichmentFailure(Exception ex)
        {
            if (GraphFileMetadataLoader.IsRetryableGraphFailure(ex))
            {
                return true;
            }
            for (var e = ex; e != null; e = e.InnerException)
            {
                if (e is OperationCanceledException || e is TimeoutException)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// True when <paramref name="contextId"/> is a known reference that Graph can never resolve to a
        /// SharePoint / OneDrive file - a local drive path (<c>C:\...</c>), a UNC path
        /// (<c>\\server\share</c>) or the <c>DataAgent</c> sentinel - so the lookup should be skipped.
        /// Copilot events routinely reference such non-SharePoint contexts (a user asking Copilot about a file
        /// on their desktop); resolving them via Graph is a guaranteed miss. Deliberately conservative: returns
        /// false (i.e. still attempt) for anything else, including URLs, opaque ids and null/empty - so behaviour
        /// is unchanged for every context except the clearly-non-SharePoint ones.
        /// </summary>
        public static bool ShouldSkipGraphFileLookup(string contextId)
        {
            if (string.IsNullOrWhiteSpace(contextId))
            {
                return false;
            }

            var id = contextId.Trim();

            // Local drive path, e.g. C:\Users\... or D:/...
            if (id.Length >= 3 && char.IsLetter(id[0]) && id[1] == ':' && (id[2] == '\\' || id[2] == '/'))
            {
                return true;
            }

            // UNC path, e.g. \\server\share\...
            if (id.StartsWith("\\\\", StringComparison.Ordinal))
            {
                return true;
            }

            // Known non-file sentinel.
            if (id.Equals("DataAgent", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        private void AddChatOnly(CopilotAuditLogContent auditRecord, CommonAuditEvent baseOfficeEvent)
        {
            var row = new ChatOnlyCopilotLogTempEntity();
            PopulateCommonStagingFields(row, auditRecord, baseOfficeEvent);
            _stagingWriter.StageChatOnly(row);
        }

        /// <summary>
        /// Fills the fields every Copilot staging row carries, regardless of workload (SharePoint
        /// file / Teams meeting / chat-only). Kept in one place so a newly persisted audit field
        /// can't be wired into two of the three staging paths and silently dropped on the third.
        /// </summary>
        private void PopulateCommonStagingFields(BaseCopilotLogTempEntity row, CopilotAuditLogContent auditRecord, CommonAuditEvent baseOfficeEvent)
        {
            row.EventId = baseOfficeEvent.Id;
            // app_host is a NOT NULL staging column, so fall back rather than failing the whole
            // batch insert on a payload that omits AppHost (previously only the chat-only path did).
            row.AppHost = auditRecord.CopilotEventData?.AppHost ?? "Unknown";
            row.AgentId = auditRecord.AgentId;
            row.AgentName = auditRecord.AgentName;
            row.AgentFallbackName = auditRecord.AgentFallbackName;
            row.IsCustomAgent = auditRecord.IsCustomAgent;
            row.AccessedResourcesJson = SerializeAccessedResources(auditRecord.CopilotEventData?.AccessedResources);
            row.MessagesJson = SerializeMessages(auditRecord);
            row.ModelTransparencyDetailsJson = SerializeModelTransparencyDetails(auditRecord);
            row.ContextsJson = SerializeContexts(auditRecord.CopilotEventData?.Contexts);
            row.AISystemPluginsJson = SerializeAISystemPlugins(auditRecord);
            row.ThreadId = auditRecord.CopilotEventData?.ThreadId;
            row.ConversationId = auditRecord.CopilotEventData?.ConversationId;
            row.ClientRegion = auditRecord.ClientRegion;
            row.CopilotLogVersion = auditRecord.CopilotLogVersion;
            row.CopilotCreditEstimateTotal = auditRecord.Cost?.TotalCredits;
            row.CopilotCreditEstimateJson = SerializeCopilotCreditEstimation(auditRecord);
        }

        /// <summary>
        /// Serializes AccessedResources list to JSON for staging table storage
        /// </summary>
        internal string SerializeAccessedResources(IEnumerable<AccessedResource> accessedResources)
        {
            if (accessedResources == null || !accessedResources.Any())
            {
                return null;
            }

            try
            {
                return JsonConvert.SerializeObject(accessedResources);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to serialize AccessedResources");
                return null;
            }
        }

        /// <summary>
        /// Serializes Messages from CopilotAuditLogContent to JSON for staging table storage.
        /// Uses the ParsedAuditEvent property which contains the deserialized audit event data.
        ///
        /// BOTH prompts and responses are serialized. Previously only responses (IsPrompt = false)
        /// were kept, because the only field persisted was the message id and a prompt row carried
        /// no extra information. They are kept now because the persisted is_prompt flag would be a
        /// constant if prompts were dropped, and because JailbreakDetected is a property OF the prompt -
        /// dropping prompt rows would discard the audit feed's only jailbreak signal outright.
        ///
        /// This used to be justified by the schema's Size instead. That was wrong: Microsoft documents
        /// Size as "currently not used", so it is NULL in practice and carries no input volume. See the
        /// remarks on CopilotMessage.Size.
        ///
        /// Cost estimation is unaffected: it reads ParsedAuditEvent directly and does its own IsPrompt
        /// filtering.
        /// </summary>
        internal string SerializeMessages(CopilotAuditLogContent auditRecord)
        {
            if (auditRecord?.ParsedAuditEvent?.Messages == null || auditRecord.ParsedAuditEvent.Messages.Count == 0)
            {
                return null;
            }

            try
            {
                return JsonConvert.SerializeObject(WithMessageIdsThatFit(auditRecord.ParsedAuditEvent.Messages));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to serialize Messages from audit record");
                return null;
            }
        }

        /// <summary>
        /// The messages as staged: an Id longer than <c>copilot_event_messages.message_id</c> is replaced by its
        /// <see cref="AuditStagingText.FitIdentifier"/> form. The merge reads the Id out of the staged JSON, and one longer
        /// value used to fail the shared Copilot merge for the whole batch, on every retry. The parsed event is not
        /// changed: credit estimation reads it too.
        /// </summary>
        private List<CostEstimate.Message> WithMessageIdsThatFit(List<CostEstimate.Message> messages)
        {
            if (!messages.Any(m => m?.Id != null && m.Id.Length > AuditStagingText.CopilotMessageIdMaxLength))
            {
                return messages;
            }

            var staged = new List<CostEstimate.Message>(messages.Count);
            foreach (var message in messages)
            {
                if (message?.Id == null || message.Id.Length <= AuditStagingText.CopilotMessageIdMaxLength)
                {
                    staged.Add(message);
                    continue;
                }

                _totalOverWidthMessageIds++;
                _longestOverWidthMessageId = Math.Max(_longestOverWidthMessageId, message.Id.Length);
                staged.Add(new CostEstimate.Message
                {
                    Id = AuditStagingText.FitIdentifier(message.Id, AuditStagingText.CopilotMessageIdMaxLength),
                    IsPrompt = message.IsPrompt,
                    JailbreakDetected = message.JailbreakDetected,
                    Size = message.Size,
                    Type = message.Type,
                });
            }
            return staged;
        }

        /// <summary>
        /// Serializes the interaction's Contexts to JSON for staging table storage. ALL contexts are
        /// serialized, including the ones the file/meeting resolution above ignores (it only ever
        /// acts on the first file or meeting context), so nothing in an unordered Contexts collection
        /// is silently discarded.
        /// </summary>
        internal string SerializeContexts(IEnumerable<Context> contexts)
        {
            if (contexts == null || !contexts.Any())
            {
                return null;
            }

            try
            {
                return JsonConvert.SerializeObject(contexts);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to serialize Contexts");
                return null;
            }
        }

        /// <summary>
        /// Serializes the AISystemPlugin entries (plugins / connectors that grounded the answer) to
        /// JSON for staging table storage. Prefers the strongly-typed CopilotEventData collection and
        /// falls back to the parsed audit event, since the two are populated from the same payload
        /// but different call sites construct one or the other.
        /// </summary>
        internal string SerializeAISystemPlugins(CopilotAuditLogContent auditRecord)
        {
            var plugins = auditRecord?.CopilotEventData?.AISystemPlugin;
            if (plugins == null || plugins.Count == 0)
            {
                plugins = auditRecord?.ParsedAuditEvent?.AISystemPlugin;
            }

            if (plugins == null || plugins.Count == 0)
            {
                return null;
            }

            try
            {
                return JsonConvert.SerializeObject(plugins);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to serialize AISystemPlugin entries from audit record");
                return null;
            }
        }

        /// <summary>
        /// Serializes ModelTransparencyDetails from CopilotAuditLogContent to JSON for staging table storage.
        /// Used to track which AI models (e.g., DEEP_LEO for deep reasoning) were used in the conversation.
        /// </summary>
        internal string SerializeModelTransparencyDetails(CopilotAuditLogContent auditRecord)
        {
            if (auditRecord?.ParsedAuditEvent?.ModelTransparencyDetails == null ||
                auditRecord.ParsedAuditEvent.ModelTransparencyDetails.Count == 0)
            {
                return null;
            }

            try
            {
                return JsonConvert.SerializeObject(WithModelNamesThatFit(auditRecord.ParsedAuditEvent.ModelTransparencyDetails));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to serialize ModelTransparencyDetails from audit record");
                return null;
            }
        }

        /// <summary>
        /// The model details as staged: a ModelName longer than <c>copilot_ai_models.name</c> is trimmed to it, as the merge
        /// already trims the provider and version beside it. One longer name used to fail the shared Copilot merge for the
        /// whole batch, on every retry. The parsed event is not changed: credit estimation reads the model names.
        /// </summary>
        private List<CostEstimate.ModelTransparencyDetail> WithModelNamesThatFit(List<CostEstimate.ModelTransparencyDetail> models)
        {
            if (!models.Any(m => m?.ModelName != null && m.ModelName.Length > AuditStagingText.CopilotAiModelNameMaxLength))
            {
                return models;
            }

            var staged = new List<CostEstimate.ModelTransparencyDetail>(models.Count);
            foreach (var model in models)
            {
                if (model?.ModelName == null || model.ModelName.Length <= AuditStagingText.CopilotAiModelNameMaxLength)
                {
                    staged.Add(model);
                    continue;
                }

                _totalOverWidthModelNames++;
                _longestOverWidthModelName = Math.Max(_longestOverWidthModelName, model.ModelName.Length);
                staged.Add(new CostEstimate.ModelTransparencyDetail
                {
                    ModelName = AuditStagingText.TrimToLength(model.ModelName, AuditStagingText.CopilotAiModelNameMaxLength),
                    ModelProviderName = model.ModelProviderName,
                    ModelVersion = model.ModelVersion,
                });
            }
            return staged;
        }

        /// <summary>
        /// Serializes CopilotCreditEstimation from CopilotAuditLogContent to JSON for staging table storage.
        /// Contains breakdown of Copilot Credits consumed including generative answers, tenant graph grounding, deep reasoning, etc.
        /// </summary>
        internal string SerializeCopilotCreditEstimation(CopilotAuditLogContent auditRecord)
        {
            if (auditRecord?.Cost == null)
            {
                return null;
            }

            try
            {
                return JsonConvert.SerializeObject(auditRecord.Cost);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to serialize CopilotCreditEstimation from audit record");
                return null;
            }
        }

        /// <summary>
        /// Commits all staged entities to their respective staging tables + merge scripts, then clears internal state.
        /// </summary>
        public async Task CommitAllChanges()
        {
            _logger.LogDebug($"Committing batch: {_totalFilesCount} file(s), {_totalMeetingsCount} meeting(s), {_totalChatOnlyCount} chat-only event(s) to SQL.");

            // The staging tables, merge scripts and per-table timing now live in the writer (see #367).
            // The timings come back so this trace keeps interleaving them with the per-workload event
            // counts, which only the manager knows.
            var timings = await _stagingWriter.CommitAllChanges();

            var copilotTimingMsg = $"Copilot commit timing: SP-docs {(timings.SharePoint.TotalMilliseconds / 1000.0).ToString("n1")}s ({_totalFilesCount.ToString("n0")} file event(s)), " +
                $"Teams {(timings.Teams.TotalMilliseconds / 1000.0).ToString("n1")}s ({_totalMeetingsCount.ToString("n0")} meeting event(s)), " +
                $"chat-only {(timings.ChatOnly.TotalMilliseconds / 1000.0).ToString("n1")}s ({_totalChatOnlyCount.ToString("n0")} chat-only event(s)).";
            // Surface a slow Copilot merge (the usual bottleneck) at Information so it stands out in the traces;
            // keep routine fast batches at Debug to avoid per-batch noise.
            if (timings.Total.TotalMilliseconds >= 5000)
                _logger.LogInformation(copilotTimingMsg);
            else
                _logger.LogDebug(copilotTimingMsg);

            // One line per batch for what enrichment could not do. Queued interactions are recovered by the durable worker;
            // without Storage there is no queue, so those stay chat-only.
            var queued = _totalUnenrichedAfterTransientFailure - _totalUnenrichedWithoutDurableRetry;
            if (queued > 0)
            {
                _logger.LogWarning($"Copilot enrichment: {queued.ToString("n0")} interaction(s) in this batch were saved without " +
                    "their file or meeting details because Microsoft Graph failed transiently (throttling, server errors or timeouts). " +
                    "They are queued for durable re-enrichment; until a retry succeeds or the item reaches a terminal outcome, " +
                    "file and meeting breakdowns under-count them.");
            }
            if (_totalUnenrichedWithoutDurableRetry > 0)
            {
                _logger.LogWarning($"Copilot enrichment: {_totalUnenrichedWithoutDurableRetry.ToString("n0")} interaction(s) in this batch " +
                    "were saved chat-only, without their file or meeting details, because Microsoft Graph failed transiently and no " +
                    "durable retry queue is configured (no Storage connection string). They will not be re-enriched, so file and meeting " +
                    "breakdowns under-count them. Configure Storage to have such interactions retried.");
            }

            LogInLockLookupStats();

            if (_totalOverWidthMessageIds > 0 || _totalOverWidthModelNames > 0)
            {
                _logger.LogWarning($"Copilot metadata: {_totalOverWidthMessageIds:n0} message id(s) were longer than " +
                    $"copilot_event_messages.message_id ({AuditStagingText.CopilotMessageIdMaxLength} characters; longest {_longestOverWidthMessageId:n0}) " +
                    "and were stored in a shortened form that still tells them apart; " +
                    $"{_totalOverWidthModelNames:n0} AI model name(s) were longer than copilot_ai_models.name " +
                    $"({AuditStagingText.CopilotAiModelNameMaxLength} characters; longest {_longestOverWidthModelName:n0}) and were trimmed to it. " +
                    "The interactions were saved.");
            }

            // Clear counters for next batch. The staged rows are cleared by the writer.
            _totalFilesCount = 0;
            _totalMeetingsCount = 0;
            _totalChatOnlyCount = 0;
            _totalUnenrichedAfterTransientFailure = 0;
            _totalUnenrichedWithoutDurableRetry = 0;
            _totalOverWidthMessageIds = 0;
            _longestOverWidthMessageId = 0;
            _totalOverWidthModelNames = 0;
            _longestOverWidthModelName = 0;
        }

        /// <summary>
        /// One line per batch for the Graph lookups made while the save held its SQL lock, the cost D-3 bounded. Debug when
        /// quick and clean, Information when slow, Warning when any failed transiently or hit their deadline.
        /// </summary>
        private void LogInLockLookupStats()
        {
            var loader = _copilotEventAdaptor as GraphFileMetadataLoader;
            if (loader == null) return;
            var now = loader.InLockStats;
            var batch = now.Since(_inLockStatsAtBatchStart);
            _inLockStatsAtBatchStart = now;
            if (batch.Lookups == 0) return;

            var message = $"Copilot enrichment in-lock lookups: {batch.Lookups:n0} lookup(s), {batch.CacheHits:n0} cache hit(s), " +
                $"{batch.Resolved:n0} resolved, {batch.Unresolvable:n0} unresolvable, {batch.Transient:n0} transient " +
                $"({batch.MemoSkips:n0} skipped Graph after a recent transient failure, {batch.DeadlineHits:n0} hit the deadline); " +
                $"{batch.GraphCalls:n0} Graph call(s), no SDK retries; elapsed {batch.ElapsedMs:n0} ms.";
            if (batch.Transient > 0)
                _logger.LogWarning(message);
            else if (batch.ElapsedMs >= 5000)
                _logger.LogInformation(message);
            else
                _logger.LogDebug(message);
        }

        /// <summary>
        /// Repairs any <c>dbo.copilot_chats</c> rows that are missing the denormalised <c>user_id</c> /
        /// <c>time_stamp</c> columns, copying them from the parent audit event.
        ///
        /// <para>
        /// Migration <c>DenormaliseCopilotChatUserAndTime</c> backfills existing rows once and is then stamped,
        /// but the columns stay NULLable - so a chat inserted by an OLDER importer during the upgrade window,
        /// or into a clustered-key range the backfill had already passed, keeps NULL for ever. Every Copilot
        /// report filters <c>c.time_stamp &gt;= @from</c>, and NULL fails that comparison, so such rows would be
        /// silently missing from the figures. That is the defect class issue #360 was raised for, so the
        /// importer heals them rather than relying on the upgrade being performed perfectly.
        /// </para>
        /// <para>
        /// <b>Called once per import CYCLE from the web-job top level</b> (<c>Program.cs</c>, immediately after
        /// the <c>DownloadActivityData</c> try/catch and OUTSIDE it), deliberately not from the merge SQL, not
        /// per save batch, and not from <c>ActivityImporter.LoadReportsAndSave</c>. Each of those was tried and
        /// each leaves a hole: the merge only runs when its staging queue has rows; the save path is skipped
        /// when a cycle downloads nothing; and <c>LoadReportsAndSave</c> is skipped when the activity import
        /// throws or when no organisation URLs are configured. The repair only needs SQL, so it must not be
        /// gated on the import having succeeded.
        /// </para>
        /// <para>
        /// Costs 4 logical reads when there is nothing to do (a seek to the head of
        /// <c>IX_copilot_chats_time_stamp_user_id</c>, where NULLs sort first), measured on a 12M-row table.
        /// Never allowed to fail an import: an import that saved its data is a success even if this
        /// maintenance step could not run, and it is simply retried on the next cycle.
        /// </para>
        /// <para>
        /// The command timeout is finite on purpose. <c>CommandTimeout = 0</c> would mean that if the UPDATE
        /// were ever blocked on a lock it would wait for ever - and a hang is not an exception, so the
        /// try/catch below could not rescue it and the web job's cycle would stall indefinitely. Timing out
        /// and retrying on the next cycle is strictly safer for a best-effort maintenance step.
        /// </para>
        /// </summary>
        public static async Task RepairDenormalisedColumnsAsync(string connectionString, ILogger logger)
        {
            if (string.IsNullOrEmpty(connectionString)) return;

            // Generous enough for the bounded 1M-row drain (measured ~107s for 12M rows), but finite.
            const int repairTimeoutSecs = 1800;

            try
            {
                var rr = new ProjectResourceReader(System.Reflection.Assembly.GetExecutingAssembly());
                var sql = rr.ReadResourceString(
                    "WebJob.Office365ActivityImporter.Engine.ActivityAPI.Copilot.SQL.repair_denormalised_copilot_columns.sql");

                using (var con = AzureSqlTokenAuth.CreateConnection(connectionString))
                {
                    await con.OpenAsync();
                    using (var cmd = new SqlCommand(sql, con) { CommandTimeout = repairTimeoutSecs })
                    {
                        var repaired = await cmd.ExecuteScalarAsync();
                        var count = repaired == null || repaired == DBNull.Value ? 0L : Convert.ToInt64(repaired);
                        if (count > 0)
                        {
                            logger.LogWarning(
                                $"Repaired {count:n0} Copilot interaction(s) that were missing their denormalised "
                                + "user/timestamp columns, and were therefore invisible to the Copilot Adoption "
                                + "report. This is expected shortly after upgrading; if it keeps happening, an "
                                + "older importer build is still writing to this database.");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "Could not repair denormalised Copilot columns this cycle. The import itself succeeded; "
                    + "any affected interactions stay hidden from Copilot reports until a later cycle repairs them.");
            }
        }

        /// <summary>
        /// Merges Copilot agents that an older importer split across several <c>copilot_agents</c> rows. Each row
        /// is mapped to the id <see cref="CopilotAuditLogContent.NormalizeAgentId"/> produces today, and the rows
        /// that share an id are merged into one, interactions included. See
        /// <c>repair_split_copilot_agents.sql</c> and issue #699.
        /// </summary>
        /// <remarks>
        /// Called once per import cycle from the web-job top level, straight after
        /// <see cref="RepairDenormalisedColumnsAsync"/> and for the same reasons. It must heal a database whose
        /// import is failing, idle or switched off, and it catches rows an older importer writes during an upgrade.
        /// When there is nothing to merge it costs two scans of <c>copilot_agents</c> (measured at 54 ms for 51,000
        /// agents). It never fails an import, and
        /// its timeout is finite for the same reason as the other repair's: a hang can't be caught.
        /// </remarks>
        public static async Task RepairSplitAgentsAsync(string connectionString, ILogger logger)
        {
            if (string.IsNullOrEmpty(connectionString)) return;

            try
            {
                var result = await RunSplitAgentRepairAsync(connectionString);
                if (result.MergedAgentRows > 0 || result.RekeyedAgentRows > 0 || result.MovedInteractions > 0)
                {
                    logger.LogWarning(
                        $"Merged {result.MergedAgentRows:n0} duplicate Copilot agent row(s) and re-keyed "
                        + $"{result.RekeyedAgentRows:n0}, moving {result.MovedInteractions:n0} interaction(s) onto the "
                        + "rows that were kept. Older builds imported some agents under more than one id. This is "
                        + "expected once after upgrading; if it keeps happening, an older importer build is still "
                        + "writing to this database."
                        + (result.PendingAgentRows > 0
                            ? $" {result.PendingAgentRows:n0} row(s) still have interactions to move, and the next cycle will finish them."
                            : string.Empty));
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "Could not merge duplicate Copilot agent rows this cycle. The import itself succeeded; the "
                    + "affected agents stay split in Copilot reports until a later cycle merges them.");
            }
            try
            {
                await RunHistoricalEvidenceRepairAsync(connectionString, logger);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not repair historical Copilot origin flags or unsupported time-only mappings this cycle. A later cycle will retry.");
            }
        }

        /// <summary>
        /// Repairs at most 1,000 recognised unknown agent flags and restores at most 50,000 unsupported
        /// time-only duplicate guesses from one bounded page. Turn repair commits its cursor with
        /// the deletes and starts another sweep a day after draining. Never infers historical credits.
        /// </summary>
        internal static async Task RunHistoricalEvidenceRepairAsync(string connectionString, ILogger logger)
        {
            var rr = new ProjectResourceReader(System.Reflection.Assembly.GetExecutingAssembly());
            var sql = rr.ReadResourceString(
                "WebJob.Office365ActivityImporter.Engine.ActivityAPI.Copilot.SQL.repair_historical_copilot_evidence.sql");
            using (var con = AzureSqlTokenAuth.CreateConnection(connectionString))
            {
                await con.OpenAsync();
                using (var cmd = new SqlCommand(sql, con) { CommandTimeout = 300 })
                using (var reader = await cmd.ExecuteReaderAsync())
                {
                    if (await reader.ReadAsync())
                    {
                        var classified = Convert.ToInt32(reader["ClassifiedAgents"]);
                        var restored = Convert.ToInt32(reader["RestoredTurns"]);
                        if (classified > 0 || restored > 0)
                            logger.LogWarning($"Recovered origin for {classified:n0} Copilot agent(s) and restored {restored:n0} unsupported time-only turn mappings. No historical credits were inferred.");
                    }
                }
            }
        }

        /// <summary>Runs <c>repair_split_copilot_agents.sql</c> once and returns what it did.</summary>
        internal static async Task<CopilotAgentRepairResult> RunSplitAgentRepairAsync(string connectionString)
        {
            // Generous enough for the bounded 1M-interaction move, but finite.
            const int repairTimeoutSecs = 1800;

            var rr = new ProjectResourceReader(System.Reflection.Assembly.GetExecutingAssembly());
            var sql = rr.ReadResourceString(
                "WebJob.Office365ActivityImporter.Engine.ActivityAPI.Copilot.SQL.repair_split_copilot_agents.sql");

            using (var con = AzureSqlTokenAuth.CreateConnection(connectionString))
            {
                await con.OpenAsync();
                using (var cmd = new SqlCommand(sql, con) { CommandTimeout = repairTimeoutSecs })
                using (var reader = await cmd.ExecuteReaderAsync())
                {
                    if (!await reader.ReadAsync())
                    {
                        return new CopilotAgentRepairResult();
                    }

                    return new CopilotAgentRepairResult
                    {
                        MergedAgentRows = Convert.ToInt32(reader["MergedAgentRows"]),
                        RekeyedAgentRows = Convert.ToInt32(reader["RekeyedAgentRows"]),
                        MovedInteractions = Convert.ToInt64(reader["MovedInteractions"]),
                        PendingAgentRows = Convert.ToInt32(reader["PendingAgentRows"]),
                    };
                }
            }
        }

        public void Dispose()
        {
            // Nothing disposable currently. Placeholder for future enhancements.
        }
    }

    public interface ICopilotMetadataLoader
    {
        Task<SpoDocumentFileInfo> GetSpoFileInfo(string copilotId, string eventUpn);
        Task<MeetingMetadata> GetMeetingInfo(string threadId, string userGuid);
        Task<string> GetUserIdFromUpn(string userPrincipalName);
    }

    /// <summary>What one run of <c>repair_split_copilot_agents.sql</c> did.</summary>
    public class CopilotAgentRepairResult
    {
        /// <summary>Rows merged into another row and deleted.</summary>
        public int MergedAgentRows { get; set; }

        /// <summary>Kept rows whose agent_id was rewritten to the canonical id.</summary>
        public int RekeyedAgentRows { get; set; }

        /// <summary>Interactions moved onto a kept row.</summary>
        public long MovedInteractions { get; set; }

        /// <summary>Rows still waiting to be merged, because they have interactions left to move.</summary>
        public int PendingAgentRows { get; set; }
    }
}
