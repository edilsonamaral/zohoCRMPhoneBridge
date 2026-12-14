using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using Sufficit.Asterisk.Manager;
using Sufficit.Asterisk.Manager.Action;
using Sufficit.Asterisk.Manager.Connection;
namespace AsteriskZoho
{
    internal static partial class MapPostExtensions
    {
        [GeneratedRegex(@"\d{6,12}")]
        private static partial Regex ZohoNumericIdRegex();

        [GeneratedRegex(@"(\d{2,6})$")]
        private static partial Regex ExtensionDigitsRegex();

        [GeneratedRegex(@"(?:^|&)([^=]+)=([^&]*)")]
        private static partial Regex KvMatchesRegex();

        [GeneratedRegex(@"^\d+$")]
        private static partial Regex NumericIdRegex();

        [GeneratedRegex(@"[^A-Za-z0-9 \-_.]")]
        private static partial Regex SanitizeRegex();



        [GeneratedRegex(@"\s+")]
        private static partial Regex CollapseWhitespaceRegex();

        // NANP regex: optional +1 or 1 prefix, then 10 digits where
        // area code = [2-9] followed by two digits that are NOT both 1 (excludes N11 service codes like 911),
        // exchange = [2-9] followed by two digits,
        // rejects fictitious numbers: 555-555-xxxx and any NPA-555-01xx.
        [GeneratedRegex(@"^(?:\+?1)?(?!555555)([2-9](?!11)\d{2})(?!55501)([2-9]\d{2})(\d{4})$")]
        private static partial Regex UsaPhoneRegex();

        // Internal extensions are always 3-4 digits — never fewer (1-2 digit destinations
        // are feature codes, not extensions) and never more.
        [GeneratedRegex(@"^\d{3,4}$")]
        private static partial Regex InternalExtensionRegex();

        private static readonly TimeSpan ClickToDialDedupeWindow = TimeSpan.FromSeconds(5);

private static string SanitizePhoneNumber(string?  rawNumber)
{
    if (string.IsNullOrWhiteSpace(rawNumber))
        return string.Empty;

    // Remove URL encoding artifacts and normalize
    var cleaned = rawNumber. Trim();
    
    // Handle URL-encoded plus sign variants (%2B, %252B, 2B prefix)
    if (cleaned.StartsWith("%2B", StringComparison. OrdinalIgnoreCase))
    {
        cleaned = "+" + cleaned.Substring(3);
    }
    else if (cleaned.StartsWith("%252B", StringComparison.OrdinalIgnoreCase))
    {
        cleaned = "+" + cleaned.Substring(5);
    }
    else if (cleaned.StartsWith("2B", StringComparison.OrdinalIgnoreCase) && cleaned.Length > 2)
    {
        // Remove "2B" prefix (common URL encoding artifact for "+")
        cleaned = cleaned. Substring(2);
    }
    
    // Remove any remaining non-digit characters except leading +
    bool hasLeadingPlus = cleaned.StartsWith("+");
    cleaned = System.Text.RegularExpressions.Regex.Replace(
        cleaned,
        @"[^\d]",
        ""
    );
    
    if (hasLeadingPlus && ! string.IsNullOrEmpty(cleaned))
    {
        cleaned = "+" + cleaned;
    }

    return cleaned;
}

        /// <summary>
        /// Destination cannot be originated: empty, contains letters (e.g. 123dswcdw2342),
        /// or is not a 10-digit NANP number (including fictitious 555-555-xxxx).
        /// Letters must be detected on the raw value — SanitizePhoneNumber strips them,
        /// which would otherwise turn garbage into a shorter digit string (or even a
        /// coincidental valid NANP number).
        /// </summary>
        private static bool IsInvalidClickToDialDestination(string? raw, string? sanitized)
        {
            if (string.IsNullOrWhiteSpace(sanitized))
                return true;
            if (!string.IsNullOrWhiteSpace(raw) && raw.Any(char.IsLetter))
                return true;
            return !UsaPhoneRegex().IsMatch(sanitized);
        }

        /// <summary>
        /// True if <paramref name="extension"/> (2-4 digits) is an active extension belonging
        /// to the same tenant (accountcode) as the calling <paramref name="zohoUser"/>. This is
        /// the only thing that lets a short, non-NANP destination past click-to-dial validation —
        /// it must be a real, active extension for THIS tenant, not merely short-looking, so it
        /// can't be used to dial another tenant's extension or an unprovisioned number.
        /// </summary>
        private static async Task<bool> IsActiveExtensionForCallerTenantAsync(
            IDatabaseAccess databaseAccess, string zohoUser, string extension)
        {
            try
            {
                const string sql = @"
SELECT 1 FROM zoho_users caller
JOIN zoho_users target ON target.accountcode = caller.accountcode
WHERE (caller.zoho_user = @user OR caller.email = @user)
  AND target.extension = @ext
  AND target.active = 1
LIMIT 1;";
                var result = await databaseAccess.ExecuteScalarAsync(sql, cmd =>
                {
                    cmd.Parameters.AddWithValue("@user", zohoUser);
                    cmd.Parameters.AddWithValue("@ext", extension);
                });
                return result != null && result != DBNull.Value;
            }
            catch (Exception ex)
            {
                Log.Logger.Warning(ex, "[ClickToDial] Tenant extension lookup failed for zohouser={ZohoUser} ext={Ext}", zohoUser, extension);
                return false;
            }
        }


/// <summary>
/// Checks if this click-to-dial request is a duplicate within the deduplication window. 
/// Returns true if duplicate (should be ignored), false if new request.
/// </summary>
private static bool IsDuplicateClickToDialRequest(string zohoUser, string toNumber)
{
    var dedupeKey = $"{zohoUser}:{toNumber}";
    var now = DateTime.UtcNow;

    // Cleanup old entries (older than 2x the window to avoid memory leak)
    var cutoff = now.AddSeconds(-ClickToDialDedupeWindow.TotalSeconds * 2);
    foreach (var kvp in Program.RecentClickToDialRequests.ToArray())
    {
        if (kvp.Value < cutoff)
        {
            Program.RecentClickToDialRequests.TryRemove(kvp.Key, out _);
        }
    }

    // Check if we've seen this exact request recently
    if (Program.RecentClickToDialRequests.TryGetValue(dedupeKey, out var lastRequestTime))
    {
        if (now - lastRequestTime < ClickToDialDedupeWindow)
        {
            return true; // Duplicate - should be ignored
        }
    }

    // Record this request (use AddOrUpdate in case of race)
    Program.RecentClickToDialRequests[dedupeKey] = now;
    return false; // New request - process it
}


        private static string GetZohoFrom(string? extensionNumber, string? extensionForPbx)
        {
            if (!string.IsNullOrEmpty(extensionNumber))
                return extensionNumber!;
            if (!string.IsNullOrEmpty(extensionForPbx))
            {
                var m = ExtensionDigitsRegex().Match(extensionForPbx!);
                if (m.Success)
                    return m.Groups[1].Value;
                var digits = new string(extensionForPbx!.Where(char.IsDigit).ToArray());
                if (!string.IsNullOrEmpty(digits))
                {
                    if (digits.Length <= 6) return digits;
                    return digits.Substring(digits.Length - 6);
                }
            }
            return string.Empty;
        }

        private static string GetNumericPeer(string? extensionForPbx, string? extensionNumber)
        {
            if (!string.IsNullOrWhiteSpace(extensionNumber) && NumericIdRegex().IsMatch(extensionNumber))
                return extensionNumber!;

            if (!string.IsNullOrWhiteSpace(extensionForPbx))
            {
                var m = ExtensionDigitsRegex().Match(extensionForPbx!);
                if (m.Success) return m.Groups[1].Value;
                var digits = new string(extensionForPbx!.Where(char.IsDigit).ToArray());
                if (!string.IsNullOrEmpty(digits)) return digits;
            }

            return string.Empty;
        }

        // Logs incoming /clicktodial request and recovers zohouser/key when possible.
        private static async Task<(IFormCollection? form, string zohoUser, string providedKey)> LogAndNormalizeClickToDialRequest(HttpContext ctx, string zohoUser, string providedKey)
        {
            IFormCollection? form = null;
            try
            {
                ctx.Request.EnableBuffering();

                try
                {
                    var headersPreview = new List<string>();
                    foreach (var h in ctx.Request.Headers)
                        headersPreview.Add($"{h.Key}: {string.Join(",", h.Value.ToArray())}");
                    Log.Logger.Information("[ClickToDial] Incoming headers:\n{Headers}", string.Join("\n", headersPreview.ToArray()));
                }
                catch (Exception ex)
                {
                    Log.Logger.Warning(ex, "[ClickToDial] Failed to enumerate/request headers for logging");
                }

                if (ctx.Request.HasFormContentType)
                {
                    form = await ctx.Request.ReadFormAsync();
                    var fields = new List<string>();
                    foreach (var k in form.Keys)
                    {
                        var keyName = k ?? string.Empty;
                        if (string.IsNullOrEmpty(keyName)) { fields.Add("<empty-key>"); continue; }
                        if (form.TryGetValue(keyName, out var val))
                        {
                            var vstr = val.ToString();
                            var masked = vstr;
                            if (!string.IsNullOrEmpty(masked) && masked.Length > 40)
                                masked = masked.Substring(0, 8) + "...(masked)";
                            fields.Add($"{keyName}={masked}");
                        }
                        else fields.Add($"{keyName}=<missing>");
                    }
                    Log.Logger.Information("[ClickToDial] Incoming form fields: {Form}", string.Join("&", fields.ToArray()));

                    if (string.IsNullOrEmpty(zohoUser) && form.TryGetValue("zohouser", out var zVal)) zohoUser = zVal.ToString() ?? string.Empty;
                    if (string.IsNullOrEmpty(providedKey) && form.TryGetValue("key", out var kVal)) providedKey = kVal.ToString() ?? string.Empty;
                }
                else
                {
                    using var reader = new StreamReader(ctx.Request.Body, leaveOpen: true);
                    ctx.Request.Body.Position = 0;
                    var raw = await reader.ReadToEndAsync();
                    ctx.Request.Body.Position = 0;
                    var rawPreview = raw;
                    if (!string.IsNullOrEmpty(rawPreview) && rawPreview.Length > 1024) rawPreview = rawPreview.Substring(0, 1024) + "...(truncated)";
                    Log.Logger.Information("[ClickToDial] Raw request body (first 1KB): {Body}", rawPreview);

                    if (string.IsNullOrEmpty(zohoUser))
                    {
                        var kvMatches = KvMatchesRegex().Matches(raw ?? "");
                        foreach (Match m in kvMatches)
                        {
                            if (m.Groups.Count >= 3)
                            {
                                var k = Uri.UnescapeDataString(m.Groups[1].Value ?? "");
                                var v = Uri.UnescapeDataString(m.Groups[2].Value ?? "");
                                if (k.Equals("zohouser", StringComparison.OrdinalIgnoreCase)) { zohoUser = v ?? string.Empty; break; }
                            }
                        }
                    }
                }

                if (string.IsNullOrEmpty(providedKey))
                {
                    if (ctx.Request.Headers.TryGetValue("key", out var keyHeader) && !string.IsNullOrWhiteSpace(keyHeader))
                        providedKey = keyHeader.ToString();
                }

                // Recover numeric Zoho id when placeholder passed
                var userFieldIndicators = new[] { "user", "id", "zoho", "zohouser" };
                var phoneFieldBlacklist = new[] { "tonumber", "to", "from", "caller", "number", "phone", "mobile", "msisdn" };

                if (!string.IsNullOrEmpty(zohoUser) && (zohoUser.Contains("{") || zohoUser.Contains("}")))
                {
                    string? recovered = null;
                    if (form != null)
                    {
                        var candidateKeys = new[] { "zohouserid", "zohouser_id", "zoho_user_id", "userid", "user_id", "user.id", "user", "id" };
                        foreach (var ck in candidateKeys)
                        {
                            if (form.TryGetValue(ck, out var v) && !string.IsNullOrWhiteSpace(v))
                            {
                                var m = ZohoNumericIdRegex().Match(v.ToString());
                                if (m.Success) { recovered = m.Value; Log.Logger.Information("[ClickToDial] Found numeric Zoho id in alternate form field '{Key}' -> {Id}", ck, recovered); break; }
                            }
                        }

                        if (recovered == null)
                        {
                            foreach (var k in form.Keys)
                            {
                                var keyName = k ?? "";
                                var lowerKey = keyName.ToLowerInvariant();
                                if (phoneFieldBlacklist.Any(b => string.Equals(b, lowerKey, StringComparison.OrdinalIgnoreCase))) continue;
                                if (!userFieldIndicators.Any(ind => lowerKey.Contains(ind))) continue;
                                if (form.TryGetValue(keyName, out var vv))
                                {
                                    var v = vv.ToString();
                                    var m = ZohoNumericIdRegex().Match(v ?? "");
                                    if (m.Success) { recovered = m.Value; Log.Logger.Information("[ClickToDial] Recovered numeric Zoho id from form field '{Key}' -> {Id}", keyName, recovered); break; }
                                }
                            }
                        }
                    }

                    if (recovered == null)
                    {
                        foreach (var h in ctx.Request.Headers)
                        {
                            var headerName = h.Key ?? "";
                            var lowerHeader = headerName.ToLowerInvariant();
                            if (!userFieldIndicators.Any(ind => lowerHeader.Contains(ind))) continue;
                            var m = ZohoNumericIdRegex().Match(h.Value.ToString());
                            if (m.Success) { recovered = m.Value; Log.Logger.Information("[ClickToDial] Recovered numeric Zoho id from header '{Header}' -> {Id}", h.Key, recovered); break; }
                        }
                    }

                    if (!string.IsNullOrEmpty(recovered)) { Log.Logger.Information("[ClickToDial] Substituting placeholder '{Original}' with recovered Zoho user id {Recovered}", zohoUser, recovered); zohoUser = recovered; }
                    else Log.Logger.Warning("[ClickToDial] Received placeholder-like zohouser='{Zohouser}' and no numeric id could be recovered from form/headers", zohoUser);
                }
            }
            catch (Exception ex)
            {
                Log.Logger.Warning(ex, "[ClickToDial] Failed to log/normalize incoming request");
            }

            return (form, zohoUser, providedKey);
        }

        // Unified ClickToDial handler: validates request, enqueues originate and returns 202 Accepted.
        private static async Task<IResult> ClickToDialHandler(
            HttpContext ctx,
            IConfiguration configuration,
            ManagerConnection manager,
            IDatabaseAccess databaseAccess)
        {
            // Read initial query values (they may be overridden by LogAndNormalizeClickToDialRequest)
            var providedKey = ctx.Request.Query["key"].ToString();
            var zohoUser = ctx.Request.Query["zohouser"].ToString();

            var norm = await LogAndNormalizeClickToDialRequest(ctx, zohoUser, providedKey);
            var form = norm.form;
            zohoUser = norm.zohoUser;
            providedKey = norm.providedKey;

//            string toNumber = "";
// Extract raw tonumber from form or query
var rawToNumber = form != null && form.TryGetValue("tonumber", out var tval)
    ? tval.ToString() ?? ""
    : ctx.Request.Query["tonumber"].ToString();

// Sanitize the phone number to remove URL encoding artifacts
var toNumber = SanitizePhoneNumber(rawToNumber);

Log.Logger.Information("[ClickToDial] Sanitized tonumber: {Raw} => {Clean}", rawToNumber, toNumber);

            if (string.IsNullOrWhiteSpace(zohoUser) || !(Helpers.EmailRegex().IsMatch(zohoUser) || NumericIdRegex().IsMatch(zohoUser)))
            {
                Log.Logger.Error("[ClickToDial] Invalid zohouser: {ZohoUser}", zohoUser);
                return Results.BadRequest(new { success = false, error = "Invalid or missing zohouser (email or numeric id)." });
            }

            // 123dswcdw2342 must not be originated: strip-letters sanitization would leave
            // 1232342, skip this check, and never send clicktodialerror code=invalid.
            // 555-555-xxxx is rejected by UsaPhoneRegex (fictitious NANP) — that path already
            // showed the Invalid Number popup; alphanumeric destinations did not.
            var isInvalidDestination = IsInvalidClickToDialDestination(rawToNumber, toNumber);

            // Not a NANP number, but shaped like one of our internal extensions (3-4 digits,
            // no letters in the raw value)? Only accept it if it's a real, active extension
            // for the SAME tenant as the calling zohouser — never just because it's short.
            if (isInvalidDestination
                && !string.IsNullOrWhiteSpace(rawToNumber)
                && !rawToNumber.Any(char.IsLetter)
                && InternalExtensionRegex().IsMatch(toNumber))
            {
                var isTenantExtension = await IsActiveExtensionForCallerTenantAsync(databaseAccess, zohoUser, toNumber);
                if (isTenantExtension)
                {
                    Log.Logger.Information(
                        "[ClickToDial] Accepting internal extension destination: raw={Raw} sanitized={Clean} zohouser={ZohoUser}",
                        rawToNumber, toNumber, zohoUser);
                    isInvalidDestination = false;
                }
            }

            if (isInvalidDestination)
            {
                Log.Logger.Error(
                    "[ClickToDial] Invalid destination number: raw={Raw} sanitized={Clean} — sending clicktodialerror code=invalid",
                    rawToNumber, toNumber);

                // Use the number Zoho actually clicked (123dswcdw2342), not the
                // letter-stripped leftover (1232342 → +1232342). That rewrite made
                // clicktodialerror SUCCESS without a popup: PhoneBridge could not
                // attach the error to the click-to-dial. 555-555-xxxx still works
                // because its digits already look like E.164.
                var toForError = !string.IsNullOrWhiteSpace(rawToNumber) ? rawToNumber : (toNumber ?? "");
                var errorFieldsInvalid = new Dictionary<string, string>
                {
                    ["code"] = "invalid",
                    ["from"] = "",
                    ["to"] = toForError,
                    ["zohouser"] = zohoUser,
                    ["message"] = "Invalid number",
                    ["id"] = Guid.NewGuid().ToString("N"),
                };
                var zohoErrorEndpointInvalid = configuration["Zoho:Endpoints:ClickToDialError"] ?? "clicktodialerror";
                Program.Tracking.EnqueueZohoNotification(errorFieldsInvalid, zohoErrorEndpointInvalid);

                // PhoneBridge shows the Invalid Number popup from clicktodialerror, not from
                // our HTTP status. 400 here made Zoho treat /clicktodial as a failed request
                // and skip the popup (same 200 convention as duplicate suppression).
                return Results.Ok();
            }

// === ADD THIS DEDUPLICATION CHECK ===
if (IsDuplicateClickToDialRequest(zohoUser, toNumber))
{
    Log.Logger. Warning("[ClickToDial] Duplicate request detected for zohouser={ZohoUser} tonumber={ToNumber}; ignoring", zohoUser, toNumber);
    // Return 200 OK so Zoho doesn't retry
    return Results.Json(new { success = true, message = "Duplicate request ignored", duplicate = true }, statusCode: StatusCodes.Status200OK);
}

            var masterKey = await ClickToDialKeyHelper.ResolveMasterKeyAsync(configuration, ctx.RequestAborted)
                .ConfigureAwait(false);

            if (string.IsNullOrEmpty(masterKey) || string.IsNullOrEmpty(providedKey) || !ClickToDialKeyHelper.ValidateUserKey(masterKey, zohoUser, providedKey))
            {
                Log.Logger.Warning("[ClickToDial] Unauthorized attempt for {ZohoUser}", zohoUser);
                return Results.Json(new { success = false, error = "Unauthorized" }, statusCode: StatusCodes.Status401Unauthorized);
            }

            var normalizedTo = Helpers.FormatPhoneNumber(toNumber);
            var amiExten = Helpers.NormalizeNumber(toNumber);
            if (!string.IsNullOrEmpty(amiExten) && amiExten.StartsWith("+")) amiExten = amiExten.Substring(1);

            if (string.IsNullOrEmpty(normalizedTo) || string.IsNullOrEmpty(amiExten))
            {
                Log.Logger.Error("[ClickToDial] Failed to normalize tonumber: {ToNumber}", toNumber);
                var errorFieldsNormalize = new Dictionary<string, string>
                {
                    ["code"] = "invalid",
                    ["from"] = "",
                    ["to"] = toNumber ?? "",
                    ["zohouser"] = zohoUser,
                    ["message"] = "Invalid number",
                    ["id"] = Guid.NewGuid().ToString("N"),
                };
                Program.Tracking.EnqueueZohoNotification(
                    errorFieldsNormalize,
                    configuration["Zoho:Endpoints:ClickToDialError"] ?? "clicktodialerror");
                return Results.BadRequest(new { success = false, error = "Failed to normalize phone number." });
            }

            // Lookup agent extension mapping
            string? extensionNumber = null;
            string? accountCode = null;
            try
            {
                const string findExtSql = "SELECT CONCAT(IFNULL(accountcode, ''), '|', IFNULL(extension, '')) FROM zoho_users WHERE zoho_user = @user OR email = @user LIMIT 1;";
                var obj = await databaseAccess.ExecuteScalarAsync(findExtSql, cmd =>
                {
                    cmd.Parameters.AddWithValue("@user", zohoUser);
                });
                var combined = obj as string;
                if (!string.IsNullOrEmpty(combined))
                {
                    var parts = combined.Split('|', 2);
                    accountCode = parts.Length > 0 ? parts[0] : string.Empty;
                    extensionNumber = parts.Length > 1 ? parts[1] : string.Empty;
                }
            }
            catch (DatabaseAccessException dbEx) when (dbEx.ErrorCode == 1146)
            {
                Log.Logger.Error(dbEx, "[MySQL] Missing table `zoho_users`.");
                return Results.Problem(detail: "Server not configured (missing mapping table).", statusCode: StatusCodes.Status500InternalServerError);
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex, "[ClickToDial] DB lookup failed for zohouser={ZohoUser}", zohoUser);
                return Results.Problem(detail: "Unable to look up agent extension.", statusCode: StatusCodes.Status500InternalServerError);
            }

            if (string.IsNullOrWhiteSpace(extensionNumber))
            {
                Log.Logger.Warning("[ClickToDial] No extension mapped for {ZohoUser}", zohoUser);
                return Results.BadRequest(new { success = false, error = "No extension mapped for this Zoho user.", code = "no_extension" });
            }

            var extensionForPbx = (accountCode ?? string.Empty) + extensionNumber;
            var requestId = Guid.NewGuid().ToString("N");
            var pbxCallId = requestId;
            // Sticky tenant for this CTD call so AMI answer/end and ringing notify use the same OAuth grant.
            if (!string.IsNullOrWhiteSpace(accountCode))
                Program.ApiCallIdToAccountCode[pbxCallId] = accountCode.Trim();
            Program.PendingOriginates[requestId] = (Extension: extensionForPbx, Destination: Helpers.NormalizeNumber(toNumber) ?? "", RequestedAtUtc: DateTime.UtcNow);

            // Channel tech is known from AmiChannelService.DetectTechnologyAsync (startup/reconnect
            // probe) — use it directly instead of guessing/trying multiple prefixes.
            var amiCh = ctx.RequestServices.GetRequiredService<IAmiChannelService>();
            var techChannelPrefix = amiCh.Technology switch
            {
                "chan_sip" => "SIP",
                "pjsip" => "PJSIP",
                _ => null
            };

            if (techChannelPrefix == null)
            {
                Log.Logger.Warning(
                    "[ClickToDial] Cannot originate for {Peer}: Asterisk channel technology not yet detected",
                    extensionForPbx);
                return Results.Json(
                    new { success = false, error = "PBX technology not yet detected", requestId, code = "technology_unknown" },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            var channelPrefix = $"{techChannelPrefix}/{extensionForPbx}";
            try
            {
                var (peerOnline, peerConfident) = await IsPeerOnlineAsync(
                    ctx.RequestServices,
                    extensionForPbx,
                    ctx.RequestAborted
                );

                Log.Logger.Information(
                    "########## peerOnline={Online} confident={Confident} peer={Peer}",
                    peerOnline, peerConfident, extensionForPbx);

                // Only hard-block when CLI confidently says Found && !Online.
                // Soft-fail (AMI down / not found / parse ambiguous) proceeds so CTD is not
                // blocked by false offline (e.g. "AMA flags: Unknown" false positives).
                if (!peerOnline && peerConfident)
                {
                    Log.Logger.Warning(
                        "[ClickToDial] Peer {Peer} confidently offline; skipping originate and sending peer_offline error",
                        extensionForPbx);
                    var numericPeer = GetNumericPeer(extensionForPbx, extensionNumber);
                    // Zoho expects click-to-dial errors posted to the configured ClickToDialError endpoint.
                    var zohoClickToDialErrorEndpoint = configuration["Zoho:Endpoints:ClickToDialError"] ?? "clicktodialerror";

                    var errorFieldsPeerOffline = new Dictionary<string, string>
                    {
                        // Per Zoho PhoneBridge spec, use 'rejected' for originate rejection/failure.
                        ["code"] = "rejected",
                        ["from"] = GetZohoFrom(extensionNumber, extensionForPbx),
                        ["to"] = normalizedTo ?? "",
                        ["zohouser"] = zohoUser,
                        ["message"] = "Extension is offline",
                        ["id"] = pbxCallId,
                        ["peer"] = numericPeer,
                        ["channelPrefix"] = channelPrefix
                    };
                    if (!string.IsNullOrWhiteSpace(accountCode))
                        errorFieldsPeerOffline["accountcode"] = accountCode.Trim();

                    Program.Tracking.EnqueueZohoNotification(errorFieldsPeerOffline, zohoClickToDialErrorEndpoint);

                    return Results.Json(new { success = false, error = "Peer offline", requestId, code = "peer_offline" }, statusCode: StatusCodes.Status400BadRequest);
                }

                if (!peerConfident)
                {
                    Log.Logger.Warning(
                        "[ClickToDial] Peer check inconclusive for {Peer}; proceeding with originate (soft-fail)",
                        extensionForPbx);
                }
            }
            catch (Exception ex)
            {
                Log.Logger.Warning(ex, "[ClickToDial] Peer online check failed for {Peer}; proceeding with originate (soft-fail).", extensionForPbx);
            }

            // Pre-register pre:chan key (do not count as evidence)
            try
            {
                var preKey = $"pre:chan:{channelPrefix}";
                Program.PbxKeyToApiCallId.TryAdd(preKey, pbxCallId);
                var bag = Program.ApiCallIdToPbxKeys.GetOrAdd(pbxCallId, _ => new ConcurrentBag<string>());
                bag.Add(preKey);
            }
            catch { /* best-effort */ }

            // Determine originate configuration
            var contextName = !string.IsNullOrWhiteSpace(accountCode)
                ? $"ivr-{accountCode}"
                : (configuration["Asterisk:DefaultContext"] ?? "from-internal");

            // Start background originate and respond 202 Accepted
            _ = Task.Run(async () =>
            {
                try
                {
                    await DoOriginateAndNotifyAsync(configuration, manager, requestId, pbxCallId, extensionForPbx, extensionNumber, amiExten, contextName, techChannelPrefix, normalizedTo, zohoUser, accountCode);
                }
                catch (Exception exBg)
                {
                    Log.Logger.Error(exBg, "[ClickToDial] Background originate for request {RequestId} threw", requestId);
                }
            });

            Log.Logger.Information("[ClickToDial] Originate queued: requestId={Req} pbxCallId={Pbx}", requestId, pbxCallId);
            return Results.Json(new { success = true, requestId, message = "Originate queued" }, statusCode: StatusCodes.Status202Accepted);
        }

        // Background originate worker. This relies on shared helpers in mappost.cs (ExtractAmiResponse, ExtractAnyStringFromAmiResponse, SanitizeZohoMessage, etc.)
        private static async Task DoOriginateAndNotifyAsync(
            IConfiguration configuration,
            ManagerConnection manager,
            string requestId,
            string pbxCallId,
            string extensionForPbx,
            string? extensionNumber,
            string amiExten,
            string contextName,
            string channelPrefix,
            string normalizedTo,
            string zohoUser,
            string? accountCode = null)
        {
            async Task<object?> SendActionWithReconnectAsyncLocal(ManagerConnection mgr, OriginateAction action, CancellationToken ct)
            {
                try
                {
                    Log.Logger.Debug("[AMI] Sending action (channel={Channel}, exten={Exten})", action.Channel, action.Exten);
                    var resp = await mgr.SendActionAsync(action, ct);
                    return resp;
                }
                catch (Exception firstEx)
                {
                    // If AMI responded with a manager-level failure, rethrow (not a transport error)
                    if (firstEx.GetType().FullName == "Sufficit.Asterisk.Manager.AsteriskManagerResponseFailedException"
                        || (firstEx.InnerException != null && firstEx.InnerException.GetType().FullName == "Sufficit.Asterisk.Manager.AsteriskManagerActionException"))
                    {
                        // SUPPRESS stack trace logging here; emit a succinct warning instead.
                        Log.Logger.Warning("[AMI] AMI responded with action failure for Channel={Channel} Exten={Exten}. Not retrying.", action.Channel, action.Exten);
                        throw;
                    }

                    // If cancellation requested, bubble
                    if (ct.IsCancellationRequested || firstEx is TaskCanceledException || firstEx is OperationCanceledException)
                    {
                        Log.Logger.Debug(firstEx, "[AMI] SendActionAsync cancelled/aborted; not attempting reconnect/retry");
                        throw;
                    }

                    // Attempt full AMI Login (not bare Connect) then retry
                    Log.Logger.Warning(firstEx, "[AMI] SendActionAsync failed; attempting re-login and retry");

                    try
                    {
                        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
                        connectCts.CancelAfter(TimeSpan.FromSeconds(30));
                        await AmiSession.EnsureAuthenticatedAsync(mgr, connectCts.Token);
                        Log.Logger.Information("[AMI] Re-authenticated after SendAction failure");
                    }
                    catch (Exception connEx)
                    {
                        Log.Logger.Error(connEx, "[AMI] Re-login attempt failed");
                        throw;
                    }

                    try
                    {
                        using var retryCts = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
                        retryCts.CancelAfter(TimeSpan.FromSeconds(15));
                        var resp2 = await mgr.SendActionAsync(action, retryCts.Token);
                        Log.Logger.Information("[AMI] SendActionAsync retry succeeded");
                        return resp2;
                    }
                    catch (Exception retryEx)
                    {
                        Log.Logger.Error(retryEx, "[AMI] Retry after re-login failed");
                        throw;
                    }
                }
            }

            CancellationToken ct = CancellationToken.None;

            bool originateSucceeded = false;
            string finalCallId = pbxCallId;
            string? amiUniqueId = null;
            string? lastRespText = null;
            string? lastRespMessage = null;
            Exception? lastException = null;

            bool originateManagerFailure = false;

            {
                try
                {
                    string channel = $"{channelPrefix}/{extensionForPbx}";

                    var originate = new OriginateAction
                    {
                        Channel = channel,
                        Exten = amiExten,
                        Context = contextName,
                        Priority = configuration["Asterisk:DefaultPriority"] ?? "1",
                        CallerId = extensionNumber,
                    };

                    try
                    {
                        var t = originate.GetType();

                        var linkedProp = t.GetProperty("LinkedId") ?? t.GetProperty("LinkedID") ?? t.GetProperty("Linked");
                        if (linkedProp != null && linkedProp.CanWrite)
                        {
                            linkedProp.SetValue(originate, finalCallId);
                            Log.Logger.Debug("[ClickToDial] Set direct LinkedId property on OriginateAction -> {Linked}", finalCallId);
                        }

                        var varProp = t.GetProperty("Variables") ?? t.GetProperty("Variable") ?? t.GetProperty("SetVar");
                        if (varProp != null)
                        {
                            var pType = varProp.PropertyType;

                            if (pType == typeof(string))
                            {
                                varProp.SetValue(originate, $"ZOHO_REQID={pbxCallId};LINKEDID={finalCallId}");
                                Log.Logger.Debug("[ClickToDial] Set Variables (string) on OriginateAction -> {Vars}", $"ZOHO_REQID={pbxCallId};LINKEDID={finalCallId}");
                            }
                            else if (typeof(System.Collections.IDictionary).IsAssignableFrom(pType))
                            {
                                var dict = Activator.CreateInstance(typeof(System.Collections.Generic.Dictionary<string, string>)) as System.Collections.IDictionary;
                                dict?.GetType().GetMethod("Add")?.Invoke(dict, new object[] { "ZOHO_REQID", pbxCallId });
                                dict?.GetType().GetMethod("Add")?.Invoke(dict, new object[] { "LINKEDID", finalCallId });
                                varProp.SetValue(originate, dict);
                                Log.Logger.Debug("[ClickToDial] Set Variables (IDictionary) on OriginateAction");
                            }
                            else if (pType == typeof(string[]))
                            {
                                varProp.SetValue(originate, new[] { $"ZOHO_REQID={pbxCallId}", $"LINKEDID={finalCallId}" });
                                Log.Logger.Debug("[ClickToDial] Set Variables (string[]) on OriginateAction");
                            }
                        }
                    }
                    catch (Exception exVar)
                    {
                        Log.Logger.Debug(exVar, "[ClickToDial] Could not set LINKEDID/ZOHO_REQID on OriginateAction (non-fatal)");
                    }

                    object? response = null;
                    var sw = System.Diagnostics.Stopwatch.StartNew();

                    try
                    {
                        Log.Logger.Debug("[ClickToDial] AMI originate (channel={Channel}) starting", originate.Channel);

                        response = await SendActionWithReconnectAsyncLocal(manager, originate, CancellationToken.None);

                        sw.Stop();
                        Log.Logger.Information("[ClickToDial] AMI originate returned in {ElapsedMs}ms (channel={Channel})", sw.ElapsedMilliseconds, originate.Channel);
                    }
                    catch (Polly.Timeout.TimeoutRejectedException tre)
                    {
                        sw.Stop();
                        Log.Logger.Warning(tre, "[ClickToDial] AMI originate timed out after {ElapsedMs}ms for channel={Channel}", sw.ElapsedMilliseconds, originate.Channel);
                        response = null;
                    }
                    catch (TaskCanceledException tce)
                    {
                        sw.Stop();
                        Log.Logger.Warning(tce, "[ClickToDial] AMI originate task canceled after {ElapsedMs}ms for channel={Channel}", sw.ElapsedMilliseconds, originate.Channel);
                        response = null;
                    }
                    catch (OperationCanceledException oce)
                    {
                        sw.Stop();
                        Log.Logger.Warning(oce, "[ClickToDial] AMI originate cancelled after {ElapsedMs}ms for channel={Channel}", sw.ElapsedMilliseconds, originate.Channel);
                        response = null;
                    }
                    catch (Exception ex)
                    {
                        sw.Stop();

                        try
                        {
                            var fullName = ex.GetType().FullName ?? "";
                            var innerFullName = ex.InnerException?.GetType().FullName ?? "";
                            if (fullName == "Sufficit.Asterisk.Manager.AsteriskManagerResponseFailedException"
                                || innerFullName == "Sufficit.Asterisk.Manager.AsteriskManagerActionException")
                            {
                                originateManagerFailure = true;
                                var numericPeer = GetNumericPeer(extensionForPbx, extensionNumber);
                                Log.Logger.Warning("The response indicates a failure. - Peer {Peer} is offline", numericPeer);
                            }
                            else
                            {
                                Log.Logger.Warning(ex, "[ClickToDial] Background exception while originating for {Ext}", extensionForPbx);
                            }
                        }
                        catch
                        {
                            Log.Logger.Warning(ex, "[ClickToDial] Background exception while originating for {Ext}", extensionForPbx);
                        }

                        lastException = ex;
                        response = null;
                    }

                    if (response == null)
                    {
                        Log.Logger.Debug("[ClickToDial] No AMI response for channel={Channel}", channel);
                    }
                    else
                    {
                        var (loopRespText, loopRespMessage, loopRespUniqueId, loopRespLinkedId) = ExtractAmiResponse(response);

                        var rawText = ExtractAnyStringFromAmiResponse(response) ?? "";
                        var rawPreview = rawText.Length > 2048 ? rawText.Substring(0, 2048) + "...(truncated)" : rawText;

                        Log.Logger.Information("[ClickToDial] AMI originate result: requestId={Req} pbxCallId={Pbx} success={Success} Response={Resp} Message={Msg} UniqueId={Uid} LinkedId={Lid}",
                            requestId, finalCallId, string.Equals(loopRespText, "Success", StringComparison.OrdinalIgnoreCase), loopRespText ?? "<null>", loopRespMessage ?? "<null>", loopRespUniqueId ?? "<null>", loopRespLinkedId ?? "<null>");

                        Log.Logger.Debug("[ClickToDial] AMI originate raw response preview for requestId={Req}: {Preview}", requestId, rawPreview);

                        var (rResp, rMsg, rUid, rLid) = ExtractAmiResponse(response);

                        if (!string.IsNullOrEmpty(rUid))
                            Log.Logger.Information("[ClickToDial] Originate attempt returned UniqueId={UniqueId} for req {Req}", rUid, requestId);
                        if (!string.IsNullOrEmpty(rLid))
                            Log.Logger.Information("[ClickToDial] Originate attempt returned LinkedId={LinkedId} for req {Req}", rLid, requestId);

                        originateSucceeded = string.Equals(loopRespText, "Success", StringComparison.OrdinalIgnoreCase);
                        lastRespText = loopRespText;
                        lastRespMessage = loopRespMessage;

                        Log.Logger.Information("[ClickToDial] Originate attempt: success={Success} resp={Resp} msg={Msg} ext={Ext} -> {To}",
                            originateSucceeded, loopRespText, loopRespMessage, extensionForPbx, normalizedTo);

                        if (!string.IsNullOrEmpty(loopRespMessage))
                        {
                            if (originateSucceeded)
                                Log.Logger.Information("[ClickToDial] AMI says: {Msg}", loopRespMessage);
                            else
                                Log.Logger.Warning("[ClickToDial] AMI says: {Msg}", loopRespMessage);
                        }
                    }
                }
                catch (Exception outer)
                {
                    Log.Logger.Error(outer, "[ClickToDial] Unexpected error originating for {Ext}", extensionForPbx);
                    lastException = outer;
                }
            }

            try
            {
                try { Program.PbxKeyToApiCallId.TryAdd(finalCallId, finalCallId); } catch { }

                if (originateSucceeded)
                {
                    // CallStartTimes entry
                    Program.CallStartTimes.TryAdd(finalCallId, new CallStartTime
                    {
                        IsIncoming = false,
                        Caller = extensionNumber ?? "",
                        Connected = normalizedTo ?? "",
                        StartUtc = DateTime.UtcNow,
                        StartTimeStr = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss")
                    });

                    var recordSuccess = new CallRecord(finalCallId, extensionNumber ?? "", normalizedTo ?? "", "out", DateTime.UtcNow, 0, 0, "pending", "initiated");
                    await Program.CallRecordChannel.Writer.WriteAsync(recordSuccess, CancellationToken.None);

                    var successFields = new Dictionary<string, string>
                    {
                        ["type"] = "dialed",
                        ["state"] = "ringing",
                        ["from"] = GetZohoFrom(extensionNumber, extensionForPbx),
                        ["to"] = normalizedTo ?? "",
                        ["zohouser"] = zohoUser,
                        ["id"] = finalCallId,
                    };
                    if (!string.IsNullOrWhiteSpace(accountCode))
                        successFields["accountcode"] = accountCode.Trim();
                    
                    Log.Logger.Information("[ClickToDial] Background Zoho notify payload for callnotify: {Payload}", successFields);
                    Program.Tracking.EnqueueZohoNotification(successFields, "callnotify");
                    
                    // NOTE: PendingOriginates entry remains until NewChannel event maps it
                    // It will be cleaned up in FinalizeCallFromUserEventAsync
                    return;
                }

                // On failure, clean up the pending originate
                try
                {
                    Program.PendingOriginates.TryRemove(requestId, out _);
                    Log.Logger.Debug("[ClickToDial] Removed pending originate {RequestId} due to failure", requestId);
                }
                catch { }

                // Continue with existing error handling code below...
                var reason = !string.IsNullOrEmpty(lastRespMessage) ? lastRespMessage : (lastException?.Message ?? "Originate failed");
                Log.Logger.Warning("[ClickToDial] Background final originate failure: {Reason}", reason);

                var recordFailedFinal = new CallRecord(finalCallId, extensionNumber ?? "", normalizedTo ?? "", "out", DateTime.UtcNow, 0, 0, "failed", DetermineErrorCode(reason ?? string.Empty).ToString().ToLowerInvariant());
                await Program.CallRecordChannel.Writer.WriteAsync(recordFailedFinal, CancellationToken.None);

                var errorFieldsFinal = new Dictionary<string, string>
                {
                    ["code"] = "notavailable",
                    ["from"] = GetZohoFrom(extensionNumber, extensionForPbx),
                    ["to"] = normalizedTo ?? "",
                    ["zohouser"] = zohoUser,
                    ["message"] = reason ?? "Originate failed",
                    ["id"] = finalCallId,
                    ["peer"] = GetNumericPeer(extensionForPbx, extensionNumber),
                    ["channelPrefix"] = $"{channelPrefix}/{extensionForPbx}"
                };
                if (!string.IsNullOrWhiteSpace(accountCode))
                    errorFieldsFinal["accountcode"] = accountCode.Trim();

                if (originateManagerFailure)
                {
                    Log.Logger.Information("[ClickToDial] Manager-level originate failure for {Pbx}; quick evidence re-check before sending clicktodialerror.", finalCallId);

                    // IMPORTANT: mark this recorded call as failed so downstream AMI events (which may arrive
                    // after a manager-level originate failure) do not generate a 'ringing' or 'answered' notify.
                    // We use a distinct 'failed' marker to indicate an authoritative originate failure.
                    try
                    {
                        Program.ApiCallIdState.TryAdd(finalCallId, "failed");
                        Log.Logger.Debug("[ClickToDial] Marked apiCallId {Pbx} state as 'failed' due to manager-level originate failure", finalCallId);
                    }
                    catch { /* best-effort */ }

                    const int QuickRecheckDelayMs = 1000;
                    await Task.Delay(QuickRecheckDelayMs);

                    bool stillHasEvidence = false;
                    try
                    {
                        var evidenceChannelPrefix = errorFieldsFinal.TryGetValue("channelPrefix", out var cp) ? cp : $"{channelPrefix}/{extensionForPbx}";
                        stillHasEvidence = IsLogicalCallAlreadyCreatedByEvidence(finalCallId, amiUniqueId, null, evidenceChannelPrefix, extensionNumber, normalizedTo);
                    }
                    catch (Exception exEvidence)
                    {
                        Log.Logger.Warning(exEvidence, "[ClickToDial] Evidence re-check threw for {Pbx}; proceeding to send clicktodialerror.", finalCallId);
                        stillHasEvidence = false;
                    }

                    if (stillHasEvidence)
                    {
                        Log.Logger.Information("[ClickToDial] Evidence appeared during quick re-check for {Pbx}; handling evidence-based notify.", finalCallId);

                        if (Program.ApiCallIdState.TryGetValue(finalCallId, out var recordedState) && !string.IsNullOrEmpty(recordedState))
                        {
                            var st = recordedState.ToLowerInvariant();
                            // If a terminal state has been recorded, do not emit redundant "ringing".
                            // - If already 'ended' or 'answered' then there's nothing to do.
                            // - If already 'failed' (authoritative originate failure) we want to send a final
                            //   'missed' notify for outbound originates instead of emitting 'ringing'.
                            if (st == "ended" || st == "answered")
                            {
                                Log.Logger.Information("[ClickToDial] Skipping 'ringing' for {Pbx} because recorded state is already '{State}'", finalCallId, recordedState);
                                return;
                            }

                            if (st == "failed")
                            {
                                Log.Logger.Information("[ClickToDial] Recorded state is 'failed' for {Pbx}; emitting clicktodialerror (rejected) instead of 'ringing'", finalCallId);

                                // Prepare best-effort start/time info
                                Program.CallStartTimes.TryGetValue(finalCallId, out var startInfo);
                                var startUtc = startInfo?.StartUtc ?? DateTime.UtcNow;
                                var startTimeStr = startInfo?.StartTimeStr ?? startUtc.ToString("yyyy-MM-dd HH:mm:ss");

                                // Persist a CallRecord indicating final failed outcome (duration = 0)
                                try
                                {
                                    var failedRecord = new CallRecord(finalCallId, extensionNumber ?? "", normalizedTo ?? "", "out", startUtc, 0, 0, "failed", "rejected");
                                    await Program.CallRecordChannel.Writer.WriteAsync(failedRecord, CancellationToken.None);
                                }
                                catch (Exception recEx)
                                {
                                    Log.Logger.Warning(recEx, "[ClickToDial] Failed to write failed CallRecord for {Pbx} (non-fatal)", finalCallId);
                                }

                                // Build click-to-dial error payload according to Zoho PhoneBridge spec
                                try
                                {
                                    // avoid reusing the same local name in this scope (fixes CS0136)
                                    var zohoClickToDialErrorEndpointLocal = configuration["Zoho:Endpoints:ClickToDialError"] ?? "clicktodialerror";

                                    // Build a Zoho-friendly message: strip disallowed characters and collapse whitespace.
                                    // Zoho's API may reject values with unexpected punctuation (PATTERN_NOT_MATCHED).
                                    var rawMsg2 = "Originate rejected by PBX/agent";
                                    var sanitized = SanitizeZohoMessage(rawMsg2);
                                    // Further restrict to a safe character subset: letters, digits, space, dash, underscore, dot
                                    sanitized = SanitizeRegex().Replace(sanitized ?? "", " ").Trim();
                                    sanitized = CollapseWhitespaceRegex().Replace(sanitized, " ");
                                    if (string.IsNullOrWhiteSpace(sanitized))
                                        sanitized = "rejected";

                                    var errorPayload = new Dictionary<string, string>
                                    {
                                        ["code"] = "rejected",
                                        ["from"] = GetZohoFrom(extensionNumber, extensionForPbx),
                                        ["to"] = normalizedTo ?? "",
                                        ["zohouser"] = zohoUser,
                                        ["message"] = sanitized,
                                        ["id"] = finalCallId,
                                        ["peer"] = GetNumericPeer(extensionForPbx, extensionNumber),
                                        ["start_time"] = startTimeStr,
                                        ["duration"] = "0",
                                        ["channelPrefix"] = $"{channelPrefix}/{extensionForPbx}"
                                    };
                                    if (!string.IsNullOrWhiteSpace(accountCode))
                                        errorPayload["accountcode"] = accountCode.Trim();

                                    Log.Logger.Information("[ClickToDial] Emitting clicktodialerror (rejected) for {Pbx}: {Payload}", finalCallId, errorPayload);
                                    Program.Tracking.EnqueueZohoNotification(errorPayload, zohoClickToDialErrorEndpointLocal);
                                }
                                catch (Exception notifyEx)
                                {
                                    Log.Logger.Warning(notifyEx, "[ClickToDial] Failed to enqueue clicktodialerror for {Pbx}", finalCallId);
                                }
                                return;
                            }
                        }

                        Program.CallStartTimes.TryAdd(finalCallId, new CallStartTime
                        {
                            IsIncoming = false,
                            Caller = extensionNumber ?? "",
                            Connected = normalizedTo ?? "",
                            StartUtc = DateTime.UtcNow,
                            StartTimeStr = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss")
                        });

                        try
                        {
                            var recordSuccess = new CallRecord(finalCallId, extensionNumber ?? "", normalizedTo ?? "", "out", DateTime.UtcNow, 0, 0, "pending", "initiated");
                            await Program.CallRecordChannel.Writer.WriteAsync(recordSuccess, CancellationToken.None);
                        }
                        catch (Exception recEx)
                        {
                            Log.Logger.Warning(recEx, "[ClickToDial] Failed to write CallRecord for {Pbx} (non-fatal)", finalCallId);
                        }

                        var successFields = new Dictionary<string, string>
                        {
                            ["type"] = "dialed",
                            ["state"] = "ringing",
                            ["id"] = finalCallId,
                            ["from"] = GetZohoFrom(extensionNumber, extensionForPbx),
                            ["to"] = normalizedTo ?? "",
                            ["zohouser"] = zohoUser
                        };
                        if (!string.IsNullOrWhiteSpace(accountCode))
                            successFields["accountcode"] = accountCode.Trim();

                        Log.Logger.Information("[ClickToDial] Evidence-based Zoho notify payload for callnotify: {Payload}", successFields);
                        try
                        {
                            Program.Tracking.EnqueueZohoNotification(successFields, "callnotify");
                        }
                        catch (Exception notifyEx)
                        {
                            Log.Logger.Warning(notifyEx, "[ClickToDial] Failed to enqueue evidence-based callnotify for {Pbx}", finalCallId);
                        }

                        return;
                    }

                    Log.Logger.Warning("[ClickToDial] Quick re-check: still no PBX/AMI evidence for {Pbx}; sending clicktodialerror immediately.", finalCallId);
                    if (errorFieldsFinal.TryGetValue("message", out var rawMsg)) errorFieldsFinal["message"] = SanitizeZohoMessage(rawMsg);
                    Program.Tracking.EnqueueZohoNotification(errorFieldsFinal, "clicktodialerror");
                    return;
                }

                // Ensure the Zoho click-to-dial error endpoint and canonical error code (rejected) are used.
                var zohoClickToDialErrorEndpoint = configuration["Zoho:Endpoints:ClickToDialError"] ?? "clicktodialerror";
                errorFieldsFinal["code"] = "rejected";
                await SendOrDeferClickToDialErrorAsync(errorFieldsFinal, amiUniqueId, finalCallId, Helpers.NormalizeNumber(normalizedTo), $"{channelPrefix}/{extensionForPbx}", extensionNumber, zohoClickToDialErrorEndpoint);

            }
            catch (Exception exFinal)
            {
                Log.Logger.Error(exFinal, "[ClickToDial] Background finalization for request {RequestId} failed", requestId);
            }
        }
    }
}
