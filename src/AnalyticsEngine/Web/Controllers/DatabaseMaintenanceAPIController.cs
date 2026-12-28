using Common.Entities;
using Newtonsoft.Json;
using System;
using System.Data.Entity;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Http;
using Web.AnalyticsWeb.Models.UserFilters;
using Web.AnalyticsWeb.Security;

namespace Web.AnalyticsWeb.Controllers
{
    public sealed class DatabaseMaintenanceSettings
    {
        [JsonProperty("cleanupEnabled")] public bool CleanupEnabled { get; set; }
        [JsonProperty("retentionDays")] public int RetentionDays { get; set; }
        [JsonProperty("revision")] public int Revision { get; set; }
        [JsonProperty("lastStartedUtc")] public DateTime? LastStartedUtc { get; set; }
        [JsonProperty("lastCompletedUtc")] public DateTime? LastCompletedUtc { get; set; }
        [JsonProperty("lastResult")] public string LastResult { get; set; }
        [JsonProperty("prunedBefore")] public DateTime? PrunedBefore { get; set; }
    }

    public sealed class DatabaseMaintenanceChange
    {
        [JsonProperty("cleanupEnabled")] public bool? CleanupEnabled { get; set; }
        [JsonProperty("retentionDays")] public int? RetentionDays { get; set; }
        [JsonProperty("revision")] public int? Revision { get; set; }
    }

    [Authorize]
    [RequirePortalPermission(PortalPermission.Administration)]
    [RoutePrefix("api/DatabaseMaintenance")]
    public sealed class DatabaseMaintenanceAPIController : ApiController
    {
        private readonly Func<AnalyticsEntitiesContext> _open;

        public DatabaseMaintenanceAPIController() : this(() => new AnalyticsEntitiesContext()) { }
        internal DatabaseMaintenanceAPIController(Func<AnalyticsEntitiesContext> open) => _open = open;

        [HttpGet, Route("")]
        public async Task<IHttpActionResult> Get(CancellationToken token = default)
        {
            using (var db = _open())
            {
                var settings = await db.Database.SqlQuery<DatabaseMaintenanceSettings>(@"
SELECT cleanup_enabled AS CleanupEnabled, retention_days AS RetentionDays, revision AS Revision,
       last_started_utc AS LastStartedUtc, last_completed_utc AS LastCompletedUtc,
       last_result AS LastResult, pruned_before AS PrunedBefore
FROM dbo.database_maintenance WHERE id = 1").SingleOrDefaultAsync(token);
                if (settings == null) return StatusCode(HttpStatusCode.ServiceUnavailable);
                return Ok(settings);
            }
        }

        [HttpPost, Route(""), RequireSameOriginXhr]
        public async Task<IHttpActionResult> Save([FromBody] DatabaseMaintenanceChange change, CancellationToken token = default)
        {
            if (!ModelState.IsValid || change?.CleanupEnabled == null || change.Revision == null || change.Revision < 0
                || change.RetentionDays == null || change.RetentionDays < 30 || change.RetentionDays > 3650)
                return BadRequest();

            using (var db = _open())
            {
                var updated = await db.Database.ExecuteSqlCommandAsync(@"
UPDATE dbo.database_maintenance
SET cleanup_enabled = @p0, retention_days = @p1, revision = revision + 1
WHERE id = 1 AND revision = @p2", token, change.CleanupEnabled.Value, change.RetentionDays.Value, change.Revision.Value);
                if (updated != 1) return Conflict();
            }
            return await Get(token);
        }
    }
}
