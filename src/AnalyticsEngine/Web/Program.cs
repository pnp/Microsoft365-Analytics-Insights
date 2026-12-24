using Common.Entities.Config;
using Common.Entities.Models;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Web.AnalyticsWeb;

var builder = WebApplication.CreateBuilder(args);

// The Copilot Adoption, Investment and Spend endpoints take the user filter on the query string (the CSV and Excel exports are
// plain links). The System.Web build lifted the host's query-string limit to 16 KB in Web.Template.config
// so the portal, not the host, explains an over-long filter; Kestrel's request line defaults to 8 KB.
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestLineSize = 16 * 1024);

// The product's own configuration object, still read from the App Service / config file exactly as
// it was under System.Web. Constructed once here so a misconfigured deployment fails at startup
// rather than on the first request.
var appConfig = new AppConfig();
// Same shared Application Insights channel and fixed, content-free warning as the stable host.
var signInLog = new Lazy<DataUtils.AnalyticsLogger>(
    () => new DataUtils.AnalyticsLogger(appConfig.AppInsightsConnectionString, "Web sign-in"));

builder.Services.AddAuthentication(options =>
{
    options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
})
.AddCookie(options => PortalBrowserSecurity.ConfigureSessionCookie(options, appConfig.WebAppURL))
.AddOpenIdConnect(options =>
{
    options.ClientId = appConfig.ClientID;
    options.ClientSecret = appConfig.ClientSecret;
    // Match the v2 token endpoint used by RefreshOAuthToken with v2 discovery and issuer metadata.
    options.Authority = $"{appConfig.Authority}/v2.0";
    options.SignedOutRedirectUri = appConfig.WebAppURL;
    options.ResponseType = OpenIdConnectResponseType.Code;
    options.UsePkce = true;
    options.TokenValidationParameters.ValidateIssuer = true;

    options.Scope.Clear();
    foreach (var scope in DelegatedGraphConsent.SignInScopes.Split(' ', StringSplitOptions.RemoveEmptyEntries))
    {
        options.Scope.Add(scope);
    }

    options.Events = new OpenIdConnectEvents
    {
        // An expired session must not turn an API call into a sign-in redirect.
        //
        // The OIDC handler converts the 401 from an [Authorize]'d controller into a 302 to
        // login.microsoftonline.com. A top-level navigation handles that fine, but the SPA's fetch()
        // follows the redirect cross-origin, the login page carries no CORS headers, and the call
        // rejects with an opaque "TypeError: Failed to fetch" - so the portal just breaks with no
        // hint that the user simply needs to sign in again.
        //
        // For API requests we therefore suppress the redirect and leave the plain 401 in place.
        OnRedirectToIdentityProvider = context =>
        {
            if (DelegatedGraphConsent.IsTeamsConnect(context.Properties))
            {
                DelegatedGraphConsent.ConfigureChallenge(
                    context.Properties,
                    context.ProtocolMessage,
                    context.HttpContext.User);
            }

            if (context.ProtocolMessage.RequestType == OpenIdConnectRequestType.Authentication
                && AuthRequestRules.IsApiRequest(context.Request))
            {
                context.HandleResponse();
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;

                // Only flag it as an expired session when there is genuinely no signed-in user.
                // A 401 raised by a controller while the user IS signed in (SiteTokenAPI having no
                // Graph refresh token) must not bounce them through a pointless sign-in.
                var signedIn = context.HttpContext.User?.Identity?.IsAuthenticated == true;
                if (!signedIn)
                {
                    context.Response.Headers[AuthRequestRules.SessionExpiredHeader] = "true";
                }
            }

            return Task.CompletedTask;
        },

        // The OIDC handler redeems the marked Teams challenge. Carry its refresh token only until the
        // principal has been validated, then put it in the encrypted, httpOnly cookie claim.
        OnTokenResponseReceived = context =>
        {
            DelegatedGraphConsent.CaptureRefreshToken(context.Properties, context.TokenEndpointResponse);
            return Task.CompletedTask;
        },
        OnTokenValidated = context =>
        {
            DelegatedGraphConsent.CompleteTokenValidation(context.Properties, context.Principal);
            return Task.CompletedTask;
        },
        OnRemoteFailure = context => PortalSignInRecovery.OnRemoteFailureAsync(context,
            message => signInLog.Value.LogWarning(message)),
    };
})
.AddOpenIdConnect(AgentCostConsent.AuthenticationType, options => AgentCostConsent.ConfigureOptions(options, appConfig));

builder.Services.AddAuthorization();
builder.Services.AddCopilotCostConnection();

// CORS for the org URLs the tracker is deployed to, replacing AllowCorsForOrgUrlsAttribute. Never with
// credentials, as on the Web API build: see OrgUrlCorsPolicy.Configure.
builder.Services.AddCors(options => options.AddPolicy(OrgUrlCorsPolicy.PolicyName, OrgUrlCorsPolicy.Configure));

builder.Services.AddExceptionHandler<AnalyticsWebExceptionHandler>();

// JSON exactly as the Web API 2 build on dev/main writes it - Newtonsoft, names as declared or as
// [JsonProperty] gives them, [JsonIgnore] honoured. The default System.Text.Json formatter ignores
// those attributes and renamed or leaked fields the shared portal reads; see WebApiCompatibleJson.
// Every state-changing API call must come from the portal's own scripts: see SameOriginStateChangeFilter.
builder.Services.AddControllersWithViews(options => options.AddCrossSiteRequestDefence()).AddWebApiCompatibleJson();

var app = builder.Build();

app.UsePortalResponseHeaders();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
}

// Static assets from wwwroot - but never index.html itself, which PortalHosting hands on to
// HomeController so the build label is stamped into it and [Authorize] applies.
app.UseCopilotCostCallback();
app.UsePortalStaticFiles();
app.UseRouting();
app.UseCors(OrgUrlCorsPolicy.PolicyName);
app.UseAuthentication();
app.UseAuthorization();

// Attribute-routed API controllers, the Account and Home conventional routes carried across from
// RouteConfig, and a fallback that serves the portal page through HomeController (not from disk,
// which would skip the build-label substitution). See PortalHosting.
app.MapPortalRoutes();

// Global.asax's Application_Start / Application_End, re-homed on the ASP.NET Core host lifetime.
// Resume any user organisation CSV import the previous process was running when it stopped (in the
// background; it never throws), and drain the telemetry pipelines on shutdown - the Copilot Adoption
// HostStopping stage is what separates "recycled under a run" from "the run hung" (issue #441).
Web.AnalyticsWeb.Models.UserScope.UserScopePurgeRunner.ConfigureHostStopping(app.Lifetime.ApplicationStopping);
app.Lifetime.ApplicationStarted.Register(Web.AnalyticsWeb.Controllers.UserOrgAPIController.ResumeInterruptedImportsAfterStartup);
app.Lifetime.ApplicationStarted.Register(Web.AnalyticsWeb.Models.UserScope.UserScopePurgeRunner.Instance.ResumeInterrupted);
app.Lifetime.ApplicationStarted.Register(() => _ = CheckStartupSchemaAsync());
app.Lifetime.ApplicationStopping.Register(() =>
{
    Web.AnalyticsWeb.Models.LicenceActivity.LicenceActivityTelemetry.Shutdown();
    Web.AnalyticsWeb.Models.UserOrgs.UserOrgImportAppInsights.Shutdown();
    Web.AnalyticsWeb.Models.CopilotAdoption.CopilotAdoptionTelemetryHost.Shutdown("ApplicationStopping");
    try
    {
        Task.Run(() => DataUtils.AnalyticsLogger.FlushSharedTelemetry()).Wait(TimeSpan.FromSeconds(2));
    }
    catch (Exception)
    {
        // Match the stable host: telemetry must never hold shutdown open.
    }
});

app.Run();

async Task CheckStartupSchemaAsync()
{
    var token = app.Lifetime.ApplicationStopping;
    try
    {
        var logger = new DataUtils.AnalyticsLogger(appConfig.AppInsightsConnectionString, "Web startup");
        await Common.Entities.Health.DefaultRuntimeHealth.CheckRuntimeSchemaAsync(
            appConfig.ConnectionStrings.DatabaseConnectionString, logger, token);
    }
    catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    catch (Exception ex)
    {
        System.Diagnostics.Trace.TraceError("STARTUP-SCHEMA-CHECK: outcome=Unknown exceptionType={0}", ex.GetType().Name);
    }
}
