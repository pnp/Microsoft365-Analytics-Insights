using System.Linq;
using System.Web.Http;
using System.Web.Http.ExceptionHandling;

namespace Web.AnalyticsWeb
{
    public static class WebApiConfig
    {
        public static void Register(HttpConfiguration config)
        {
            config.MapHttpAttributeRoutes();

            // Without this, an exception escaping a controller becomes a bare 500 with no telemetry
            // anywhere - which is precisely why the fault behind issue #360 could not be found.
            config.Services.Add(typeof(IExceptionLogger), new AnalyticsWebApiExceptionLogger());

            // What the caller gets instead: a generic 500 with an errorId that matches the logged exception.
            config.Services.Replace(typeof(IExceptionHandler), new AnalyticsWebApiExceptionHandler());

            // Exception type, message and stack trace in a 500 only for a request from this machine. The default
            // policy follows <customErrors>, which the site has always shipped Off, so every caller - including the
            // anonymous webhook and tracker endpoints - was sent the full exception. The details still reach
            // Application Insights through the logger above.
            config.IncludeErrorDetailPolicy = IncludeErrorDetailPolicy.LocalOnly;

            // JSON only: the portal and the AITracker speak nothing else, and the XML formatter's DataContractSerializer
            // ignores [JsonIgnore], so it would write server-only members, privacy-floor counts among them.
            config.Formatters.Remove(config.Formatters.XmlFormatter);

            config.SetCorsPolicyProviderFactory(new AllowCorsForOrgUrlsFactory());
            config.EnableCors();

            AddCrossSiteRequestDefence(config);

            config.Routes.MapHttpRoute(
                name: "DefaultApi",
                routeTemplate: "api/{controller}/{id}",
                defaults: new { id = RouteParameter.Optional }
            );
        }

        /// <summary>
        /// Every state-changing call must come from the portal's own scripts (<see cref="SameOriginStateChangeFilter"/>).
        /// It relies on the CORS policy never allowing credentials: <see cref="AllowCorsForOrgUrlsAttribute"/>.
        /// </summary>
        public static void AddCrossSiteRequestDefence(HttpConfiguration config)
        {
            if (!config.Filters.Any(f => f.Instance is SameOriginStateChangeFilter))
            {
                config.Filters.Add(new SameOriginStateChangeFilter());
            }
        }
    }
}
