using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using MySqlConnector;
using Polly;
using Polly.Retry;
using Polly.Timeout;
using Serilog;
using Microsoft.Extensions.Hosting;

namespace AsteriskZoho
{
    // Shared JsonSerializerOptions accessible from anywhere in this file/assembly
    internal static class SharedJsonOptions
    {
        public static readonly JsonSerializerOptions Instance = new() { WriteIndented = true };
    }

    public interface ITokenStore
    {
        Task<TokenResponse?> GetTokensAsync(string? accountCode = null, CancellationToken ct = default);
        Task SaveTokensAsync(TokenResponse tokens, string? accountCode = null, CancellationToken ct = default);
    }

    public interface IZohoCredentialProvider
    {
        Task<(string ClientId, string ClientSecret, string? RedirectUri)> GetCredentialsAsync(string? accountCode = null, CancellationToken ct = default);
    }

    public interface IUserCache
    {
        bool TryGetValue(string extension, out string? user);
        void Add(string extension, string user);
        void Clear();
    }

    public interface IFileSystem
    {
        Task<string> ReadAllTextAsync(string path, CancellationToken ct = default);
        Task WriteAllTextAsync(string path, string content, CancellationToken ct = default);
        bool Exists(string path);
    }

    public interface ISecurityKeyProvider
    {
        Task<string> GetMasterKeyAsync(CancellationToken ct = default);
    }

    /// <summary>
    /// Result of multi-tenant account resolution for a call event.
    /// <see cref="Authoritative"/> means the source is strong enough to safely pick an OAuth token.
    /// </summary>
    public readonly record struct AccountCodeResolution(string? AccountCode, string Source, bool Authoritative);

     public interface IHelpers
     {
         Task SyncZohoUsersAsync(CancellationToken ct = default, string? accountCode = null);
         Task<string?> GetZohoUserForExtensionAsync(string extension, string? accountCode, CancellationToken ct = default);
         Task<string> GetValidAccessTokenAsync(CancellationToken ct = default);
         Task<string> GetValidAccessTokenAsync(string accountCode, CancellationToken ct = default);
         Task<string> ResolvePhoneBridgeV3BaseAsync(string accountCode, CancellationToken ct = default);

         /// <summary>
         /// Resolve which Zoho tenant owns an event, in authority order:
         /// sticky maps → AMI AccountCode → channel peer prefix → zohouser (CTD) → unique extension mapping.
         /// </summary>
         Task<AccountCodeResolution> ResolveAccountCodeAsync(
             string? amiAccountCode = null,
             string? channel = null,
             string? extension = null,
             string? zohoUser = null,
             string? stickyLinkedId = null,
             string? stickyApiCallId = null,
             CancellationToken ct = default);

         /// <summary>Stamp linkedId/apiCallId → accountCode for the rest of the call.</summary>
         void RememberAccountCode(string? accountCode, string? linkedId = null, string? apiCallId = null);

Task<bool> NotifyZohoCallAsync(IDictionary<string, string> fields, CancellationToken ct = default, string relativePath = "callnotify");

         Task<bool> EnableZohoClickToDialAsync(IEnumerable<string>? zohoUsers = null, bool syncFirst = false, string? accountCode = null);
	Task<bool> EnableZohoCallControlAsync(bool syncFirst, CancellationToken ct = default, string? accountCode = null);
        Task<Dictionary<string, string>> TryRegisterClickToDialPlaceholdersAsync(string zohoUser, string clickToDialUri, IEnumerable<string> placeholders, CancellationToken ct = default);
        Task<bool> LogZohoCrmCallAsync(string accountCode, string externalNumber, bool isIncoming, bool isMissed, DateTime startTimeUtc, int durationSeconds, string? voiceUrl = null, string? zohoUserId = null, string? extension = null, CancellationToken ct = default);

        /// <summary>
        /// One CRM Calls row for a single user. Caller and callee each get their own
        /// invocation. Does not share From/To/subject with the other user.
        /// </summary>
        Task CreateCallLogForUserAsync(
            string accountCode,
            string forExtension,
            bool isIncoming,
            string otherExtension,
            DateTime startTimeUtc,
            int durationSeconds,
            string? voiceUrl = null,
            CancellationToken ct = default);

        /// <summary>All account codes with a stored OAuth grant (zoho_credentials.account_code).</summary>
        Task<List<string>> GetKnownAccountCodesAsync(CancellationToken ct = default);
     }

    internal partial class Helpers : IHelpers
    {
        private readonly IConfiguration _configuration;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly IDatabaseAccess _databaseAccess;
        private readonly ITokenStore _tokenStore;
        private readonly IZohoCredentialProvider _credentialProvider;
        private readonly IUserCache _userCache;
        private readonly ISecurityKeyProvider _securityKeyProvider;
        private readonly TimeSpan _diskReadThrottle;
        private readonly int _tokenRefreshBufferSeconds;

        // Async lock for token refresh
        private static readonly SemaphoreSlim _tokenRefreshLock = new(1, 1);
        private static DateTime _lastTokenRefresh = DateTime.MinValue;

        /// <summary>
        /// Per-process resilience for PhoneBridge HTTP: timeout each attempt, retry network/timeout/5xx/429.
        /// Request body is recreated per attempt inside <see cref="SendZohoFormAsync"/>.
        /// </summary>
        private ResiliencePipeline? _zohoHttpPipeline;
        private int _zohoHttpTimeoutSeconds = 15;
        private int _zohoHttpRetryCount = 2;

        // Generated Regex patterns - moved here from amievents. cs so other files can reference it
        [GeneratedRegex(@"^\d{3,4}$", RegexOptions.Compiled)]
        internal static partial Regex InternalExtRegex();

        [GeneratedRegex(@"^\+\d{10,15}$", RegexOptions. Compiled)]
        internal static partial Regex E164Regex();

        [GeneratedRegex(@"^SIP/([A-Za-z]*)(\d{3,4})", RegexOptions.IgnoreCase)]
        private static partial Regex SipPeerPattern();

        [GeneratedRegex(@"^PJSIP/([A-Za-z]*)(\d{3,4})", RegexOptions.IgnoreCase)]
        private static partial Regex PjsipPeerPattern();

        [GeneratedRegex(@"^Local/(\d{3,4})@", RegexOptions.IgnoreCase)]
        private static partial Regex LocalPeerPattern();

        [GeneratedRegex(@"^[^\s@]+@[^\s@]+\.[^\s@]+$", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
        internal static partial Regex EmailRegex();

        [GeneratedRegex(@"^[\d\+\s\-\(\)]+$", RegexOptions.Compiled)]
        internal static partial Regex PhoneNumberRegex();

        [GeneratedRegex(@"^SIP\/([^\/\-\s]+)(?:-.*)?$", RegexOptions.IgnoreCase)]
        private static partial Regex SipExtractPattern();

        [GeneratedRegex(@"^PJSIP\/([^\/\-\s]+)(?:-.*)?$", RegexOptions.IgnoreCase)]
        private static partial Regex PjsipExtractPattern();

        [GeneratedRegex(@"^\d+$")]
        private static partial Regex AllDigitsPattern();

        public Helpers(
            IConfiguration configuration,
            IHttpClientFactory httpClientFactory,
            IDatabaseAccess databaseAccess,
            ITokenStore tokenStore,
            IZohoCredentialProvider credentialProvider,
            IUserCache userCache,
            ISecurityKeyProvider securityKeyProvider)
        {
            _configuration = configuration;
            _httpClientFactory = httpClientFactory;
            _databaseAccess = databaseAccess;
            _tokenStore = tokenStore;
            _credentialProvider = credentialProvider;
            _userCache = userCache;
            _securityKeyProvider = securityKeyProvider;
            _diskReadThrottle = TimeSpan.FromSeconds(configuration.GetValue<int>("Zoho: DiskReadThrottleSeconds", 30));
            _tokenRefreshBufferSeconds = configuration.GetValue<int>("Zoho: TokenRefreshBufferSeconds", 300);
            _zohoHttpTimeoutSeconds = Math.Clamp(configuration.GetValue("Zoho:HttpTimeoutSeconds", 15), 3, 120);
            _zohoHttpRetryCount = Math.Clamp(configuration.GetValue("Zoho:HttpRetryCount", 2), 0, 5);
            _zohoHttpPipeline = BuildZohoHttpPipeline(_zohoHttpTimeoutSeconds, _zohoHttpRetryCount);
        }

        private static ResiliencePipeline BuildZohoHttpPipeline(int timeoutSeconds, int retryCount)
        {
            // Polly v8: the FIRST strategy added is outermost. Add retry first so it
            // wraps the timeout, making each attempt independently time-bounded and
            // letting the retry observe TimeoutRejectedException from the inner timeout.
            var builder = new ResiliencePipelineBuilder();

            if (retryCount > 0)
            {
                builder.AddRetry(new RetryStrategyOptions
                {
                    MaxRetryAttempts = retryCount,
                    Delay = TimeSpan.FromMilliseconds(400),
                    BackoffType = DelayBackoffType.Exponential,
                    UseJitter = true,
                    ShouldHandle = new PredicateBuilder()
                        .Handle<HttpRequestException>()
                        .Handle<TaskCanceledException>()
                        .Handle<TimeoutRejectedException>()
                        .Handle<ZohoTransientHttpException>(),
                    OnRetry = args =>
                    {
                        Log.Logger.Warning(
                            args.Outcome.Exception,
                            "[Zoho] HTTP retry attempt={Attempt} delay={Delay}",
                            args.AttemptNumber + 1,
                            args.RetryDelay);
                        return ValueTask.CompletedTask;
                    }
                });
            }

            builder.AddTimeout(TimeSpan.FromSeconds(timeoutSeconds));

            return builder.Build();
        }

        /// <summary>
        /// application/x-www-form-urlencoded body. '+' must be %2B (E.164) — a raw
        /// '+' is a space and Zoho drops it from the customer number.
        /// </summary>
        private static string EncodeZohoFormBody(IDictionary<string, string> form)
        {
            return string.Join("&", form.Select(kv =>
                $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value ?? "")}"));
        }

        /// <summary>
        /// POST form to Zoho with per-attempt request rebuild, timeout, and transient retries.
        /// Does not retry on 4xx (except 429). Caller still handles INVALID_TOKEN refresh separately.
        /// </summary>
        private async Task<(bool Success, int StatusCode, string Body)> SendZohoFormAsync(
            HttpClient client,
            string uri,
            string accessToken,
            IDictionary<string, string> form,
            CancellationToken ct)
        {
            var pipeline = _zohoHttpPipeline ?? ResiliencePipeline.Empty;
            var formCopy = new Dictionary<string, string>(form, StringComparer.OrdinalIgnoreCase);

            try
            {
                return await pipeline.ExecuteAsync(async token =>
                {
                    // EscapeDataString encodes '+' as %2B. PhoneBridge requires E.164
                    // customer numbers with the plus URL-encoded; a raw '+' in
                    // application/x-www-form-urlencoded is a space, so Zoho would
                    // show 14072526262 with no '+'.
                    var encoded = EncodeZohoFormBody(formCopy);
                    using var content = new StringContent(encoded, Encoding.UTF8);
                    content.Headers.ContentType =
                        new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-www-form-urlencoded");
                    using var req = new HttpRequestMessage(HttpMethod.Post, uri) { Content = content };
                    req.Headers.TryAddWithoutValidation("Authorization", $"Zoho-oauthtoken {accessToken}");

                    using var resp = await client.SendAsync(req, token).ConfigureAwait(false);
                    var body = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                    var code = (int)resp.StatusCode;

                    if (resp.IsSuccessStatusCode)
                        return (true, code, body);

                    // Retry only transient HTTP failures; leave 4xx (and INVALID_TOKEN body) to caller.
                    if (code >= 500 || code == 429)
                        throw new ZohoTransientHttpException(code, body);

                    return (false, code, body);
                }, ct).ConfigureAwait(false);
            }
            catch (TimeoutRejectedException ex)
            {
                Log.Logger.Warning(ex, "[Zoho] HTTP timed out after {Seconds}s uri={Uri}", _zohoHttpTimeoutSeconds, uri);
                return (false, 0, "timeout");
            }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
            {
                Log.Logger.Warning(ex, "[Zoho] HTTP canceled/timed out uri={Uri}", uri);
                return (false, 0, "timeout");
            }
            catch (ZohoTransientHttpException ex)
            {
                Log.Logger.Error("[Zoho] HTTP still failing after retries status={Status} uri={Uri} body={Body}",
                    ex.StatusCode, uri, ex.ResponseBody);
                return (false, ex.StatusCode, ex.ResponseBody);
            }
            catch (HttpRequestException ex)
            {
                Log.Logger.Error(ex, "[Zoho] HTTP request failed uri={Uri}", uri);
                return (false, 0, ex.Message);
            }
        }

        private sealed class ZohoTransientHttpException : Exception
        {
            public int StatusCode { get; }
            public string ResponseBody { get; }

            public ZohoTransientHttpException(int statusCode, string body)
                : base($"Zoho HTTP {statusCode}")
            {
                StatusCode = statusCode;
                ResponseBody = body ?? "";
            }
        }

        internal static string?  GetPeerFromChannel(string?  channel)
        {
            if (string.IsNullOrWhiteSpace(channel)) return null;

            // SIP/EVOLVE101-000000a1 → 101
            var mSip = SipPeerPattern().Match(channel);
            if (mSip.Success) return mSip.Groups[2].Value;

            // PJSIP/user123-000001 → 123
            var mPjsip = PjsipPeerPattern().Match(channel);
            if (mPjsip.Success) return mPjsip.Groups[2].Value;

            // Local/101@context-000001;1 → 101
            var mLocal = LocalPeerPattern().Match(channel);
            if (mLocal.Success) return mLocal.Groups[1].Value;

            return null;
        }


public async Task<bool> EnableZohoCallControlAsync(bool syncFirst, CancellationToken ct = default, string? accountCode = null)
{
    try
    {
        if (syncFirst)
        {
            await SyncZohoUsersAsync(ct, accountCode);
        }

        // No explicit account: fan out per known account instead of authenticating every
        // user across every account with a single "whichever grant is freshest" token —
        // same class of bug fixed in EnableZohoClickToDialAsync/SyncZohoUsersAsync.
        if (accountCode == null)
        {
            return await FanOutPerAccountCodeAsync("EnableZohoCallControlAsync",
                ac => EnableZohoCallControlAsync(syncFirst: false, ct, accountCode: ac));
        }

        var token = await GetValidAccessTokenAsync(accountCode, ct);
        var client = _httpClientFactory.CreateClient("Zoho");
        var baseUriRaw = _configuration["Zoho:CallControlBase"]
            ?? throw new InvalidOperationException("Missing Zoho:CallControlBase in config");
        // Ensure trailing slash so hangup/mute/... append cleanly.
        var baseUri = baseUriRaw.EndsWith('/') ? baseUriRaw : baseUriRaw + "/";

        var apiDomain = await ResolvePhoneBridgeV3BaseAsync(accountCode, ct).ConfigureAwait(false);
        var callControlUrl = $"{apiDomain.TrimEnd('/')}/callcontrol";

        // Full URI set per https://www.zoho.com/phonebridge/developer/v3/call-control.html
        // (answeruri was missing — Zoho lists it first; without a complete set some UIs hide controls.)
        var controlUris = new Dictionary<string, string>
        {
            ["answeruri"] = $"{baseUri}answer",
            ["hungupuri"] = $"{baseUri}hangup",
            ["muteuri"] = $"{baseUri}mute",
            ["unmuteuri"] = $"{baseUri}unmute",
            ["holduri"] = $"{baseUri}hold",
            ["unholduri"] = $"{baseUri}unhold",
            ["keypressuri"] = $"{baseUri}keypress",
        };

        bool allSuccess = true;

        // Org-level enable (matches Zoho sample: URIs without requiring zohouser first).
        try
        {
            Log.Logger.Information(
                "[Zoho] Posting org-level CallControl enable for accountCode={AccountCode} answeruri={Answer} hungupuri={Hangup}",
                accountCode, controlUris["answeruri"], controlUris["hungupuri"]);

            var (orgOk, orgStatus, orgBody) = await SendZohoFormAsync(client, callControlUrl, token, controlUris, ct);
            if (!orgOk)
            {
                allSuccess = false;
                Log.Logger.Error(
                    "[Zoho] Org-level CallControl enable failed (accountCode={AccountCode}): {Status} {Body}",
                    accountCode, orgStatus, orgBody);
            }
            else
            {
                Log.Logger.Information(
                    "[Zoho] Org-level CallControl enable OK (accountCode={AccountCode}): {Body}",
                    accountCode, orgBody);
            }
        }
        catch (Exception orgEx)
        {
            allSuccess = false;
            Log.Logger.Error(orgEx, "[Zoho] Org-level CallControl enable threw (accountCode={AccountCode})", accountCode);
        }

        var users = await GetAllZohoUsersAsync(accountCode, ct);
        var masterKey = await _securityKeyProvider.GetMasterKeyAsync(ct);

        Log.Logger.Information(
            "[Zoho] Enabling CallControl for {Count} user(s) (accountCode={AccountCode})",
            users.Count, accountCode);

        foreach (var user in users)
        {
            try
            {
                var perUserKey = ClickToDialKeyHelper.GenerateUserKey(masterKey, user);
                var authorizationParamJson = System.Text.Json.JsonSerializer.Serialize(
                    new { name = "key", value = perUserKey });

                var formData = new Dictionary<string, string>(controlUris)
                {
                    ["zohouser"] = user,
                    // Same auth style as click-to-dial so Zoho can attach key on control webhooks.
                    ["authorizationparam"] = authorizationParamJson,
                };

                await LogMaskedZohoFormAsync(formData, perUserKey, "[Zoho] CallControl", ct).ConfigureAwait(false);

                var (ok, status, body) = await SendZohoFormAsync(client, callControlUrl, token, formData, ct);
                var bodyMasked = MaskContainingSecret(body, perUserKey);

                if (!ok)
                {
                    allSuccess = false;
                    Log.Logger.Error(
                        "[Zoho] Failed enabling call control for user {User} (accountCode={AccountCode}): {Status} {Body}",
                        user, accountCode, status, bodyMasked);
                }
                else
                {
                    Log.Logger.Information(
                        "[Zoho] Enabled call control for user {User} (accountCode={AccountCode}): {Body}",
                        user, accountCode, bodyMasked);
                }
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex, "[Zoho] Exception enabling call control for user {User} (accountCode={AccountCode})", user, accountCode);
                allSuccess = false;
            }
        }

        return allSuccess;
    }
    catch (Exception ex)
    {
        Log.Logger.Error(ex, "[Zoho] Error in EnableZohoCallControlAsync");
        return false;
    }
}


        // Implementation: TryRegisterClickToDialPlaceholdersAsync
        public async Task<Dictionary<string, string>> TryRegisterClickToDialPlaceholdersAsync(
            string zohoUser,
            string clickToDialUri,
            IEnumerable<string> placeholders,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(zohoUser)) throw new ArgumentNullException(nameof(zohoUser));
            if (string.IsNullOrWhiteSpace(clickToDialUri)) throw new ArgumentNullException(nameof(clickToDialUri));
            if (placeholders == null) throw new ArgumentNullException(nameof(placeholders));

            var results = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // Obtain masterKey and access token scoped to the tenant that owns this zohouser.
            var masterKey = await _securityKeyProvider.GetMasterKeyAsync(ct);
            var userAc = await ResolveAccountCodeAsync(zohoUser: zohoUser, ct: ct);
            if (string.IsNullOrWhiteSpace(userAc.AccountCode) || !userAc.Authoritative)
            {
                throw new InvalidOperationException(
                    $"Cannot register click-to-dial placeholders: no authoritative accountCode for zohouser={zohoUser} (source={userAc.Source}).");
            }
            var token = await GetValidAccessTokenAsync(userAc.AccountCode, ct);
            var client = _httpClientFactory.CreateClient("Zoho");
            var apiDomain = await ResolvePhoneBridgeV3BaseAsync(userAc.AccountCode, ct).ConfigureAwait(false);
            var baseUrl = $"{apiDomain.TrimEnd('/')}/clicktodial";

            foreach (var placeholderRaw in placeholders)
            {
                var placeholder = (placeholderRaw ?? "").Trim();
                if (string.IsNullOrEmpty(placeholder)) continue;

                try
                {
                    // Generate per-user key for this zohoUser
                    var perUserKey = ClickToDialKeyHelper.GenerateUserKey(masterKey, zohoUser);

                    // Build payloads
                    var authorizationParamJson = JsonSerializer.Serialize(new { name = "key", value = perUserKey });
                    var clickToDialParamJson = JsonSerializer.Serialize(new[] { new { name = "zohouser", value = placeholder } });

                    var formData = new Dictionary<string, string>
                    {
                        ["clicktodialuri"] = clickToDialUri,
                        ["zohouser"] = zohoUser,
                        ["authorizationparam"] = authorizationParamJson,
                        ["clicktodialparam"] = clickToDialParamJson,
                    };

                    Log.Logger.Information("[Zoho:Tester] Trying placeholder '{Placeholder}' for user {ZohoUser} with clicktodialuri={Uri}", placeholder, zohoUser, clickToDialUri);
                    await LogMaskedZohoFormAsync(formData, perUserKey, "[Zoho:Tester]", ct).ConfigureAwait(false);

                    Log.Logger.Information("[Zoho:Tester] Sending registration for placeholder '{Placeholder}'...", placeholder);
                    var (ok, status, body) = await SendZohoFormAsync(client, baseUrl, token, formData, ct);
                    var bodyMasked = MaskContainingSecret(body, perUserKey);

                    if (!ok)
                    {
                        Log.Logger.Warning("[Zoho:Tester] Registration failed for placeholder '{Placeholder}' user {ZohoUser}: {Status} {Body}", placeholder, zohoUser, status, bodyMasked);
                        results[placeholder] = $"ERROR {status}: {bodyMasked}";
                    }
                    else
                    {
                        Log.Logger.Information("[Zoho:Tester] Registration succeeded for placeholder '{Placeholder}' user {ZohoUser}: {Body}", placeholder, zohoUser, bodyMasked);
                        results[placeholder] = $"OK: {bodyMasked}";
                    }
                }
                catch (Exception ex)
                {
                    Log.Logger.Error(ex, "[Zoho:Tester] Exception while trying placeholder '{Placeholder}' for user {ZohoUser}", placeholder, zohoUser);
                    results[placeholder] = $"EXCEPTION: {ex.Message}";
                }
            }

            return results;
        }







// Replace NormalizeExtensionAsync in helpers.cs with this improved implementation
internal static async Task<string?> NormalizeExtensionAsync(IDatabaseAccess databaseAccess, string? rawExtension, CancellationToken ct = default)
{
    if (string.IsNullOrWhiteSpace(rawExtension) || string.Equals(rawExtension, "<unknown>", StringComparison.OrdinalIgnoreCase))
    {
        Log.Logger.Warning("[Zoho] Skipping normalization: Empty or unknown extension {Raw}", rawExtension ?? "null");
        return null;
    }

    rawExtension = rawExtension.Trim();

    // If it's already a short internal extension (e.g., "101" or "1001")
    if (InternalExtRegex().IsMatch(rawExtension))
    {
        // Log.Logger.Debug("[Zoho] Normalized {Raw} to {Extension} (already valid)", rawExtension, rawExtension);
        return rawExtension;
    }

    // If it's a long numeric string (phone number, unique id, etc.),
    // try to match trailing extension candidates (4 then 3 digits) and verify they exist in zoho_users.
    if (rawExtension.All(char.IsDigit) && rawExtension.Length > 4)
    {
        var candidateLengths = new[] { 4, 3 };
        foreach (var len in candidateLengths)
        {
            if (rawExtension.Length >= len)
            {
                var cand = rawExtension.Substring(rawExtension.Length - len);
                if (InternalExtRegex().IsMatch(cand))
                {
                    try
                    {
                        const string sqlCheck = "SELECT 1 FROM zoho_users WHERE extension = @ext LIMIT 1;";
                        var scalar = await databaseAccess.ExecuteScalarAsync(sqlCheck, cmd => cmd.Parameters.AddWithValue("@ext", cand));
                        if (scalar != null)
                        {
                            Log.Logger.Debug("[Zoho] Normalized {Raw} to {Extension} by trailing-digit match", rawExtension, cand);
                            return cand;
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Logger.Debug(ex, "[Zoho] Trailing-digit existence check failed for candidate {Cand} from raw {Raw}", cand, rawExtension);
                    }
                }
            }
        }
    }

    // Handle SIP format and plain prefix formats (e.g., "SIP/EVOLVE101-0000002b" or "EVOLVE101")
    string prefix;
    var sipMatch = SipExtractPattern().Match(rawExtension);
    if (sipMatch.Success)
    {
        prefix = sipMatch.Groups[1].Value; // e.g., "EVOLVE101" or "101"
    }
    else
    {
        // If the value looks like "PJSIP/..." try that as well
        var pjsipMatch = PjsipExtractPattern().Match(rawExtension);
        if (pjsipMatch.Success)
        {
            prefix = pjsipMatch.Groups[1].Value;
        }
        else
        {
            // Accept raw prefix as-is (covers cases like "EVOLVE101")
            prefix = rawExtension;
            Log.Logger.Debug("[Zoho] Treating raw value as prefix for normalization: {Raw} -> {Prefix}", rawExtension, prefix);
        }
    }

    // If prefix is a valid short extension (e.g., "101")
    if (InternalExtRegex().IsMatch(prefix))
    {
        Log.Logger.Debug("[Zoho] Normalized {Raw} to {Extension}", rawExtension, prefix);
        return prefix;
    }

    // Try to find a matching accountcode (best match: longest accountcode that is a prefix of prefix)
    const string sqlBestMatch = @"
        SELECT accountcode
        FROM zoho_users
        WHERE accountcode IS NOT NULL
          AND @prefix LIKE CONCAT(accountcode, '%')
        ORDER BY CHAR_LENGTH(accountcode) DESC
        LIMIT 1;
    ";

    try
    {
        var readerResult = await databaseAccess.ExecuteReaderAsync(sqlBestMatch, cmd =>
        {
            cmd.Parameters.AddWithValue("@prefix", prefix);
        });
        await using var conn = readerResult.Conn;
        await using var reader = readerResult.Reader;
        if (await reader.ReadAsync(ct))
        {
            var accountCode = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
            if (!string.IsNullOrEmpty(accountCode) && prefix.StartsWith(accountCode, StringComparison.OrdinalIgnoreCase))
            {
                var normalizedExtension = prefix.Substring(accountCode.Length);
                if (InternalExtRegex().IsMatch(normalizedExtension))
                {
                    Log.Logger.Debug("[Zoho] Normalized {Raw} to {Extension} using accountcode {AccountCode}", rawExtension, normalizedExtension, accountCode);
                    return normalizedExtension;
                }
            }
        }
    }
    catch (DatabaseAccessException dbEx)
    {
        // If targeted lookup isn't possible, fall back to scanning accountcodes
        Log.Logger.Warning(dbEx, "[Zoho] Best-match accountcode lookup failed; falling back to full scan. ErrorCode={Code}", dbEx.ErrorCode);
        try
        {
            const string fallbackSql = "SELECT accountcode FROM zoho_users WHERE accountcode IS NOT NULL;";
            var readerResult = await databaseAccess.ExecuteReaderAsync(fallbackSql, null);
            await using var conn2 = readerResult.Conn;
            await using var rdr = readerResult.Reader;
            while (await rdr.ReadAsync(ct))
            {
                if (rdr.IsDBNull(0)) continue;
                var accountCode = rdr.GetString(0);
                if (string.IsNullOrEmpty(accountCode)) continue;
                if (prefix.StartsWith(accountCode, StringComparison.OrdinalIgnoreCase))
                {
                    var normalizedExtension = prefix.Substring(accountCode.Length);
                    if (InternalExtRegex().IsMatch(normalizedExtension))
                    {
                        Log.Logger.Debug("[Zoho] Normalized {Raw} to {Extension} using accountcode {AccountCode}", rawExtension, normalizedExtension, accountCode);
                        return normalizedExtension;
                    }
                }
            }
        }
        catch (Exception inner)
        {
            Log.Logger.Error(inner, "[Zoho] Fallback accountcode scan failed.");
        }
    }
    catch (Exception ex)
    {
        Log.Logger.Error(ex, "[Zoho] Accountcode lookup failed during NormalizeExtensionAsync.");
    }

    Log.Logger.Debug("[Zoho] Invalid extension after normalization: {Raw} -> {Prefix}", rawExtension, prefix);
    return null;
}















        // Normalize numbers: keep digits, preserve '+'
        internal static string NormalizeNumber(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return string.Empty;

            var s = raw.Trim();
            if (string.Equals(s, "<unknown>", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s, "unknown", StringComparison.OrdinalIgnoreCase))
                return string.Empty;

            bool hadPlus = false;
            var sb = new StringBuilder(s.Length);

            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if (i == 0 && ch == '+')
                {
                    hadPlus = true;
                    continue;
                }
                if (ch >= '0' && ch <= '9')
                    sb.Append(ch);
            }

            if (sb.Length == 0)
                return string.Empty;

            if (hadPlus)
                return "+" + sb.ToString();

            if (sb.Length == 10)
                return "+1" + sb.ToString();
            if (sb.Length == 11 && sb[0] == '1')
                return "+1" + sb.ToString(1, 10);
            if (sb.Length >= 11)
                return "+" + sb.ToString();

            return sb.ToString();
        }


// Replacement SyncZohoUsersAsync method
public async Task SyncZohoUsersAsync(CancellationToken ct = default, string? accountCode = null)
{
    // No explicit account: this used to fetch phonebridge/v3/users with a single token
    // resolved by "whichever grant was refreshed most recently" — silently syncing the
    // wrong account's user list the moment two accounts are active. Fan out per-account.
    if (accountCode == null)
    {
        var accountCodes = await GetKnownAccountCodesAsync();
        if (accountCodes.Count == 0)
        {
            Log.Logger.Warning("[Zoho] SyncZohoUsersAsync: no known account codes in zoho_credentials.");
            return;
        }

        foreach (var ac in accountCodes)
        {
            await SyncZohoUsersAsync(ct, ac);
        }
        return;
    }

    var apiDomain = await ResolvePhoneBridgeV3BaseAsync(accountCode, ct).ConfigureAwait(false);
    // Ensure correct /users URL regardless of trailing slash
    var baseUrl = $"{apiDomain.TrimEnd('/')}/users";

    try
    {
        Log.Logger.Information("[Zoho] SyncZohoUsersAsync starting for accountCode={AccountCode}", accountCode);

        var token = await GetValidAccessTokenAsync(accountCode, ct);
        var client = _httpClientFactory.CreateClient("Zoho");
        var allUsers = 0;
        var page = 1;
        const int perPage = 200;
        // Track every zohouser returned so we can deactivate stale rows for this tenant.
        // Only applied after a complete, successful pagination (no mid-sync API failure).
        var syncedUserIds = new HashSet<string>(StringComparer.Ordinal);
        var syncCompletedCleanly = false;

        while (true)
        {
            var url = $"{baseUrl}?page={page}&per_page={perPage}";
            Log.Logger.Debug("[Zoho] Fetching users page {Page} for accountCode={AccountCode} from {Url}", page, accountCode, url);

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Authorization", $"Zoho-oauthtoken {token}");

            var resp = await client.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);

            Log.Logger.Information("[Zoho] Response for page {Page} (accountCode={AccountCode}): {StatusCode} {Body}",
                page, accountCode, (int)resp.StatusCode, body);

            if (!resp.IsSuccessStatusCode)
            {
                // PBX_NOT_REGISTERED is per Zoho org/OAuth grant — call out the account so multi-tenant
                // logs are not misread as "Evolve Telecom is broken" when only one account is unintegrated.
                if (body.Contains("PBX_NOT_REGISTERED", StringComparison.OrdinalIgnoreCase) ||
                    body.Contains("PROVIDER_NOT_REGISTERED", StringComparison.OrdinalIgnoreCase))
                {
                    Log.Logger.Error(
                        "[Zoho] Users fetch failed for accountCode={AccountCode} page {Page}: PhoneBridge not integrated for this org ({Status} {Body}). Re-authorize that account and/or call GET /integrate?accountCode={AccountCode}.",
                        accountCode, page, (int)resp.StatusCode, body);
                }
                else
                {
                    Log.Logger.Error(
                        "[Zoho] Users fetch failed for accountCode={AccountCode} page {Page}: {Status} {Body}",
                        accountCode, page, (int)resp.StatusCode, body);
                }
                break;
            }

            try
            {
                using var json = JsonDocument.Parse(body);

                if (json.RootElement.TryGetProperty("code", out var code) && json.RootElement.TryGetProperty("message", out var message))
                {
                    Log.Logger.Error(
                        "[Zoho] API error for accountCode={AccountCode} page {Page}: {Code} - {Message}",
                        accountCode, page, code.GetString(), message.GetString());
                    break;
                }

                JsonElement users;
                if (json.RootElement.TryGetProperty("users", out users) ||
                    (json.RootElement.TryGetProperty("data", out var data) && data.TryGetProperty("users", out users)))
                {
                    if (users.ValueKind != JsonValueKind.Array)
                    {
                        Log.Logger.Warning("[Zoho] 'users' property is not an array for accountCode={AccountCode} page {Page}", accountCode, page);
                        break;
                    }

                    if (users.GetArrayLength() == 0)
                    {
                        Log.Logger.Information("[Zoho] No more users to fetch for accountCode={AccountCode} page {Page}", accountCode, page);
                        // Empty page after successful HTTP is a normal end-of-list signal.
                        syncCompletedCleanly = true;
                        break;
                    }

                    var userBatch = new List<(string Id, string Email, string FullName, string Extension, string AccountCode)>();

                    foreach (var user in users.EnumerateArray())
                    {
                        string zohoUserId = user.TryGetProperty("zohouser", out var z) ? z.GetString() ?? "" : "";
                        string email = user.TryGetProperty("email", out var e) ? e.GetString() ?? "" : "";
                        string fullName = user.TryGetProperty("username", out var u) ? u.GetString() ?? "" : "";

                        if (string.IsNullOrWhiteSpace(zohoUserId) || string.IsNullOrWhiteSpace(email))
                        {
                            Log.Logger.Warning(
                                "[Zoho] Skipping user with missing zohouser or email on accountCode={AccountCode} page {Page}",
                                accountCode, page);
                            continue;
                        }

                        // Zoho's Phonebridge users API does not return extension/accountcode fields
                        // (confirmed via logged responses — only zohouser/email/username come back),
                        // so the extension mapping is sourced entirely from zoho_user_extensions.
                        string extension = "";

                        try
                        {
                            const string sqlExt = "SELECT extension FROM zoho.zoho_user_extensions WHERE zoho_user_email = @email LIMIT 1;";
                            var readerResult = await _databaseAccess.ExecuteReaderAsync(sqlExt, cmd =>
                            {
                                cmd.Parameters.AddWithValue("@email", email);
                            });

                            await using var connExt = readerResult.Conn;
                            await using var rdrExt = readerResult.Reader;
                            if (await rdrExt.ReadAsync(ct) && !rdrExt.IsDBNull(0))
                            {
                                extension = rdrExt.GetString(0).Trim();
                                Log.Logger.Debug("[Zoho] Looked up zoho_user_extensions for {Email}: extension={Ext}", email, extension);
                            }
                        }
                        catch (DatabaseAccessException dbEx) when (dbEx.ErrorCode == 1146)
                        {
                            Log.Logger.Warning(dbEx, "[Zoho] zoho_user_extensions table missing; skipping lookup for {Email}", email);
                        }
                        catch (Exception ex)
                        {
                            Log.Logger.Debug(ex, "[Zoho] zoho_user_extensions lookup failed for {Email}", email);
                        }

                        // We know for certain which account this token belongs to.
                        string userAccountCode = accountCode;

                        if (string.IsNullOrEmpty(extension))
                        {
                            // Still persist the PhoneBridge user so Click-to-Dial / call-control
                            // enable can run after re-auth. Dial originate needs a later mapping.
                            Log.Logger.Warning(
                                "[Zoho] No extension mapping in zoho_user_extensions for user {ZohoUser} email={Email} (accountCode={AccountCode}); saving with empty extension",
                                zohoUserId, email, accountCode);
                        }

                        userBatch.Add((zohoUserId, email, fullName, extension, userAccountCode));
                        syncedUserIds.Add(zohoUserId);
                    }

                    if (userBatch.Count > 0)
                    {
                        var sb = new StringBuilder();
                        sb.AppendLine("INSERT INTO zoho_users (zoho_user, email, full_name, active, extension, accountcode) VALUES");

                        for (int i = 0; i < userBatch.Count; i++)
                        {
                            sb.Append($"(@id{i}, @em{i}, @fn{i}, 1, @ext{i}, @ac{i})");
                            if (i < userBatch.Count - 1)
                                sb.AppendLine(",");
                        }

                        // Use COALESCE(NULLIF(TRIM(VALUES(...)),''), column) to avoid overwriting existing DB values with empty/whitespace strings or NULLs.
                        sb.AppendLine(" ON DUPLICATE KEY UPDATE " +
                                      " email = VALUES(email), " +
                                      " full_name = VALUES(full_name), " +
                                      " active = 1, " +
                                      " extension = COALESCE(NULLIF(TRIM(VALUES(extension)),''), extension), " +
                                      " accountcode = COALESCE(NULLIF(TRIM(VALUES(accountcode)),''), accountcode), " +
                                      " last_synced = CURRENT_TIMESTAMP;");

                        try
                        {
                            var (conn, tx) = await _databaseAccess.BeginTransactionAsync();
                            try
                            {
                                await using var cmd = conn.CreateCommand();
                                cmd.Transaction = tx;
                                cmd.CommandText = sb.ToString();

                                for (int i = 0; i < userBatch.Count; i++)
                                {
                                    cmd.Parameters.AddWithValue($"@id{i}", userBatch[i].Id);
                                    cmd.Parameters.AddWithValue($"@em{i}", userBatch[i].Email);
                                    cmd.Parameters.AddWithValue($"@fn{i}", userBatch[i].FullName ?? "");
                                    // extension is NOT NULL in schema — use empty string, never NULL.
                                    // ON DUPLICATE KEY keeps prior non-empty extension via COALESCE above.
                                    cmd.Parameters.AddWithValue($"@ext{i}", userBatch[i].Extension ?? "");
                                    cmd.Parameters.AddWithValue($"@ac{i}", string.IsNullOrWhiteSpace(userBatch[i].AccountCode) ? (object)DBNull.Value : userBatch[i].AccountCode);
                                }

                                await cmd.ExecuteNonQueryAsync(ct);
                                await tx.CommitAsync(ct);

                                allUsers += userBatch.Count;
                                Log.Logger.Information(
                                    "[Zoho] Inserted/updated {BatchCount} users from page {Page} for accountCode={AccountCode} (total so far: {Total})",
                                    userBatch.Count, page, accountCode, allUsers);
                            }
                            catch (Exception innerEx)
                            {
                                await tx.RollbackAsync(ct);
                                Log.Logger.Error(innerEx, "[MySQL] Transaction rolled back for accountCode={AccountCode} page {Page}", accountCode, page);
                                throw;
                            }
                            finally
                            {
                                await conn.DisposeAsync();
                            }
                        }
                        catch (DatabaseAccessException dbEx) when (dbEx.ErrorCode == 1146)
                        {
                            Log.Logger.Error(dbEx, "[MySQL] Missing table `zoho_users`.");
                            throw;
                        }
                    }
                    else
                    {
                        Log.Logger.Information("[Zoho] No users found on accountCode={AccountCode} page {Page}", accountCode, page);
                    }

                    bool hasMoreRecords = false;
                    if (json.RootElement.TryGetProperty("info", out var info) &&
                        info.TryGetProperty("more_records", out var moreRecords) &&
                        moreRecords.ValueKind == JsonValueKind.True)
                    {
                        hasMoreRecords = true;
                    }

                    if (!hasMoreRecords)
                    {
                        Log.Logger.Information("[Zoho] No more records to fetch for accountCode={AccountCode} page {Page}", accountCode, page);
                        syncCompletedCleanly = true;
                        break;
                    }

                    page++;
                }
                else
                {
                    Log.Logger.Warning("[Zoho] No 'users' array found in response for accountCode={AccountCode} page {Page}", accountCode, page);
                    break;
                }
            }
            catch (JsonException ex)
            {
                Log.Logger.Error(ex, "[Zoho] Failed to parse JSON response for accountCode={AccountCode} page {Page}: {Body}",
                    accountCode, page, body);
                break;
            }
        }

        Log.Logger.Information(
            "[Zoho] Sync completed for accountCode={AccountCode}: {TotalUsers} users across {Pages} pages (clean={Clean}).",
            accountCode, allUsers, page, syncCompletedCleanly);

        // Deactivate rows for this tenant that PhoneBridge no longer returns.
        // Without this, re-auth against a different org leaves stale zohouser IDs mapped to
        // extensions and callnotify fails with INVALID ZOHO USER.
        if (syncCompletedCleanly && syncedUserIds.Count > 0)
        {
            try
            {
                const string sqlDeactivate = @"
UPDATE zoho_users
SET active = 0, last_synced = CURRENT_TIMESTAMP
WHERE accountcode = @ac
  AND active = 1
  AND zoho_user IS NOT NULL
  AND zoho_user <> ''
  AND zoho_user NOT IN ({0});";

                // Parameterize each id (avoid string concat of user-controlled values into SQL).
                var idParams = new List<string>();
                for (int i = 0; i < syncedUserIds.Count; i++)
                    idParams.Add($"@sid{i}");

                var deactivateSql = string.Format(sqlDeactivate, string.Join(",", idParams));
                var deactivated = await _databaseAccess.ExecuteAsync(deactivateSql, cmd =>
                {
                    cmd.Parameters.AddWithValue("@ac", accountCode);
                    int i = 0;
                    foreach (var id in syncedUserIds)
                        cmd.Parameters.AddWithValue($"@sid{i++}", id);
                });

                if (deactivated > 0)
                {
                    Log.Logger.Warning(
                        "[Zoho] Deactivated {Count} stale zoho_users for accountCode={AccountCode} (not present in PhoneBridge user list). Re-map extensions if needed.",
                        deactivated, accountCode);
                }
            }
            catch (Exception deEx)
            {
                Log.Logger.Error(deEx, "[Zoho] Failed to deactivate stale users for accountCode={AccountCode}", accountCode);
            }
        }
        else if (syncCompletedCleanly && syncedUserIds.Count == 0)
        {
            Log.Logger.Warning(
                "[Zoho] Sync for accountCode={AccountCode} returned zero users — leaving existing zoho_users rows unchanged (refusing mass-deactivate).",
                accountCode);
        }

        _userCache.Clear();
        const string sqlAll = "SELECT extension, zoho_user FROM zoho_users WHERE active = 1 AND extension IS NOT NULL AND extension <> '';";
        var result = await _databaseAccess.ExecuteReaderAsync(sqlAll, null);
        await using var conn2 = result.Conn;
        await using var reader = result.Reader;
        while (await reader.ReadAsync(ct))
        {
            var ext = reader.GetString(0);
            var zohoUser = reader.GetString(1);
            // Last write wins if the same extension is mapped under multiple tenants.
            _userCache.Add(ext, zohoUser);
        }
    }
    catch (Exception ex)
    {
        Log.Logger.Error(ex, "[Zoho] SyncZohoUsersAsync failed for accountCode={AccountCode}.", accountCode);
    }
}



        public async Task<string?> GetZohoUserForExtensionAsync(string extension, string? accountCode, CancellationToken ct = default)
        {
            Log.Logger.Debug("[Zoho] Looking up Zoho user for extension {Ext} (accountCode={AccountCode})",
                extension, accountCode ?? "(any)");
            string? normalizedExtension = await NormalizeExtensionAsync(_databaseAccess, extension, ct);
            if (string.IsNullOrEmpty(normalizedExtension))
            {
                Log.Logger.Warning("[Zoho] Invalid extension for lookup: {Ext}", extension);
                return null;
            }

            var cacheKey = string.IsNullOrWhiteSpace(accountCode)
                ? normalizedExtension
                : $"{accountCode.Trim()}:{normalizedExtension}";

            if (_userCache.TryGetValue(cacheKey, out var cachedUser))
            {
                Log.Logger.Debug("[Zoho] Cache hit for {CacheKey} -> {User}", cacheKey, cachedUser);
                return cachedUser;
            }

            // Prefer active mappings scoped to tenant when known (avoids cross-tenant extension collisions).
            async Task<string?> LookupAsync()
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(accountCode))
                    {
                        const string sqlScoped =
                            "SELECT zoho_user FROM zoho_users WHERE extension = @ext AND accountcode = @ac AND active = 1 LIMIT 1;";
                        var scoped = await _databaseAccess.ExecuteScalarAsync(sqlScoped, cmd =>
                        {
                            cmd.Parameters.AddWithValue("@ext", normalizedExtension);
                            cmd.Parameters.AddWithValue("@ac", accountCode.Trim());
                        });
                        return scoped as string;
                    }

                    const string sqlAny =
                        "SELECT zoho_user FROM zoho_users WHERE extension = @ext AND active = 1 LIMIT 1;";
                    var any = await _databaseAccess.ExecuteScalarAsync(
                        sqlAny,
                        cmd => cmd.Parameters.AddWithValue("@ext", normalizedExtension));
                    return any as string;
                }
                catch (DatabaseAccessException dbEx) when (dbEx.ErrorCode == 1146)
                {
                    Log.Logger.Error(dbEx, "[MySQL] Missing table `zoho_users`.");
                    throw;
                }
            }

            var user = await LookupAsync();
            if (!string.IsNullOrWhiteSpace(user))
            {
                Log.Logger.Information("[Zoho] DB lookup success for {CacheKey} -> {User}", cacheKey, user);
                _userCache.Add(cacheKey, user);
                return user;
            }

            Log.Logger.Warning("[Zoho] No Zoho user found for extension {Ext} accountCode={AccountCode} in DB. Attempting sync...",
                normalizedExtension, accountCode ?? "(any)");
            try
            {
                await SyncZohoUsersAsync(ct, accountCode);
                user = await LookupAsync();
                if (!string.IsNullOrWhiteSpace(user))
                {
                    Log.Logger.Information("[Zoho] DB lookup success after sync for {CacheKey} -> {User}", cacheKey, user);
                    _userCache.Add(cacheKey, user);
                    return user;
                }
            }
            catch (DatabaseAccessException dbEx) when (dbEx.ErrorCode == 1146)
            {
                Log.Logger.Error(dbEx, "[MySQL] Missing table `zoho_users` during sync.");
                return null;
            }

            Log.Logger.Warning("[Zoho] No Zoho user found for extension {Ext} accountCode={AccountCode} after sync attempt",
                normalizedExtension, accountCode ?? "(any)");
            return null;
        }

        public void RememberAccountCode(string? accountCode, string? linkedId = null, string? apiCallId = null)
        {
            if (string.IsNullOrWhiteSpace(accountCode))
                return;

            var ac = accountCode.Trim();
            if (!string.IsNullOrWhiteSpace(linkedId))
                Program.LinkedIdToAccountCode[linkedId.Trim()] = ac;
            if (!string.IsNullOrWhiteSpace(apiCallId))
                Program.ApiCallIdToAccountCode[apiCallId.Trim()] = ac;
        }

        public async Task<AccountCodeResolution> ResolveAccountCodeAsync(
            string? amiAccountCode = null,
            string? channel = null,
            string? extension = null,
            string? zohoUser = null,
            string? stickyLinkedId = null,
            string? stickyApiCallId = null,
            CancellationToken ct = default)
        {
            // 0) Sticky maps — once stamped for a call, always reuse (prevents mid-call tenant flip).
            if (!string.IsNullOrWhiteSpace(stickyLinkedId) &&
                Program.LinkedIdToAccountCode.TryGetValue(stickyLinkedId.Trim(), out var stickyByLink) &&
                !string.IsNullOrWhiteSpace(stickyByLink))
            {
                Log.Logger.Debug("[Zoho] AccountCode from sticky linkedId {LinkedId} -> {AccountCode}",
                    stickyLinkedId, stickyByLink);
                return new AccountCodeResolution(stickyByLink.Trim(), "sticky-linkedid", Authoritative: true);
            }

            if (!string.IsNullOrWhiteSpace(stickyApiCallId) &&
                Program.ApiCallIdToAccountCode.TryGetValue(stickyApiCallId.Trim(), out var stickyByApi) &&
                !string.IsNullOrWhiteSpace(stickyByApi))
            {
                Log.Logger.Debug("[Zoho] AccountCode from sticky apiCallId {ApiCallId} -> {AccountCode}",
                    stickyApiCallId, stickyByApi);
                return new AccountCodeResolution(stickyByApi.Trim(), "sticky-apicallid", Authoritative: true);
            }

            // 1) AMI UserEvent AccountCode (dialplan CUSTOMERSNAME / CHANNEL accountcode) — highest authority.
            if (!string.IsNullOrWhiteSpace(amiAccountCode))
            {
                // Guard against Sufficit multi-key merge: "EVOLVE\nEVOLVE"
                var ami = UserEventMapper.Scalar(amiAccountCode) ?? amiAccountCode.Trim();
                var canonical = await CanonicalizeKnownAccountCodeAsync(ami, ct);
                var resolved = canonical ?? ami;
                Log.Logger.Debug("[Zoho] AccountCode from AMI UserEvent -> {AccountCode} (source=ami, known={Known})",
                    resolved, canonical != null);
                return new AccountCodeResolution(resolved, "ami", Authoritative: true);
            }

            // 2) Channel peer prefix (SIP/EVOLVE101-… → EVOLVE).
            var fromChannel = await TryAccountCodeFromChannelAsync(channel, ct);
            if (!string.IsNullOrWhiteSpace(fromChannel))
            {
                Log.Logger.Debug("[Zoho] AccountCode from channel {Channel} -> {AccountCode}", channel, fromChannel);
                return new AccountCodeResolution(fromChannel, "channel", Authoritative: true);
            }

            // 3) Click-to-dial: zohouser / email → zoho_users.accountcode.
            if (!string.IsNullOrWhiteSpace(zohoUser))
            {
                var fromUser = await TryAccountCodeFromZohoUserAsync(zohoUser.Trim(), ct);
                if (!string.IsNullOrWhiteSpace(fromUser.AccountCode))
                {
                    Log.Logger.Debug("[Zoho] AccountCode from zohouser {ZohoUser} -> {AccountCode} (ambiguous={Ambiguous})",
                        zohoUser, fromUser.AccountCode, !fromUser.Authoritative);
                    return fromUser;
                }
            }

            // 4) Extension mapping — only when exactly one active tenant owns that extension.
            if (!string.IsNullOrWhiteSpace(extension))
            {
                var normalized = await NormalizeExtensionAsync(_databaseAccess, extension, ct) ?? extension.Trim();
                var fromExt = await TryAccountCodeFromExtensionAsync(normalized, ct);
                if (!string.IsNullOrWhiteSpace(fromExt.AccountCode))
                {
                    Log.Logger.Debug("[Zoho] AccountCode from extension {Ext} -> {AccountCode} (authoritative={Auth})",
                        normalized, fromExt.AccountCode, fromExt.Authoritative);
                    return fromExt;
                }

                if (string.Equals(fromExt.Source, "extension-ambiguous", StringComparison.OrdinalIgnoreCase))
                {
                    Log.Logger.Warning(
                        "[Zoho] Extension {Ext} maps to multiple accountcodes — refusing to guess tenant",
                        normalized);
                    return fromExt;
                }
            }

            Log.Logger.Debug(
                "[Zoho] AccountCode unresolved (ami={Ami}, channel={Channel}, ext={Ext}, zohoUser={Zoho})",
                amiAccountCode ?? "", channel ?? "", extension ?? "", zohoUser ?? "");
            return new AccountCodeResolution(null, "none", Authoritative: false);
        }

        private async Task<string?> CanonicalizeKnownAccountCodeAsync(string candidate, CancellationToken ct)
        {
            var known = await GetKnownAccountCodesAsync(ct);
            return known.FirstOrDefault(k =>
                string.Equals(k, candidate, StringComparison.OrdinalIgnoreCase));
        }

        private async Task<string?> TryAccountCodeFromChannelAsync(string? channel, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(channel))
                return null;

            // SIP/EVOLVE101-0000 → peer "EVOLVE101"
            string? peer = null;
            var sip = SipExtractPattern().Match(channel);
            if (sip.Success)
                peer = sip.Groups[1].Value;
            else
            {
                var pjsip = PjsipExtractPattern().Match(channel);
                if (pjsip.Success)
                    peer = pjsip.Groups[1].Value;
            }

            if (string.IsNullOrWhiteSpace(peer))
                return null;

            // Peer is pure digits (e.g. "101") — no tenant prefix.
            if (peer.All(char.IsDigit))
                return null;

            var known = await GetKnownAccountCodesAsync(ct);
            if (known.Count == 0)
            {
                // Fall back to letter-prefix regex group if credentials table empty.
                var m = SipPeerPattern().Match(channel);
                if (m.Success && !string.IsNullOrWhiteSpace(m.Groups[1].Value))
                    return m.Groups[1].Value;
                return null;
            }

            // Longest known accountcode that is a prefix of the peer name.
            var match = known
                .Where(ac => !string.IsNullOrWhiteSpace(ac) &&
                             peer.StartsWith(ac, StringComparison.OrdinalIgnoreCase) &&
                             peer.Length > ac.Length &&
                             peer.Substring(ac.Length).All(char.IsDigit))
                .OrderByDescending(ac => ac.Length)
                .FirstOrDefault();

            return match;
        }

        private async Task<AccountCodeResolution> TryAccountCodeFromZohoUserAsync(string zohoUser, CancellationToken ct)
        {
            try
            {
                const string sql = @"
SELECT DISTINCT accountcode
FROM zoho_users
WHERE active = 1
  AND accountcode IS NOT NULL AND accountcode <> ''
  AND (zoho_user = @u OR email = @u);";

                var codes = new List<string>();
                var result = await _databaseAccess.ExecuteReaderAsync(sql, cmd =>
                    cmd.Parameters.AddWithValue("@u", zohoUser));
                await using var conn = result.Conn;
                await using var reader = result.Reader;
                while (await reader.ReadAsync(ct))
                {
                    if (!reader.IsDBNull(0))
                    {
                        var ac = reader.GetString(0).Trim();
                        if (!string.IsNullOrEmpty(ac) &&
                            !codes.Contains(ac, StringComparer.OrdinalIgnoreCase))
                            codes.Add(ac);
                    }
                }

                if (codes.Count == 1)
                    return new AccountCodeResolution(codes[0], "zohouser", Authoritative: true);
                if (codes.Count > 1)
                    return new AccountCodeResolution(null, "zohouser-ambiguous", Authoritative: false);
            }
            catch (Exception ex)
            {
                Log.Logger.Debug(ex, "[Zoho] AccountCode lookup by zohouser failed for {ZohoUser}", zohoUser);
            }

            return new AccountCodeResolution(null, "zohouser-none", Authoritative: false);
        }

        private async Task<AccountCodeResolution> TryAccountCodeFromExtensionAsync(string extension, CancellationToken ct)
        {
            try
            {
                const string sql = @"
SELECT DISTINCT accountcode
FROM zoho_users
WHERE active = 1
  AND extension = @ext
  AND accountcode IS NOT NULL AND accountcode <> '';";

                var codes = new List<string>();
                var result = await _databaseAccess.ExecuteReaderAsync(sql, cmd =>
                    cmd.Parameters.AddWithValue("@ext", extension));
                await using var conn = result.Conn;
                await using var reader = result.Reader;
                while (await reader.ReadAsync(ct))
                {
                    if (!reader.IsDBNull(0))
                    {
                        var ac = reader.GetString(0).Trim();
                        if (!string.IsNullOrEmpty(ac) &&
                            !codes.Contains(ac, StringComparer.OrdinalIgnoreCase))
                            codes.Add(ac);
                    }
                }

                if (codes.Count == 1)
                    return new AccountCodeResolution(codes[0], "extension-unique", Authoritative: true);
                if (codes.Count > 1)
                    return new AccountCodeResolution(null, "extension-ambiguous", Authoritative: false);
            }
            catch (Exception ex)
            {
                Log.Logger.Debug(ex, "[Zoho] AccountCode lookup by extension failed for {Ext}", extension);
            }

            return new AccountCodeResolution(null, "extension-none", Authoritative: false);
        }

        public async Task<string> GetValidAccessTokenAsync(CancellationToken ct = default)
            => await GetValidAccessTokenCoreAsync(await ResolveImplicitAccountCodeOrThrowAsync(ct), ct, forceRefresh: false);

        public async Task<string> GetValidAccessTokenAsync(string accountCode, CancellationToken ct = default)
            => await GetValidAccessTokenCoreAsync(accountCode, ct, forceRefresh: false);

        /// <summary>
        /// Parameterless token requests are only safe when exactly one tenant is configured.
        /// Multi-tenant setups must pass accountCode explicitly.
        /// </summary>
        private async Task<string> ResolveImplicitAccountCodeOrThrowAsync(CancellationToken ct)
        {
            var known = await GetKnownAccountCodesAsync(ct);
            var distinct = known
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (distinct.Count == 1)
                return distinct[0];

            throw new InvalidOperationException(
                distinct.Count == 0
                    ? "Access token requested without accountCode and no zoho_credentials rows exist. Authorize a tenant first."
                    : $"Access token requested without accountCode but {distinct.Count} tenants are configured ({string.Join(", ", distinct)}). Pass accountCode explicitly.");
        }

        private async Task<string> GetValidAccessTokenCoreAsync(string? accountCode, CancellationToken ct, bool forceRefresh = false)
        {
            // Multi-tenant: null accountCode must not silently pick another org's token.
            if (string.IsNullOrWhiteSpace(accountCode))
            {
                throw new InvalidOperationException(
                    "Access token requested without accountCode. Pass the tenant (e.g. EVOLVE) so the correct OAuth grant is used.");
            }

            // Initial token fetch and null check
            var tokens = await _tokenStore.GetTokensAsync(accountCode, ct);
            if (tokens == null || string.IsNullOrEmpty(tokens.RefreshToken))
                throw new InvalidOperationException($"No valid tokens for accountCode={accountCode}. Authorize at /authorize?accountCode={accountCode}.");

            var age = DateTime.UtcNow - tokens.IssuedAt;
            var refreshThreshold = TimeSpan.FromMinutes(40);

            bool needRefresh = forceRefresh ||
                age > refreshThreshold ||
                DateTime.UtcNow >= tokens.IssuedAt.AddSeconds(tokens.ExpiresIn - _tokenRefreshBufferSeconds);

            if (needRefresh)
            {
                await _tokenRefreshLock.WaitAsync(ct);
                try
                {
                    // Re-check tokens after acquiring the lock
                    tokens = await _tokenStore.GetTokensAsync(accountCode, ct);
                    if (tokens == null || string.IsNullOrEmpty(tokens.RefreshToken))
                        throw new InvalidOperationException("No valid tokens. Authorize at /authorize.");

                    age = DateTime.UtcNow - tokens.IssuedAt;
                    needRefresh = forceRefresh ||
                        age > refreshThreshold ||
                        DateTime.UtcNow >= tokens.IssuedAt.AddSeconds(tokens.ExpiresIn - _tokenRefreshBufferSeconds);

                    // Throttle: avoid refresh if one just happened (<3 seconds ago)
                    if ((DateTime.UtcNow - _lastTokenRefresh).TotalSeconds < 3)
                    {
                        Log.Logger.Debug("[Zoho] Token just refreshed by another thread (throttle), using cached.");
                        return tokens.AccessToken!;
                    }
                    _lastTokenRefresh = DateTime.UtcNow;

                    Log.Logger.Information(
                        "[Zoho] Refreshing access token (force={Force}, age={Age}, expiresIn={ExpiresIn}s, buffer={Buffer}s, accountCode={AccountCode})",
                        forceRefresh, age, tokens.ExpiresIn, _tokenRefreshBufferSeconds, accountCode ?? "default");

                    var (clientId, clientSecret, _) = await _credentialProvider.GetCredentialsAsync(accountCode, ct);
                    var httpClient = _httpClientFactory.CreateClient();
                    var tokenUrl = await ResolveAccountsTokenUrlAsync(tokens, httpClient, ct).ConfigureAwait(false);

                    var retries = _configuration.GetValue<int>("Zoho:RefreshRetries", 3);

                    for (int i = 0; i < retries; i++)
                    {
                        var form = new FormUrlEncodedContent(new Dictionary<string, string>
                        {
                            ["refresh_token"] = tokens.RefreshToken!,
                            ["client_id"] = clientId,
                            ["client_secret"] = clientSecret,
                            ["grant_type"] = "refresh_token",
                        });

                        var resp = await httpClient.PostAsync(tokenUrl, form, ct);
                        var json = await resp.Content.ReadAsStringAsync(ct);

                        if (!resp.IsSuccessStatusCode)
                        {
                            Log.Logger.Error("[Zoho] Refresh attempt {Attempt}/{Retries} failed: {Status} {Body}",
                                i + 1, retries, resp.StatusCode, json);

                            if (i < retries - 1)
                            {
                                await Task.Delay(_configuration.GetValue<int>("Zoho:RetryDelayMs", 1000) * (i + 1), ct);
                                continue;
                            }
                            throw new InvalidOperationException($"Zoho refresh failed: {resp.StatusCode} {json}");
                        }

                        var parsed = JsonSerializer.Deserialize<TokenResponse>(json) ?? new TokenResponse();
                        var access = parsed.AccessToken ?? ExtractFromJson(json, "access_token");
                        if (string.IsNullOrWhiteSpace(access))
                        {
                            Log.Logger.Error(
                                "[Zoho] Refresh returned HTTP {Status} with no access_token (accountCode={AccountCode}): {Body}",
                                resp.StatusCode, accountCode ?? "default", json);
                            throw new InvalidOperationException($"Zoho refresh returned no access_token: {json}");
                        }

                        var refreshedApiDomain = parsed.ApiDomain
                            ?? ExtractFromJson(json, "api_domain")
                            ?? tokens.ApiDomain;

                        var toSave = new TokenResponse
                        {
                            AccessToken = access,
                            RefreshToken = tokens.RefreshToken,
                            ExpiresIn = parsed.ExpiresIn > 0 ? parsed.ExpiresIn : 3600,
                            IssuedAt = DateTime.UtcNow,
                            AccountCode = tokens.AccountCode ?? accountCode,
                            Location = tokens.Location,
                            AccountsUrl = tokens.AccountsUrl,
                            ApiDomain = refreshedApiDomain,
                        };

                        // Use the account code the token was originally loaded under,
                        // so a null-accountCode refresh doesn't create a stale 'default' row.
                        var saveKey = accountCode ?? tokens.AccountCode;
                        await _tokenStore.SaveTokensAsync(toSave, saveKey, ct);
                        Log.Logger.Information("[Zoho] Token refreshed successfully, new expiry in {ExpiresIn}s", toSave.ExpiresIn);
                        return access;
                    }

                    throw new InvalidOperationException("Failed to refresh token after retries.");
                }
                finally
                {
                    _tokenRefreshLock.Release();
                }
            }

            Log.Logger.Debug("[Zoho] Using cached access token (age={Age})", age);
            return tokens.AccessToken!;
        }

        /// <summary>
        /// Token endpoint for this tenant: stored accounts URL from OAuth location/serverinfo.
        /// </summary>
        private async Task<string> ResolveAccountsTokenUrlAsync(
            TokenResponse tokens,
            HttpClient http,
            CancellationToken ct)
        {
            if (!string.IsNullOrWhiteSpace(tokens.AccountsUrl))
                return ZohoApiUrls.TokenEndpoint(tokens.AccountsUrl);

            if (!string.IsNullOrWhiteSpace(tokens.Location))
            {
                var fromLoc = await ZohoOAuthDiscovery.GetAccountsUrlAsync(http, tokens.Location, ct)
                    .ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(fromLoc))
                    return ZohoApiUrls.TokenEndpoint(fromLoc);
            }

            var discoveredUs = await ZohoOAuthDiscovery.GetAccountsUrlAsync(http, "us", ct)
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(discoveredUs))
                return ZohoApiUrls.TokenEndpoint(discoveredUs);

            throw new InvalidOperationException(
                $"Cannot resolve Zoho accounts token URL (accountCode={tokens.AccountCode}, location={tokens.Location}). Re-authorize.");
        }

        public async Task<string> ResolvePhoneBridgeV3BaseAsync(string accountCode, CancellationToken ct = default)
        {
            var tokens = await _tokenStore.GetTokensAsync(accountCode, ct).ConfigureAwait(false);
            var fromToken = ZohoApiUrls.PhoneBridgeV3(tokens?.ApiDomain);
            if (!string.IsNullOrWhiteSpace(fromToken))
                return fromToken;

            var fallback = _configuration["Zoho:ApiUrl"];
            if (!string.IsNullOrWhiteSpace(fallback))
            {
                Log.Logger.Warning(
                    "[Zoho] No stored api_domain for {AccountCode}; using Zoho:ApiUrl until this tenant re-authorizes",
                    accountCode);
                return fallback.TrimEnd('/');
            }

            throw new InvalidOperationException(
                $"No PhoneBridge API domain for accountCode={accountCode}. Re-authorize so api_domain is stored.");
        }

        private async Task<string> ResolveCrmBaseAsync(string accountCode, CancellationToken ct)
        {
            var tokens = await _tokenStore.GetTokensAsync(accountCode, ct).ConfigureAwait(false);
            var fromToken = ZohoApiUrls.CrmV8(tokens?.ApiDomain);
            if (!string.IsNullOrWhiteSpace(fromToken))
                return fromToken;

            var fallback = _configuration["Zoho:CrmApiUrl"];
            if (!string.IsNullOrWhiteSpace(fallback))
            {
                Log.Logger.Warning(
                    "[Zoho] No stored api_domain for {AccountCode} CRM; using Zoho:CrmApiUrl until re-authorize",
                    accountCode);
                return fallback.TrimEnd('/');
            }

            throw new InvalidOperationException(
                $"No CRM API domain for accountCode={accountCode}. Re-authorize so api_domain is stored.");
        }





public Task<bool> NotifyZohoCallAsync(
    IDictionary<string, string> fields,
    CancellationToken ct = default,
    string relativePath = "callnotify")
{
    return NotifyZohoCallCoreAsync(fields ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), ct, relativePath);
}













private async Task<bool> NotifyZohoCallCoreAsync(
    IDictionary<string, string> fields,
    CancellationToken ct = default,
    string relativePath = "callnotify")
{
	relativePath = relativePath ?? "callnotify";
    fields = fields ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    fields.TryGetValue("from", out var rawFrom);
    fields.TryGetValue("to", out var rawTo);
    fields.TryGetValue("message", out var message);
    fields.TryGetValue("zohouser", out var zohoUserId);
    var callAccountCode = fields.TryGetValue("accountcode", out var acVal)
        ? (string.IsNullOrWhiteSpace(acVal) ? null : acVal.Trim())
        : null;

    // Multi-tenant: never send PhoneBridge traffic without a known account.
    // If callers omitted accountcode, try sticky maps / zohouser before giving up.
    if (string.IsNullOrWhiteSpace(callAccountCode))
    {
        fields.TryGetValue("id", out var notifyCallId);
        var resolved = await ResolveAccountCodeAsync(
            amiAccountCode: null,
            channel: null,
            extension: null,
            zohoUser: zohoUserId,
            stickyLinkedId: null,
            stickyApiCallId: notifyCallId,
            ct: ct);

        if (!string.IsNullOrWhiteSpace(resolved.AccountCode) && resolved.Authoritative)
        {
            callAccountCode = resolved.AccountCode.Trim();
            fields["accountcode"] = callAccountCode;
            RememberAccountCode(callAccountCode, apiCallId: notifyCallId);
            Log.Logger.Information(
                "[Zoho] Filled missing accountcode for {Path} from {Source}: {AccountCode}",
                relativePath, resolved.Source, callAccountCode);
        }
        else
        {
            Log.Logger.Error(
                "[Zoho] {Path} blocked — no authoritative accountCode (source={Source}, zohouser={ZohoUser}, id={Id}). Refusing default/latest-token fallback.",
                relativePath, resolved.Source, zohoUserId ?? "", notifyCallId ?? "");
            return false;
        }
    }

    // Local mapping helper
    static string MapToZohoErrorCode(string? internalCode)
    {
        if (string.IsNullOrWhiteSpace(internalCode)) return "notavailable";

        switch (internalCode.Trim().ToLowerInvariant())
        {
            case "busy":
            case "busyerror": return "busy";
            case "invalid": return "invalid";
            case "blocked": return "blocked";
            case "noanswer": return "noanswer";
            case "rejected": return "rejected";
            case "peer_offline": return "notavailable";
            case "ami_timeout": return "notavailable";
            case "notfound": return "invalid";
            default: return "notavailable";
        }
    }

    static string NormalizeCandidate(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return "";
        var s = candidate!.Trim();
        if (s.StartsWith("%2B", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("%252B", StringComparison.OrdinalIgnoreCase))
        {
            try { s = Uri.UnescapeDataString(s); } catch { }
        }
        try { return NormalizeNumber(s) ?? ""; }
        catch { return ""; }
    }

    var normalizedTo = NormalizeCandidate(rawTo);

    async Task<string> TryResolveFromNumberAsync(IDictionary<string, string> flds)
    {
        var tryKeys = new[] { "from_number", "callerid", "caller", "caller_id", "from", "from_extension" };
        foreach (var k in tryKeys)
        {
            if (flds.TryGetValue(k, out var val) && !string.IsNullOrWhiteSpace(val))
            {
                var normalized = NormalizeCandidate(val);
                if (!string.IsNullOrEmpty(normalized) && normalized.StartsWith("+"))
                    return normalized;
            }
        }

        var zohoUser = flds.TryGetValue("zohouser", out var zu) ? zu : null;
        var email = flds.TryGetValue("email", out var em) ? (string.IsNullOrWhiteSpace(em) ? null : em.Trim()) : null;

        if (string.IsNullOrWhiteSpace(email) && !string.IsNullOrWhiteSpace(zohoUser))
        {
            try
            {
                const string qEmail = "SELECT email FROM zoho.zoho_users WHERE zoho_user = @user LIMIT 1;";
                var scalarEmail = await _databaseAccess.ExecuteScalarAsync(qEmail, cmd => cmd.Parameters.AddWithValue("@user", zohoUser));
                email = (scalarEmail as string ?? "").Trim();
                if (string.IsNullOrWhiteSpace(email)) email = null;
                Log.Logger.Debug("[Zoho] Resolved email for zohouser {Zoho}: {Email}", zohoUser, email ?? "<none>");
            }
            catch (Exception ex)
            {
                Log.Logger.Debug(ex, "[Zoho] Could not lookup email for zohouser {Zoho}", zohoUser);
                email = null;
            }
        }

        var accountCode = flds.TryGetValue("accountcode", out var ac)
            ? (string.IsNullOrWhiteSpace(ac) ? null : ac.Trim())
            : null;

        try
        {
            var mainCaller = await _databaseAccess.GetMainCallerIdAsync(zohoUser, email, accountCode);
            if (!string.IsNullOrWhiteSpace(mainCaller))
            {
                var normalized = NormalizeCandidate(mainCaller);
                if (!string.IsNullOrEmpty(normalized) && normalized.StartsWith("+"))
                    return normalized;
            }
        }
        catch (DatabaseAccessException dbEx)
        {
            Log.Logger.Warning(dbEx, "[Zoho] DB lookup for maincallerid failed");
        }
        catch (Exception ex)
        {
            Log.Logger.Warning(ex, "[Zoho] Unexpected maincallerid lookup error");
        }

        var cfgFallback = _configuration["Zoho:DefaultFromNumber"];
        if (!string.IsNullOrWhiteSpace(cfgFallback))
        {
            var nf = NormalizeCandidate(cfgFallback);
            if (!string.IsNullOrEmpty(nf) && nf.StartsWith("+"))
                return nf;
        }

        return "";
    }

    //
    // CLICK-TO-DIAL ERROR BLOCK
    //
    if (string.Equals(relativePath?.Trim(), "clicktodialerror", StringComparison.OrdinalIgnoreCase))
    {
        var suppliedCode = fields.TryGetValue("code", out var sc) ? (sc?.Trim() ?? "") : "";
        var zohoCode = MapToZohoErrorCode(suppliedCode);

        // code=invalid: keep the destination Zoho clicked (123dswcdw2342).
        // NormalizeNumber strips letters and the E.164 rewrite turned it into
        // +1232342 — API SUCCESS, but the Invalid Number popup never attached.
        if (string.Equals(zohoCode, "invalid", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(rawTo))
        {
            normalizedTo = rawTo.Trim();
        }
        else
        {
            if (string.IsNullOrEmpty(normalizedTo))
            {
                var rawDigits = new string((rawTo ?? "").Where(char.IsDigit).ToArray());
                if (rawDigits.Length > 0)
                    normalizedTo = rawDigits;
            }

            if (string.IsNullOrEmpty(normalizedTo))
            {
                Log.Logger.Error("[Zoho] clicktodialerror: invalid 'to' (raw={Raw})", rawTo ?? "");
                return false;
            }

            if (!normalizedTo.StartsWith("+", StringComparison.Ordinal))
            {
                var d = new string(normalizedTo.Where(char.IsDigit).ToArray());
                if (d.Length == 10)
                    normalizedTo = "+1" + d;
                else if (d.Length == 11 && d[0] == '1')
                    normalizedTo = "+" + d;
                else if (d.Length >= 10)
                    normalizedTo = "+" + d;
            }
        }

        if (string.IsNullOrEmpty(normalizedTo))
        {
            Log.Logger.Error("[Zoho] clicktodialerror: invalid 'to' (raw={Raw})", rawTo ?? "");
            return false;
        }

        var fromNumber = await TryResolveFromNumberAsync(fields);
        if (string.IsNullOrEmpty(fromNumber))
        {
            Log.Logger.Error("[Zoho] clicktodialerror: cannot resolve 'from'");
            return false;
        }

        // Build the form
        var form = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["code"] = zohoCode,
            ["from"] = fromNumber,
            ["to"] = normalizedTo
        };

        if (!string.IsNullOrWhiteSpace(zohoUserId)) form["zohouser"] = zohoUserId;
        if (!string.IsNullOrWhiteSpace(message)) form["message"] = message;

        if (string.IsNullOrWhiteSpace(callAccountCode))
        {
            Log.Logger.Error("[Zoho] clicktodialerror blocked — no authoritative accountCode (zohouser={ZohoUser})", zohoUserId ?? "");
            return false;
        }

        var errorPreview = EncodeZohoFormBody(form);
        Log.Logger.Information(
            "[Zoho] Sending clicktodialerror (accountCode={AccountCode}): {Preview}",
            callAccountCode, errorPreview);

        return await SendZohoNotifyWithRetryAsync(callAccountCode, relativePath ?? "callnotify", form, "clicktodialerror", ct)
            .ConfigureAwait(false);
    }

    //
    // NORMAL CALL NOTIFY / CALLUPDATE
    //
var formNormal = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
{
    ["type"]     = fields.TryGetValue("type", out var t) ? (t ?? "") : "",
    ["state"]    = fields.TryGetValue("state", out var s) ? (s ?? "") : "",
    ["id"]       = fields.TryGetValue("id", out var i) ? (i ?? "") : "",
    // PhoneBridge: inbound `from` and outbound `to` (the customer) must be E.164.
    // NormalizeCandidate uses NormalizeNumber: NANP 10-digit → +1…, already-E.164
    // kept, agent extensions stay short. Literal '+' is URL-encoded as %2B by
    // FormUrlEncodedContent in SendZohoFormAsync — do not store %2B in the value.
    ["from"]     = NormalizeCandidate(rawFrom),
    ["to"]       = NormalizeCandidate(rawTo),
    ["zohouser"] = fields.TryGetValue("zohouser", out var zu2) ? (zu2 ?? "") : ""
};

if (fields.TryGetValue("start_time", out var stVal) && !string.IsNullOrWhiteSpace(stVal))
    formNormal["start_time"] = stVal;
if (fields.TryGetValue("duration", out var durVal) && !string.IsNullOrWhiteSpace(durVal))
    formNormal["duration"] = durVal;
if (fields.TryGetValue("code", out var codeVal2) && !string.IsNullOrWhiteSpace(codeVal2))
    formNormal["code"] = codeVal2;
if (fields.TryGetValue("message", out var msgVal2) && !string.IsNullOrWhiteSpace(msgVal2))
    formNormal["message"] = msgVal2;
// ADD THIS LINE:
if (fields.TryGetValue("voiceuri", out var voiceUriVal) && !string.IsNullOrWhiteSpace(voiceUriVal))
    formNormal["voiceuri"] = voiceUriVal;
if (fields.TryGetValue("transferredcallid", out var transferredVal) && !string.IsNullOrWhiteSpace(transferredVal))
    formNormal["transferredcallid"] = transferredVal;



if (string.IsNullOrWhiteSpace(callAccountCode))
{
    Log.Logger.Error("[Zoho] callnotify blocked — accountCode still empty after resolution");
    return false;
}

var preview = EncodeZohoFormBody(formNormal);
Log.Logger.Information("[Zoho]_ _ _ _ _  Sending {Path} (accountCode={AccountCode}): {Preview}",
    relativePath, callAccountCode, preview);

return await SendZohoNotifyWithRetryAsync(callAccountCode, relativePath ?? "callnotify", formNormal, "callnotify", ct)
    .ConfigureAwait(false);
}

/// <summary>
/// Shared tail for NotifyZohoCallCoreAsync's clicktodialerror/callnotify branches:
/// resolve token → send form → on INVALID_TOKEN body, force-refresh once and retry.
/// </summary>
private async Task<bool> SendZohoNotifyWithRetryAsync(
    string callAccountCode,
    string relativePath,
    IDictionary<string, string> form,
    string logTag,
    CancellationToken ct)
{
    string? token;
    try
    {
        token = await GetValidAccessTokenCoreAsync(callAccountCode, ct, false);
    }
    catch (Exception ex)
    {
        Log.Logger.Error(ex, "[Zoho] {Tag}: no token for accountCode={AccountCode}", logTag, callAccountCode);
        return false;
    }
    if (string.IsNullOrWhiteSpace(token))
    {
        Log.Logger.Warning("[Zoho] {Tag}: no token for accountCode={AccountCode}", logTag, callAccountCode);
        return false;
    }

    var client = _httpClientFactory?.CreateClient("Zoho");
    if (client == null)
    {
        Log.Logger.Error("[Zoho] HttpClient factory not available (CreateClient returned null)");
        return false;
    }

    string apiDomain;
    try
    {
        apiDomain = await ResolvePhoneBridgeV3BaseAsync(callAccountCode, ct).ConfigureAwait(false);
    }
    catch (Exception ex)
    {
        Log.Logger.Error(ex, "[Zoho] {Tag}: no PhoneBridge domain for accountCode={AccountCode}", logTag, callAccountCode);
        return false;
    }

    var baseUrl = apiDomain.TrimEnd('/');
    var rel = (relativePath ?? "callnotify").TrimStart('/');
    var uri = $"{baseUrl}/{rel}";

    var safeForm = form ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    var (ok, status, body) = await SendZohoFormAsync(client, uri, token, safeForm, ct).ConfigureAwait(false);

    if (ok)
    {
        Log.Logger.Information("[Zoho] {Tag} OK: {Body}", logTag, body);
        return true;
    }

    // retry token refresh (once) — auth failure, not Polly transient
    if (!string.IsNullOrEmpty(body) && body.Contains("INVALID_TOKEN", StringComparison.OrdinalIgnoreCase))
    {
        try
        {
            var refreshed = await GetValidAccessTokenCoreAsync(callAccountCode, ct, true);
            if (!string.IsNullOrWhiteSpace(refreshed))
            {
                var (ok2, status2, body2) = await SendZohoFormAsync(client, uri, refreshed, safeForm, ct).ConfigureAwait(false);

                if (ok2)
                {
                    Log.Logger.Information("[Zoho] {Tag} OK after refresh: {Body}", logTag, body2);
                    return true;
                }

                Log.Logger.Error("[Zoho] {Tag} retry failed: Status={Status} Body={Body}", logTag, status2, body2);
                return false;
            }
        }
        catch (Exception ex)
        {
            Log.Logger.Error(ex, "[Zoho] {Tag} refresh failed", logTag);
            return false;
        }
    }

    Log.Logger.Error("[Zoho] {Tag} failed: Status={Status} Body={Body}", logTag, status, body);
    return false;
}























        public async Task<bool> EnableZohoClickToDialAsync(IEnumerable<string>? zohoUsers = null, bool syncFirst = false, string? accountCode = null)
        {
            bool allSuccess = true;

            try
            {
                var masterKey = await _securityKeyProvider.GetMasterKeyAsync();

                // Scope sync to the account being enabled when known. Avoids failing/noise from
                // unrelated tenants (e.g. TENANT_B PBX_NOT_REGISTERED) during TENANT_A re-auth.
                if (syncFirst)
                {
                    Log.Logger.Information(
                        "[Zoho] Syncing users before enabling Click to Dial (accountCode={AccountCode})...",
                        accountCode ?? "(all)");
                    await SyncZohoUsersAsync(CancellationToken.None, accountCode);
                }

                // No explicit account and no explicit user list: this used to grab every user
                // across every account and register them all with a single token resolved by
                // "whichever grant was refreshed most recently" — silently wrong the moment two
                // accounts have synced users. Fan out per-account instead, each with its own token.
                if (zohoUsers == null && accountCode == null)
                {
                    return await FanOutPerAccountCodeAsync("EnableZohoClickToDialAsync",
                        ac => EnableZohoClickToDialAsync(zohoUsers: null, syncFirst: false, accountCode: ac));
                }

                if (zohoUsers == null || !zohoUsers.Any())
                {
                    Log.Logger.Information("[Zoho] Fetching zoho_users from DB (accountCode={AccountCode})...", accountCode ?? "(all)");
                    zohoUsers = await GetAllZohoUsersAsync(accountCode);
                }

                if (string.IsNullOrWhiteSpace(accountCode))
                {
                    Log.Logger.Error("[Zoho] EnableZohoClickToDialAsync reached token step without accountCode");
                    return false;
                }
                var token = await GetValidAccessTokenAsync(accountCode, CancellationToken.None);
                var client = _httpClientFactory.CreateClient("Zoho");
                var apiDomain = await ResolvePhoneBridgeV3BaseAsync(accountCode, CancellationToken.None).ConfigureAwait(false);
                var baseUrl = $"{apiDomain.TrimEnd('/')}/clicktodial";
                var clickToDialUri = _configuration["Zoho:ClickToDialUri"] ?? "https://phonebridge.example.com/clicktodial";

                // Zoho docs sample enable is org-level: POST with clicktodialuri only.
                // Always send this first so support can see an enable hit even before per-user POSTs.
                try
                {
                    Log.Logger.Information(
                        "[Zoho] Posting org-level ClickToDial enable for accountCode={AccountCode} uri={Uri} url={Url}",
                        accountCode, clickToDialUri, baseUrl);

                    var orgForm = new Dictionary<string, string> { ["clicktodialuri"] = clickToDialUri };
                    var (orgOk, orgStatus, orgBody) = await SendZohoFormAsync(client, baseUrl, token, orgForm, CancellationToken.None);
                    if (!orgOk)
                    {
                        Log.Logger.Error(
                            "[Zoho] Org-level ClickToDial enable failed (accountCode={AccountCode}): {Status} {Body}",
                            accountCode, orgStatus, orgBody);
                        allSuccess = false;
                    }
                    else
                    {
                        Log.Logger.Information(
                            "[Zoho] Org-level ClickToDial enable OK (accountCode={AccountCode}): {Body}",
                            accountCode, orgBody);
                    }
                }
                catch (Exception orgEx)
                {
                    Log.Logger.Error(orgEx, "[Zoho] Org-level ClickToDial enable threw (accountCode={AccountCode})", accountCode);
                    allSuccess = false;
                }

                var userList = zohoUsers?.Where(u => !string.IsNullOrWhiteSpace(u)).ToList() ?? new List<string>();
                if (userList.Count == 0)
                {
                    Log.Logger.Warning(
                        "[Zoho] No zoho_users to register for ClickToDial (accountCode={AccountCode}); org-level enable was still sent.",
                        accountCode);
                    return allSuccess;
                }

                Log.Logger.Information(
                    "[Zoho] Enabling ClickToDial for {Count} user(s) (accountCode={AccountCode})",
                    userList.Count, accountCode);

                foreach (var zohoUser in userList)
                {
                    try
                    {
                        var perUserKey = ClickToDialKeyHelper.GenerateUserKey(masterKey, zohoUser);

                        // Decide what value to register with Zoho for the clicktodial param:
                        // - If the zohoUser we're registering is already a numeric Zoho user id, register that id literally.
                        // - Otherwise fall back to the configured placeholder (or "{user.id}" by default).
                        var configuredPlaceholder = _configuration["Zoho:ClickToDialPlaceholder"]?.Trim();
                        var placeholder = !string.IsNullOrEmpty(configuredPlaceholder) ? configuredPlaceholder : "{user.id}";

                        string clickToDialValue;
			if (!string.IsNullOrEmpty(zohoUser) && AllDigitsPattern().IsMatch(zohoUser))
                        {
                            clickToDialValue = zohoUser;
                            Log.Logger.Information("[Zoho] Registering click-to-dial value as raw Zoho user id for user {ZohoUser}", zohoUser);
                        }
                        else
                        {
                            clickToDialValue = placeholder;
                            Log.Logger.Information("[Zoho] Registering click-to-dial value as placeholder '{Placeholder}' for user {ZohoUser}", clickToDialValue, zohoUser);
                        }

                        // prepare JSON payloads for Zoho
                        var authorizationParamJson = JsonSerializer.Serialize(new { name = "key", value = perUserKey });
                        var clickToDialParamJson = JsonSerializer.Serialize(new[] { new { name = "zohouser", value = clickToDialValue } });

                        // build form data (what we'll POST to Zoho)
                        var formData = new Dictionary<string, string>
                        {
                            ["clicktodialuri"] = clickToDialUri,
                            ["zohouser"] = zohoUser,
                            ["authorizationparam"] = authorizationParamJson,
                            ["clicktodialparam"] = clickToDialParamJson,
                        };

                        Log.Logger.Information("[Zoho] Preparing to register ClickToDial for user {ZohoUser}", zohoUser);
                        Log.Logger.Information("[Zoho] ClickToDial registration values: clicktodialuri={Uri}, placeholderOrValue={ValueSnippet}, perUserKeyMasked={KeyMasked}",
                            clickToDialUri,
                            clickToDialValue.Length > 64 ? clickToDialValue.Substring(0, 64) + "..." : clickToDialValue,
                            MaskSecret(perUserKey));
                        await LogMaskedZohoFormAsync(formData, perUserKey, "[Zoho]").ConfigureAwait(false);

                        Log.Logger.Information("[Zoho] Sending Enable ClickToDial POST to {Url} for user {ZohoUser} (accountCode={AccountCode})", baseUrl, zohoUser, accountCode);
                        var (ok, status, body) = await SendZohoFormAsync(client, baseUrl, token, formData, CancellationToken.None);
                        var bodyMasked = MaskContainingSecret(body, perUserKey);

                        if (!ok)
                        {
                            Log.Logger.Error("[Zoho] Enable Click to Dial failed for user {ZohoUser} (accountCode={AccountCode}): {Status} {Body}", zohoUser, accountCode ?? "(default)", status, bodyMasked);
                            allSuccess = false;
                            continue;
                        }

                        Log.Logger.Information("[Zoho] Click to Dial enabled for user {ZohoUser} (accountCode={AccountCode}): {Body}", zohoUser, accountCode ?? "(default)", bodyMasked);
                    }
                    catch (Exception ex)
                    {
                        Log.Logger.Error(ex, "[Zoho] Error enabling Click to Dial for user {ZohoUser}", zohoUser);
                        allSuccess = false;
                    }
                }

                return allSuccess;
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex, "[Zoho] Error in EnableZohoClickToDialAsync");
                return false;
            }
        }

        private async Task<List<string>> GetAllZohoUsersAsync(string? accountCode = null, CancellationToken ct = default)
        {
            var users = new List<string>();
            // Only active users: after re-auth against a different org, stale IDs are
            // deactivated so we must not re-enable Click-to-Dial for them (INVALID_USER).
            var sql = accountCode != null
                ? "SELECT DISTINCT zoho_user FROM zoho_users WHERE active = 1 AND zoho_user IS NOT NULL AND zoho_user <> '' AND accountcode = @ac;"
                : "SELECT DISTINCT zoho_user FROM zoho_users WHERE active = 1 AND zoho_user IS NOT NULL AND zoho_user <> '';";

            try
            {
                var result = await _databaseAccess.ExecuteReaderAsync(sql, cmd =>
                {
                    if (accountCode != null)
                        cmd.Parameters.AddWithValue("@ac", accountCode);
                });
                await using var conn = result.Conn;
                await using var reader = result.Reader;
                while (await reader.ReadAsync(ct))
                {
                    users.Add(reader.GetString(0));
                }
            }
            catch (DatabaseAccessException dbEx) when (dbEx.ErrorCode == 1146)
            {
                Log.Logger.Error(dbEx, "[MySQL] Missing table `zoho_users`.");
                throw new InvalidOperationException("Missing zoho_users table in database.", dbEx);
            }
            catch (DatabaseAccessException dbEx)
            {
                Log.Logger.Error(dbEx, "[MySQL] Failed to fetch zoho_users");
                throw new InvalidOperationException("Failed to fetch zoho_users from database.", dbEx);
            }

            //Log.Logger.Information("[MySQL] Fetched {Count} unique zoho_users", users.Count);
            return users;
        }

        public async Task<List<string>> GetKnownAccountCodesAsync(CancellationToken ct = default)
        {
            var codes = new List<string>();
            const string sql = "SELECT account_code FROM zoho_credentials WHERE account_code IS NOT NULL";

            try
            {
                var result = await _databaseAccess.ExecuteReaderAsync(sql, null);
                await using var conn = result.Conn;
                await using var reader = result.Reader;
                while (await reader.ReadAsync(ct))
                {
                    if (!reader.IsDBNull(0))
                        codes.Add(reader.GetString(0));
                }
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex, "[Zoho] Failed to load known account codes from zoho_credentials.");
            }

            return codes;
        }

        /// <summary>
        /// Shared "no explicit account: fan out per known account code, each with its own token"
        /// pattern used by EnableZohoClickToDialAsync/EnableZohoCallControlAsync. Callers decide
        /// their own fan-out trigger condition and recursive call; this only shares fetching the
        /// known codes, the empty-list short-circuit, and result aggregation.
        /// </summary>
        private async Task<bool> FanOutPerAccountCodeAsync(string logTag, Func<string, Task<bool>> perAccountCode)
        {
            var accountCodes = await GetKnownAccountCodesAsync();
            if (accountCodes.Count == 0)
            {
                Log.Logger.Warning("[Zoho] {Tag}: no known account codes in zoho_credentials.", logTag);
                return true;
            }

            bool overallSuccess = true;
            foreach (var ac in accountCodes)
            {
                var ok = await perAccountCode(ac);
                overallSuccess &= ok;
            }
            return overallSuccess;
        }

        /// <summary>Truncates a secret to its first 8 chars for safe logging (e.g. per-user click-to-dial keys).</summary>
        private static string MaskSecret(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (s.Length <= 8) return "***";
            return s.Substring(0, 8) + "...";
        }

        private static string MaskContainingSecret(string? text, string? secret)
        {
            if (string.IsNullOrEmpty(text)) return "";
            if (string.IsNullOrEmpty(secret)) return text;
            return text.Replace(secret, MaskSecret(secret), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Logs a form-urlencoded Zoho POST with authorizationparam / per-user key masked.
        /// Used by Click-to-Dial enable, the placeholder tester, and Call Control enable.
        /// </summary>
        private static async Task LogMaskedZohoFormAsync(
            IDictionary<string, string> form,
            string? secretToMask,
            string logPrefix,
            CancellationToken ct = default)
        {
            string maskedAuthJson;
            if (form.TryGetValue("authorizationparam", out var authJson) && !string.IsNullOrEmpty(authJson))
            {
                try
                {
                    using var doc = JsonDocument.Parse(authJson);
                    if (doc.RootElement.TryGetProperty("name", out var nm)
                        && doc.RootElement.TryGetProperty("value", out var val))
                    {
                        maskedAuthJson = JsonSerializer.Serialize(
                            new { name = nm.GetString(), value = MaskSecret(val.GetString() ?? "") });
                    }
                    else
                    {
                        maskedAuthJson = MaskSecret(authJson);
                    }
                }
                catch
                {
                    maskedAuthJson = MaskSecret(authJson);
                }
            }
            else
            {
                maskedAuthJson = "";
            }

            var formPreview = string.Join("&", form.Select(kv =>
            {
                if (kv.Key.Equals("authorizationparam", StringComparison.OrdinalIgnoreCase))
                    return $"{kv.Key}={Uri.EscapeDataString(maskedAuthJson)}";
                return $"{kv.Key}={Uri.EscapeDataString(kv.Value ?? "")}";
            }));

            Log.Logger.Information("{Prefix} Form preview (masked): {FormPreview}", logPrefix, formPreview);

            using var content = new FormUrlEncodedContent(form);
            var rawBody = await content.ReadAsStringAsync(ct).ConfigureAwait(false);
            Log.Logger.Information(
                "{Prefix} Raw request body (masked): {RawBodyMasked}",
                logPrefix,
                MaskContainingSecret(rawBody, secretToMask));
        }

        /// <summary>
        /// Customer number for PhoneBridge: E.164 with a literal '+'.
        /// FormUrlEncodedContent encodes '+' as %2B on the wire — do not pre-encode
        /// %2B here (that becomes %252B). Extensions and other short numbers are
        /// left as digits (NormalizeNumber does not add a country code under 10 digits).
        /// </summary>
        public static string? FormatPhoneNumber(string? input)
        {
            if (string.IsNullOrWhiteSpace(input)) return null;

            var s = input.Trim();
            if (s.StartsWith("%2B", StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith("%252B", StringComparison.OrdinalIgnoreCase))
            {
                try { s = Uri.UnescapeDataString(s); } catch { }
            }

            var n = NormalizeNumber(s);
            return string.IsNullOrEmpty(n) ? null : n;
        }

        private static string? ExtractFromJson(string json, string key)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String)
                    return v.GetString();
            }
            catch { }
            return null;
        }

        public async Task<bool> LogZohoCrmCallAsync(string accountCode, string externalNumber, bool isIncoming, bool isMissed, DateTime startTimeUtc, int durationSeconds, string? voiceUrl = null, string? zohoUserId = null, string? extension = null, CancellationToken ct = default)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(accountCode))
                {
                    Log.Logger.Error("[CRM] LogZohoCrmCallAsync requires accountCode — refusing cross-tenant token fallback");
                    return false;
                }

                var token = await GetValidAccessTokenAsync(accountCode, ct);
                var crmBase = (await ResolveCrmBaseAsync(accountCode, ct).ConfigureAwait(false)).TrimEnd('/');
                var client = _httpClientFactory.CreateClient("Zoho");

                string? whoId = null;
                try { whoId = await FindCrmContactByPhoneAsync(client, token, crmBase, externalNumber, ct); }
                catch (Exception ex) { Log.Debug(ex, "[CRM] Contact lookup skipped for {Phone}", externalNumber); }

                var callType = isMissed ? "Missed" : (isIncoming ? "Inbound" : "Outbound");
                var dur = TimeSpan.FromSeconds(Math.Max(0, durationSeconds));
                var durStr = $"{(int)dur.TotalHours:D2}:{dur.Minutes:D2}:{dur.Seconds:D2}";

                var extDigits = new string((extension ?? "").Where(char.IsDigit).ToArray());
                var otherDigits = new string((externalNumber ?? "").Where(char.IsDigit).ToArray());
                var isInternal = InternalExtRegex().IsMatch(extDigits) && InternalExtRegex().IsMatch(otherDigits);
                var subject = isInternal
                    ? (isIncoming
                        ? $"Incoming call from {externalNumber} to {extension}"
                        : $"Outgoing call from {extension} to {externalNumber}")
                    : $"Call - {externalNumber}";
                var description = isInternal
                    ? $"Internal PBX | {extDigits} called {otherDigits} | {callType}"
                    : $"PBX call | Number: {externalNumber} | Direction: {callType}";

                var record = new Dictionary<string, object>
                {
                    ["Subject"] = subject,
                    ["Call_Type"] = callType,
                    ["Call_Start_Time"] = startTimeUtc.ToString("yyyy-MM-ddTHH:mm:ss+00:00"),
                    ["Call_Duration"] = durStr,
                    ["Description"] = description
                };

                // Zoho's own standard Calls fields (Caller_ID/Dialled_Number/From_Number__s/
                // To_Number__s) were never populated — same from=<customer>/to=<extension>
                // convention already used for callnotify: inbound has the customer calling
                // in to our extension, outbound is the reverse.
                if (!string.IsNullOrWhiteSpace(extension))
                {
                    record["Caller_ID"] = isIncoming ? externalNumber : extension;
                    record["Dialled_Number"] = isIncoming ? extension : externalNumber;
                    record["From_Number__s"] = isIncoming ? externalNumber : extension;
                    record["To_Number__s"] = isIncoming ? extension : externalNumber;
                }

                if (whoId != null)
                    record["Who_Id"] = new { id = whoId };

                if (!string.IsNullOrWhiteSpace(voiceUrl))
                    record["Voice_Recording__s"] = voiceUrl;

                if (!string.IsNullOrWhiteSpace(zohoUserId))
                    record["Owner"] = new { id = zohoUserId };

                var body = JsonSerializer.Serialize(new { data = new[] { record } });
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{crmBase}/Calls");
                req.Headers.TryAddWithoutValidation("Authorization", $"Zoho-oauthtoken {token}");
                req.Content = new StringContent(body, Encoding.UTF8, "application/json");

                using var resp = await client.SendAsync(req, ct);
                var respBody = await resp.Content.ReadAsStringAsync(ct);

                if (resp.IsSuccessStatusCode)
                {
                    Log.Information("[CRM] Call logged: {ExternalNumber} {CallType} duration={Duration} whoId={WhoId} owner={Owner} voiceUrl={VoiceUrl}",
                        externalNumber, callType, durStr, whoId ?? "none", zohoUserId ?? "none", voiceUrl ?? "none");
                    return true;
                }

                Log.Warning("[CRM] Call log rejected {StatusCode}: {Body}", (int)resp.StatusCode, respBody);
                return false;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[CRM] Failed to log call for {ExternalNumber}", externalNumber);
                return false;
            }
        }

        public async Task CreateCallLogForUserAsync(
            string accountCode,
            string forExtension,
            bool isIncoming,
            string otherExtension,
            DateTime startTimeUtc,
            int durationSeconds,
            string? voiceUrl = null,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(accountCode) || string.IsNullOrWhiteSpace(forExtension))
                return;

            try
            {
                var owner = await GetZohoUserForExtensionAsync(forExtension, accountCode, ct);
                if (string.IsNullOrWhiteSpace(owner))
                {
                    Log.Logger.Warning("[CRM] No Zoho user for {Ext} — skip this user's call log", forExtension);
                    return;
                }

                var token = await GetValidAccessTokenAsync(accountCode, ct);
                var crmBase = (await ResolveCrmBaseAsync(accountCode, ct).ConfigureAwait(false)).TrimEnd('/');
                var client = _httpClientFactory.CreateClient("Zoho");

                var dur = TimeSpan.FromSeconds(Math.Max(0, durationSeconds));
                var durStr = $"{(int)dur.TotalHours:D2}:{dur.Minutes:D2}:{dur.Seconds:D2}";
                var callType = durationSeconds <= 0 ? "Missed" : (isIncoming ? "Inbound" : "Outbound");
                // The other extension is safe in free-text fields (Subject/Description) —
                // it's the phone-typed fields (Caller_ID/Dialled_Number/From_Number__s/
                // To_Number__s) that Zoho uses to match a call to a user's log, so only
                // forExtension may ever go in those. Putting otherExtension there caused
                // this same row to surface on both users' logs.
                var subject = isIncoming ? $"Inbound from {otherExtension}" : $"Outbound to {otherExtension}";

                var record = new Dictionary<string, object>
                {
                    ["Subject"] = subject,
                    ["Call_Type"] = callType,
                    ["Call_Start_Time"] = startTimeUtc.ToString("yyyy-MM-ddTHH:mm:ss+00:00"),
                    ["Call_Duration"] = durStr,
                    ["Description"] = isIncoming
                        ? $"Internal extension call | Inbound from {otherExtension}"
                        : $"Internal extension call | Outbound to {otherExtension}",
                    ["Owner"] = new { id = owner }
                };
                if (isIncoming)
                    record["To_Number__s"] = forExtension;
                else
                    record["From_Number__s"] = forExtension;
                if (!string.IsNullOrWhiteSpace(voiceUrl))
                    record["Voice_Recording__s"] = voiceUrl;

                var id = await PostCrmCallAsync(client, token, crmBase, record, ct);
                Log.Logger.Information(
                    "[CRM] Call log for user {Ext} id={Id} type={Type} subject={Subject} other={Other} owner={Owner}",
                    forExtension, id ?? "(failed)", callType, subject, otherExtension, owner);
            }
            catch (Exception ex)
            {
                Log.Logger.Warning(ex, "[CRM] Call log for user {Ext} failed", forExtension);
            }
        }

        private static async Task<string?> PostCrmCallAsync(
            HttpClient client, string token, string crmBase, Dictionary<string, object> record, CancellationToken ct)
        {
            var body = JsonSerializer.Serialize(new { data = new[] { record } });
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{crmBase}/Calls");
            req.Headers.TryAddWithoutValidation("Authorization", $"Zoho-oauthtoken {token}");
            req.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using var resp = await client.SendAsync(req, ct);
            var respBody = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                Log.Logger.Warning("[CRM] Internal call POST {Status}: {Body}", (int)resp.StatusCode, respBody);
                return null;
            }

            try
            {
                using var doc = JsonDocument.Parse(respBody);
                if (doc.RootElement.TryGetProperty("data", out var data)
                    && data.GetArrayLength() > 0
                    && data[0].TryGetProperty("details", out var details)
                    && details.TryGetProperty("id", out var id))
                    return id.GetString();
            }
            catch (Exception ex)
            {
                Log.Logger.Debug(ex, "[CRM] Could not parse Call id from {Body}", respBody);
            }

            return null;
        }

        private static async Task<string?> FindCrmContactByPhoneAsync(HttpClient client, string token, string crmBase, string phone, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(phone))
                return null;

            var digits = new string(phone.Where(char.IsDigit).ToArray());
            if (digits.Length <= 6)
                return null;

            var encoded = Uri.EscapeDataString(phone);
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{crmBase}/Contacts/search?phone={encoded}");
            req.Headers.TryAddWithoutValidation("Authorization", $"Zoho-oauthtoken {token}");
            using var resp = await client.SendAsync(req, ct);

            if (!resp.IsSuccessStatusCode)
                return null;

            var json = await resp.Content.ReadAsStringAsync(ct);
            if (string.IsNullOrWhiteSpace(json))
                return null;

            using var doc = JsonDocument.Parse(json);

            if (doc.RootElement.TryGetProperty("data", out var data) && data.GetArrayLength() > 0)
                return data[0].TryGetProperty("id", out var id) ? id.GetString() : null;

            return null;
        }
    }

    internal static class ClickToDialKeyHelper
    {
        internal const string MasterKeyConfigPath = "Zoho:Security:ClickToDialMasterKey";

        public static string GenerateUserKey(string masterKey, string userId)
        {
            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(masterKey));
            var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(userId));
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        public static bool ValidateUserKey(string masterKey, string userId, string providedKey)
        {
            if (string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(providedKey))
                return false;

            var expected = GenerateUserKey(masterKey, userId);
            return string.Equals(expected, providedKey, StringComparison.Ordinal);
        }

        /// <summary>
        /// Config <c>Zoho:Security:ClickToDialMasterKey</c>, then UsersMasterKeyPath file.
        /// </summary>
        public static async Task<string?> ResolveMasterKeyAsync(IConfiguration configuration, CancellationToken ct = default)
        {
            var masterKey = configuration[MasterKeyConfigPath];
            if (!string.IsNullOrEmpty(masterKey))
                return masterKey;

            try
            {
                var usersKeyPath = configuration["Zoho:Security:UsersMasterKeyPath"];
                if (!string.IsNullOrWhiteSpace(usersKeyPath) && File.Exists(usersKeyPath))
                {
                    try
                    {
                        var fileText = await File.ReadAllTextAsync(usersKeyPath, ct).ConfigureAwait(false);
                        if (TryParseMasterKey(fileText, out var fromFile) && !string.IsNullOrEmpty(fromFile))
                        {
                            Log.Logger.Information("[ClickToDial] Loaded master key from UsersMasterKeyPath ({Path})", usersKeyPath);
                            return fromFile;
                        }

                        Log.Logger.Warning("[ClickToDial] UsersMasterKeyPath file found but no MasterKey property could be extracted ({Path})", usersKeyPath);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception exFile)
                    {
                        Log.Logger.Warning(exFile, "[ClickToDial] Failed to read/parse UsersMasterKeyPath ({Path})", usersKeyPath);
                    }
                }
                else
                {
                    Log.Logger.Debug("[ClickToDial] No ClickToDialMasterKey in configuration and UsersMasterKeyPath either missing or file does not exist.");
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Log.Logger.Warning(ex, "[ClickToDial] Unexpected error while attempting to load master key from filesystem fallback.");
            }

            return null;
        }

        public static string ExtractProvidedKey(HttpRequest request, IFormCollection? form)
        {
            var key = request.Query["key"].ToString();
            if (string.IsNullOrEmpty(key) && form != null && form.TryGetValue("key", out var formKey))
                key = formKey.ToString();
            if (string.IsNullOrEmpty(key) && request.Headers.TryGetValue("key", out var headerKey) && !string.IsNullOrWhiteSpace(headerKey))
                key = headerKey.ToString();
            if (string.IsNullOrEmpty(key))
            {
                var auth = request.Query["authorizationparam"].ToString();
                if (string.IsNullOrEmpty(auth) && form != null && form.TryGetValue("authorizationparam", out var formAuth))
                    auth = formAuth.ToString();
                key = TryParseAuthorizationParamKey(auth) ?? string.Empty;
            }

            return key ?? string.Empty;
        }

        public static string ExtractZohoUser(HttpRequest request, IFormCollection? form)
        {
            var user = request.Query["zohouser"].ToString();
            if (string.IsNullOrEmpty(user) && form != null && form.TryGetValue("zohouser", out var formUser))
                user = formUser.ToString();
            return user ?? string.Empty;
        }

        public static async Task<IResult?> UnauthorizedIfInvalidAsync(
            HttpRequest request,
            IFormCollection? form,
            IConfiguration configuration,
            CancellationToken ct,
            string logTag)
        {
            var zohoUser = ExtractZohoUser(request, form);
            var providedKey = ExtractProvidedKey(request, form);
            var masterKey = await ResolveMasterKeyAsync(configuration, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(masterKey)
                || string.IsNullOrEmpty(providedKey)
                || string.IsNullOrWhiteSpace(zohoUser)
                || !ValidateUserKey(masterKey, zohoUser, providedKey))
            {
                Log.Logger.Warning("{Tag} Unauthorized attempt for {ZohoUser}", logTag, zohoUser);
                return Results.Json(new { success = false, error = "Unauthorized" }, statusCode: StatusCodes.Status401Unauthorized);
            }

            return null;
        }

        /// <summary>
        /// PhoneBridge call-control (hangup/hold/mute/…) often POSTs <c>callrefid</c> only —
        /// no key and no zohouser (Zoho v3 hungupuri). Accept a per-user key when present;
        /// otherwise accept a currently live callrefid (unguessable 32-char token).
        /// </summary>
        public static async Task<IResult?> UnauthorizedIfInvalidCallControlAsync(
            HttpRequest request,
            IFormCollection? form,
            string? callrefid,
            IConfiguration configuration,
            CancellationToken ct,
            string logTag)
        {
            var zohoUser = ExtractZohoUser(request, form);
            var providedKey = ExtractProvidedKey(request, form);

            if (!string.IsNullOrEmpty(providedKey) && !string.IsNullOrWhiteSpace(zohoUser))
                return await UnauthorizedIfInvalidAsync(request, form, configuration, ct, logTag)
                    .ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(callrefid) && IsLiveCallrefid(callrefid))
            {
                Log.Logger.Information(
                    "{Tag} Auth via live callrefid (Zoho sent no key/zohouser) id={Id}",
                    logTag, callrefid);
                return null;
            }

            Log.Logger.Warning(
                "{Tag} Unauthorized attempt for {ZohoUser} callrefid={Id} hasKey={HasKey}",
                logTag, zohoUser, callrefid ?? "", !string.IsNullOrEmpty(providedKey));
            return Results.Json(new { success = false, error = "Unauthorized" }, statusCode: StatusCodes.Status401Unauthorized);
        }

        public static bool IsLiveCallrefid(string? id)
        {
            if (string.IsNullOrWhiteSpace(id))
                return false;

            if (Program.ApiCallIdToPbxKeys.TryGetValue(id, out var keys) && keys != null && !keys.IsEmpty)
                return true;
            if (Program.ActiveAgentChannelByRecordedId.ContainsKey(id))
                return true;
            if (Program.ActiveExternalChannelByRecordedId.ContainsKey(id))
                return true;
            return false;
        }

        private static string? TryParseAuthorizationParamKey(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return null;

            try
            {
                using var doc = JsonDocument.Parse(raw);
                var root = doc.RootElement;
                var name = root.TryGetProperty("name", out var n) ? n.GetString() : null;
                var value = root.TryGetProperty("value", out var v) ? v.GetString() : null;
                if (string.Equals(name, "key", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(value))
                    return value;
            }
            catch (JsonException)
            {
            }

            return null;
        }

        private static bool TryParseMasterKey(string? fileText, out string? key)
        {
            key = null;
            if (string.IsNullOrWhiteSpace(fileText))
                return false;

            try
            {
                var data = JsonSerializer.Deserialize<Dictionary<string, string>>(fileText);
                if (data != null && data.TryGetValue("MasterKey", out var fromJson) && !string.IsNullOrEmpty(fromJson))
                {
                    key = fromJson;
                    return true;
                }
            }
            catch (JsonException)
            {
            }

            var m = Regex.Match(fileText, @"""MasterKey""\s*:\s*""([^""]+)""", RegexOptions.IgnoreCase);
            if (m.Success && m.Groups.Count > 1)
            {
                key = m.Groups[1].Value;
                return true;
            }

            return false;
        }
    }

    internal class InMemoryUserCache : IUserCache
    {
        private readonly ConcurrentDictionary<string, string> _cache = new();

        public bool TryGetValue(string extension, out string? user) => _cache.TryGetValue(extension, out user);
        public void Add(string extension, string user) => _cache[extension] = user;
        public void Clear() => _cache.Clear();
    }

    internal class FileSystemTokenStore : ITokenStore
    {
        private readonly IFileSystem _fileSystem;
        private readonly string _tokenFilePath;
        private readonly TimeSpan _diskReadThrottle;
        private TokenResponse? _cachedTokens;
        private DateTime _lastDiskRead = DateTime.MinValue;
        private readonly object _lock = new();

        public FileSystemTokenStore(IConfiguration configuration, IFileSystem fileSystem)
        {
            _fileSystem = fileSystem;
            _tokenFilePath = configuration["Zoho:TokenFilePath"] ?? throw new InvalidOperationException("Missing Zoho:TokenFilePath");
            _diskReadThrottle = TimeSpan.FromSeconds(configuration.GetValue<int>("Zoho:DiskReadThrottleSeconds", 30));
        }

        public async Task<TokenResponse?> GetTokensAsync(string? accountCode = null, CancellationToken ct = default)
        {
            lock (_lock)
            {
                if (_cachedTokens != null)
                    return _cachedTokens;

                if (DateTime.UtcNow - _lastDiskRead < _diskReadThrottle)
                {
                    Log.Logger.Debug("[Zoho] Throttling disk read for tokens; using cache or null");
                    return _cachedTokens;
                }
            }

            if (!_fileSystem.Exists(_tokenFilePath))
                return null;

            try
            {
                var json = await _fileSystem.ReadAllTextAsync(_tokenFilePath, ct);
                var tokens = JsonSerializer.Deserialize<TokenResponse>(json);
                lock (_lock)
                {
                    if (tokens != null)
                    {
                        _cachedTokens = tokens;
                        _lastDiskRead = DateTime.UtcNow;
                    }
                }
                return tokens;
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex, "[Zoho] Failed to read tokens from disk: {Path}", _tokenFilePath);
                return null;
            }
        }

        public async Task SaveTokensAsync(TokenResponse tokens, string? accountCode = null, CancellationToken ct = default)
        {
            try
            {
                lock (_lock)
                {
                    _cachedTokens = tokens;
                }

                var payload = JsonSerializer.Serialize(tokens, SharedJsonOptions.Instance);
                await _fileSystem.WriteAllTextAsync(_tokenFilePath, payload, ct);
                Log.Logger.Debug("[Zoho] Successfully saved tokens to {Path}", _tokenFilePath);
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex, "[Zoho] Failed to persist tokens to {Path}: {Message}", _tokenFilePath, ex.Message);
            }
        }
    }

    internal class DatabaseTokenStore : ITokenStore
    {
        private readonly IDatabaseAccess _db;
        private readonly TimeSpan _cacheThrottle;
        private readonly ConcurrentDictionary<string, (TokenResponse tokens, DateTime fetchedAt)> _cache = new();

        public DatabaseTokenStore(IDatabaseAccess db, IConfiguration config)
        {
            _db = db;
            _cacheThrottle = TimeSpan.FromSeconds(config.GetValue<int>("Zoho:DiskReadThrottleSeconds", 30));
        }

        private readonly SemaphoreSlim _schemaLock = new(1, 1);
        private bool _schemaReady;

        // MySQL 1060 ER_DUP_FIELDNAME. ExecuteAsync wraps MySqlException, so the
        // outer message is "Failed to execute non-query" — never "Duplicate column".
        private static bool IsDuplicateColumn(Exception ex)
        {
            for (var e = ex; e != null; e = e.InnerException)
            {
                if (e is DatabaseAccessException dae && dae.ErrorCode == 1060)
                    return true;
                if (e is MySqlException mysql && mysql.Number == 1060)
                    return true;
                if (e.Message.Contains("Duplicate column", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private async Task<bool> TokenColumnExistsAsync(string column, CancellationToken _)
        {
            const string sql = @"SELECT COUNT(*) FROM information_schema.COLUMNS
                WHERE TABLE_SCHEMA = DATABASE()
                  AND TABLE_NAME = 'zoho_tokens'
                  AND COLUMN_NAME = @col";
            try
            {
                var result = await _db.ExecuteScalarAsync(sql, cmd =>
                {
                    cmd.Parameters.AddWithValue("@col", column);
                }).ConfigureAwait(false);
                return Convert.ToInt64(result ?? 0L) > 0;
            }
            catch (Exception ex)
            {
                Log.Logger.Debug(ex, "[Zoho] Could not check zoho_tokens.{Column}; will try ALTER", column);
                return false;
            }
        }

        private async Task EnsureDomainColumnsAsync(CancellationToken ct)
        {
            if (_schemaReady)
                return;
            await _schemaLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_schemaReady)
                    return;

                foreach (var (column, definition) in new[]
                {
                    ("location", "VARCHAR(16) NULL"),
                    ("accounts_url", "VARCHAR(255) NULL"),
                    ("api_domain", "VARCHAR(255) NULL"),
                })
                {
                    if (await TokenColumnExistsAsync(column, ct).ConfigureAwait(false))
                        continue;

                    try
                    {
                        await _db.ExecuteAsync(
                            $"ALTER TABLE zoho_tokens ADD COLUMN `{column}` {definition}",
                            null).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (IsDuplicateColumn(ex))
                    {
                        // already migrated (this process raced another instance)
                    }
                }
                _schemaReady = true;
            }
            finally
            {
                _schemaLock.Release();
            }
        }

        private static string? OptionalString(System.Data.Common.DbDataReader r, string column)
        {
            try
            {
                var i = r.GetOrdinal(column);
                return r.IsDBNull(i) ? null : r.GetString(i);
            }
            catch (IndexOutOfRangeException)
            {
                return null;
            }
        }

        public async Task<TokenResponse?> GetTokensAsync(string? accountCode = null, CancellationToken ct = default)
        {
            try
            {
                await EnsureDomainColumnsAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Columns may already exist; do not block token reads on a migration miss.
                Log.Logger.Warning(ex, "[Zoho] Schema ensure failed; attempting token read anyway");
            }

            var cacheKey = accountCode ?? "__default__";
            if (_cache.TryGetValue(cacheKey, out var entry) && DateTime.UtcNow - entry.fetchedAt < _cacheThrottle)
            {
                Log.Logger.Debug("[Zoho] Throttling DB token read (accountCode={Key}); using cache", cacheKey);
                return entry.tokens;
            }

            try
            {
                // Never fall back to "most recently issued" token — that silently picks the wrong tenant.
                if (string.IsNullOrWhiteSpace(accountCode))
                {
                    Log.Logger.Error("[Zoho] GetTokensAsync called without accountCode — refusing latest-token fallback");
                    return null;
                }

                const string sqlByKey = @"SELECT account_code, access_token, refresh_token, expires_in, issued_at,
                    location, accounts_url, api_domain
                    FROM zoho_tokens WHERE account_code = @key LIMIT 1";

                await using var dbReader = await _db.ExecuteReaderAsync(sqlByKey, cmd =>
                {
                    cmd.Parameters.AddWithValue("@key", accountCode.Trim());
                });

                if (!await dbReader.Reader.ReadAsync(ct))
                    return null;

                var r = dbReader.Reader;
                var dbAccountCode = r.IsDBNull(r.GetOrdinal("account_code")) ? accountCode : r.GetString("account_code");
                var tokens = new TokenResponse
                {
                    AccessToken  = r.IsDBNull(r.GetOrdinal("access_token"))  ? null : r.GetString("access_token"),
                    RefreshToken = r.IsDBNull(r.GetOrdinal("refresh_token")) ? null : r.GetString("refresh_token"),
                    ExpiresIn    = r.GetInt32("expires_in"),
                    IssuedAt     = DateTime.SpecifyKind(r.GetDateTime("issued_at"), DateTimeKind.Utc),
                    AccountCode  = dbAccountCode,
                    Location     = OptionalString(r, "location"),
                    AccountsUrl  = OptionalString(r, "accounts_url"),
                    ApiDomain    = OptionalString(r, "api_domain"),
                };

                _cache[cacheKey] = (tokens, DateTime.UtcNow);
                return tokens;
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex, "[Zoho] Failed to read tokens from DB (accountCode={Key})", cacheKey);
                return null;
            }
        }

        public async Task SaveTokensAsync(TokenResponse tokens, string? accountCode = null, CancellationToken ct = default)
        {
            try
            {
                await EnsureDomainColumnsAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Logger.Warning(ex, "[Zoho] Schema ensure failed; attempting token save anyway");
            }

            var key      = accountCode ?? "default";
            var cacheKey = accountCode ?? "__default__";

            _cache[cacheKey] = (tokens, DateTime.UtcNow);
            // Invalidate the __default__ alias whenever any account-specific token is saved,
            // so GetTokensAsync(null) re-reads from DB and picks up the new token.
            if (cacheKey != "__default__")
                _cache.TryRemove("__default__", out _);

            const string sql = @"INSERT INTO zoho_tokens (account_code, access_token, refresh_token, expires_in, issued_at, location, accounts_url, api_domain)
                VALUES (@key, @at, @rt, @ei, @ia, @loc, @acc, @api)
                ON DUPLICATE KEY UPDATE
                    access_token  = @at,
                    refresh_token = COALESCE(@rt, refresh_token),
                    expires_in    = @ei,
                    issued_at     = @ia,
                    location      = COALESCE(@loc, location),
                    accounts_url  = COALESCE(@acc, accounts_url),
                    api_domain    = COALESCE(@api, api_domain)";

            try
            {
                await _db.ExecuteAsync(sql, cmd =>
                {
                    cmd.Parameters.AddWithValue("@key", key);
                    cmd.Parameters.AddWithValue("@at", (object?)tokens.AccessToken  ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@rt", (object?)tokens.RefreshToken ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@ei", tokens.ExpiresIn);
                    cmd.Parameters.AddWithValue("@ia", tokens.IssuedAt.ToUniversalTime());
                    cmd.Parameters.AddWithValue("@loc", (object?)tokens.Location ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@acc", (object?)tokens.AccountsUrl ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@api", (object?)tokens.ApiDomain ?? DBNull.Value);
                });
                Log.Logger.Debug("[Zoho] Saved tokens to DB (accountCode={Key} location={Loc} api_domain={Api})",
                    key, tokens.Location ?? "", tokens.ApiDomain ?? "");
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex, "[Zoho] Failed to save tokens to DB (accountCode={Key})", key);
            }
        }
    }

    internal class ConfigurationCredentialProvider : IZohoCredentialProvider
    {
        private readonly IConfiguration _configuration;

        public ConfigurationCredentialProvider(IConfiguration configuration)
        {
            _configuration = configuration;
        }

        public Task<(string ClientId, string ClientSecret, string? RedirectUri)> GetCredentialsAsync(string? accountCode = null, CancellationToken ct = default)
        {
            var clientId     = _configuration["Zoho:ClientId"]     ?? throw new InvalidOperationException("Missing Zoho:ClientId");
            var clientSecret = _configuration["Zoho:ClientSecret"] ?? throw new InvalidOperationException("Missing Zoho:ClientSecret");
            var redirectUri  = _configuration["Zoho:RedirectUri"];
            return Task.FromResult((clientId, clientSecret, redirectUri));
        }
    }

    internal class DatabaseCredentialProvider : IZohoCredentialProvider
    {
        private readonly IDatabaseAccess _db;
        private readonly IConfiguration _configuration;

        public DatabaseCredentialProvider(IDatabaseAccess db, IConfiguration configuration)
        {
            _db = db;
            _configuration = configuration;
        }

        public async Task<(string ClientId, string ClientSecret, string? RedirectUri)> GetCredentialsAsync(string? accountCode = null, CancellationToken ct = default)
        {
            if (accountCode != null)
            {
                try
                {
                    const string sql = "SELECT client_id, client_secret, redirect_uri FROM zoho_credentials WHERE account_code = @ac LIMIT 1";
                    var result = await _db.ExecuteReaderAsync(sql, cmd => cmd.Parameters.AddWithValue("@ac", accountCode));
                    await using var conn   = result.Conn;
                    await using var reader = result.Reader;
                    if (await reader.ReadAsync(ct))
                    {
                        var dbClientId     = reader.GetString(0);
                        var dbClientSecret = reader.GetString(1);
                        var dbRedirectUri  = reader.IsDBNull(2) ? null : reader.GetString(2);
                        if (!string.IsNullOrWhiteSpace(dbClientId) && !string.IsNullOrWhiteSpace(dbClientSecret))
                            return (dbClientId, dbClientSecret, dbRedirectUri);
                    }
                }
                catch (Exception ex)
                {
                    Log.Logger.Warning(ex, "[Zoho] Failed to read credentials from DB for accountCode={AccountCode}; falling back to config", accountCode);
                }
            }

            // Fall back to appsettings.json
            var clientId     = _configuration["Zoho:ClientId"]     ?? throw new InvalidOperationException("Missing Zoho:ClientId");
            var clientSecret = _configuration["Zoho:ClientSecret"] ?? throw new InvalidOperationException("Missing Zoho:ClientSecret");
            var redirectUri  = _configuration["Zoho:RedirectUri"];
            return (clientId, clientSecret, redirectUri);
        }
    }

    internal class FileSystem : IFileSystem
    {
        public Task<string> ReadAllTextAsync(string path, CancellationToken ct = default) => File.ReadAllTextAsync(path, ct);

        public Task WriteAllTextAsync(string path, string content, CancellationToken ct = default)
        {
            // Ensure parent dir exists so regeneration under /opt/zoho (or any configured path)
            // never fails with DirectoryNotFoundException.
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            return File.WriteAllTextAsync(path, content, ct);
        }

        public bool Exists(string path) => File.Exists(path);
    }

    internal class FileSystemSecurityKeyProvider : ISecurityKeyProvider
    {
        private readonly IFileSystem _fileSystem;
        private readonly string _masterKeyPath;

        // Pre-/opt/zoho default (source checkout path). A fresh /opt/zoho install with no
        // configured path must not silently mint a NEW master key if the real production key
        // still lives here — every already-registered per-user click-to-dial key is derived
        // from the master key, so a new one invalidates all of them (401s on /clicktodial).
        private const string LegacyMasterKeyPath = "/zoho/usersMasterKey.json";

        public FileSystemSecurityKeyProvider(IConfiguration configuration, IFileSystem fileSystem)
        {
            _fileSystem = fileSystem;
            // Prefer config; fall back to the install-dir default so regeneration always targets a migratable location.
            var configured = configuration["Zoho:Security:UsersMasterKeyPath"];
            _masterKeyPath = string.IsNullOrWhiteSpace(configured)
                ? "/opt/zoho/usersMasterKey.json"
                : configured;
        }

        public async Task<string> GetMasterKeyAsync(CancellationToken ct = default)
        {
            if (_fileSystem.Exists(_masterKeyPath))
            {
                var json = await _fileSystem.ReadAllTextAsync(_masterKeyPath, ct);
                var data = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
                if (data != null && data.TryGetValue("MasterKey", out var key2) && !string.IsNullOrEmpty(key2))
                {
                    return key2;
                }
            }
            else if (!string.Equals(_masterKeyPath, LegacyMasterKeyPath, StringComparison.OrdinalIgnoreCase)
                      && _fileSystem.Exists(LegacyMasterKeyPath))
            {
                // Nothing at the configured/default path yet, but the legacy location has a key —
                // migrate it instead of minting a new one that would orphan every registered
                // click-to-dial key.
                var legacyJson = await _fileSystem.ReadAllTextAsync(LegacyMasterKeyPath, ct);
                var legacyData = JsonSerializer.Deserialize<Dictionary<string, string>>(legacyJson);
                if (legacyData != null && legacyData.TryGetValue("MasterKey", out var legacyKey) && !string.IsNullOrEmpty(legacyKey))
                {
                    await _fileSystem.WriteAllTextAsync(_masterKeyPath, legacyJson, ct);
                    Log.Logger.Information(
                        "[ClickToDial] Migrated master key from legacy path {Legacy} to {Path}",
                        LegacyMasterKeyPath, _masterKeyPath);
                    return legacyKey;
                }
            }

            var newKey = Guid.NewGuid().ToString("N");
            var payload = JsonSerializer.Serialize(new { MasterKey = newKey }, SharedJsonOptions.Instance);
            await _fileSystem.WriteAllTextAsync(_masterKeyPath, payload, ct);
            Log.Logger.Warning(
                "[ClickToDial] No master key found at {Path} or legacy {Legacy} — generated a NEW key. " +
                "Every previously-registered per-user click-to-dial key is now invalid until users are re-enabled.",
                _masterKeyPath, LegacyMasterKeyPath);
            return newKey;
        }
    }

    public class ZohoTokenRefresher : BackgroundService
    {
        private readonly IHelpers _helpers;
        private readonly IDatabaseAccess _db;
        private readonly Microsoft.Extensions.Logging.ILogger<ZohoTokenRefresher> _logger;
        private readonly TimeSpan _refreshInterval = TimeSpan.FromMinutes(25);

        public ZohoTokenRefresher(IHelpers helpers, IDatabaseAccess db, Microsoft.Extensions.Logging.ILogger<ZohoTokenRefresher> logger)
        {
            _helpers = helpers;
            _db = db;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _logger.LogInformation("[Zoho] Background token refresher started. Interval={Interval}", _refreshInterval);

            while (!stoppingToken.IsCancellationRequested)
            {
                var accountCodes = await GetAccountCodesAsync(stoppingToken);

                foreach (var accountCode in accountCodes)
                {
                    try
                    {
                        var token = await _helpers.GetValidAccessTokenAsync(accountCode, stoppingToken);
                        _logger.LogInformation("[Zoho] Background refresh completed for {AccountCode}. Token={TokenSnippet}...",
                            accountCode, token?.Length > 8 ? token.Substring(0, 8) : "null");
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "[Zoho] Background refresh failed for {AccountCode}.", accountCode);
                    }
                }

                try
                {
                    await Task.Delay(_refreshInterval, stoppingToken);
                }
                catch (TaskCanceledException)
                {
                    break;
                }
            }

            _logger.LogInformation("[Zoho] Background token refresher stopped.");
        }

        private async Task<List<string>> GetAccountCodesAsync(CancellationToken ct)
        {
            var codes = await _helpers.GetKnownAccountCodesAsync(ct);
            await WarnOnOrphanedTokensAsync(codes, ct);
            return codes;
        }

        private async Task WarnOnOrphanedTokensAsync(List<string> knownAccountCodes, CancellationToken ct)
        {
            try
            {
                var result = await _db.ExecuteReaderAsync(
                    "SELECT account_code FROM zoho_tokens WHERE account_code IS NOT NULL",
                    null);
                await using var conn = result.Conn;
                await using var reader = result.Reader;
                while (await reader.ReadAsync(ct))
                {
                    if (reader.IsDBNull(0))
                        continue;

                    var tokenAccountCode = reader.GetString(0);
                    if (!knownAccountCodes.Contains(tokenAccountCode))
                    {
                        _logger.LogWarning(
                            "[Zoho] zoho_tokens has account_code={AccountCode} with no matching row in zoho_credentials; it will not be auto-refreshed.",
                            tokenAccountCode);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Zoho] Failed to check zoho_tokens for orphaned account codes.");
            }
        }
    }
}
