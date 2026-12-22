using App.ControlPanel.Engine.Entities;
using App.ControlPanel.Engine.InstallerTasks;
using App.ControlPanel.Engine.Models;
using Azure.ResourceManager.AppService;
using Azure.ResourceManager.Resources;
using CloudInstallEngine.Models;
using Common.Entities.Installer;
using Microsoft.Extensions.Logging;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace App.ControlPanel.Engine
{
    /// <summary>
    /// Top-level installer class. Executes a full solution install based on a SolutionInstallConfig values
    /// </summary>
    public class SolutionInstaller : BaseInstallProcessWithProxy
    {
        public SolutionInstaller(SolutionInstallConfig config, ILogger logger, SoftwareReleaseConfig softwareConfig, InstallerProxyConfig proxyConfig,
            string installingUsername, string configPassword) : base(config, logger, proxyConfig)
        {
            _softwareConfig = softwareConfig;
            this.InstalledByUsername = installingUsername;
            _configPassword = configPassword;
        }

        /// <summary>
        /// Installed by who?
        /// </summary>
        public string InstalledByUsername { get; set; }

        private readonly SoftwareReleaseConfig _softwareConfig;
        private readonly string _configPassword;

        /// <summary>
        /// Main execution entrypoint. Accepts an optional <see cref="CancellationToken"/> so the UI
        /// can request cancellation via a Cancel button. Cooperative cancellation interrupts
        /// requests and waits as well as preventing subsequent tasks from starting.
        /// </summary>
        public async Task InstallOrUpdate(CancellationToken ct = default(CancellationToken))
        {
            CancellationToken = ct;
            InstallerNetworkProxy.ApplyProcessWide(_proxyConfig, _logger);

            // Wrap the inbound logger so every WARN/ERROR raised during the run is captured
            // into an end-of-run summary block. Use the underlying _logger when emitting the
            // summary itself so its lines aren't re-captured recursively.
            var summary = new InstallSummary();
            var log = (ILogger)new SummaryCapturingLogger(_logger, summary);
            AzurePaaSInstallJob azureBackeEndCreationJob = null;
            var cancelled = false;

            log.LogInformation($"Starting install. Authenticating & selecting subscription '{this.Config.Subscription.DisplayName}'...");

            // Setup the things. Catch as specific exceptions as possible; Azure & our own exceptions
            try
            {
                ct.ThrowIfCancellationRequested();
                var azureSub = ConnectToSubscription(ct);
                log.LogInformation("=== Phase: Azure backend resources ===");
                // Get/create AppService + SQL and supporting Azure resources. Binaries installed post-create.
                var steps = CreateAzureInstallSteps(log, azureSub, ct);
                azureBackeEndCreationJob = steps.Backend;
                await azureBackeEndCreationJob.Install();

                ct.ThrowIfCancellationRequested();
                // Secure resources with RBAC roles
                log.LogInformation("=== Phase: RBAC role assignments ===");
                try
                {
                    var resourceSecurityJob = new ResourceSecurityInstallJob(log, Config, azureSub);
                    resourceSecurityJob.CancellationToken = ct;
                    await resourceSecurityJob.Install();
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    log.LogError($"Failed to assign RBAC roles: {ex.Message}. Continuing installation...");
                }

                ct.ThrowIfCancellationRequested();
                // Run stuff now everything in Azure is created
                log.LogInformation("=== Phase: App Service configuration & content deploy ===");
                await steps.PostCreate.RunPostCreatePaaSTasks(
                    azureBackeEndCreationJob.CreatedWebSiteResource,
                    azureBackeEndCreationJob.CreatedAppServicePlan,
                    azureBackeEndCreationJob.DatabasePaaSInfo,
                    azureBackeEndCreationJob.Storage,
                    azureBackeEndCreationJob.CreatedAutomationAccount,
                    azureBackeEndCreationJob.AppInsights,
                    azureBackeEndCreationJob.CognitiveServicesInfo,
                    azureBackeEndCreationJob.FoundryPromptInfo,
                    azureBackeEndCreationJob.KeyVault,
                    azureBackeEndCreationJob.SBQueueWithConnectionString?.ConnectionString, azureBackeEndCreationJob.Subscription,
                    azureBackeEndCreationJob.CreatedSqlServer,
                    azureBackeEndCreationJob.SqlAuthDecision,
                    azureBackeEndCreationJob.InstallerObjectId
                );

                ct.ThrowIfCancellationRequested();
                // Warm-up app-service
                log.LogInformation("=== Phase: App Service warm-up ===");
                var adminSiteUrl = $"https://{azureBackeEndCreationJob.CreatedWebSiteResource.Data.HostNames.First()}/";
                var siteWarm = await WarmupAppServiceSite(log, adminSiteUrl, ct);
                if (siteWarm)
                {
                    // The home page hit above only warms up MVC + the auth pipeline (since it
                    // redirects/challenges before any controller runs). The Web API stack — and the
                    // first call to AppConfig / AnalyticsLogger inside CallRecordWebhookController —
                    // is still cold, so the first real Graph call-notification can take 30s+ on the
                    // first request. POST to the anonymous Graph validation-handshake on the webhook
                    // controller (?validationToken=...) so every layer below the controller is touched
                    // as part of the install run.
                    await WarmupCallRecordWebhook(log, adminSiteUrl, ct);
                }

                await AppServiceWebJobHealthVerifier.VerifyAndLogAsync(
                    azureBackeEndCreationJob.CreatedWebSiteResource,
                    _proxyConfig,
                    log,
                    ct,
                    BaseAnalyticsSolutionInstallJob.InstallerCredential(Config));
                ct.ThrowIfCancellationRequested();

                log.LogInformation($"Reminder: Ensure Azure AD app registration for the runtime account has correct authentication configuration (see 'Configure Reply URLs' of deployment guide).");

                // Open admin site?
                if (Config.TasksConfig.OpenAdminSitePostInstall)
                {
                    OpenAdminSite(log, adminSiteUrl);
                }

                // Warn if no sites configured for import (and needed)
                var needSiteFilter = Config.SolutionConfig.ImportTaskSettings.WebTraffic || Config.SolutionConfig.ImportTaskSettings.ActivityLog;
                if (needSiteFilter && Config.SharePointConfig.TargetSites.Count == 0)
                {
                    log.LogInformation($"IMPORTANT! There are no configured SharePoint urls specified. Please add manually at least one URL to allow site data import. " +
                        $"See 'Configure Filtered URLs' in deployment guide for more info.");
                }
            }
            catch (Exception ex) when (ct.IsCancellationRequested)
            {
                // The token decides, not the exception type. SqlClient reports a command that is cancelled
                // in flight as a SqlException ("Operation cancelled by user"); only a token that was already
                // cancelled before the call gives an OperationCanceledException. Catching just that type
                // reported a Cancel during a database step as a FATAL unexpected error. The other way round
                // holds too: an OperationCanceledException while the token is still live is a timeout (an
                // HttpClient's, say), a real failure, and is left to the FATAL handler below with its type shown.
                log.LogWarning("Install cancelled by user. No further installation tasks will run. Azure operations already accepted may still finish; cancellation does not roll back changes.");
                if (!(ex is OperationCanceledException))
                {
                    // Keep what the interrupted call said, in case a real failure landed at the same moment.
                    log.LogInformation("The operation that was interrupted reported: " + CloudInstallEngine.ExceptionMessages.Format(ex));
                }
                cancelled = true;
                return;
            }
            catch (InstallException ex)       // General API error
            {
                log.LogError(ex.Message);
                return;
            }
            catch (Exception ex)            // Anything else
            {
                // Anything else. Log error as fatal — include the full InnerException chain
                // (the installer ILogger drops the Exception arg, so without this the inner
                // cause of wrapper exceptions is lost).
                log.LogError($"FATAL: Unexpected error of type '{ex.GetType().Name}': " + CloudInstallEngine.ExceptionMessages.Format(ex));
                Console.WriteLine(ex);
                InstallerLogs.AddToWindowsEventLog($"FATAL: Unexpected error of type '{ex.GetType().Name}': " + CloudInstallEngine.ExceptionMessages.Format(ex), true);
                InstallerLogs.AddToWindowsEventLog(ex.ToString(), true);
                return;
            }
            finally
            {
                try
                {
                    await CheckWebJobsAfterInstallAsync(
                        azureBackeEndCreationJob?.TaskResults.Values.OfType<WebSiteResource>().FirstOrDefault(), log);
                }
                catch (Exception ex)
                {
                    log.LogError("WebJobsCleanup: outcome=Failed exceptionType={ExceptionType}; {Failure} " +
                        "Remove WEBJOBS_STOPPED and AnalyticsUpgradeWebJobsPreviousState from App Service application settings manually, then check both continuous WebJobs.",
                        ex.GetType().Name, ConfigureAzureComponentsTasks.DescribeWebJobsCleanupFailure(ex));
                }
                PrintFinalStatus(summary, cancelled, azureBackeEndCreationJob?.ManualNetworkCleanup);
            }
        }

        internal virtual async Task CheckWebJobsAfterInstallAsync(WebSiteResource webApp, ILogger logger)
        {
            if (webApp == null) return;
            logger.LogInformation("=== Phase: Final WebJobs check ===");
            await ConfigureAzureComponentsTasks.EnsureWebJobsRunningAsync(webApp, logger);
        }

        internal static void OpenAdminSite(ILogger log, string adminSiteUrl, Action<string> open = null)
        {
            try
            {
                if (open != null) open(adminSiteUrl);
                else System.Diagnostics.Process.Start(adminSiteUrl)?.Dispose();
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception ||
                ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
            {
                log.LogWarning("Could not open the administration website automatically (exceptionType={ExceptionType}). " +
                    "Installation will continue. Open {AdminSiteUrl} manually in a browser.", ex.GetType().Name, adminSiteUrl);
            }
        }

        /// <summary>
        /// Signs in to Azure and selects the subscription - the first step of a run. Virtual so a test can drive
        /// the cancellation and failure handling in <see cref="InstallOrUpdate"/> without an Azure account.
        /// </summary>
        internal virtual SubscriptionResource ConnectToSubscription(CancellationToken ct)
            => BaseAnalyticsSolutionInstallJob.FromConfig(this.Config, ct);

        internal (AzurePaaSInstallJob Backend, ConfigureAzureComponentsTasks PostCreate) CreateAzureInstallSteps(
            ILogger log, SubscriptionResource subscription, CancellationToken ct)
        {
            var postCreate = new ConfigureAzureComponentsTasks(Config, log, _proxyConfig, InstalledByUsername, _softwareConfig) { CancellationToken = ct };
            var backend = new AzurePaaSInstallJob(log, Config, subscription,
                () => Config.CheckpointPrivateNetworking(_configPassword, log)) { CancellationToken = ct };
            // Only a full install replaces both collections. A PaaS-only job need not read their secrets.
            backend.WebsiteTask.BeforeExistingSiteUpdateAsync = postCreate.PreflightExistingSiteAsync;
            return (backend, postCreate);
        }

        /// <summary>
        /// Emit final completion line + structured summary block. Uses the underlying logger
        /// (not the summary-capturing wrapper) so summary lines aren't recursively captured.
        /// </summary>
        private void PrintFinalStatus(InstallSummary summary, bool cancelled, PrivateNetworkCleanupAdvice manualNetworkCleanup)
        {
            if (cancelled)
            {
                _logger.LogInformation($"Install cancelled — {summary.ErrorCount} error(s), {summary.WarningCount} warning(s) before cancellation.");
            }
            else if (summary.ErrorCount == 0 && summary.WarningCount == 0)
            {
                _logger.LogInformation("All tasks completed.");
            }
            else
            {
                _logger.LogInformation($"Completed with {summary.ErrorCount} error(s), {summary.WarningCount} warning(s). See summary below.");
            }
            summary.Print(_logger);
            manualNetworkCleanup?.LogDetails(_logger);
        }

        /// <summary>
        /// Hit the admin site and retry on 5xx for ~2 minutes — the App Service has just been
        /// (re)started and cold-start 503s for 30-90s are normal. Only declare failure once the
        /// retry window is exhausted, or on a non-5xx unexpected response. Honors the
        /// <paramref name="ct"/> so the user's Cancel button short-circuits the wait.
        /// </summary>
        private async Task<bool> WarmupAppServiceSite(ILogger log, string adminSiteUrl, CancellationToken ct = default(CancellationToken))
        {
            // Cold-start App Service occasionally needs >2 minutes when binaries were just deployed
            // and the app warms up alongside SQL/private-endpoint resolution. Keep the
            // overall budget generous and the per-request timeout short enough that a single hung
            // request (e.g. VNet integration not yet propagated) can't eat the whole window.
            const int totalWarmupSeconds = 180;
            log.LogInformation($"Warming up web-application '{adminSiteUrl}' (retrying on 5xx for up to {totalWarmupSeconds}s)...");
            await Task.Delay(5000, ct);     // initial 5s grace

            using (var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(20) })
            {
                // Per-request timeout deliberately shorter than the overall budget so a single hung
                // request can't consume the whole 2-minute warmup window (cold-start App Service
                // sometimes hangs the first request rather than 503-ing).
                var deadline = DateTime.UtcNow.AddSeconds(totalWarmupSeconds);
                int attempt = 0;
                HttpStatusCode? lastStatus = null;
                string lastError = null;

                while (DateTime.UtcNow < deadline)
                {
                    ct.ThrowIfCancellationRequested();
                    attempt++;
                    try
                    {
                        var response = await httpClient.GetAsync(adminSiteUrl, ct);
                        lastStatus = response.StatusCode;
                        // Any redirect counts as "the app is serving" - the admin site 302s to the Entra
                        // sign-in endpoint for an unauthenticated request. HttpClient follows redirects by
                        // default so this normally sees the final 200, but a redirect it declines to follow
                        // (e.g. an https -> http downgrade) must not be reported as an install failure.
                        // The previous test listed Moved and MovedPermanently, which are both 301 and so
                        // could never match the 302 this site actually returns.
                        var statusCode = (int)response.StatusCode;
                        if (response.StatusCode == HttpStatusCode.OK)
                        {
                            log.LogInformation($"Web-app warmup OK ({statusCode} {response.StatusCode}) on attempt {attempt}.");
                            return true;
                        }
                        if (statusCode >= 300 && statusCode < 400)
                        {
                            // The app is serving (IIS/ASP.NET started), which is all warm-up needs to prove.
                            // HttpClient follows redirects by default, so a 3xx surfacing here means the chain
                            // was NOT followed to completion - most likely the redirect limit was exhausted,
                            // or it was a scheme downgrade. Accept it, because the old check tested Moved and
                            // MovedPermanently (both 301) and so could never match the 302 this site returns -
                            // but say so, since a redirect loop is worth a human look.
                            log.LogWarning($"Web-app warmup got {statusCode} {response.StatusCode} on attempt {attempt} and the redirect was not followed to completion. " +
                                $"Treating the App Service as started, but if the admin site is unusable check the app registration's Reply URLs / sign-in configuration for a redirect loop.");
                            return true;
                        }
                        if (statusCode < 500)
                        {
                            log.LogError($"Web-app warmup got unexpected non-success response {statusCode} {response.StatusCode} — check manually that the App Service is started.");
                            return false;
                        }
                        // 5xx — keep retrying
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (HttpRequestException ex)
                    {
                        lastError = ex.Message;
                    }
                    catch (TaskCanceledException)
                    {
                        lastError = "request timed out";
                    }

                    var remaining = deadline - DateTime.UtcNow;
                    if (remaining <= TimeSpan.Zero) break;

                    var delaySeconds = Math.Min(30, 5 * attempt);
                    var actualDelay = TimeSpan.FromSeconds(Math.Min(delaySeconds, Math.Max(1, (int)remaining.TotalSeconds)));
                    log.LogInformation($"Web-app warmup attempt {attempt}: {(lastStatus.HasValue ? $"{(int)lastStatus.Value} {lastStatus.Value}" : lastError ?? "no response")}. Retrying in {(int)actualDelay.TotalSeconds}s...");
                    await Task.Delay(actualDelay, ct);
                }

                var lastDetail = lastStatus.HasValue ? $"{(int)lastStatus.Value} {lastStatus.Value}" : lastError ?? "no response";

                // Only offer the private-endpoint explanation when this install actually uses a VNet.
                // Blaming it unconditionally sent operators of ordinary public deployments looking for a
                // networking fault that did not exist. Equally, when nothing ever answered we cannot claim
                // the site "is reachable but failing to start" - that is a different diagnosis entirely.
                string guidance;
                if (this.Config?.NetworkConfig?.Enabled == true)
                {
                    guidance = $"If the installer is running off-VNet, the App Service's hostname resolves to its private endpoint and the warm-up request can't reach it — try browsing '{adminSiteUrl}' from a machine on the VNet, or temporarily enable Public Network Access on the App Service to verify it started.";
                }
                else if (lastStatus.HasValue)
                {
                    guidance = $"The App Service answered, so it is reachable, but the application is failing to start. Check the startup errors in the App Service's LogFiles/eventlog.xml (Kudu / Advanced Tools), and browse '{adminSiteUrl}' to confirm.";
                }
                else
                {
                    guidance = $"Nothing answered the warm-up request, so this is a connectivity problem rather than a failed application start — check DNS resolution for '{adminSiteUrl}', any proxy in front of the installer, and that the App Service is started and allows public access.";
                }

                log.LogError($"Web-app warmup did not succeed within {totalWarmupSeconds}s — last response was {lastDetail}. {guidance}");
                return false;
            }
        }

        /// <summary>
        /// POSTs the Graph validation-handshake to the anonymous CallRecordWebhookController so the
        /// Web API stack, AppConfig and AnalyticsLogger are initialised in the same install run.
        /// Without this the first real Microsoft Graph call-record notification can take 30s+ while
        /// the API pipeline cold-starts. Best-effort: failures log a WARN and do not fail the install
        /// (the home-page warm-up above has already confirmed the App Service itself is up; the
        /// webhook endpoint will still work on first real use, just with a cold-start delay).
        /// </summary>
        private async Task WarmupCallRecordWebhook(ILogger log, string adminSiteUrl, CancellationToken ct = default(CancellationToken))
        {
            // 90s is plenty: the App Service is already serving the home page successfully by this
            // point, so all we're waiting on is the Web API pipeline + first AppConfig load.
            const int totalWarmupSeconds = 90;
            var token = $"installer-warmup-{Guid.NewGuid():N}";
            var webhookUrl = $"{adminSiteUrl}api/CallRecordWebhook?validationToken={token}";
            var endpointForLog = $"{adminSiteUrl}api/CallRecordWebhook";

            log.LogInformation($"Warming up webhook endpoint '{endpointForLog}' (retrying on 5xx for up to {totalWarmupSeconds}s)...");

            using (var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(20) })
            {
                var deadline = DateTime.UtcNow.AddSeconds(totalWarmupSeconds);
                int attempt = 0;
                HttpStatusCode? lastStatus = null;
                string lastError = null;

                while (DateTime.UtcNow < deadline)
                {
                    ct.ThrowIfCancellationRequested();
                    attempt++;
                    try
                    {
                        // Empty JSON body — the controller's validationToken branch short-circuits
                        // before model binding matters, but sending application/json keeps the Web
                        // API formatter selection sane and avoids 415s from a missing Content-Type.
                        using (var requestBody = new StringContent(string.Empty, System.Text.Encoding.UTF8, "application/json"))
                        {
                            var response = await httpClient.PostAsync(webhookUrl, requestBody, ct);
                            lastStatus = response.StatusCode;
                            if (response.StatusCode == HttpStatusCode.OK)
                            {
                                var bodyText = (await response.Content.ReadAsStringAsync())?.Trim();
                                if (string.Equals(bodyText, token, StringComparison.Ordinal))
                                {
                                    log.LogInformation($"Webhook warmup OK (200) on attempt {attempt} — controller echoed the validation token, Web API stack is hot.");
                                    return;
                                }
                                log.LogWarning($"Webhook warmup got 200 on attempt {attempt} but response body did not echo the validation token (got '{bodyText}'). Endpoint is reachable but may not be the expected CallRecordWebhookController — check the deployment.");
                                return;
                            }
                            if ((int)response.StatusCode < 500)
                            {
                                log.LogWarning($"Webhook warmup got unexpected non-success response {(int)response.StatusCode} {response.StatusCode} on attempt {attempt} — the app is up but the webhook endpoint did not respond as expected. Teams call notifications may cold-start on first real use; this is non-fatal.");
                                return;
                            }
                            // 5xx — keep retrying
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (HttpRequestException ex)
                    {
                        lastError = ex.Message;
                    }
                    catch (TaskCanceledException)
                    {
                        lastError = "request timed out";
                    }

                    var remaining = deadline - DateTime.UtcNow;
                    if (remaining <= TimeSpan.Zero) break;

                    var delaySeconds = Math.Min(15, 3 * attempt);
                    var actualDelay = TimeSpan.FromSeconds(Math.Min(delaySeconds, Math.Max(1, (int)remaining.TotalSeconds)));
                    log.LogInformation($"Webhook warmup attempt {attempt}: {(lastStatus.HasValue ? $"{(int)lastStatus.Value} {lastStatus.Value}" : lastError ?? "no response")}. Retrying in {(int)actualDelay.TotalSeconds}s...");
                    await Task.Delay(actualDelay, ct);
                }

                var lastDetail = lastStatus.HasValue ? $"{(int)lastStatus.Value} {lastStatus.Value}" : lastError ?? "no response";
                log.LogWarning($"Webhook warmup did not succeed within {totalWarmupSeconds}s — last response was {lastDetail}. Teams call notifications may cold-start on first real use; this is non-fatal.");
            }
        }
    }
}