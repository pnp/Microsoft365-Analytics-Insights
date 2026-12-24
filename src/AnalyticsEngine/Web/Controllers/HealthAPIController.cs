using Common.Entities.Config;
using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Web.AnalyticsWeb.Models.Health;
using Web.AnalyticsWeb.Security;

namespace Web.AnalyticsWeb.Controllers
{
    /// <summary>
    /// Serves the system-health data ("is it working?") consumed by the SPA's Health page. Split into
    /// independently-cached sub-sections (summary / data / liveness / exceptions / components / config)
    /// so the SPA fetches only the sub-section the user is looking at, and a slow / failing data source
    /// degrades that one section instead of the whole page. Best-effort throughout: a data-source hiccup
    /// sets an error field on its section, never a non-200. Reuses the app's existing Entra credential +
    /// App Insights connection string - no new config. See HEALTH-MONITORING-DESIGN.md (#144).
    /// Administration only, including the summary and data sections the Insights overview used to show
    /// everyone: whether the service is healthy is the admin side of the portal (#660).
    /// </summary>
    [Authorize]
    [RequirePortalPermission(PortalPermission.Administration)]
    [Route("api/Health")]
    public class HealthAPIController  : ControllerBase
    {
        private readonly HealthService _health;

        /// <summary>
        /// Serves from the process-wide <see cref="HealthService.Default"/>: the per-section caches and
        /// single-flight gates are instance state, so every request must share one instance.
        /// </summary>
        public HealthAPIController() : this(HealthService.Default)
        {
        }

        internal HealthAPIController(HealthService health)
        {
            _health = health ?? throw new ArgumentNullException(nameof(health));
        }

        /// <summary>The service this controller will serve from. Exposed so a test can prove the wiring above.</summary>
        internal HealthService Service => _health;

        // GET: api/Health  (and api/Health/summary)
        // Lightweight overview: the overall traffic-light + per-section grid. Skips the heavy SQL scans
        // (only probes DB reachability and identity metadata), so the page stays cheap on a big tenant.
        [HttpGet]
        [Route("")]
        [Route("summary")]
        public async Task<IActionResult> Summary(CancellationToken cancellationToken)
        {
            return Ok(await _health.LoadSummaryAsync(new AppConfig(), cancellationToken));
        }

        // GET: api/Health/data
        // SQL data overview: approximate counts + DB size (cheap DMVs) and bounded, timeout-capped
        // recent-volume + freshness scans. This is the only heavy section, loaded on demand.
        [HttpGet]
        [Route("data")]
        public async Task<IActionResult> Data()
        {
            var config = new AppConfig();
            return Ok(await _health.LoadDataAsync(config.ImportJobSettings.Agent365PackageCatalog));
        }

        // GET: api/Health/liveness
        [HttpGet]
        [Route("liveness")]
        public async Task<IActionResult> Liveness(CancellationToken cancellationToken)
        {
            return Ok(await _health.LoadLivenessAsync(new AppConfig(), cancellationToken));
        }

        // GET: api/Health/exceptions
        [HttpGet]
        [Route("exceptions")]
        public async Task<IActionResult> Exceptions(CancellationToken cancellationToken)
        {
            return Ok(await _health.LoadExceptionsAsync(new AppConfig(), cancellationToken));
        }

        // GET: api/Health/components
        [HttpGet]
        [Route("components")]
        public async Task<IActionResult> Components(CancellationToken cancellationToken)
        {
            return Ok(await _health.LoadComponentsAsync(new AppConfig(), cancellationToken));
        }

        // GET: api/Health/config
        [HttpGet]
        [Route("config")]
        public async Task<IActionResult> Config(CancellationToken cancellationToken)
        {
            return Ok(await _health.LoadConfigAsync(new AppConfig(), cancellationToken));
        }
    }
}