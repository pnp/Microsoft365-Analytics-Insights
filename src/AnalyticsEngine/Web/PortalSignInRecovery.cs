using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using System;
using System.Threading.Tasks;

namespace Web.AnalyticsWeb
{
    /// <summary>
    /// Core equivalent of the stable host's nonce recovery. Never accepts an invalid callback:
    /// a fresh challenge carries a single-retry marker in the handler's protected state.
    /// </summary>
    public static class PortalSignInRecovery
    {
        internal const string RetryProperty = "Portal.SignInRetry";
        // Core serves the SPA's public files from wwwroot, not Scripts/portal/build.
        internal const string RecoveryPage = "/sign-in.html";

        public static async Task OnRemoteFailureAsync(RemoteFailureContext context, Action<string> logSignInWarning = null)
        {
            // Optional Teams consent has its own recovery path, even for an invalid nonce.
            if (DelegatedGraphConsent.IsTeamsConnect(context.Properties))
            {
                var exception = context.Failure ?? new InvalidOperationException("The OpenID Connect request failed.");
                var error = context.Request.Query["error"].ToString();
                var description = context.Request.Query["error_description"].ToString();
                if (!string.IsNullOrEmpty(error)) exception.Data["error"] = error;
                if (!string.IsNullOrEmpty(description)) exception.Data["error_description"] = description;
                var failure = DelegatedGraphConsent.DescribeAuthorizationFailure(null, exception);
                context.HandleResponse();
                context.Response.Redirect(DelegatedGraphConsent.FailureReturnUri(failure));
                return;
            }

            if (AuthRequestRules.IsApiRequest(context.Request) || !IsNonceFailure(context.Failure))
                return; // Do not turn state/correlation/signature/consent failures into retries.

            context.HandleResponse();
            var retry = context.Properties != null && !context.Properties.Items.ContainsKey(RetryProperty);
            if (retry)
            {
                var fresh = new AuthenticationProperties { RedirectUri = "/" };
                fresh.Items[RetryProperty] = "1";
                await context.HttpContext.ChallengeAsync(context.Scheme.Name, fresh);
            }
            else
            {
                context.Response.Redirect(RecoveryPage);
            }

            try
            {
                logSignInWarning?.Invoke(retry
                        ? "Portal sign-in: nonce validation failed. Starting a fresh sign-in."
                        : "Portal sign-in: nonce validation failed. Showing the sign-in recovery page.");
            }
            catch (Exception)
            {
                // Telemetry must not interrupt recovery.
            }
        }

        private static bool IsNonceFailure(Exception exception)
        {
            for (var current = exception; current != null; current = current.InnerException)
                if (current is OpenIdConnectProtocolInvalidNonceException) return true;
            return false;
        }
    }
}
