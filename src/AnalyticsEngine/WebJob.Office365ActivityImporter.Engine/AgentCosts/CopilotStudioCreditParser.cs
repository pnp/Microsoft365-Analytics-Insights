using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;

namespace WebJob.Office365ActivityImporter.Engine.AgentCosts
{
    /// <summary>
    /// Turns the Power Platform licensing API's capacity response, and the environment-management list, into figures.
    ///
    /// Pure and static so the awkward part - a response shape that is only partly documented - can be tested
    /// against captured JSON without HTTP, a tenant or a database. Consumption comes from the usage reports API and
    /// is read by <see cref="CopilotStudioCreditReportParser"/>.
    /// </summary>
    /// <remarks>
    /// Field names are matched case-insensitively: this is not a schema we control.
    /// </remarks>
    public static class CopilotStudioCreditParser
    {
        /// <summary>
        /// Parses the tenant entitlement response. Returns null when the payload carries no entitlement, so
        /// the caller can tell "no capacity information" from "capacity of zero".
        /// </summary>
        public static CopilotStudioCapacitySnapshot ParseCapacity(JObject response)
        {
            if (response == null) return null;

            var entitlement = GetProperty(response, "entitlement") as JObject;
            if (entitlement == null) return null;

            var capacity = GetProperty(entitlement, "capacity") as JObject;
            var payGo = GetProperty(entitlement, "payGo") as JObject;

            var snapshot = new CopilotStudioCapacitySnapshot();

            if (capacity != null)
            {
                snapshot.Entitled = GetDecimal(GetProperty(capacity, "entitled") as JObject, "value");

                var consumed = GetProperty(capacity, "consumed") as JObject;
                if (consumed != null)
                {
                    snapshot.Consumed = GetDecimal(consumed, "value");
                    snapshot.ConsumptionType = GetString(consumed, "consumptionType");
                    snapshot.ConsumedLastUpdatedOn = GetDateTime(consumed, "lastUpdatedOn");
                }

                snapshot.Allocated = GetDecimal(GetProperty(capacity, "allocated") as JObject, "value");
                snapshot.Available = GetDecimal(capacity, "availableQuantity");
                snapshot.Status = GetString(capacity, "status");
            }

            if (payGo != null)
            {
                // Observed on a live tenant: payGo carries an "entitled" object and NO "consumed" one, so
                // this legitimately stays null there. Deliberately not falling back to payGo.entitled -
                // entitled and consumed are different quantities, and reporting one as the other on a spend
                // page would be a straightforward lie.
                snapshot.PayAsYouGoConsumed = GetDecimal(GetProperty(payGo, "consumed") as JObject, "value");
            }

            return snapshot;
        }

        /// <summary>
        /// Parses an environment-management response into an id =&gt; name map. Environments with no id are
        /// skipped, and a duplicate id keeps the first name seen.
        /// </summary>
        public static IReadOnlyDictionary<string, string> ParseEnvironmentNames(JObject response)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (response == null) return map;

            var value = GetProperty(response, "value") as JArray;
            if (value == null) return map;

            foreach (var entry in value)
            {
                var environment = entry as JObject;
                if (environment == null) continue;

                var id = GetString(environment, "id") ?? GetString(environment, "name");
                if (string.IsNullOrWhiteSpace(id)) continue;

                // The display name lives on the properties object in the documented shape, and sometimes at
                // the top level. Neither is guaranteed, and a missing name is not an error.
                var properties = GetProperty(environment, "properties") as JObject;
                var displayName = (properties != null ? GetString(properties, "displayName") : null)
                    ?? GetString(environment, "displayName");

                if (!map.ContainsKey(id))
                {
                    map.Add(id, displayName);
                }
            }

            return map;
        }

        /// <summary>Case-insensitive property read, because the response casing is not ours to rely on.</summary>
        private static JToken GetProperty(JObject o, string name)
        {
            if (o == null) return null;
            var property = o.Property(name, StringComparison.OrdinalIgnoreCase);
            return property?.Value;
        }

        private static string GetString(JObject o, string name)
        {
            var token = GetProperty(o, name);
            if (token == null || token.Type == JTokenType.Null) return null;

            var s = token.Type == JTokenType.String ? token.Value<string>() : token.ToString();
            return string.IsNullOrWhiteSpace(s) ? null : s;
        }

        private static decimal? GetDecimal(JObject o, string name)
        {
            var token = GetProperty(o, name);
            if (token == null || token.Type == JTokenType.Null) return null;

            if (token.Type == JTokenType.Integer || token.Type == JTokenType.Float)
            {
                return token.Value<decimal>();
            }

            // Numbers sometimes arrive quoted. Invariant culture, so a decimal point is never read as a
            // thousands separator on a host with a European locale.
            return decimal.TryParse(token.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : (decimal?)null;
        }

        private static DateTime? GetDateTime(JObject o, string name)
        {
            var token = GetProperty(o, name);
            if (token == null || token.Type == JTokenType.Null) return null;

            if (token.Type == JTokenType.Date)
            {
                return NormaliseToUtc(token.Value<DateTime>());
            }

            var s = token.ToString();
            if (string.IsNullOrWhiteSpace(s)) return null;

            // AdjustToUniversal so an offset-bearing timestamp becomes UTC; AssumeUniversal so one without an
            // offset (which is what "2026-08-23T00:00:00" is) is not reinterpreted through the host's local
            // time zone. Without the latter, the same response would produce a different usage day depending
            // on where the web-job happens to run.
            return DateTime.TryParse(s, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed)
                ? NormaliseToUtc(parsed)
                : (DateTime?)null;
        }

        private static DateTime NormaliseToUtc(DateTime value)
        {
            switch (value.Kind)
            {
                case DateTimeKind.Utc:
                    return value;
                case DateTimeKind.Local:
                    return value.ToUniversalTime();
                default:
                    return DateTime.SpecifyKind(value, DateTimeKind.Utc);
            }
        }
    }
}
