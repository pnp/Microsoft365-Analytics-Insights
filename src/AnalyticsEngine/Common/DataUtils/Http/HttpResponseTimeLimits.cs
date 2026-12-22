namespace DataUtils.Http
{
    /// <summary>
    /// Process-wide time limits that every <see cref="AutoThrottleHttpClient"/> starts with, set once at WebJob startup from
    /// AppConfig. A process that never sets them, such as the portal or the installer, gets the defaults.
    ///
    /// The defaults leave a wide margin on purpose. On a small test tenant most responses began within 2 seconds, but audit
    /// content of only a few tens of KB took up to 10 seconds to begin, and larger tenants can be slower. A limit that is too
    /// short loses data; one that is too long only delays noticing a dead connection.
    /// </summary>
    public static class HttpResponseTimeLimits
    {
        public const int DefaultHeadersTimeoutSeconds = 600;
        public const int DefaultStallTimeoutSeconds = 300;

        private static int _headersTimeoutSeconds = DefaultHeadersTimeoutSeconds;
        private static int _stallTimeoutSeconds = DefaultStallTimeoutSeconds;

        /// <summary>Longest wait for one attempt's response headers. A value below 1 means the default.</summary>
        public static int HeadersTimeoutSeconds
        {
            get => _headersTimeoutSeconds;
            set => _headersTimeoutSeconds = value > 0 ? value : DefaultHeadersTimeoutSeconds;
        }

        /// <summary>Longest gap with no bytes arriving while a response body is read. A value below 1 means the default.</summary>
        public static int StallTimeoutSeconds
        {
            get => _stallTimeoutSeconds;
            set => _stallTimeoutSeconds = value > 0 ? value : DefaultStallTimeoutSeconds;
        }
    }
}