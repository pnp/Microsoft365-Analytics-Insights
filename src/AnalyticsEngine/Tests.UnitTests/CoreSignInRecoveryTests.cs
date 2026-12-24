extern alias AnalyticsWeb;
using AnalyticsWeb::Web.AnalyticsWeb;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Tests.UnitTests
{
    [TestClass]
    public class CoreSignInRecoveryTests
    {
        [DataTestMethod]
        [DataRow("cookie")]
        [DataRow("nonce")]
        public async Task NonceFailure_RejectsCallback_ThenFreshProtectedChallengeCanSignIn(string failure)
        {
            using var site = new Site();
            var challenge = await site.Client.GetAsync("/sign-in");
            var retry = await site.Callback(challenge, failure);
            Assert.AreEqual(HttpStatusCode.Redirect, retry.StatusCode);
            Assert.IsFalse(SignedIn(retry));
            Assert.AreEqual("/authorize", retry.Headers.Location.AbsolutePath);
            var original = QueryHelpers.ParseQuery(challenge.Headers.Location.Query);
            var next = QueryHelpers.ParseQuery(retry.Headers.Location.Query);
            Assert.AreNotEqual(original["nonce"].ToString(), next["nonce"].ToString());
            Assert.AreEqual("code", next["response_type"].ToString());
            Assert.IsFalse(string.IsNullOrEmpty(next["code_challenge"]));
            Assert.AreEqual("1", site.Options.StateDataFormat.Unprotect(next["state"]).Items["Portal.SignInRetry"]);
            Assert.AreEqual(1, site.Redemptions, "Core code flow must reach the fake token endpoint before nonce validation.");
            var accepted = await site.Callback(retry);
            Assert.AreEqual("/", accepted.Headers.Location.ToString());
            Assert.IsTrue(SignedIn(accepted));
        }

        [DataTestMethod]
        [DataRow("cookie")]
        [DataRow("nonce")]
        public async Task RepeatedNonceFailure_StopsWithoutSigningIn_EvenWhenEveryNonceCookieIsDropped(string failure)
        {
            using var site = new Site();
            var retry = await site.Callback(await site.Client.GetAsync("/sign-in"), failure);
            var stopped = await site.Callback(retry, failure);
            Assert.AreEqual(HttpStatusCode.Redirect, stopped.StatusCode);
            Assert.AreEqual("/sign-in.html", stopped.Headers.Location.ToString());
            Assert.IsFalse(SignedIn(stopped));
        }

        [TestMethod]
        public async Task TeamsNonceFailure_UsesTeamsReturnPath_NotGeneralSignInRetry()
        {
            using var site = new Site();
            var failed = await site.Callback(await site.Client.GetAsync("/teams"), "cookie");
            Assert.AreEqual(HttpStatusCode.Redirect, failed.StatusCode);
            StringAssert.StartsWith(failed.Headers.Location.ToString(), DelegatedGraphConsent.TeamsPermissionsRoute + "?teamsConnect=failed");
            Assert.IsFalse(SignedIn(failed));
        }

        [DataTestMethod]
        [DataRow("state")]
        [DataRow("correlation")]
        [DataRow("signature")]
        [DataRow("declined")]
        public async Task OtherFailures_DoNotRetryOrAcceptTheCallback(string failure)
        {
            using var site = new Site();
            var failed = await site.Callback(await site.Client.GetAsync("/sign-in"), failure);
            Assert.AreEqual(HttpStatusCode.InternalServerError, failed.StatusCode);
            Assert.IsNull(failed.Headers.Location);
            Assert.IsFalse(SignedIn(failed));
        }

        [TestMethod]
        public async Task ApiChallenge_Remains401_NotAnOidcNavigation()
        {
            using var site = new Site();
            var response = await site.Client.GetAsync("/api/probe");
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.IsNull(response.Headers.Location);
        }

        [TestMethod]
        public async Task LoggingFailure_CannotInterruptTheFreshChallenge()
        {
            using var site = new Site(brokenLogger: true);
            var retry = await site.Callback(await site.Client.GetAsync("/sign-in"), "cookie");
            Assert.AreEqual(HttpStatusCode.Redirect, retry.StatusCode);
            Assert.AreEqual("/authorize", retry.Headers.Location.AbsolutePath);
            Assert.IsFalse(SignedIn(retry));
        }

        // The Core counterparts of the stable host's DelegatedGraphConsentPipelineTests for the session cookie and the
        // response headers. The cookie options and the header middleware are the ones Program.cs registers.
        [DataTestMethod]
        [DataRow("https://contoso.example/", "https", true)]
        [DataRow("https://contoso.example/", "http", true)]
        [DataRow("http://localhost/", "http", false)]
        public async Task SignIn_SessionCookieIsLax_AndSecureForThePublicHttpsUrl(string publicUrl, string callbackScheme, bool secure)
        {
            using var site = new Site(publicUrl: publicUrl);
            var challenge = await site.Client.GetAsync("/insights");
            Assert.AreEqual("form_post", QueryHelpers.ParseQuery(challenge.Headers.Location.Query)["response_mode"].ToString());
            var nonce = CookieAttributes(challenge, ".AspNetCore.OpenIdConnect.Nonce.");
            Assert.IsTrue(nonce.Contains("SameSite=None"), "The nonce must still cross the Entra form_post.");

            // Vary the scheme the host reports at the callback independently of the browser-facing URL.
            var callback = await site.Callback(challenge, scheme: callbackScheme);
            Assert.IsTrue(SignedIn(callback));
            var session = CookieAttributes(callback, ".AspNetCore.Cookies=");
            Assert.IsTrue(session.Contains("SameSite=Lax"), "The portal cookie must state its SameSite policy.");
            Assert.IsTrue(session.Contains("HttpOnly"));
            Assert.AreEqual(secure, session.Contains("Secure"));
        }

        [DataTestMethod]
        [DataRow("https://contoso.example/", false, "max-age=86400")]
        [DataRow("http://contoso.example/", true, null)]
        [DataRow("http://localhost/", false, null)]
        [DataRow("https://localhost/", false, null)]
        [DataRow("https://127.0.0.1:5001/", false, null)]
        public async Task TransportSecurity_UsesTheHostsSecureScheme_ExceptOnLoopback(string requestUrl, bool forwardedHttps, string expected)
        {
            using var site = new Site(publicUrl: requestUrl);
            var request = new HttpRequestMessage(HttpMethod.Get, "/insights");
            if (forwardedHttps) request.Headers.Add("X-Forwarded-Proto", "https");
            var response = await site.Client.SendAsync(request);

            Assert.AreEqual(HttpStatusCode.Redirect, response.StatusCode, "The portal must not take over the host's HTTP redirects.");
            Assert.AreEqual("/authorize", response.Headers.Location.AbsolutePath);
            Assert.AreEqual(expected, Header(response, "Strict-Transport-Security"));
        }

        [TestMethod]
        public async Task ResponseDefaults_OnChallengeAndCallback_DoNotReplaceAStricterPolicy()
        {
            using var site = new Site(publicUrl: "http://localhost/");
            var challenge = await site.Client.GetAsync("/insights");
            Assert.AreEqual("nosniff", Header(challenge, "X-Content-Type-Options"));
            Assert.AreEqual("strict-origin-when-cross-origin", Header(challenge, "Referrer-Policy"));
            Assert.AreEqual("SAMEORIGIN", Header(challenge, "X-Frame-Options"));

            var callback = await site.Client.PostAsync("/copilot-cost/callback", new FormUrlEncodedContent(new Dictionary<string, string>()));
            Assert.AreEqual(HttpStatusCode.Redirect, callback.StatusCode);
            Assert.AreEqual("nosniff", Header(callback, "X-Content-Type-Options"));
            Assert.AreEqual("no-referrer", Header(callback, "Referrer-Policy"));
        }

        /// <summary>The header's only value, or null when it is absent. More than one value fails.</summary>
        private static string Header(HttpResponseMessage response, string name) =>
            response.Headers.TryGetValues(name, out var values) ? values.Single() : null;

        private static HashSet<string> CookieAttributes(HttpResponseMessage response, string prefix) =>
            new HashSet<string>(response.Headers.GetValues("Set-Cookie")
                .Single(cookie => cookie.StartsWith(prefix, StringComparison.Ordinal))
                .Split(';').Skip(1).Select(part => part.Trim()), StringComparer.OrdinalIgnoreCase);

        private static bool SignedIn(HttpResponseMessage response) =>
            response.Headers.TryGetValues("Set-Cookie", out var cookies)
            && cookies.Any(c => c.StartsWith(".AspNetCore.Cookies=", StringComparison.Ordinal));

        private sealed class Site : IDisposable
        {
            private const string Issuer = "https://login.contoso.example/tenant/v2.0";
            private const string ClientId = "00000000-0000-0000-0000-000000000000";
            private static readonly SymmetricSecurityKey Key = new SymmetricSecurityKey(
                Encoding.UTF8.GetBytes("synthetic-core-nonce-signing-key-not-a-production-secret-00000000000"));
            private readonly IHost _host;
            private string _tamper;
            private string _issuedNonce;
            internal HttpClient Client { get; }
            internal int Redemptions { get; private set; }
            internal OpenIdConnectOptions Options => _host.Services
                .GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get(OpenIdConnectDefaults.AuthenticationScheme);

            internal Site(bool brokenLogger = false, string publicUrl = "https://contoso.example/")
            {
                _host = new HostBuilder().ConfigureWebHost(web =>
                {
                    web.UseTestServer();
                    web.ConfigureServices(services =>
                    {
                        services.AddDataProtection().UseEphemeralDataProtectionProvider();
                        services.AddCopilotCostConnection();
                        services.AddAuthentication(options =>
                        {
                            options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                            options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
                        }).AddCookie(options => PortalBrowserSecurity.ConfigureSessionCookie(options, publicUrl)).AddOpenIdConnect(options =>
                        {
                            options.ClientId = ClientId;
                            options.ClientSecret = "synthetic-client-secret";
                            options.ResponseType = OpenIdConnectResponseType.Code;
                            options.UsePkce = true;
                            // Do not call HandleCodeRedemption: Core deliberately skips protocol/nonce
                            // validation for developer-supplied token responses. Exercise the normal
                            // redemption and validation path, with only the HTTP transport replaced.
                            options.Backchannel = new HttpClient(new TokenEndpoint(this));
                            options.Configuration = new OpenIdConnectConfiguration
                            {
                                Issuer = Issuer,
                                AuthorizationEndpoint = "https://login.contoso.example/authorize",
                                TokenEndpoint = "https://login.contoso.example/token",
                            };
                            options.Configuration.SigningKeys.Add(Key);
                            options.Events.OnRemoteFailure = context => PortalSignInRecovery.OnRemoteFailureAsync(
                                context, brokenLogger ? _ => throw new InvalidOperationException("synthetic logging failure") : null);
                            options.Events.OnRedirectToIdentityProvider = context =>
                            {
                                if (AuthRequestRules.IsApiRequest(context.Request))
                                {
                                    context.HandleResponse();
                                    context.Response.StatusCode = 401;
                                }
                                return Task.CompletedTask;
                            };
                        });
                    });
                    web.Configure(app =>
                    {
                        app.UsePortalResponseHeaders();
                        app.UseCopilotCostCallback();
                        // Capture only the test host's default failure response; the real OIDC handler,
                        // protected state, correlation/nonce cookies, token validator and cookie signer run.
                        app.Use(async (context, next) =>
                        {
                            try { await next(); }
                            catch (AuthenticationFailureException) { context.Response.StatusCode = 500; }
                        });
                        app.UseAuthentication();
                        app.Run(context => context.ChallengeAsync(OpenIdConnectDefaults.AuthenticationScheme,
                            context.Request.Path == "/teams" ? DelegatedGraphConsent.CreateTeamsConnectProperties()
                                : new AuthenticationProperties { RedirectUri = "/" }));
                    });
                }).Start();
                Client = _host.GetTestClient();
                Client.BaseAddress = new Uri(publicUrl);
            }

            internal Task<HttpResponseMessage> Callback(HttpResponseMessage challenge, string tamper = null, string scheme = null)
            {
                _tamper = tamper;
                var query = QueryHelpers.ParseQuery(challenge.Headers.Location.Query);
                _issuedNonce = query["nonce"].ToString();
                var state = tamper == "state" ? "invalid-state" : query["state"].ToString();
                var fields = new Dictionary<string, string> { ["state"] = state, ["code"] = "synthetic-code" };
                if (tamper == "declined") { fields.Remove("code"); fields["error"] = "access_denied"; }
                var address = (scheme ?? Client.BaseAddress.Scheme) + "://" + Client.BaseAddress.Host + "/signin-oidc";
                var request = new HttpRequestMessage(HttpMethod.Post, address) { Content = new FormUrlEncodedContent(fields) };
                if (challenge.Headers.TryGetValues("Set-Cookie", out var cookies))
                {
                    var selected = cookies.Where(c => !(tamper == "cookie" && c.StartsWith(".AspNetCore.OpenIdConnect.Nonce.", StringComparison.Ordinal))
                        && !(tamper == "correlation" && c.StartsWith(".AspNetCore.Correlation.", StringComparison.Ordinal)));
                    request.Headers.Add("Cookie", string.Join("; ", selected.Select(c => c.Split(';')[0])));
                }
                return Client.SendAsync(request);
            }

            private sealed class TokenEndpoint : HttpMessageHandler
            {
                private readonly Site _site;
                internal TokenEndpoint(Site site) { _site = site; }

                protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                {
                    Assert.AreEqual("https://login.contoso.example/token", request.RequestUri.AbsoluteUri);
                    var form = await request.Content.ReadAsStringAsync(cancellationToken);
                    StringAssert.Contains(form, "grant_type=authorization_code");
                    StringAssert.Contains(form, "code_verifier=");
                    _site.Redemptions++;
                    var claims = new[]
                    {
                        new Claim("sub", "synthetic-subject"),
                        new Claim("iat", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(), ClaimValueTypes.Integer64),
                        new Claim("nonce", _site._tamper == "nonce" ? "wrong-nonce" : _site._issuedNonce),
                    };
                    var key = _site._tamper == "signature" ? new SymmetricSecurityKey(new byte[64]) : Key;
                    var token = new JwtSecurityToken(Issuer, ClientId, claims,
                        DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(5),
                        new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
                    var body = JsonConvert.SerializeObject(new
                    {
                        access_token = "synthetic-access", token_type = "Bearer", expires_in = 300,
                        id_token = new JwtSecurityTokenHandler().WriteToken(token),
                    });
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(body, Encoding.UTF8, "application/json"),
                    };
                }
            }

            public void Dispose() { Client.Dispose(); _host.Dispose(); }
        }
    }
}
