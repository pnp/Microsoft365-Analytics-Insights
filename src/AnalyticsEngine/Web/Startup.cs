using Owin;

namespace Web.AnalyticsWeb
{
    public partial class Startup
    {
        public void Configuration(IAppBuilder app)
        {
            ConfigureResponseHeaders(app);
            ConfigureAuth(app);
        }

        internal static void ConfigureResponseHeaders(IAppBuilder app)
        {
            app.Use((context, next) =>
            {
                var response = context.Response;
                var headers = response.Headers;
                response.OnSendingHeaders(_ =>
                {
                    // Some endpoints already set these, in particular the billing callback's no-referrer.
                    if (!headers.ContainsKey("X-Content-Type-Options"))
                        headers.Set("X-Content-Type-Options", "nosniff");
                    if (!headers.ContainsKey("Referrer-Policy"))
                        headers.Set("Referrer-Policy", "strict-origin-when-cross-origin");

                    // Only the host's TLS signal is trusted, not forwarding headers from a request.
                    // Keep the policy host-only and leave localhost development and HTTP redirects to the host.
                    if (context.Request.IsSecure && !context.Request.Uri.IsLoopback
                        && !headers.ContainsKey("Strict-Transport-Security"))
                        headers.Set("Strict-Transport-Security", "max-age=86400");
                }, null);
                return next();
            });
        }
    }
}
