using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace AsteriskZoho
{
    /// <summary>
    /// Zoho DC discovery. The only fixed host is the documented catalog
    /// https://accounts.zoho.com/oauth/serverinfo — never hardcode zohoapis.eu / .in / etc.
    /// Token response api_domain is the base for PhoneBridge and CRM for that customer.
    /// </summary>
    internal static class ZohoOAuthDiscovery
    {
        public const string ServerInfoUrl = "https://accounts.zoho.com/oauth/serverinfo";

        private static readonly SemaphoreSlim Gate = new(1, 1);
        private static IReadOnlyDictionary<string, string>? _locations;
        private static DateTime _fetchedUtc = DateTime.MinValue;
        private static readonly TimeSpan Ttl = TimeSpan.FromHours(12);

        public static async Task<string?> GetAccountsUrlAsync(
            HttpClient http,
            string? location,
            CancellationToken ct = default)
        {
            var loc = string.IsNullOrWhiteSpace(location) ? "us" : location.Trim();
            var map = await GetLocationsAsync(http, ct).ConfigureAwait(false);
            if (map.TryGetValue(loc, out var url) && !string.IsNullOrWhiteSpace(url))
                return url.TrimEnd('/');
            if (map.TryGetValue(loc.ToLowerInvariant(), out url) && !string.IsNullOrWhiteSpace(url))
                return url.TrimEnd('/');
            Log.Logger.Error("[Zoho] serverinfo has no accounts URL for location={Location}", loc);
            return null;
        }

        public static async Task<IReadOnlyDictionary<string, string>> GetLocationsAsync(
            HttpClient http,
            CancellationToken ct = default)
        {
            if (_locations != null && DateTime.UtcNow - _fetchedUtc < Ttl)
                return _locations;

            await Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_locations != null && DateTime.UtcNow - _fetchedUtc < Ttl)
                    return _locations;

                using var resp = await http.GetAsync(ServerInfoUrl, ct).ConfigureAwait(false);
                var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    Log.Logger.Error("[Zoho] serverinfo HTTP {Status}: {Body}", (int)resp.StatusCode, json);
                    return _locations ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                }

                using var doc = JsonDocument.Parse(json);
                var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (doc.RootElement.TryGetProperty("locations", out var locations)
                    && locations.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in locations.EnumerateObject())
                    {
                        var v = p.Value.GetString();
                        if (!string.IsNullOrWhiteSpace(v))
                            map[p.Name] = v.TrimEnd('/');
                    }
                }

                _locations = map;
                _fetchedUtc = DateTime.UtcNow;
                Log.Logger.Information(
                    "[Zoho] serverinfo loaded {Count} locations: {Keys}",
                    map.Count, string.Join(",", map.Keys));
                return map;
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex, "[Zoho] Failed to fetch {Url}", ServerInfoUrl);
                return _locations ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
            finally
            {
                Gate.Release();
            }
        }
    }

    internal static class ZohoApiUrls
    {
        /// <summary>
        /// Token api_domain is e.g. https://www.zohoapis.eu — PhoneBridge v3 lives under it.
        /// If a full .../phonebridge/v3 URL was stored, return it as-is.
        /// </summary>
        public static string? PhoneBridgeV3(string? apiDomain)
        {
            if (string.IsNullOrWhiteSpace(apiDomain))
                return null;
            var d = apiDomain.Trim().TrimEnd('/');
            if (d.Contains("/phonebridge", StringComparison.OrdinalIgnoreCase))
                return d;
            return d + "/phonebridge/v3";
        }

        public static string? CrmV8(string? apiDomain)
        {
            if (string.IsNullOrWhiteSpace(apiDomain))
                return null;
            var d = apiDomain.Trim().TrimEnd('/');
            if (d.Contains("/crm", StringComparison.OrdinalIgnoreCase))
                return d;
            return d + "/crm/v8";
        }

        public static string TokenEndpoint(string accountsUrl)
            => $"{accountsUrl.TrimEnd('/')}/oauth/v2/token";
    }
}
