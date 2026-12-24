using System;
using System.Web;
using System.Web.Http;
using System.Web.Mvc;
using System.Web.Hosting;
using System.Web.Routing;
using System.Web.SessionState;
using Web.AnalyticsWeb.Models.CopilotAdoption;

namespace Web.AnalyticsWeb
{
    public class Global : System.Web.HttpApplication
    {
        protected void Application_Start(object sender, EventArgs e)
        {
            MvcHandler.DisableMvcResponseHeader = true;
            AreaRegistration.RegisterAllAreas();
            FilterConfig.RegisterGlobalFilters(GlobalFilters.Filters);
            RouteConfig.RegisterRoutes(RouteTable.Routes);
            GlobalConfiguration.Configure(WebApiConfig.Register);

            // Keep the health page reachable even if SQL is unavailable during startup.
            HostingEnvironment.QueueBackgroundWorkItem(async token =>
            {
                try
                {
                    var config = new Common.Entities.Config.AppConfig();
                    var logger = new DataUtils.AnalyticsLogger(config.AppInsightsConnectionString, "Web startup");
                    await Common.Entities.Health.DefaultRuntimeHealth.CheckRuntimeSchemaAsync(
                        config.ConnectionStrings.DatabaseConnectionString, logger, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.TraceError("STARTUP-SCHEMA-CHECK: outcome=Unknown exceptionType={0}", ex.GetType().Name);
                }
            });

            // Starts again a User scope purge the previous process was running, when purge records are kept in Azure
            // Table storage (in memory there is nothing to resume). In the background, and it never fails start-up.
            Models.UserScope.UserScopePurgeRunner.Instance.ResumeInterrupted();

            // Picks up any user organisation CSV import the previous process was running when it was
            // recycled. In the background, and it never throws.
            Controllers.UserOrgAPIController.ResumeInterruptedImportsAfterStartup();
        }
        protected void Application_PostAuthorizeRequest()
        {
            // ASP.NET session state is DISABLED deliberately - do not set this back to Required.
            //
            // Nothing in this solution reads or writes Session or TempData; sign-in is OIDC and is held
            // in an auth cookie, not in session. Requiring session state therefore bought nothing, and
            // cost a great deal: SessionStateModule takes an EXCLUSIVE per-session lock for the whole of
            // every request that requires session state, so every request carrying one browser's
            // ASP.NET_SessionId cookie is processed strictly one at a time.
            //
            // That is invisible on fast pages and fatal on slow ones. The Copilot Adoption SPA polls
            // three endpoints concurrently, and each poll parks for up to
            // CopilotAdoptionAPIController.FirstResponseBudget waiting for the shared analysis. Serialised,
            // the site can only answer ONE poll per budget while three arrive every budget, so the queue
            // grows without bound: response times climb by a whole budget per round until the client's
            // polling ceiling gives up and reports the analysis as "taking longer than expected" - which
            // is never what has actually gone wrong. A browser trace of the failure shows the signature
            // plainly: consecutive responses spaced exactly one budget apart, on separate connections,
            // with near-zero stalled time, so it is the server serialising and not the browser queueing.
            //
            // Reproduced with three concurrent requests to an async handler with a 2s budget:
            // Required + a declared Session_Start = 6,287ms with handler starts 2s apart (one at a time);
            // Disabled = 2,146ms with all three starting together.
            //
            // The declared (empty) Session_Start that used to live in this class mattered too: declaring
            // it is what made ASP.NET persist the new session and issue the cookie that the requests then
            // contended over. With no session there is nothing to start, so it has gone with it.
            HttpContext.Current.SetSessionStateBehavior(SessionStateBehavior.Disabled);
        }

        protected void Application_BeginRequest(object sender, EventArgs e)
        {
        }

        protected void Application_AuthenticateRequest(object sender, EventArgs e)
        {
        }

        protected void Application_Error(object sender, EventArgs e)
        {
            // This handler existed but was empty, so every unhandled ASP.NET-pipeline error was dropped
            // silently. Web API failures are covered separately by AnalyticsWebApiExceptionLogger; this
            // catches the MVC and pipeline half.
            var error = Server?.GetLastError();

            // Every request for a path that does not exist lands here as an HttpException 404. Anyone can send
            // those by the thousand, and none of them is a fault in this application.
            if (WebExceptionTelemetry.IsRoutineNotFound(error)) return;

            WebExceptionTelemetry.Report(error, "AspNet pipeline");
        }

        /// <summary>
        /// Drains the Copilot adoption telemetry on shutdown, recording why the host stopped.
        /// </summary>
        /// <remarks>
        /// The <c>HostStopping</c> stage this emits is what separates "the worker was recycled out
        /// from under a run" from "the run hung" when diagnosing a stuck analysis - the distinction
        /// that identified issue #441. Losing it makes that class of fault materially harder to see.
        /// <para>
        /// <c>Application_End</c> and <c>HostingEnvironment.ShutdownReason</c> are System.Web only.
        /// A move to ASP.NET Core must re-home this onto
        /// <c>IHostApplicationLifetime.ApplicationStopping</c> (or an <c>IHostedService.StopAsync</c>),
        /// otherwise it simply stops being called and the stage silently disappears.
        /// </para>
        /// </remarks>
        protected void Application_End(object sender, EventArgs e)
        {
            Models.LicenceActivity.LicenceActivityTelemetry.Shutdown();
            Models.UserOrgs.UserOrgImportAppInsights.Shutdown();
            CopilotAdoptionTelemetryHost.Shutdown(HostingEnvironment.ShutdownReason.ToString());

            // Every AnalyticsLogger in the process shares one channel per connection string, buffered for up to 30
            // seconds; send what is left. On the default channel a flush is a synchronous send, so it is bounded
            // here rather than allowed to hold up shutdown when Application Insights cannot be reached.
            try
            {
                System.Threading.Tasks.Task.Run(() => DataUtils.AnalyticsLogger.FlushSharedTelemetry())
                    .Wait(TimeSpan.FromSeconds(2));
            }
            catch (Exception)
            {
                // The process is stopping; telemetry must never obstruct that.
            }
        }
    }
}