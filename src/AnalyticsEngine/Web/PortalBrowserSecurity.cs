using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using System;
using System.Threading.Tasks;

namespace Web.AnalyticsWeb
{
    /// <summary>
    /// What the portal tells the browser about its session cookie and its responses. The Core counterpart of
    /// <c>Startup.ConfigureAuth</c>, <c>Startup.ConfigureResponseHeaders</c> and the <c>customHeaders</c> of
    /// <c>Web.Template.config</c> on the stable branch.
    /// </summary>
    public static class PortalBrowserSecurity
    {
        /// <summary>
        /// The session cookie is always Secure when the installer's browser-facing reply URL is HTTPS, even if TLS
        /// terminates before this host. Local HTTP keeps the scheme-based behaviour. This is only the portal session: the
        /// OpenID Connect nonce and correlation cookies must still cross the Entra form_post, so they stay SameSite=None.
        /// </summary>
        public static void ConfigureSessionCookie(CookieAuthenticationOptions options, string webAppUrl)
        {
            var httpsReply = Uri.TryCreate(webAppUrl, UriKind.Absolute, out var replyUri)
                && replyUri.Scheme == Uri.UriSchemeHttps;
            options.Cookie.SecurePolicy = httpsReply ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
            options.Cookie.SameSite = SameSiteMode.Lax;
        }

        /// <summary>
        /// Default response headers for every reply, static files and sign-in redirects included. Register it first.
        /// An endpoint that already set a stricter value keeps it, in particular the billing callback's no-referrer.
        /// </summary>
        public static IApplicationBuilder UsePortalResponseHeaders(this IApplicationBuilder app) =>
            app.Use((context, next) =>
            {
                context.Response.OnStarting(() =>
                {
                    var headers = context.Response.Headers;
                    SetDefault(headers, "X-Content-Type-Options", "nosniff");
                    SetDefault(headers, "Referrer-Policy", "strict-origin-when-cross-origin");
                    SetDefault(headers, "X-Frame-Options", "SAMEORIGIN");

                    // Only the host's TLS signal is trusted, not forwarding headers from a request.
                    // Keep the policy host-only and leave localhost development and HTTP redirects to the host.
                    if (context.Request.IsHttps && !IsLoopback(context.Request.Host))
                        SetDefault(headers, "Strict-Transport-Security", "max-age=86400");
                    return Task.CompletedTask;
                });
                return next(context);
            });

        private static void SetDefault(IHeaderDictionary headers, string name, string value)
        {
            if (StringValues.IsNullOrEmpty(headers[name])) headers[name] = value;
        }

        private static bool IsLoopback(HostString host) =>
            Uri.TryCreate("https://" + host.ToUriComponent(), UriKind.Absolute, out var uri) && uri.IsLoopback;
    }
}
