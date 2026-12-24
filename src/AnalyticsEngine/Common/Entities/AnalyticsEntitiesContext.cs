using Common.Entities.Config;
using Common.Entities.Entities;
using Common.Entities.Entities.AgentCosts;
using Common.Entities.Entities.AuditLog;
using Common.Entities.Entities.Copilot;
using Common.Entities.Entities.Teams;
using Common.Entities.Entities.UsageReports;
using Common.Entities.Entities.Email;
using Common.Entities.Entities.WebTraffic;
using Common.Entities.Teams;
using Microsoft.Extensions.Logging;
using DataUtils.Sql;
using System.Data.Common;
using System.Data.Entity;
using System.Linq;

namespace Common.Entities
{
    /// <summary>
    /// The database model
    /// </summary>
    /// <remarks>
    /// Add-Migration -Name "ExtendedUsageReports" -ProjectName "Entities" -StartUpProjectName "WebJob.Office365ActivityImporter"
    /// Update-Database -TargetMigration "PageCommentsAndLikes" -ProjectName "Entities" -StartUpProjectName "WebJob.Office365ActivityImporter"
    /// </remarks>
    public class AnalyticsEntitiesContext : DbContext
    {
        #region Constructors

        /// <summary>The connection string the whole solution stores its data under.</summary>
        public const string ConnectionStringName = "SPOInsightsEntities";

#if DEBUG
        public AnalyticsEntitiesContext() : this(ConfiguredConnectionString(), false,
            !AzureSqlTokenAuth.NeedsAccessToken(ConfiguredConnectionString())) { }
#else

        public AnalyticsEntitiesContext() : this(ConfiguredConnectionString(), false, false) { }
#endif

        /// <summary>
        /// The configured database connection string, resolved by us rather than by EF.
        /// </summary>
        /// <remarks>
        /// <para>
        /// This constructor used to pass EF the literal <c>"name=SPOInsightsEntities"</c> and let EF
        /// look the name up. That lookup is EF's own, and it goes to
        /// <c>ConfigurationManager.ConnectionStrings</c> - the App.config/Web.config
        /// <c>&lt;connectionStrings&gt;</c> section - which no longer exists on this branch. EF cannot
        /// be pointed at <see cref="AnalyticsConfig"/> for name resolution, so the name has to be
        /// resolved before EF sees it and handed over as an actual connection string.
        /// </para>
        /// <para>
        /// Resolved per construction rather than cached, because the connection string is legitimately
        /// swapped at runtime: the integration tests point the context at a scratch database
        /// (<c>ScratchDatabase</c>, <c>ActivityApiDbStressRunner</c>) by overriding it in
        /// configuration and then constructing a context.
        /// </para>
        /// <para>
        /// Passed with <c>isConnectionString: false</c> even though it <i>is</i> a connection string,
        /// which looks wrong and is not. That flag does not tell EF anything - EF already recognises a
        /// connection string by the <c>=</c> in it - it controls whether this constructor
        /// <i>reassigns</i> <c>Database.Connection.ConnectionString</c> afterwards. Doing so here would
        /// break EF migrations: <c>DbMigrator</c> retargets a context at another database by pushing a
        /// <c>DbConnectionInfo</c> that the base constructor picks up (<c>DbContextInfo</c>), and a
        /// later assignment silently overwrites it. The migration would then run against the configured
        /// database instead of the requested one - which is how <c>UpgradeFromStableTests</c> caught it.
        /// The flag stays meaningful for the callers that pass a connection string <i>and</i> want the
        /// reassignment.
        /// </para>
        /// </remarks>
        private static string ConfiguredConnectionString()
        {
            var configured = AnalyticsConfig.ConnectionStrings[ConnectionStringName];
            if (configured == null)
            {
                throw new System.Configuration.ConfigurationErrorsException(
                    $"No connection string named '{ConnectionStringName}' is configured. Set it in " +
                    "appsettings.json, in user secrets, or as the environment variable " +
                    $"'ConnectionStrings__{ConnectionStringName}' - which is what Azure App Service " +
                    $"produces from the connection string the installer writes (SQLAZURECONNSTR_{ConnectionStringName}).");
            }

            return configured.ConnectionString;
        }


        /// <summary>
        /// Init context for DB
        /// </summary>
        /// <param name="dbName">Name or full connection-string</param>
        /// <param name="isConnectionString">Is connection-string instead of connection-string name</param>
        public AnalyticsEntitiesContext(string dbName, bool isConnectionString, bool autoUpdate) : base(dbName)
        {

            this.Database.Log = (a) => System.Diagnostics.Debug.WriteLine(a);
            SetRuntimeInitializer(autoUpdate);


            // Infinite command timeout. Default is whatever provider is, but we're doing long operations so need more.
            // Use Database.CommandTimeout rather than touching ObjectContext here: ObjectContext creation can trigger
            // EF6's database initializer, which token-authenticated runtime contexts deliberately skip (issue #609).
            this.Database.CommandTimeout = 0;

            if (isConnectionString)
            {
                this.Database.Connection.ConnectionString = dbName;
            }

            this.Configuration.ProxyCreationEnabled = false;

            // Emit SARGable SQL for `col == value` comparisons. EF6 defaults to C# null semantics, which
            // translate `where col == @p` into `col = @p OR (col IS NULL AND @p IS NULL)` - a non-SARGable
            // predicate that forces an index SCAN (e.g. the per-event user lookup by user_name and the site
            // lookup by site_id were the top-CPU queries on a large tenant, scanning millions of times).
            // With database null semantics the predicate becomes a plain `col = @p` that can seek the index.
            // Trade-off: a `col == @p` where @p is null no longer matches rows with a NULL column (SQL, not
            // C#, semantics) - which these lookups never rely on (you never resolve a user by a null UPN).
            // A seek also needs @p to be the column's type: users.user_name is varchar but mapped as Unicode,
            // so lookups by UPN wrap the value in DbFunctions.AsNonUnicode (see UserCache.Load, #713).
            this.Configuration.UseDatabaseNullSemantics = true;

        }

        public AnalyticsEntitiesContext(DbConnection sqlConn) : this(sqlConn, true)
        {
        }

        /// <param name="contextOwnsConnection">
        /// False to borrow an open connection the caller keeps - such as the one holding the users-and-licences writer
        /// lock, whose session must outlive each context made on it.
        /// </param>
        public AnalyticsEntitiesContext(DbConnection sqlConn, bool contextOwnsConnection) : base(sqlConn, contextOwnsConnection)
        {
            if (AzureSqlTokenAuth.NeedsAccessToken(sqlConn?.ConnectionString))
            {
                // This constructor has no autoUpdate of its own, so a token-backed context must not inherit a
                // create/migrate initializer some other context registered. Registered WITHOUT this connection's
                // string: EF keeps one initializer per context TYPE for the whole process, so anything captured here
                // would decide for every later context too. The wrapper classifies each context it initializes.
                Database.SetInitializer(new TokenAuthenticatedSqlInitializer(new CreateDatabaseIfNotExists<AnalyticsEntitiesContext>()));
            }

            this.Database.CommandTimeout = 0;

            // Keep SARGable comparisons on the save-path context too (this ctor is used by the importer's
            // CommitAll). See the note in the constructor above.
            this.Configuration.UseDatabaseNullSemantics = true;
        }

        #endregion

        /// <summary>
        /// Registers the EF6 initializer this context was asked for. The implicit runtime check
        /// (<c>CreateDatabaseIfNotExists</c>) is skipped for Entra-token Azure SQL; an explicit migration
        /// (<paramref name="autoUpdate"/>) never is.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Runtime App Service identities are contained database users and cannot log in to <c>master</c>.
        /// EF6's existence/create path probes <c>master</c>, can then fall back to an un-tokenised open of the
        /// real database, and wrongly tries to create it - so on an Entra-only install the web app and web-jobs
        /// failed on every request. The installer owns database creation and migrations, so the runtime check
        /// has nothing to do there (#609).
        /// </para>
        /// <para>
        /// <c>autoUpdate</c> is left alone on purpose: it is how <c>DatabaseUpgrader</c> - the installer and
        /// <c>--initdb</c> - applies migrations (<c>new AnalyticsEntitiesContext(cs, true, true)</c> then
        /// <c>Database.Initialize(true)</c>), and the installer's identity can reach <c>master</c>. Wrapping it
        /// as well made every Entra-only upgrade report "Database initialised successfully" having applied no
        /// migration at all. In DEBUG builds the parameterless constructor still migrates local and other
        /// non-token connections, but an Entra runtime uses the installer-managed schema in either build.
        /// </para>
        /// <para>
        /// Initialization now happens at a context's first EF use, not at construction: the constructors set
        /// <c>Database.CommandTimeout</c> rather than touching <c>ObjectContext</c>, which built the model and ran
        /// the initializer immediately.
        /// </para>
        /// </remarks>
        private static void SetRuntimeInitializer(bool autoUpdate)
        {
            if (autoUpdate)
            {
                Database.SetInitializer(new MigrateDatabaseToLatestVersion<AnalyticsEntitiesContext, Migrations.Configuration>(true));
                return;
            }

            Database.SetInitializer(new TokenAuthenticatedSqlInitializer(new CreateDatabaseIfNotExists<AnalyticsEntitiesContext>()));
        }

        /// <summary>
        /// Runs the wrapped initializer unless the context being initialized connects with an Entra access token.
        /// </summary>
        /// <remarks>
        /// Decides from the context it is handed, never from state captured at registration: EF registers
        /// initializers per context type, last writer wins, so a captured token connection string made every
        /// later context in the process - SQL-authentication and LocalDB ones included - skip its initializer.
        /// </remarks>
        private sealed class TokenAuthenticatedSqlInitializer : IDatabaseInitializer<AnalyticsEntitiesContext>
        {
            private readonly IDatabaseInitializer<AnalyticsEntitiesContext> _inner;

            public TokenAuthenticatedSqlInitializer(IDatabaseInitializer<AnalyticsEntitiesContext> inner)
            {
                _inner = inner;
            }

            public void InitializeDatabase(AnalyticsEntitiesContext context)
            {
                if (AzureSqlTokenAuth.NeedsAccessToken(context?.Database?.Connection?.ConnectionString))
                {
                    return;
                }

                _inner?.InitializeDatabase(context);
            }
        }

        /// <summary>
        /// Outputs the changes to be made & then calls SaveChangesAsync
        /// </summary>
        public void PrintChangesAndSaveToSQL(ILogger logger)
        {
            var adds = this.ChangeTracker.Entries().Where(e => e.State == EntityState.Added).ToList();
            var mods = this.ChangeTracker.Entries().Where(e => e.State == EntityState.Modified).ToList();
            if (adds.Count > 0 || mods.Count > 0)
            {
                logger.LogInformation($"Saving changes to SQL. Inserts: {adds.Count}, updates: {mods.Count}...");
            }
            else
            {
                logger.LogInformation("No changes to commit to SQL.");
            }

            this.SaveChanges();
        }

        /// <summary>
        /// Define model schema
        /// </summary>
        protected override void OnModelCreating(DbModelBuilder modelBuilder)
        {
            // Add unique indexes
            modelBuilder.Entity<Site>().HasIndex(b => b.UrlBase).IsUnique();
            modelBuilder.Entity<Web>().HasIndex(b => b.url_base).IsUnique();


            modelBuilder.Entity<TeamDefinition>().HasIndex(b => b.GraphID).IsUnique();
            modelBuilder.Entity<TeamChannel>().HasIndex(b => b.GraphID).IsUnique();

            modelBuilder.Entity<CallModality>().HasIndex(b => b.Name).IsUnique();


            modelBuilder.Entity<CallSessionModalityLookup>()
             .HasIndex(c => new { c.CallModalityID, c.CallSessionID })
             .IsUnique();

            modelBuilder.Entity<TeamTabDefinition>()
             .HasIndex(t => new { t.GraphID })
             .IsUnique();

            modelBuilder.Entity<CallRecord>()
             .HasIndex(t => new { t.GraphID })
             .IsUnique();

            modelBuilder.Entity<O365ClientApplication>().HasIndex(v => v.ClientApplicationId).IsUnique();


            modelBuilder.Entity<UserDepartment>()
             .HasIndex(t => new { t.Name })
             .IsUnique();

            modelBuilder.Entity<UserJobTitle>()
             .HasIndex(t => new { t.Name })
             .IsUnique();
            modelBuilder.Entity<UserJobTitle>()
             .HasIndex(t => new { t.Name })
             .IsUnique();
            modelBuilder.Entity<UserOfficeLocation>()
             .HasIndex(t => new { t.Name })
             .IsUnique();

            modelBuilder.Entity<LicenseType>()
             .HasIndex(t => new { t.Name })
             .IsUnique();

            modelBuilder.Entity<UserLicenseTypeLookup>()
             .HasIndex(t => new { t.LicenseTypeId, t.UserId })
             .IsUnique();

            modelBuilder.Entity<StateOrProvince>()
             .HasIndex(t => new { t.Name })
             .IsUnique();

            modelBuilder.Entity<CountryOrRegion>()
             .HasIndex(t => new { t.Name })
             .IsUnique();

            modelBuilder.Entity<CompanyName>()
             .HasIndex(t => new { t.Name })
             .IsUnique();


            modelBuilder.Entity<Clicks>()
             .HasIndex(t => new { t.HitID, t.UrlId, t.TimeStamp })
             .IsUnique();
            modelBuilder.Entity<ClickedElementTitle>()
             .HasIndex(t => new { t.Name })
             .IsUnique();

            modelBuilder.Entity<ClickedElementsClassNames>()
             .HasIndex(t => new { t.AllClassNames })
             .IsUnique();

            modelBuilder.Entity<FileMetadataFieldName>()
             .HasIndex(t => new { t.Name })
             .IsUnique();
            modelBuilder.Entity<FileMetadataPropertyValue>()
             .HasIndex(t => new { t.UrlId, t.FieldId })
             .IsUnique();

            // Power Platform lookups - unique by external id so we don't duplicate apps/flows/environments
            modelBuilder.Entity<PowerApp>().HasIndex(p => p.AppId).IsUnique();            modelBuilder.Entity<PowerAutomateFlow>().HasIndex(f => f.FlowId).IsUnique();
            modelBuilder.Entity<PowerAppEnvironment>().HasIndex(e => e.EnvironmentId).IsUnique();
            modelBuilder.Entity<PowerPlatformClientType>().HasIndex(t => t.Name).IsUnique();
            modelBuilder.Entity<PowerPlatformConnector>().HasIndex(c => c.Name).IsUnique();
            modelBuilder.Entity<PowerAppConnector>().HasIndex(j => new { j.PowerAppId, j.ConnectorId }).IsUnique();
            modelBuilder.Entity<PowerAutomateFlowConnector>().HasIndex(j => new { j.FlowId, j.ConnectorId }).IsUnique();
            modelBuilder.Entity<PowerAppShareEventMetadata>().HasIndex(s => new { s.EventId, s.SharedWithUserId }).IsUnique();
            modelBuilder.Entity<PowerAutomateFlowShareEventMetadata>().HasIndex(s => new { s.EventId, s.SharedWithUserId }).IsUnique();

            // Power BI / Copilot Studio lookups
            modelBuilder.Entity<PowerBIWorkspace>().HasIndex(w => w.WorkspaceId).IsUnique();
            modelBuilder.Entity<PowerBIReport>().HasIndex(r => r.ReportId).IsUnique();
            modelBuilder.Entity<PowerBIDashboard>().HasIndex(d => d.DashboardId).IsUnique();
            modelBuilder.Entity<CopilotStudioBot>().HasIndex(b => b.BotId).IsUnique();

            // DLP dimensions are upserted by id from the audit feed, so uniqueness is what makes the
            // merge's "insert if not already there" safe under concurrent importer batches.
            modelBuilder.Entity<DlpPolicy>().HasIndex(p => p.PolicyId).IsUnique();
            modelBuilder.Entity<DlpRule>().HasIndex(r => r.RuleId).IsUnique();

            // Agent cost imports (Copilot Studio credits + Azure Cost Management).
            //
            // Money and credit figures are decimal(18,6), not the EF default decimal(18,2): an Azure meter
            // is routinely priced in millionths of a currency unit (the Copilot Studio message meter is
            // $0.01, and a single day's slice can be a fraction of that), so two decimal places would round
            // real spend to zero.
            modelBuilder.Entity<CopilotStudioCreditDaily>().Property(c => c.BilledCredits).HasPrecision(18, 6);
            modelBuilder.Entity<CopilotStudioCreditDaily>().Property(c => c.NonBilledCredits).HasPrecision(18, 6);
            modelBuilder.Entity<CopilotStudioCreditUserDaily>().Property(c => c.BilledCredits).HasPrecision(18, 6);
            modelBuilder.Entity<CopilotStudioCreditCapacity>().Property(c => c.Entitled).HasPrecision(18, 6);
            modelBuilder.Entity<CopilotStudioCreditCapacity>().Property(c => c.Consumed).HasPrecision(18, 6);
            modelBuilder.Entity<CopilotStudioCreditCapacity>().Property(c => c.Allocated).HasPrecision(18, 6);
            modelBuilder.Entity<CopilotStudioCreditCapacity>().Property(c => c.Available).HasPrecision(18, 6);
            modelBuilder.Entity<CopilotStudioCreditCapacity>().Property(c => c.PayAsYouGoConsumed).HasPrecision(18, 6);
            modelBuilder.Entity<AzureCostDaily>().Property(c => c.Cost).HasPrecision(18, 6);
            modelBuilder.Entity<AzureCostDaily>().Property(c => c.Quantity).HasPrecision(18, 6);

            // Both fact tables are re-imported over a trailing window, because both sources restate history:
            // Azure re-estimates an open billing period several times a day, and Copilot Studio consumption
            // is recalculated as usage days settle. The unique index is what makes that re-import an upsert
            // instead of a duplicate, and it leads on the usage date so a date-range report still seeks.
            modelBuilder.Entity<CopilotStudioCreditDaily>()
                .HasIndex(c => new { c.UsageDate, c.DimensionHash }).IsUnique();
            modelBuilder.Entity<CopilotStudioCreditUserDaily>()
                .HasIndex(c => new { c.UsageDate, c.DimensionHash }).IsUnique();
            modelBuilder.Entity<AzureCostDaily>()
                .HasIndex(c => new { c.UsageDate, c.RowHash }).IsUnique();

            modelBuilder.Entity<EmailAddress>()
             .HasIndex(t => new { t.Address })
             .IsUnique();

            modelBuilder.Entity<SentEmail>()
             .HasIndex(t => new { t.GraphMessageId })
             .IsUnique();

            modelBuilder.Entity<SentEmail>()
             .HasRequired(s => s.FromAddress)
             .WithMany()
             .HasForeignKey(s => s.FromAddressID)
             .WillCascadeOnDelete(false);

            // Recipients live in sent_email_recipients so a message with N recipients
            // is stored as one sent_emails row plus N join rows.
            modelBuilder.Entity<SentEmailRecipient>()
             .HasRequired(r => r.SentEmail)
             .WithMany(s => s.Recipients)
             .HasForeignKey(r => r.SentEmailID)
             .WillCascadeOnDelete(true);

            modelBuilder.Entity<SentEmailRecipient>()
             .HasRequired(r => r.RecipientAddress)
             .WithMany()
             .HasForeignKey(r => r.RecipientAddressID)
             .WillCascadeOnDelete(false);

            modelBuilder.Entity<SentEmailRecipient>()
             .HasIndex(t => new { t.SentEmailID, t.RecipientAddressID })
             .IsUnique();

            // Copilot tenant user-counts are narrow/tall: one row per app per date. This unique key is what
            // makes the import an upsert - re-importing an overlapping period (Graph gap-fills the last ~3
            // days) updates the same rows instead of duplicating them. ReportPeriodDays is NULL for trend
            // rows, and SQL Server treats NULLs as equal in a unique index, so a D7 refresh and a D180
            // backfill converge on one row per (date, app).
            modelBuilder.Entity<CopilotUserCountLog>()
             .HasIndex(c => new { c.ReportType, c.ReportPeriodDays, c.ReportDate, c.AppName })
             .IsUnique();

            // One per-user Copilot snapshot per user per report date PER PERIOD. The period belongs in the key:
            // D7 and D28 describe the same user and date with different prompt counts, active-day counts and
            // last-activity values, so they are different facts rather than a conflict.
            modelBuilder.Entity<CopilotUsageUserActivityLog>()
             .HasIndex(c => new { c.Date, c.UserID, c.ReportPeriodDays })
             .IsUnique();

            #region Copilot AI interaction history

            // One row per Copilot thread per user. The key is (user, session_ref) rather than session_ref
            // alone because a thread can be shared - a Teams meeting Copilot session, for instance, shows up
            // in more than one participant's history. A globally unique session_ref would make the second
            // pilot user's insert collide and abort the batch.
            modelBuilder.Entity<CopilotInteractionSession>()
             .HasIndex(s => new { s.UserId, s.SessionRef })
             .IsUnique();

            // Non-unique index on session_ref on its own, so joining back to copilot_chats.thread_id (which
            // doesn't know about our user id) still seeks rather than scans.
            modelBuilder.Entity<CopilotInteractionSession>()
             .HasIndex(s => s.SessionRef);

            // The importer's idempotency guarantee. It deliberately re-reads a few seconds either side of
            // each user's watermark (Graph's createdDateTime filter is a strict 'gt', so without the overlap
            // a second interaction created in the same second as the watermark would be lost for good). The
            // re-read rows are filtered out by an existence check on this key; the unique constraint is the
            // backstop if two cycles ever overlap.
            modelBuilder.Entity<CopilotInteraction>()
             .HasIndex(i => new { i.SessionId, i.GraphInteractionId })
             .IsUnique();

            // Reporting is always a date range, usually sliced by user.
            modelBuilder.Entity<CopilotInteraction>()
             .HasIndex(i => new { i.UserId, i.CreatedUtc });

            modelBuilder.Entity<CopilotInteraction>()
             .HasIndex(i => i.CreatedUtc);

            // Pairing a prompt with its response across import batches.
            modelBuilder.Entity<CopilotInteraction>()
             .HasIndex(i => i.RequestId);

            // user_id here is denormalised from the session purely so per-user reporting doesn't need a
            // join. Cascade must be off: users -> sessions -> interactions is already a delete path, and
            // adding users -> interactions on top gives SQL Server two cascade paths to the same table,
            // which it rejects outright ("may cause cycles or multiple cascade paths"). Interactions are
            // still removed with their session, and CleanDataByUser deletes them explicitly by user.
            modelBuilder.Entity<CopilotInteraction>()
             .HasRequired(i => i.User)
             .WithMany()
             .HasForeignKey(i => i.UserId)
             .WillCascadeOnDelete(false);

            // Stops a prompt accumulating duplicate key phrases if it is ever re-scored.
            modelBuilder.Entity<CopilotInteractionKeyword>()
             .HasIndex(k => new { k.InteractionId, k.KeyWordId })
             .IsUnique();

            // One watermark per user - the importer's read-modify-write depends on it.
            modelBuilder.Entity<CopilotInteractionUserWatermark>()
             .HasIndex(w => w.UserId)
             .IsUnique();

            // Lookup tables are resolved by name, so duplicates would silently split reporting.
            modelBuilder.Entity<CopilotInteractionAppClass>().HasIndex(t => t.Name).IsUnique();
            modelBuilder.Entity<CopilotInteractionConversationType>().HasIndex(t => t.Name).IsUnique();
            modelBuilder.Entity<CopilotInteractionTypeLookup>().HasIndex(t => t.Name).IsUnique();
            modelBuilder.Entity<CopilotInteractionLocale>().HasIndex(t => t.Name).IsUnique();
            modelBuilder.Entity<CopilotInteractionDevice>().HasIndex(t => t.Name).IsUnique();

            #endregion

            base.OnModelCreating(modelBuilder);
        }

        #region Properties/Tables

        public virtual DbSet<SharePointEventMetadata> sharepoint_events { get; set; }
        public virtual DbSet<ExchangeEventMetadata> exchange_events { get; set; }
        public virtual DbSet<AzureADEventMetadata> azure_ad_events { get; set; }
        public virtual DbSet<GeneralEventMetada> general_audit_events { get; set; }

        public virtual DbSet<Site> sites { get; set; }
        public virtual DbSet<Web> webs { get; set; }
        public virtual DbSet<CommonAuditEvent> AuditEventsCommon { get; set; }
        public virtual DbSet<Browser> browsers { get; set; }
        public virtual DbSet<City> cities { get; set; }
        public virtual DbSet<Country> countries { get; set; }
        public virtual DbSet<Device> devices { get; set; }
        public virtual DbSet<SPEventFileExtension> event_file_ext { get; set; }
        public virtual DbSet<SPEventFileName> event_file_names { get; set; }
        public virtual DbSet<EventOperation> event_operations { get; set; }
        public virtual DbSet<SPEventType> event_types { get; set; }

        public virtual DbSet<Hit> hits { get; set; }
        public virtual DbSet<ImportLog> import_log { get; set; }
        public virtual DbSet<OperatingSystem> operating_systems { get; set; }
        public virtual DbSet<OrgUrl> org_urls { get; set; }
        public virtual DbSet<Org> orgs { get; set; }
        public virtual DbSet<PageTitle> page_titles { get; set; }
        public virtual DbSet<IgnoredEvent> ignored_audit_events { get; set; }
        public virtual DbSet<Province> provinces { get; set; }
        public virtual DbSet<SearchTerm> search_terms { get; set; }
        public virtual DbSet<Search> searches { get; set; }
        public virtual DbSet<UserSession> sessions { get; set; }


        public virtual DbSet<Url> urls { get; set; }
        public virtual DbSet<User> users { get; set; }


        public virtual DbSet<Language> Languages { get; set; }
        public virtual DbSet<KeyWord> KeyWords { get; set; }

        public virtual DbSet<TeamDefinition> Teams { get; set; }
        public virtual DbSet<TeamOwners> TeamOwners { get; set; }
        public virtual DbSet<TeamChannel> TeamChannels { get; set; }
        public virtual DbSet<TeamMembershipLog> TeamMembershipLogs { get; set; }
        public virtual DbSet<GlobalTeamsUserUsageLog> TeamUserActivityLogs { get; set; }
        public virtual DbSet<GlobalTeamsUserDeviceUsageLog> TeamsUserDeviceUsageLog { get; set; }
        public virtual DbSet<AppPlatformUserActivityLog> AppPlatformUserUsageLog { get; set; }
        public virtual DbSet<TeamTabDefinition> TeamTabDefinitions { get; set; }

        public virtual DbSet<TeamsReactionType> TeamsReactionTypes { get; set; }
        public virtual DbSet<TeamsUserReaction> TeamsUserReactions { get; set; }

        public virtual DbSet<OutlookUsageActivityLog> OutlookUsageActivityLogs { get; set; }
        public virtual DbSet<OneDriveUserActivityLog> OneDriveUserActivityLogs { get; set; }
        public virtual DbSet<OneDriveUsageLog> OneDriveUsageLogs { get; set; }
        public virtual DbSet<SharePointUserActivityLog> SharePointUserActivityLogs { get; set; }
        public virtual DbSet<YammerUserActivityLog> YammerUserActivityLogs { get; set; }
        public virtual DbSet<YammerGroupActivityLog> YammerGroupActivityLogs { get; set; }
        public virtual DbSet<YammerDeviceActivityLog> YammerDeviceActivityLogs { get; set; }
        public virtual DbSet<SharePointSitesFileWeeklyStats> SharePointSiteStats { get; set; }

        /// <summary>Tenant-level Copilot enabled/active user counts from the Graph Copilot user-count reports.</summary>
        public virtual DbSet<CopilotUserCountLog> CopilotUserCountLogs { get; set; }

        /// <summary>Per-user Copilot usage from the Graph Copilot usage user-detail report.</summary>
        public virtual DbSet<CopilotUsageUserActivityLog> CopilotUsageUserActivityLogs { get; set; }

        /// <summary>Diagnostics for each Copilot usage-report import (row counts, concealed-identity detection).</summary>
        public virtual DbSet<CopilotUsageReportImportLog> CopilotUsageReportImportLogs { get; set; }

        public virtual DbSet<ChannelStatsLog> TeamChannelStats { get; set; }
        public virtual DbSet<ChannelLogKeyword> TeamChannelStatKeywords { get; set; }
        public virtual DbSet<ChannelLogLanguage> TeamChannelStatLanguages { get; set; }

        public virtual DbSet<ChannelTabLog> ChannelTabLogs { get; set; }

        public virtual DbSet<CallRecord> CallRecords { get; set; }
        public virtual DbSet<CallSession> CallSessions { get; set; }
        public virtual DbSet<CallSessionModalityLookup> CallModalityLookups { get; set; }
        public virtual DbSet<CallModality> CallModalities { get; set; }
        public virtual DbSet<CallFailureReasonLookup> CallFailures { get; set; }
        public virtual DbSet<CallFeedback> CallFeedback { get; set; }
        public virtual DbSet<CallType> CallTypes { get; set; }


        public virtual DbSet<ConfigState> ConfigStates { get; set; }
        public virtual DbSet<TelemetryReport> TelemetryReports { get; set; }

        public virtual DbSet<YammerGroup> YammerGroups { get; set; }

        public virtual DbSet<O365ClientApplication> O365ClientApplications { get; set; }
        public virtual DbSet<UserDepartment> UserDepartments { get; set; }
        public virtual DbSet<UserJobTitle> UserJobTitles { get; set; }
        public virtual DbSet<UserOfficeLocation> UserOfficeLocations { get; set; }
        public virtual DbSet<UserUsageLocation> UserUsageLocations { get; set; }
        public virtual DbSet<LicenseType> LicenseTypes { get; set; }
        public virtual DbSet<UserLicenseTypeLookup> UserLicenseTypeLookups { get; set; }

        public virtual DbSet<StateOrProvince> StateOrProvinces { get; set; }
        public virtual DbSet<CountryOrRegion> CountryOrRegions { get; set; }
        public virtual DbSet<CompanyName> CompanyNames { get; set; }

        public virtual DbSet<GroupsCrawlConfig> GroupsCrawlConfig { get; set; }

        public virtual DbSet<Clicks> Clicks { get; set; }
        public virtual DbSet<ClickedElementsClassNames> ClickedElementsClassNames { get; set; }
        public virtual DbSet<ClickedElementTitle> ClickedElementTitles { get; set; }

        public virtual DbSet<FileMetadataFieldName> FileMetadataFields { get; set; }
        public virtual DbSet<FileMetadataPropertyValue> FileMetadataPropertyValues { get; set; }

        public virtual DbSet<PageLike> UrlLikes { get; set; }
        public virtual DbSet<PageComment> UrlComments { get; set; }


        public DbSet<CopilotChat> CopilotChats { get; set; }
        public DbSet<CopilotEventMetadataFile> CopilotEventMetadataFiles { get; set; }
        public DbSet<CopilotEventMetadataMeeting> CopilotEventMetadataMeetings { get; set; }
        public DbSet<CopilotAgent> CopilotAgents { get; set; }
        public DbSet<CopilotAccessedResourceId> CopilotAccessedResourceIds { get; set; }
        public DbSet<CopilotAccessedResourceName> CopilotAccessedResourceNames { get; set; }
        public DbSet<CopilotAccessedResourceSiteUrl> CopilotAccessedResourceSiteUrls { get; set; }
        public DbSet<CopilotAccessedResourceType> CopilotAccessedResourceTypes { get; set; }
        public DbSet<CopilotAccessedResourceAction> CopilotAccessedResourceActions { get; set; }
        public DbSet<SensitivityLabel> SensitivityLabels { get; set; }
        public DbSet<CopilotEventAccessedResource> CopilotEventAccessedResources { get; set; }

        // All interaction contexts (the importer only resolves the first file/meeting one)
        public DbSet<CopilotContextType> CopilotContextTypes { get; set; }
        public DbSet<CopilotEventContext> CopilotEventContexts { get; set; }

        // Message tracking
        public DbSet<CopilotMessage> CopilotMessages { get; set; }

        // AI Model transparency
        public DbSet<CopilotAIModel> CopilotAIModels { get; set; }
        public DbSet<CopilotEventAIModel> CopilotEventAIModels { get; set; }

        // AI system plugins / connectors that grounded the answer
        public DbSet<CopilotAISystemPlugin> CopilotAISystemPlugins { get; set; }
        public DbSet<CopilotEventAISystemPlugin> CopilotEventAISystemPlugins { get; set; }

        // Power Platform
        public virtual DbSet<PowerApp> power_apps { get; set; }
        public virtual DbSet<PowerAutomateFlow> power_automate_flows { get; set; }
        public virtual DbSet<PowerAppEnvironment> power_app_environments { get; set; }
        public virtual DbSet<PowerPlatformClientType> power_platform_client_types { get; set; }
        public virtual DbSet<PowerPlatformConnector> power_platform_connectors { get; set; }
        public virtual DbSet<PowerAppConnector> power_app_connectors { get; set; }
        public virtual DbSet<PowerAutomateFlowConnector> power_automate_flow_connectors { get; set; }
        public virtual DbSet<PowerAppEventMetadata> power_app_events { get; set; }
        public virtual DbSet<PowerAutomateFlowEventMetadata> power_automate_flow_events { get; set; }
        public virtual DbSet<PowerAppShareEventMetadata> power_app_share_events { get; set; }
        public virtual DbSet<PowerAutomateFlowShareEventMetadata> power_automate_flow_share_events { get; set; }

        // Power BI
        public virtual DbSet<PowerBIWorkspace> power_bi_workspaces { get; set; }
        public virtual DbSet<PowerBIReport> power_bi_reports { get; set; }
        public virtual DbSet<PowerBIDashboard> power_bi_dashboards { get; set; }
        public virtual DbSet<PowerBIEventMetadata> power_bi_events { get; set; }

        // Copilot Studio
        public virtual DbSet<CopilotStudioBot> copilot_studio_bots { get; set; }
        public virtual DbSet<CopilotStudioEventMetadata> copilot_studio_events { get; set; }

        // Data Loss Prevention. The policy/rule/action dimensions are shared by both DLP sources:
        // copilot_dlp_events (policy detail embedded in a Copilot interaction, the only source that can
        // name the agent) and dlp_rule_matches (the standalone DLP.All feed, which has no agent).
        public virtual DbSet<DlpPolicy> dlp_policies { get; set; }
        public virtual DbSet<DlpRule> dlp_rules { get; set; }
        public virtual DbSet<DlpAction> dlp_actions { get; set; }
        public virtual DbSet<CopilotDlpEvent> copilot_dlp_events { get; set; }
        public virtual DbSet<DlpRuleMatch> dlp_rule_matches { get; set; }

        // Agent costs. Billed spend from the vendor, as opposed to the per-conversation credit ESTIMATE this
        // product derives from audit events - see CopilotStudioCreditDaily for why those stay separate.

        /// <summary>Billed Copilot Studio credit consumption per agent, per day, per billing dimension.</summary>
        public virtual DbSet<CopilotStudioCreditDaily> CopilotStudioCreditDaily { get; set; }

        /// <summary>
        /// Billed Copilot Studio credit consumption attributed to an individual user, per day. From the
        /// per-user entitlement routes Microsoft added in July 2026 - a different endpoint from the per-agent
        /// table above, not a breakdown of it.
        /// </summary>
        public virtual DbSet<CopilotStudioCreditUserDaily> CopilotStudioCreditUserDaily { get; set; }

        /// <summary>Daily snapshot of the tenant's whole Copilot Credits entitlement and overage status.</summary>
        public virtual DbSet<CopilotStudioCreditCapacity> CopilotStudioCreditCapacity { get; set; }

        /// <summary>Daily Azure spend from Microsoft Cost Management, filtered to the configured meters.</summary>
        public virtual DbSet<AzureCostDaily> AzureCostDaily { get; set; }

        /// <summary>Diagnostics for each agent-cost import, so an empty result can be told from a failure.</summary>
        public virtual DbSet<AgentCostImportLog> AgentCostImportLogs { get; set; }

        // Sent email import - one row per sent message, recipients live in the join table.
        public virtual DbSet<EmailAddress> EmailAddresses { get; set; }
        public virtual DbSet<SentEmail> SentEmails { get; set; }
        public virtual DbSet<SentEmailRecipient> SentEmailRecipients { get; set; }
        #endregion

        #region Copilot AI interaction history (optional import)

        /// <summary>Copilot conversation threads. <c>session_ref</c> joins to <c>copilot_chats.thread_id</c>.</summary>
        public virtual DbSet<CopilotInteractionSession> CopilotInteractionSessions { get; set; }

        /// <summary>Per-turn Copilot interaction statistics. Never contains prompt or response text.</summary>
        public virtual DbSet<CopilotInteraction> CopilotInteractions { get; set; }

        public virtual DbSet<CopilotInteractionAppClass> CopilotInteractionAppClasses { get; set; }
        public virtual DbSet<CopilotInteractionConversationType> CopilotInteractionConversationTypes { get; set; }
        public virtual DbSet<CopilotInteractionTypeLookup> CopilotInteractionTypes { get; set; }
        public virtual DbSet<CopilotInteractionLocale> CopilotInteractionLocales { get; set; }
        public virtual DbSet<CopilotInteractionDevice> CopilotInteractionDevices { get; set; }

        /// <summary>Key phrases extracted from user prompts when cognitive services are enabled.</summary>
        public virtual DbSet<CopilotInteractionKeyword> CopilotInteractionKeywords { get; set; }

        /// <summary>Per-user incremental import state and back-off list.</summary>
        public virtual DbSet<CopilotInteractionUserWatermark> CopilotInteractionUserWatermarks { get; set; }

        /// <summary>Per-run diagnostics for the interaction-history import.</summary>
        public virtual DbSet<CopilotInteractionImportLog> CopilotInteractionImportLogs { get; set; }

        #endregion
    }

    /// <summary>
    /// config automatically read by EF
    /// </summary>
    public class SPOInsightsDBConfiguration : System.Data.Entity.SqlServer.MicrosoftSqlDbConfiguration
    {
        /// <summary>
        /// The ADO.NET invariant name Azure App Service injects for a connection string saved with type
        /// <c>SQLAzure</c>, which is how the installer stores <c>SPOInsightsEntities</c>.
        /// </summary>
        internal const string LegacyProviderInvariantName = "System.Data.SqlClient";

        internal const string ProviderInvariantName = "Microsoft.Data.SqlClient";

        // https://docs.microsoft.com/en-us/ef/ef6/fundamentals/connection-resiliency/retry-logic
        public SPOInsightsDBConfiguration()
        {
            SetExecutionStrategy(ProviderInvariantName, () => new System.Data.Entity.SqlServer.MicrosoftSqlAzureExecutionStrategy());

            // Azure App Service rewrites a connection string saved as type SQLAzure into the
            // SQLAZURECONNSTR_ environment variable and hands it to .NET Framework with
            // providerName="System.Data.SqlClient". The installer saves SPOInsightsEntities with that
            // type, and every existing deployment already has it, so the running web app and web jobs
            // ask EF for the OLD invariant name no matter what this build prefers.
            //
            // Without an alias EF throws "No Entity Framework provider found for the ADO.NET provider
            // with invariant name 'System.Data.SqlClient'" on the first query after upgrade. Worse, if
            // the machine-wide factory resolved instead, connections would be
            // System.Data.SqlClient.SqlConnection and AzureSqlAccessTokenInterceptor - which casts to the
            // Microsoft.Data.SqlClient type - would silently stop attaching Entra tokens.
            //
            // The alias is deliberately NOT SetProviderFactory/SetProviderServices. Those also register a
            // REVERSE IProviderInvariantName lookup keyed on the factory instance, and because the base
            // class has already registered the modern name, the legacy registration would win and EF would
            // start calling every Microsoft.Data.SqlClient connection "System.Data.SqlClient". Provider
            // services such as the migrations SQL generator are keyed on the modern name, so that breaks
            // DatabaseUpgrader - and therefore every customer schema upgrade - while leaving ordinary
            // queries working. A forward-only resolver avoids that entirely. See issue #511.
            SetExecutionStrategy(LegacyProviderInvariantName, () => new System.Data.Entity.SqlServer.MicrosoftSqlAzureExecutionStrategy());
            AddDependencyResolver(new Sql.LegacyProviderNameAliasResolver());

            // Lets EF connect to an Azure SQL server that has SQL authentication disabled, by attaching a
            // Microsoft Entra ID access token to connections whose connection string carries no
            // credentials. No-op for every other connection, including the SQL-authentication strings
            // existing installs still use. See issue #117.
            AddInterceptor(new Sql.AzureSqlAccessTokenInterceptor());
        }
    }
}
