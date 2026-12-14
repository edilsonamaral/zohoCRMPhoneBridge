using System;
using System.Collections;
using System.Collections. Concurrent;
using System.Collections. Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System. Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Polly;
using Polly. Timeout;
using Serilog;
using Sufficit. Asterisk.Manager;
using Sufficit. Asterisk.Manager.Action;
using Sufficit. Asterisk.Manager.Connection;
using Sufficit.Asterisk.Manager.Events;
using Sufficit.Asterisk.Manager.Events.Abstracts;
using Sufficit.Asterisk.Manager.Response;

namespace AsteriskZoho
{
    // Small IDictionary extension to provide GetValueOrDefault in frameworks that don't have it. 
    internal static class DictExtensions
    {
    public static TValue? GetValueOrDefault<TKey, TValue>(
        this IDictionary<TKey, TValue> dict,
        TKey key,
        TValue? defaultValue = default)
    {
        return dict != null && dict.TryGetValue(key, out var value) ? value : defaultValue;
    }

    // ADD this overload for safe nullable key handling on string dictionaries
    public static string? GetValueOrDefault(
        this IDictionary<string, string> dict,
        string? key,
        string? defaultValue = null)
    {
        if (dict == null || string.IsNullOrEmpty(key))
            return defaultValue;

        return dict.TryGetValue(key, out var value) ? value : defaultValue;
    }
    }

    // MapPostExtensions - contains shared helpers and call-control (non click-to-dial) logic.
    internal static partial class MapPostExtensions
    {
        // Generated Regex patterns for compile-time optimization
        [GeneratedRegex(@"\s*\(peer:[^\)]*\)\s*$", RegexOptions. IgnoreCase)]
        private static partial Regex PeerSuffixPattern();

        [GeneratedRegex(@"\s*\([^\)]*\)\s*$", RegexOptions.IgnoreCase)]
        private static partial Regex ParenthesisSuffixPattern();

        [GeneratedRegex(@"[\u0000-\u001F\u007F]+")]
        private static partial Regex ControlCharPattern();

        [GeneratedRegex(@"\s+")]
        private static partial Regex WhitespacePattern();

        /// <summary>
        /// Shared mute/unmute implementation: tries the event-tracked active agent channel first,
        /// retrying once on <paramref name="chosenChannel"/> if AMI reports "No such channel".
        /// </summary>
        private static async Task SetMuteStateAsync(
            IAmiChannelService amiCh,
            string recordedId,
            string chosenChannel,
            bool mute)
        {
            Func<string, Task<(bool Success, string? ErrorMessage)>> invoke = mute
                ? ch => amiCh.MuteAsync(ch)
                : ch => amiCh.UnmuteAsync(ch);

            var verb = mute ? "Mute" : "Unmute";

            var targetChannel =
                (Program.ActiveAgentChannelByRecordedId.TryGetValue(recordedId, out var active) && !string.IsNullOrWhiteSpace(active))
                    ? active
                    : chosenChannel;

            Log.Logger.Debug("[CallControl] Attempting {Verb} via AmiChannelService on channel {Channel}", verb, targetChannel);

            var (ok, err) = await invoke(targetChannel);

            if (!ok && !string.Equals(targetChannel, chosenChannel, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(err, "No such channel", StringComparison.OrdinalIgnoreCase))
            {
                Log.Logger.Warning("[CallControl] {Verb} failed on tracked channel (No such channel). Retrying on chosenChannel={Channel}", verb, chosenChannel);
                (ok, err) = await invoke(chosenChannel);
                targetChannel = chosenChannel;
            }

            if (!ok)
                throw new Exception(err ?? $"{verb} operation failed");

            Log.Logger.Information("[CallControl] {Verb}d channel {Channel} for callrefid={Id}", verb, targetChannel, recordedId);
        }

        /// <summary>
        /// Sends each digit as a separate AMI PlayDTMF action (Asterisk's PlayDTMF only accepts
        /// one digit per action) and reports failure if any digit's response indicates an error.
        /// Receive=true so Asterisk treats the digit as coming from this channel (features,
        /// WaitExten, and the bridged peer) rather than only playing a tone to the endpoint.
        /// </summary>
        private static async Task<(bool Success, string? ErrorMessage)> SendDtmfDigitsAsync(
            ManagerConnection manager, string channel, string digits, CancellationToken ct)
        {
            var first = true;
            foreach (var digit in digits)
            {
                if (!first)
                    await Task.Delay(100, ct);
                first = false;

                Log.Logger.Debug("[CallControl] PlayDTMF channel={Channel} digit={Digit} duration=250 receive=true",
                    channel, digit);

                var resp = await manager.SendActionAsync(
                    new PlayDtmfAction
                    {
                        Channel = channel,
                        Digit = digit.ToString(),
                        Duration = 250,
                        Receive = true
                    }, ct);

                if (resp is ManagerResponseEvent mre)
                {
                    if (mre.Exception != null)
                        return (false, NormalizePlayDtmfError(mre.Exception.Message));
                    if (mre is ManagerError err)
                        return (false, NormalizePlayDtmfError(err.Message));
                    if (!string.IsNullOrEmpty(mre.Response) &&
                        mre.Response.Equals("Error", StringComparison.OrdinalIgnoreCase))
                        return (false, NormalizePlayDtmfError(mre.Message));
                }
            }
            return (true, null);
        }

        private static string NormalizePlayDtmfError(string? message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return "PlayDTMF failed";
            if (message.Contains("no such channel", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("channel does not exist", StringComparison.OrdinalIgnoreCase))
                return "No such channel";
            return message;
        }

        /// <summary>Keep 0-9, *, #, A-D only (PlayDTMF rejects anything else).</summary>
        private static string SanitizeDtmfDigits(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return string.Empty;

            var sb = new StringBuilder(raw.Length);
            foreach (var c in raw)
            {
                if (c is >= '0' and <= '9' || c is '*' or '#')
                    sb.Append(c);
                else if (c is >= 'A' and <= 'D' || c is >= 'a' and <= 'd')
                    sb.Append(char.ToUpperInvariant(c));
            }
            return sb.ToString();
        }

        /// <summary>First non-empty form or query value among <paramref name="names"/>.</summary>
        private static string ReadCallControlValue(HttpRequest req, IFormCollection? form, params string[] names)
        {
            foreach (var name in names)
            {
                if (form != null && form.TryGetValue(name, out var fv) && !string.IsNullOrWhiteSpace(fv))
                    return fv.ToString().Trim();
                var qv = req.Query[name].ToString();
                if (!string.IsNullOrWhiteSpace(qv))
                    return qv.Trim();
            }
            return string.Empty;
        }

        private static AmiEventProcessor.CallState? RecoverLiveCallForAnswer(string? recordedId, string? extHint)
        {
            var direct = FindCallByApiCallId(recordedId ?? "");
            if (direct != null)
                return direct;

            bool IsRinging(AmiEventProcessor.CallState c, string? ext)
            {
                if (!string.IsNullOrWhiteSpace(ext)
                    && c.Legs.TryGetValue(ext, out var leg)
                    && leg.State == AmiEventProcessor.State.Ringing)
                    return true;
                return c.Legs.Values.Any(l => l.State == AmiEventProcessor.State.Ringing);
            }

            var pool = Program.Tracking.ConsultationCalls.Values
                .Concat(Program.Tracking.PrimaryCalls.Values)
                .Where(c => c != null)
                .Cast<AmiEventProcessor.CallState>()
                .ToList();

            if (!string.IsNullOrWhiteSpace(extHint))
            {
                var byExt = pool.FirstOrDefault(c => IsRinging(c, extHint));
                if (byExt != null)
                    return byExt;
            }

            var ringing = pool.Where(c => IsRinging(c, null)).ToList();
            return ringing.Count == 1 ? ringing[0] : null;
        }

        private static bool IsCallAlreadyAnswered(string apiCallId, string? extensionHint = null)
        {
            var call = FindCallByApiCallId(apiCallId);
            if (call == null)
                return false;
            if (!string.IsNullOrWhiteSpace(extensionHint)
                && call.Legs.TryGetValue(extensionHint, out var leg))
                return leg.State == AmiEventProcessor.State.Answered;
            return call.IsAnswered;
        }

        /// <summary>
        /// 101's consult channel (the Dial() caller) on an attended transfer. Hanging 102
        /// while this Dial is live sends the customer to 102's voicemail after Asterisk
        /// completes the transfer. Abort this channel first instead.
        ///
        /// Zoho Answer may carry the primary callrefid — still look up the child consult
        /// (new LinkedId) so we abort 101-consult, not the original 101 talking to the trunk.
        /// </summary>
        private static string? FindConsultDialerChannel(
            AmiEventProcessor.CallState? call,
            string customerChannel,
            string ringingAgentChannel)
        {
            var linkedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void addLinked(string? id)
            {
                if (!string.IsNullOrWhiteSpace(id))
                    linkedIds.Add(id);
            }

            if (call != null)
            {
                if (call.IsConsultation)
                    addLinked(call.LinkedId);
                else
                {
                    foreach (var c in Program.Tracking.ConsultationCalls.Values)
                    {
                        if (c != null
                            && string.Equals(c.ParentApiCallId, call.ApiCallId, StringComparison.OrdinalIgnoreCase))
                            addLinked(c.LinkedId);
                    }
                }
            }

            if (Program.Tracking.ChannelToLinkedId.TryGetValue(ringingAgentChannel, out var agentLid))
                addLinked(agentLid);

            if (linkedIds.Count == 0)
                return null;

            string? fallback = null;
            foreach (var kv in Program.Tracking.ChannelToLinkedId)
            {
                var ch = kv.Key;
                if (string.IsNullOrWhiteSpace(ch) || !linkedIds.Contains(kv.Value))
                    continue;
                if (string.Equals(ch, customerChannel, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(ch, ringingAgentChannel, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (Program.Tracking.ChannelRoles.TryGetValue(ch, out var role)
                    && role == AmiEventProcessor.ChannelRole.Agent1)
                    return ch;

                if (ch.StartsWith("SIP/EVOLVE", StringComparison.OrdinalIgnoreCase)
                    || ch.StartsWith("PJSIP/EVOLVE", StringComparison.OrdinalIgnoreCase)
                    || ch.StartsWith("Local/", StringComparison.OrdinalIgnoreCase))
                    fallback ??= ch;
            }

            return fallback;
        }

        internal static AmiEventProcessor.CallState? FindCallByApiCallId(string apiCallId)
        {
            foreach (var c in Program.Tracking.PrimaryCalls.Values)
            {
                if (c != null && string.Equals(c.ApiCallId, apiCallId, StringComparison.OrdinalIgnoreCase))
                    return c;
            }
            foreach (var c in Program.Tracking.ConsultationCalls.Values)
            {
                if (c != null && string.Equals(c.ApiCallId, apiCallId, StringComparison.OrdinalIgnoreCase))
                    return c;
            }
            return null;
        }

        private static bool IsLiveNwayConsult(AmiEventProcessor.CallState c)
        {
            if (!c.IsNway || !c.IsConsultation)
                return false;
            var ext = c.Agent2Extension;
            if (string.IsNullOrWhiteSpace(ext) || !c.Legs.TryGetValue(ext, out var leg))
                return false;
            if (leg.State == AmiEventProcessor.State.Answered)
                return true;
            // Failed *0 (e.g. 1029 / subscriber absent) stays Ringing with no SIP
            // channel and must not hide a later real invitee.
            return leg.State == AmiEventProcessor.State.Ringing
                && !string.IsNullOrWhiteSpace(leg.Channel)
                && !leg.Channel.StartsWith("Local/", StringComparison.OrdinalIgnoreCase);
        }

        private static bool NwayHangsOff(AmiEventProcessor.CallState nway, AmiEventProcessor.CallState call)
        {
            if (string.Equals(nway.ApiCallId, call.ApiCallId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(nway.ParentApiCallId, call.ApiCallId, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(nway.LinkedId)
                    && string.Equals(nway.LinkedId, call.LinkedId, StringComparison.OrdinalIgnoreCase)))
                return true;

            var id = nway.ParentApiCallId;
            for (var i = 0; i < 8 && !string.IsNullOrWhiteSpace(id); i++)
            {
                if (string.Equals(id, call.ApiCallId, StringComparison.OrdinalIgnoreCase))
                    return true;
                var parent = FindCallByApiCallId(id);
                if (parent == null)
                    break;
                id = parent.ParentApiCallId;
            }
            return false;
        }

        /// <summary>
        /// Newest *0 consult that actually has an invitee on the wire. A mistyped dest
        /// (1029) leaves a ringing ghost that must not win over 102.
        /// </summary>
        internal static AmiEventProcessor.CallState? FindLiveNwayConsult(AmiEventProcessor.CallState? call)
        {
            if (call == null)
                return null;
            if (IsLiveNwayConsult(call) && !string.IsNullOrWhiteSpace(FindNwayInviteeChannel(call)))
                return call;

            var matches = Program.Tracking.ConsultationCalls.Values
                .Where(c => c != null && IsLiveNwayConsult(c) && NwayHangsOff(c, call))
                .OrderByDescending(c => c.StartedAt)
                .ToList();

            return matches.FirstOrDefault(c => !string.IsNullOrWhiteSpace(FindNwayInviteeChannel(c)))
                   ?? matches.FirstOrDefault();
        }

        internal static string? FindNwayInviteeChannel(AmiEventProcessor.CallState nway)
        {
            var ext = nway.Agent2Extension;
            if (string.IsNullOrWhiteSpace(ext))
                return null;

            if (nway.Legs.TryGetValue(ext, out var leg)
                && !string.IsNullOrWhiteSpace(leg.Channel)
                && !leg.Channel.StartsWith("Local/", StringComparison.OrdinalIgnoreCase))
                return leg.Channel.Trim();

            if (Program.ActiveAgentChannelByRecordedId.TryGetValue(nway.ApiCallId, out var mapped)
                && !string.IsNullOrWhiteSpace(mapped)
                && !mapped.StartsWith("Local/", StringComparison.OrdinalIgnoreCase))
                return mapped.Trim();

            foreach (var ch in Program.Tracking.ChannelToLinkedId.Keys)
            {
                if (string.IsNullOrWhiteSpace(ch)
                    || ch.StartsWith("Local/", StringComparison.OrdinalIgnoreCase))
                    continue;
                var peer = Helpers.GetPeerFromChannel(ch);
                if (string.Equals(peer, ext, StringComparison.OrdinalIgnoreCase))
                    return ch.Trim();
            }

            return null;
        }


public static void MapPostRoutes(
    this WebApplication app,
    IConfiguration configuration,
    ManagerConnection manager,
    IDatabaseAccess databaseAccess
)
{
    app.MapPost("/clicktodial", async (HttpContext ctx) =>
        await ClickToDialHandler(ctx, configuration, manager, databaseAccess)
    );

app.MapMethods("/callcontrol/{action}", new[] { "GET", "POST", "PUT" }, async (
    HttpContext ctx,
    string action) =>
{
    return await HandleCallControl(ctx, action, manager);
});

// EvolveAuth posts the Zoho setup payload here instead of putting clientSecret in the
// browser-visible /setup URL. Behind ZohoSecurity:SetupInitEnabled (off by default).
app.MapPost("/setup-init", async (HttpRequest request) =>
{
    if (!configuration.GetValue<bool>("ZohoSecurity:SetupInitEnabled"))
        return Results.NotFound();

    using var reader = new StreamReader(request.Body, System.Text.Encoding.UTF8);
    var rawBody = await reader.ReadToEndAsync();

    var seed = configuration["Zoho:StatusApiSeed"] ?? throw new InvalidOperationException("Missing Zoho:StatusApiSeed");
    if (!RequestSigner.Verify(rawBody, request.Headers["X-Timestamp"], request.Headers["X-Signature"], seed))
    {
        Log.Logger.Warning("[SetupInit] Unauthorized request — signature/timestamp check failed");
        return Results.Unauthorized();
    }

    SetupInitPayload? payload;
    try
    {
        payload = JsonSerializer.Deserialize<SetupInitPayload>(rawBody,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
    }
    catch (JsonException)
    {
        return Results.BadRequest();
    }

    if (payload is null ||
        string.IsNullOrWhiteSpace(payload.AccountCode) ||
        string.IsNullOrWhiteSpace(payload.ClientId) ||
        string.IsNullOrWhiteSpace(payload.ClientSecret) ||
        string.IsNullOrWhiteSpace(payload.RedirectUri))
        return Results.BadRequest();

    var token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    // Single-use, short-lived staging — never log rawBody, it contains clientSecret.
    MapGetExtensions._cache.Set($"setup:{token}", payload, TimeSpan.FromMinutes(10));

    Log.Logger.Information("[SetupInit] Staged setup for accountCode={AccountCode}", payload.AccountCode);
    return Results.Json(new { token });
});
}


private static async Task<IResult> HandleCallControl(
    HttpContext ctx,
    string action,
    ManagerConnection manager){

            // Zoho ALWAYS posts only:  callrefid=<pbxCallId>
            string recordedId = ctx.Request.Query["callrefid"].ToString();

            IFormCollection?  form = null;
            if (ctx.Request.HasFormContentType)
                form = await ctx.Request.ReadFormAsync();

            if (string.IsNullOrWhiteSpace(recordedId) && form != null)
            {
                if (form.TryGetValue("callrefid", out var v))
                    recordedId = v.ToString();
                else if (form.TryGetValue("id", out var idv))
                    recordedId = idv.ToString();
            }

            var formKeys = form == null ? "(none)" : string.Join(",", form.Keys);
            Log.Logger.Information(
                "[CallControl] Incoming {Action} callrefid={Id} formKeys={Keys} contentLength={Len}",
                action, recordedId, formKeys, ctx.Request.ContentLength);

            // Zoho ALWAYS posts only callrefid with no agent identity. When a call rang
            // multiple extensions at once (ring-group round), NotifyZohoAsync gave each
            // extension its own leg-specific id instead of the shared call id, precisely so
            // this click can be traced back to exactly one extension — resolve that here,
            // BEFORE auth, since IsLiveCallrefid only recognizes the real ApiCallId.
            string? legExtensionHint = null;
            if (Program.LegNotifyIdToApiCallId.TryGetValue(recordedId, out var parentApiCallId)
                && !string.IsNullOrWhiteSpace(parentApiCallId))
            {
                Program.LegNotifyIdToExtension.TryGetValue(recordedId, out legExtensionHint);
                Log.Logger.Information(
                    "[CallControl] Resolved leg notify id {LegId} -> callrefid={ParentId} extension={Ext}",
                    recordedId, parentApiCallId, legExtensionHint ?? "(none)");
                recordedId = parentApiCallId;
            }

            var configuration = ctx.RequestServices.GetRequiredService<IConfiguration>();
            var unauthorized = await ClickToDialKeyHelper.UnauthorizedIfInvalidCallControlAsync(
                ctx.Request, form, recordedId, configuration, ctx.RequestAborted, "[CallControl]");
            if (unauthorized != null)
                return unauthorized;

            // Zoho PhoneBridge posts a single "digit" per keypress; also accept "digits"
            // (plural) and query-string variants. Missing this was a silent no-op that
            // still returned HTTP 200, so Asterisk never saw PlayDTMF.
            var digits = ReadCallControlValue(ctx.Request, form, "digits", "digit", "dtmf", "key");

            if (string.IsNullOrWhiteSpace(recordedId))
            {
                Log.Logger.Warning("[CallControl] Missing callrefid");
                return Results.BadRequest(new { success = false, error = "Missing callrefid" });
            }

            Log.Logger.Information("[CallControl] Action={Action} for callrefid={Id}", action, recordedId);

            if (! Program.ApiCallIdToPbxKeys.TryGetValue(recordedId, out var pbxKeys) ||
                pbxKeys == null || pbxKeys.IsEmpty)
            {
                // Small retry loop:  AMI events may be processed just after originate returns. 
                // Wait up to ~1 second total (5 attempts x 200ms) for the mappings to appear.
                const int attempts = 5;
                const int delayMs = 200;

                for (int attempt = 0; attempt < attempts; attempt++)
                {
                    // quick check of existing recorded->keys
                    if (Program.ApiCallIdToPbxKeys. TryGetValue(recordedId, out var found) && found != null && ! found.IsEmpty)
                    {
                        pbxKeys = found;
                        Log.Logger.Debug("[CallControl] Resolved PBX keys from ApiCallIdToPbxKeys on attempt {Attempt} for callrefid={Id}", attempt + 1, recordedId);
                        break;
                    }

                    // reverse lookup from PbxKeyToApiCallId:  some code paths register pre: chan or uid:  keys there
                    try
                    {
                        var revKeys = Program.PbxKeyToApiCallId
                            .Where(kv => string.Equals(kv.Value, recordedId, StringComparison.OrdinalIgnoreCase))
                            .Select(kv => kv.Key)
                            .Where(k => !string.IsNullOrWhiteSpace(k))
                            . Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList();

                        if (revKeys.Count > 0)
                        {
                            pbxKeys = new ConcurrentBag<string>(revKeys);
                            // cache it back so subsequent requests are fast
                            Program.ApiCallIdToPbxKeys. TryAdd(recordedId, pbxKeys);
                            Log.Logger.Debug("[CallControl] Recovered PBX keys via reverse lookup on attempt {Attempt} for callrefid={Id}:  {Keys}", attempt + 1, recordedId, string.Join(", ", revKeys));
                            break;
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Logger.Debug(ex, "[CallControl] Reverse lookup for PBX keys failed on attempt {Attempt} for {Id}", attempt + 1, recordedId);
                    }

                    // Wait a little for AMI handlers to process events
                    try { await Task.Delay(delayMs); } catch { break; }
                }
            }

            if (pbxKeys == null || pbxKeys.IsEmpty)
            {
                if (string.Equals(action, "answer", StringComparison.OrdinalIgnoreCase))
                {
                    var recovered = RecoverLiveCallForAnswer(recordedId, legExtensionHint);
                    if (recovered != null)
                    {
                        Log.Logger.Warning(
                            "[CallControl] Answer recovered live call {Id} (from {Orig}) ext={Ext}",
                            recovered.ApiCallId, recordedId, legExtensionHint ?? recovered.AnsweredExtension ?? "");
                        recordedId = recovered.ApiCallId;
                        Program.ApiCallIdToPbxKeys.TryGetValue(recordedId, out pbxKeys);
                    }
                }

                if (pbxKeys == null || pbxKeys.IsEmpty)
                {
                    if (!string.Equals(action, "answer", StringComparison.OrdinalIgnoreCase))
                    {
                        Log.Logger.Warning("[CallControl] No PBX keys found for callrefid={Id} after retry", recordedId);
                        return Results.BadRequest(new { success = false, error = "Call not found." });
                    }
                    pbxKeys = new ConcurrentBag<string>();
                }
            }

            // Extract channels from tracked keys
            var allChannels = (pbxKeys ?? new ConcurrentBag<string>())
                .Where(k => k.StartsWith("chan:"))
                .Select(k => k.Substring(5))
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct()
                .ToList();

            if (allChannels.Count == 0
                && !string.Equals(action, "answer", StringComparison.OrdinalIgnoreCase))
            {
                Log.Logger.Warning("[CallControl] No channels for callrefid={Id}", recordedId);
                return Results.BadRequest(new { success = false, error = "No active channels for this call." });
            }

            // Prefer agent channels
            string?  agentChannel = allChannels
                .FirstOrDefault(c =>
                    c.StartsWith("SIP/EVOLVE", StringComparison.OrdinalIgnoreCase) ||
                    c.StartsWith("PJSIP/EVOLVE", StringComparison.OrdinalIgnoreCase) ||
                    c.StartsWith("Local/", StringComparison.OrdinalIgnoreCase) ||
                    Helpers.InternalExtRegex().IsMatch(c));

            // Fallback. Empty bag is allowed for Answer (resolver scans live maps).
            string chosenChannel = agentChannel ?? allChannels.FirstOrDefault() ?? string.Empty;


            try
            {
                switch (action. ToLowerInvariant())
                {
case "hold":
{
    Log.Logger.Information("[CallControl] Action=hold for callrefid={Call}", recordedId);

    var holdSvc = ctx.RequestServices.GetRequiredService<ICallHoldService>();
    var (holdOk, holdErr) = await holdSvc.HoldByApiCallIdAsync(recordedId);
    if (!holdOk)
        throw new Exception(holdErr ?? "Hold operation failed");

    break;
}

case "unhold": 
{
    Log.Logger.Information("[CallControl] Action=unhold for callrefid={Call}", recordedId);

    var holdSvc = ctx.RequestServices.GetRequiredService<ICallHoldService>();
    var (unholdOk, unholdErr) = await holdSvc.UnholdByApiCallIdAsync(recordedId);
    if (!unholdOk)
        throw new Exception(unholdErr ?? "Unhold operation failed");

    break;
}


case "hangup":
{
    Log.Logger.Information("[CallControl] Action=hangup for callrefid={Call}", recordedId);

    var amiCh = ctx.RequestServices.GetRequiredService<IAmiChannelService>();
    if (!amiCh.IsConnected)
        return Results.Problem("AMI connection not available", statusCode: 503);

    // After warm complete, Agent2's customer popup is callrefid1. End on that id must
    // hang the surviving consult (primary channels are already gone).
    var hangupCallEarly = FindCallByApiCallId(recordedId);
    if (hangupCallEarly is { IsConsultation: false }
        && Program.Tracking.ConsultationCalls.Values.FirstOrDefault(c =>
            c != null
            && c.WarmHandoffNotified
            && c.TransferSucceeded
            && string.Equals(c.ParentApiCallId, hangupCallEarly.ApiCallId, StringComparison.OrdinalIgnoreCase))
            is { } handoffConsult)
    {
        var a1 = hangupCallEarly.AnsweredExtension;
        var agent1Gone = string.IsNullOrWhiteSpace(a1)
            || !hangupCallEarly.Legs.TryGetValue(a1, out var a1Leg)
            || a1Leg.State != AmiEventProcessor.State.Answered;
        if (agent1Gone)
        {
            Log.Logger.Information(
                "[CallControl] Warm handoff hangup on callrefid1={Primary}: retarget consult {Consult}",
                recordedId, handoffConsult.ApiCallId);
            recordedId = handoffConsult.ApiCallId;
        }
    }

    // Prefer hanging up the EXTERNAL leg; AMI hangup path tears down remaining agent leg.
    // The resolver requires BOTH legs to report success, but it always fills agentChan/
    // externalChan with whatever it found (including via its own live-channel scan) even
    // on a false return — so hangup can still proceed on one remaining channel using its
    // output directly, without re-reading the same Active*ChannelByRecordedId maps the
    // resolver already checked as its first step.
    if (!AmiChannelService.TryResolveAgentAndCustomerChannels(
            recordedId, allChannels, toHint: legExtensionHint,
            out var agentChan, out var externalChan, out var resolveErr))
    {
        if (string.IsNullOrWhiteSpace(externalChan) && string.IsNullOrWhiteSpace(agentChan))
        {
            Log.Logger.Warning("[CallControl] No active channels to hangup for call {Id}: {Error}",
                recordedId, resolveErr);
            return Results.BadRequest(new { success = false, error = resolveErr ?? "No active channels for hangup" });
        }
    }

    // Live *0: each agent End only removes that agent. 101 leaving must
    // Redirect the customer onto 102 before 101's Dial() dies — hanging the
    // trunk (previous host-End path) killed everyone.
    var hangupCall = FindCallByApiCallId(recordedId);
    var nway = FindLiveNwayConsult(hangupCall);
    var nwayInviteeChan = nway != null ? FindNwayInviteeChannel(nway) : null;
    var inviteeExt = nway?.Agent2Extension;
    var hostExt = nway?.Agent1Extension;
    var endFromInvitee = nway != null
        && !string.IsNullOrWhiteSpace(nwayInviteeChan)
        && (
            (!string.IsNullOrWhiteSpace(legExtensionHint)
                && string.Equals(legExtensionHint, inviteeExt, StringComparison.OrdinalIgnoreCase))
            || (hangupCall is { IsNway: true }
                && string.Equals(hangupCall.ApiCallId, nway.ApiCallId, StringComparison.OrdinalIgnoreCase)
                && (string.IsNullOrWhiteSpace(legExtensionHint)
                    || !string.Equals(legExtensionHint, hostExt, StringComparison.OrdinalIgnoreCase))));

    string? channelToHangup;
    if (endFromInvitee)
    {
        channelToHangup = nwayInviteeChan;
        Log.Logger.Information(
            "[CallControl] Nway End from invitee {Ext}: drop {Agent} only callrefid={Id} nway={Nway}",
            inviteeExt ?? "", nwayInviteeChan, recordedId, nway!.ApiCallId);
    }
    else if (nway != null && !string.IsNullOrWhiteSpace(agentChan))
    {
        if (!string.IsNullOrWhiteSpace(externalChan)
            && !string.IsNullOrWhiteSpace(nwayInviteeChan)
            && !string.Equals(externalChan, nwayInviteeChan, StringComparison.OrdinalIgnoreCase))
        {
            // Pin this consult so the Hangup *event* our own HangupAsync(agentChan) below
            // is about to generate doesn't ALSO trigger TryKeepNwayRemainderAsync — that
            // passive handler exists for a phone physically hanging up, and doing its
            // "keep the survivors together" work a second time here raced with the park
            // just below: it re-redirected the customer we'd already parked, tore down
            // the fresh bridge, and collaterally hung up the invitee — which then got
            // wrongly reported to Zoho as "ended" even though the invitee should have
            // survived. Confirmed live 2026-08-16.
            Program.TransferInProgress[nway.ApiCallId] = DateTime.UtcNow;

            await amiCh.SetVarAsync(externalChan, "NWAY_STAY_PEER", nwayInviteeChan, ctx.RequestAborted);
            await amiCh.SetVarAsync(externalChan, "__NWAY_STAY_PEER", nwayInviteeChan, ctx.RequestAborted);
            var (stayOk, stayErr) = await amiCh.RedirectAsync(
                externalChan, "nway-stay", "s", "1", ctx.RequestAborted);
            Log.Logger.Information(
                "[CallControl] Nway End from host {Host}: park customer {Cust} on {Invitee} ok={Ok} err={Err}",
                hostExt ?? legExtensionHint ?? "", externalChan, nwayInviteeChan, stayOk, stayErr ?? "");

            // Redirect is fire-and-forget from AMI's point of view — Asterisk has not
            // actually pulled the customer out of the shared bridge yet when this returns.
            // This 3-way is still native chan_sip simple_bridge (2-party RTP passthrough)
            // even with 3 legs in it, so hanging up the host immediately after races the
            // redirect: tearing down one member via AMI Hangup destroys the whole bridge
            // object, killing the invitee's channel too, before the customer's redirected
            // Bridge(customer, invitee) in nway-stay can grab a still-live invitee.
            // Confirmed live 2026-08-16: "Bridge failed because channel ... does not exist"
            // followed by the whole call dropping. Give the redirect time to land first.
            if (stayOk)
                await Task.Delay(500, ctx.RequestAborted);
        }

        channelToHangup = agentChan;
        Log.Logger.Information(
            "[CallControl] Nway End from host {Host}: drop host {Agent} only callrefid={Id}",
            hostExt ?? legExtensionHint ?? "", agentChan, recordedId);
    }
    else if (!string.IsNullOrWhiteSpace(agentChan)
             && hangupCall != null
             && hangupCall.AnsweredExtension is { } warmAgent1
             && hangupCall.Legs.TryGetValue(warmAgent1, out var warmA1Leg)
             && warmA1Leg.State == AmiEventProcessor.State.Answered
             && Program.Tracking.ConsultationCalls.Values.FirstOrDefault(c => c != null
                    && c.Kind == AmiEventProcessor.TransferKind.Attended
                    && !c.IsNway
                    && string.Equals(c.ParentApiCallId, hangupCall.ApiCallId, StringComparison.OrdinalIgnoreCase)
                    && c.Legs.Values.Any(l => l.State == AmiEventProcessor.State.Answered)) is { } warmConsult)
    {
        // Warm transfer: Agent1 presses End on its own popup while the attended consult with Agent2
        // is answered. That COMPLETES the transfer (same as Agent1's phone hanging up): drop only
        // Agent1's channel so the customer stays with Agent2. Hanging the external trunk (below)
        // dropped the whole call. Blind/other consults and unanswered consults are unaffected.
        // In a chain of transfers (the clicked popup belongs to a consult) Agent1's channel is the leg the
        // customer's Dial() is waiting on, so dropping it takes the customer down too (confirmed live
        // 2026-10-14 11:01:08). Park the customer on Agent2's channel first, as the n-way End does.
        if (hangupCall.IsConsultation
            && !string.IsNullOrWhiteSpace(externalChan)
            && Program.ActiveAgentChannelByRecordedId.TryGetValue(warmConsult.ApiCallId, out var warmAgent2Chan)
            && !string.IsNullOrWhiteSpace(warmAgent2Chan)
            && !string.Equals(externalChan, warmAgent2Chan, StringComparison.OrdinalIgnoreCase))
        {
            Program.TransferInProgress[warmConsult.ApiCallId] = DateTime.UtcNow;
            Program.TransferInProgress[hangupCall.ApiCallId] = DateTime.UtcNow;
            await amiCh.SetVarAsync(externalChan, "NWAY_STAY_PEER", warmAgent2Chan, ctx.RequestAborted);
            await amiCh.SetVarAsync(externalChan, "__NWAY_STAY_PEER", warmAgent2Chan, ctx.RequestAborted);
            var (parkOk, parkErr) = await amiCh.RedirectAsync(
                externalChan, "nway-stay", "s", "1", ctx.RequestAborted);
            Log.Logger.Information(
                "[CallControl] Chain End: park customer {Cust} on {Agent2} ok={Ok} err={Err}",
                externalChan, warmAgent2Chan, parkOk, parkErr ?? "");
        }

        channelToHangup = agentChan;
        Log.Logger.Information(
            "[CallControl] Agent1 End completes warm transfer: drop {Agent} only callrefid={Id}; customer stays with consult {Consult}",
            agentChan, recordedId, warmConsult.ApiCallId);
    }
    else if (!string.IsNullOrWhiteSpace(agentChan)
             && hangupCall is { IsConsultation: true, Kind: AmiEventProcessor.TransferKind.Attended, IsNway: false, TransferSucceeded: false }
             && !string.IsNullOrWhiteSpace(legExtensionHint)
             && string.Equals(legExtensionHint, hangupCall.Agent2Extension, StringComparison.OrdinalIgnoreCase))
    {
        // Agent2 presses End on the live attended consult before the transfer completes: drop only
        // Agent2's channel so Agent1 keeps the customer. Hanging the external trunk (below) dropped
        // the whole call (live 2026-10-25 09:46:17, 102 ended consult from 101).
        // Phone-warm: the first SIP drop of Agent2 is treated as the page bridge collapsing and the
        // dialplan re-dials the handset (live 2026-10-25 10:05:09: 102 End re-dialed 102, the consult
        // stayed Answered, and Agent1's later End "completed" a transfer to nobody, leaving the trunk up).
        // A deliberate End is a real deny: count the retry as spent and drop the Local halves that run
        // the Dial() first so nothing re-dials.
        if (hangupCall.PhoneWarmConsult)
        {
            hangupCall.PhoneWarmSipDrops = Math.Max(hangupCall.PhoneWarmSipDrops, 1);
            var localPrefix = "Local/" + legExtensionHint + "@";
            foreach (var kv in Program.Tracking.ChannelToApiCallId.ToArray())
            {
                if (!string.Equals(kv.Value, hangupCall.ApiCallId, StringComparison.OrdinalIgnoreCase)
                    || !kv.Key.StartsWith(localPrefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                var (localOk, localErr) = await amiCh.HangupAsync(kv.Key, ct: ctx.RequestAborted);
                Log.Logger.Information(
                    "[CallControl] Phone-warm Agent2 End: drop Local half {Chan} ok={Ok} err={Err}",
                    kv.Key, localOk, localErr ?? "");
            }
        }

        channelToHangup = agentChan;
        Log.Logger.Information(
            "[CallControl] Agent2 {Ext} End on live attended consult: drop {Agent} only callrefid={Id}; customer stays with Agent1",
            legExtensionHint, agentChan, recordedId);
    }
    else
    {
        channelToHangup = !string.IsNullOrWhiteSpace(externalChan) ? externalChan : agentChan;
    }

    if (string.IsNullOrWhiteSpace(channelToHangup))
    {
        Log.Logger.Error("[CallControl] Cannot hang up call {Id}: no active channel was found", recordedId);
        return Results.Problem("No active channel found for this call", statusCode: 409);
    }

    Log.Logger.Information("[CallControl] Hanging up call {Id} by channel {Chan} (external={Ext}, agent={Agt})",
        recordedId, channelToHangup, externalChan ?? "<null>", agentChan ?? "<null>");

    var (hangOk, hangErr) = await amiCh.HangupAsync(channelToHangup, ct: ctx.RequestAborted);
    if (!hangOk)
    {
        // "No such channel" is HangupAsync's benign sentinel for the race where the
        // customer/agent already hung up naturally moments before this request arrived —
        // the call is already gone, which is exactly what a hangup was asked to achieve.
        if (string.Equals(hangErr, "No such channel", StringComparison.OrdinalIgnoreCase))
        {
            Log.Logger.Information(
                "[CallControl] Hangup no-op for callrefid={Id} channel={Chan} (already gone)",
                recordedId, channelToHangup);
            break;
        }

        Log.Logger.Error("[CallControl] Failed to hangup channel {Chan} for callrefid={Id}: {Error}",
            channelToHangup, recordedId, hangErr);
        return Results.Problem(hangErr ?? "Hangup failed", statusCode: 500);
    }

    Log.Logger.Information("[CallControl] OK: hangup executed for callrefid={Id} channel={Chan}",
        recordedId, channelToHangup);
    break;
}


                    case "answer":
                    {
                        Log.Logger.Information("[CallControl] Action=answer for callrefid={Call}", recordedId);

                        var amiCh = ctx.RequestServices.GetRequiredService<IAmiChannelService>();
                        if (!amiCh.IsConnected)
                            return Results.Problem("AMI connection not available", statusCode: 503);

                        string? formTo = null;
                        string? formZohoUser = null;
                        if (form != null)
                        {
                            if (form.TryGetValue("to", out var toVal)) formTo = toVal.ToString();
                            if (form.TryGetValue("zohouser", out var zuVal)) formZohoUser = zuVal.ToString();
                        }
                        if (string.IsNullOrWhiteSpace(formTo))
                            formTo = ctx.Request.Query["to"].ToString();
                        if (string.IsNullOrWhiteSpace(formZohoUser))
                            formZohoUser = ctx.Request.Query["zohouser"].ToString();
                        if (string.IsNullOrWhiteSpace(formTo))
                            formTo = legExtensionHint;

                        // Incoming ring groups share ONE id across agents and Zoho's Answer carries
                        // only that id, so the agent can't be named by the request. If exactly one
                        // agent is ringing it is unambiguous; with several ringing at once (parallel)
                        // it is a guess (earliest rung) and is logged as such.
                        if (string.IsNullOrWhiteSpace(formTo))
                        {
                            var ringingLegs = Program.Tracking.PrimaryCalls.Values
                                .Where(c => c != null && c.IsIncoming && !c.IsConsultation
                                            && string.Equals(c.ApiCallId, recordedId, StringComparison.OrdinalIgnoreCase))
                                .SelectMany(c => c.Legs)
                                .Where(l => l.Value.State == AmiEventProcessor.State.Ringing)
                                .OrderBy(l => l.Value.StartedAt)
                                .ToList();
                            if (ringingLegs.Count > 0)
                            {
                                formTo = ringingLegs[0].Key;
                                if (ringingLegs.Count == 1)
                                    Log.Logger.Information("[CallControl] Answer on shared id {Id}: single ringing agent {Ext}", recordedId, formTo);
                                else
                                    Log.Logger.Warning("[CallControl] Answer on shared id {Id} is ambiguous ({Count} agents ringing); using earliest {Ext}",
                                        recordedId, ringingLegs.Count, formTo);
                            }
                        }

                        if (IsCallAlreadyAnswered(recordedId, formTo))
                        {
                            Log.Logger.Information("[CallControl] Answer no-op, already answered: {Id}", recordedId);
                            break;
                        }

                        // *0 n-way: 102 is already on the live bridge and Dial()ing 101.
                        // The consult-Answer path parks the customer and zoho-aborts 102 —
                        // wrong here, since neither is meant to leave the bridge. Instead,
                        // AnswerNwayInviteAsync cancels only 101's own ringing leg and
                        // replaces it with an auto-answered one BridgeAdd'd onto the host.
                        var nwayCall = FindCallByApiCallId(recordedId);
                        if (nwayCall is { IsNway: true })
                        {
                            // IsCallAlreadyAnswered (above) reads the leg's State, but nothing
                            // sets that to Answered until a later, separate AMI event
                            // (NewState/Bridge join) arrives — so it does not catch a duplicate
                            // Answer landing in that gap. AnswerNewAgentChannel is set the
                            // instant AnswerNwayInviteAsync's replacement channel is bound
                            // (AmiEventProcessor.AmiEvents.cs ~1032), well before that later
                            // event, and stays set for the rest of the call — check it here
                            // instead of mutating leg.State ourselves, which would make the
                            // real AnswerLegAsync silently skip its own NotifyZohoAsync
                            // "answered" call when it later finds the leg no longer Ringing.
                            // Confirmed live 2026-08-16 twice: first a duplicate click hung up
                            // the channel this endpoint had just bridged in (reported to Zoho
                            // as "missed", then re-originated agent-to-agent with the customer
                            // dropped); then marking leg.State directly to fix that silently
                            // broke the genuine "answered" notification for the first Answer.
                            if (Program.AnswerNewAgentChannel.ContainsKey(recordedId))
                            {
                                Log.Logger.Information("[CallControl] Nway Answer no-op, already answered: {Id}", recordedId);
                                break;
                            }

                            var nwayExt = nwayCall.Agent2Extension ?? formTo;
                            string? nwayRingingChannel = null;
                            if (!string.IsNullOrWhiteSpace(nwayExt) && nwayCall.Legs.TryGetValue(nwayExt, out var nwayLeg))
                                nwayRingingChannel = nwayLeg.Channel;

                            if (string.IsNullOrWhiteSpace(nwayExt)
                                || string.IsNullOrWhiteSpace(nwayRingingChannel)
                                || string.IsNullOrWhiteSpace(nwayCall.NwayHostChannel))
                            {
                                Log.Logger.Information(
                                    "[CallControl] Answer on n-way invite {Id}: channel not yet known (ext={Ext} ringing={Ringing} host={Host}) — leave existing ring",
                                    recordedId, nwayExt ?? "", nwayRingingChannel ?? "(none)", nwayCall.NwayHostChannel ?? "(none)");
                                break;
                            }

                            // AnswerNwayInviteAsync is about to Hangup nwayRingingChannel on
                            // purpose. Without a pin, the Hangup handler's AnswerInProgress
                            // suppression (AmiEventProcessor.AmiEvents.cs ~1585) has no way to
                            // tell that apart from a genuine miss/reject, and reports it to Zoho
                            // as "missed" — confirmed live: 2026-08-16 00:08 test sent a false
                            // missed notification + CRM record for exactly this hangup. The pin
                            // value must be the real, still-live customer channel (not a dummy) —
                            // the suppression logic exempts only that one channel, so a genuine
                            // customer hangup during this window still processes normally.
                            string? nwayCustomerChannel = null;
                            var nwayWalk = nwayCall.ParentApiCallId;
                            var nwayWalkSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            while (!string.IsNullOrWhiteSpace(nwayWalk) && nwayWalkSeen.Add(nwayWalk))
                            {
                                if (Program.ActiveExternalChannelByRecordedId.TryGetValue(nwayWalk, out var cust)
                                    && !string.IsNullOrWhiteSpace(cust))
                                {
                                    nwayCustomerChannel = cust;
                                    break;
                                }
                                nwayWalk = FindCallByApiCallId(nwayWalk)?.ParentApiCallId;
                            }
                            if (string.IsNullOrWhiteSpace(nwayCustomerChannel))
                                Log.Logger.Warning(
                                    "[CallControl] Nway Answer {Id}: could not resolve customer channel to exempt from AnswerInProgress suppression",
                                    recordedId);

                            if (!Program.AnswerInProgress.TryAdd(recordedId, nwayCustomerChannel ?? ""))
                            {
                                Log.Logger.Information(
                                    "[CallControl] Nway Answer already in progress for {Id}, rejecting duplicate", recordedId);
                                return Results.Conflict(new { success = false, error = "Answer already in progress" });
                            }

                            bool nwayOk;
                            string? nwayErr;
                            bool nwayAutoAnswered;
                            try
                            {
                                // Same reasoning as the consult-answer path above: Zoho closes the
                                // HTTP POST in ~7-10s, but the originate can take longer, so this
                                // must not be tied to ctx.RequestAborted.
                                using var nwayAnswerCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                                (nwayOk, nwayErr, nwayAutoAnswered) = await amiCh.AnswerNwayInviteAsync(
                                    nwayRingingChannel, nwayCall.NwayHostChannel, nwayExt,
                                    nwayCall.ExternalNumber, recordedId, nwayAnswerCts.Token);
                            }
                            finally
                            {
                                // Wait for the cancelled ringing leg's Hangup event to be swallowed
                                // (map dropped) before releasing the lock — same reasoning as the
                                // two-party path's drain wait above.
                                var nwayDrainDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
                                while (DateTime.UtcNow < nwayDrainDeadline
                                       && Program.Tracking.ChannelToApiCallId.ContainsKey(nwayRingingChannel)
                                       && !ctx.RequestAborted.IsCancellationRequested)
                                {
                                    try { await Task.Delay(50, ctx.RequestAborted); } catch { break; }
                                }
                                Program.AnswerInProgress.TryRemove(recordedId, out _);
                            }

                            if (!nwayOk)
                            {
                                Log.Logger.Error("[CallControl] Nway Answer failed for {Id}: {Error}", recordedId, nwayErr);
                                return Results.Problem(nwayErr ?? "Nway answer failed", statusCode: 500);
                            }

                            Log.Logger.Information(
                                "[CallControl] Nway Answer {Result} callrefid={Id} ext={Ext} host={Host} reason={Reason}",
                                nwayAutoAnswered ? "OK" : "no-op", recordedId, nwayExt, nwayCall.NwayHostChannel, nwayErr ?? "(none)");
                            break;
                        }

                        if (!AmiChannelService.TryResolveAgentAndCustomerChannels(recordedId, allChannels, formTo, out var agentLeg, out var customerLeg, out var resolveErr))
                        {
                            Log.Logger.Warning("[CallControl] Answer cannot resolve channels for {Id}: {Error}", recordedId, resolveErr);
                            return Results.BadRequest(new { success = false, error = resolveErr });
                        }

                        var call = FindCallByApiCallId(recordedId);
                        var callerId = call?.ExternalNumber;
                        var consultDialer = FindConsultDialerChannel(call, customerLeg, agentLeg);

                        // Exclusive lock: value is the parked customer so hangups of cancelled
                        // ring-group legs can be distinguished from a real customer hangup.
                        if (!Program.AnswerInProgress.TryAdd(recordedId, customerLeg))
                        {
                            Log.Logger.Information(
                                "[CallControl] Answer already in progress for {Id}, rejecting duplicate",
                                recordedId);
                            return Results.Conflict(new { success = false, error = "Answer already in progress" });
                        }

                        // Pin parent + child consult ids too: parking the customer makes the
                        // original 101 Dial() return (primary hangup) while Answer is still
                        // running under the consult callrefid.
                        var answerPins = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { recordedId };
                        void PinAnswer(string? id)
                        {
                            if (string.IsNullOrWhiteSpace(id) || !answerPins.Add(id))
                                return;
                            Program.AnswerInProgress.TryAdd(id, customerLeg);
                        }
                        PinAnswer(call?.ParentApiCallId);
                        PinAnswer(call?.ApiCallId);
                        foreach (var c in Program.Tracking.ConsultationCalls.Values)
                        {
                            if (c == null) continue;
                            if (string.Equals(c.ApiCallId, recordedId, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(c.ParentApiCallId, recordedId, StringComparison.OrdinalIgnoreCase)
                                || (call != null && string.Equals(c.ParentApiCallId, call.ApiCallId, StringComparison.OrdinalIgnoreCase)))
                                PinAnswer(c.ApiCallId);
                        }

                        var autoAnswered = false;
                        try
                        {
                            // Zoho closes the HTTP POST in ~7–10s (499). Originate+auto-answer
                            // needs up to 20s. Do not tie AMI work to RequestAborted or we
                            // cancel the originate and rollback-hang the parked customer.
                            using var answerCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                            var (ok, err, didAutoAnswer) = await amiCh.AnswerIncomingAsync(
                                customerLeg, agentLeg, callerId, recordedId, consultDialer,
                                call?.AccountCode, answerCts.Token);
                            if (!ok)
                            {
                                Log.Logger.Error("[CallControl] Answer failed for {Id}: {Error}", recordedId, err);
                                return Results.Problem(err ?? "Answer failed", statusCode: 500);
                            }

                            autoAnswered = didAutoAnswer;
                            if (!autoAnswered)
                            {
                                Log.Logger.Information(
                                    "[CallControl] Answer kept existing ring callrefid={Id} agent={Agent} reason={Reason} (no new INVITE)",
                                    recordedId, agentLeg, err ?? "(unknown)");
                                break;
                            }

                            Program.ActiveAgentChannelByRecordedId.TryGetValue(recordedId, out var newAgent);
                            var processor = ctx.RequestServices.GetRequiredService<IAmiEventProcessor>();
                            await processor.MarkAnsweredFromCallControlAsync(recordedId, agentLeg, newAgent);
                        }
                        finally
                        {
                            // Wait until cancelled ringing-leg HangupEvents have been swallowed
                            // (maps dropped) before releasing the lock. Bounded so a lost event
                            // cannot stall the response. Softphone no-op never hung the
                            // original ringing channel, so do not wait on it.
                            if (autoAnswered)
                            {
                                var drainDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
                                while (DateTime.UtcNow < drainDeadline
                                       && Program.Tracking.ChannelToApiCallId.ContainsKey(agentLeg)
                                       && !ctx.RequestAborted.IsCancellationRequested)
                                {
                                    try { await Task.Delay(50, ctx.RequestAborted); } catch { break; }
                                }
                            }
                            foreach (var pin in answerPins)
                                Program.AnswerInProgress.TryRemove(pin, out _);
                        }

                        Log.Logger.Information(
                            "[CallControl] Answer OK callrefid={Id} agent={Agent} customer={Customer} to={To} zohouser={ZohoUser}",
                            recordedId, agentLeg, customerLeg, formTo ?? "", formZohoUser ?? "");
                        break;
                    }

case "mute":
{
    var amiCh = ctx.RequestServices.GetRequiredService<IAmiChannelService>();
    if (!amiCh.IsConnected)
        return Results.Problem("AMI connection not available", statusCode: 503);

    await MapPostExtensions.SetMuteStateAsync(amiCh, recordedId, chosenChannel, mute: true);
    break;
}

case "unmute":
{
    var amiCh = ctx.RequestServices.GetRequiredService<IAmiChannelService>();
    if (!amiCh.IsConnected)
        return Results.Problem("AMI connection not available", statusCode: 503);

    await MapPostExtensions.SetMuteStateAsync(amiCh, recordedId, chosenChannel, mute: false);
    break;
}



                    case "keypress":
                    {
                        var dtmf = SanitizeDtmfDigits(digits);
                        if (string.IsNullOrEmpty(dtmf))
                        {
                            Log.Logger.Warning(
                                "[CallControl] Keypress missing/invalid digit for callrefid={Id} raw={Raw}",
                                recordedId, digits);
                            return Results.BadRequest(new { success = false, error = "Missing digit" });
                        }

                        var targetChannel =
                            (Program.ActiveAgentChannelByRecordedId.TryGetValue(recordedId, out var activeDtmf)
                             && !string.IsNullOrWhiteSpace(activeDtmf))
                                ? activeDtmf
                                : chosenChannel;

                        if (string.IsNullOrWhiteSpace(targetChannel))
                        {
                            Log.Logger.Warning("[CallControl] Keypress has no channel for callrefid={Id}", recordedId);
                            return Results.BadRequest(new { success = false, error = "No active channel for keypress" });
                        }

                        Log.Logger.Information(
                            "[CallControl] Attempting Keypress digit={Digit} via PlayDTMF on channel {Channel}",
                            dtmf, targetChannel);

                        var (dtmfOk, dtmfErr) = await SendDtmfDigitsAsync(
                            manager, targetChannel, dtmf, ctx.RequestAborted);

                        if (!dtmfOk
                            && !string.Equals(targetChannel, chosenChannel, StringComparison.OrdinalIgnoreCase)
                            && !string.IsNullOrWhiteSpace(chosenChannel)
                            && string.Equals(dtmfErr, "No such channel", StringComparison.OrdinalIgnoreCase))
                        {
                            Log.Logger.Warning(
                                "[CallControl] Keypress failed on tracked channel (No such channel). Retrying on chosenChannel={Channel}",
                                chosenChannel);
                            (dtmfOk, dtmfErr) = await SendDtmfDigitsAsync(
                                manager, chosenChannel, dtmf, ctx.RequestAborted);
                            targetChannel = chosenChannel;
                        }

                        if (!dtmfOk)
                        {
                            Log.Logger.Error("[CallControl] Keypress failed for channel {Channel} digits={Digits}: {Error}",
                                targetChannel, dtmf, dtmfErr);
                            return Results.Problem(dtmfErr ?? "Keypress failed", statusCode: 500);
                        }

                        Log.Logger.Information(
                            "[CallControl] Keypress digit={Digit} sent on channel {Channel} for callrefid={Id}",
                            dtmf, targetChannel, recordedId);
                        break;
                    }

                    default:
                        return Results.BadRequest(new { success = false, error = "Unsupported action" });
                }

                Log.Logger.Information("[CallControl] OK:  {Action} executed for callrefid={Id}", action, recordedId);
                return Results.Json(new { success = true });
            }
            catch (Exception ex)
            {
                Log. Logger.Error(ex, "[CallControl] ERROR executing {Action} for callrefid={Id}", action, recordedId);
                return Results.Problem(ex.Message, statusCode: 500);
            }
        }

        // Shared extraction of AMI response fields (used from multiple places)
        private static (string?  resp, string? message, string? uniqueId, string? linkedId) ExtractAmiResponse(object? response)
        {
            if (response == null) return (null, null, null, null);
            try
            {
                var type = response.GetType();
                string? Get(params string[] names)
                {
                    foreach (var n in names)
                    {
                        var p = type.GetProperty(n, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                        if (p == null) continue;
                        var v = p.GetValue(response);
                        if (v == null) continue;
                        var s = v.ToString();
                        if (! string.IsNullOrEmpty(s)) return s;
                    }
                    return null;
                }
                var resp = Get("Response", "ResponseText", "Result");
                var message = Get("Message", "Output", "Result");
                var uniqueId = Get("UniqueId", "UniqueID", "Uniqueid", "DestUniqueId", "SrcUniqueId");
                var linkedId = Get("LinkedId", "LinkedID", "Linkedid", "Linked");
                return (resp, message, uniqueId, linkedId);
            }
            catch
            {
                try { return (response.ToString(), null, null, null); } catch { return (null, null, null, null); }
            }
        }

        private static string ExtractAnyStringFromAmiResponse(object? resp)
        {
            if (resp == null) return string.Empty;
            try
            {
                var t = resp.GetType();
                var sb = new List<string>();
                var candidates = new[] { "Output", "Message", "Response", "Result", "Lines", "Line" };
                foreach (var name in candidates)
                {
                    var p = t.GetProperty(name, BindingFlags. Public | BindingFlags.Instance | BindingFlags.IgnoreCase);

                    if (p != null)
                    {
                        var v = p.GetValue(resp);
                        if (v is string s && !string.IsNullOrEmpty(s)) sb.Add(s);
                        else if (v is IEnumerable<string> seqStr) sb.Add(string.Join("\n", seqStr));
                        else if (v is IEnumerable<object> seqObj) sb.Add(string.Join("\n", seqObj.Select(o => o?. ToString() ?? "")));
                        else if (v != null) sb.Add(v.ToString() ?? "");
                    }
                }
                foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (p.PropertyType == typeof(string))
                    {
                        var val = p.GetValue(resp) as string;
                        if (! string.IsNullOrEmpty(val)) sb.Add(val);
                    }
                }
                var joined = string.Join("\n", sb. Where(s => !string.IsNullOrEmpty(s)));
                return joined;
            }
            catch (Exception ex)
            {
                Log.Logger.Debug(ex, "[AMI] Failed to extract text from AMI response via reflection");
                try { return resp.ToString() ?? ""; } catch { return ""; }
            }
        }

        private static CallErrorCode DetermineErrorCode(string message)
        {
            if (string.IsNullOrEmpty(message)) return CallErrorCode.Generic;
            if (message.Contains("busy", StringComparison.OrdinalIgnoreCase)) return CallErrorCode.Busy;
            if (message.Contains("invalid", StringComparison.OrdinalIgnoreCase)) return CallErrorCode.Invalid;
            if (message.Contains("blocked", StringComparison.OrdinalIgnoreCase)) return CallErrorCode.Blocked;
            if (message.Contains("unavailable", StringComparison.OrdinalIgnoreCase)) return CallErrorCode.NotAvailable;
            if (message.Contains("no answer", StringComparison.OrdinalIgnoreCase)) return CallErrorCode.NoAnswer;
            if (message.Contains("rejected", StringComparison.OrdinalIgnoreCase)) return CallErrorCode.Rejected;
            return CallErrorCode.Generic;
        }

        private static string SanitizeZohoMessage(string?  msg)
        {
            if (string.IsNullOrWhiteSpace(msg)) return string.Empty;
            var noPeer = PeerSuffixPattern().Replace(msg, "").Trim();
            noPeer = ParenthesisSuffixPattern().Replace(noPeer, "").Trim();
            noPeer = ControlCharPattern().Replace(noPeer, " ");
            noPeer = WhitespacePattern().Replace(noPeer, " ").Trim();
            const int maxLen = 512;
            if (noPeer.Length > maxLen) noPeer = noPeer. Substring(0, maxLen);
            return noPeer;
        }

        // Evidence checker used by click-to-dial deferral logic (kept here so only one copy exists)
        private static bool IsLogicalCallAlreadyCreatedByEvidence(string?  pbxGuid, string? amiUniqueId, string? linkedUniqueId, string? channelPrefix, string? extension, string? normalizedTo)
        {
            if (string.IsNullOrEmpty(pbxGuid)) return false;
            var pbx = pbxGuid! ;

            try
            {
                if (Program.CallStartTimes.ContainsKey(pbx))
                {
                    Log.Logger.Debug("[Evidence] CallStartTimes contains PBX GUID {Pbx}", pbx);
                    return true;
                }
            }
            catch { }

            try
            {
                foreach (var kv in Program.PbxKeyToApiCallId)
                {
                    if (! string. Equals(kv.Value, pbx, StringComparison.OrdinalIgnoreCase)) continue;
                    if (kv.Key.StartsWith("pre:", StringComparison.OrdinalIgnoreCase)) continue;
                    Log.Logger.Debug("[Evidence] PbxKeyToApiCallId maps key={Key} -> recorded={Recorded} (accepted)", kv.Key, kv.Value);
                    return true;
                }
            }
            catch { }

            try
            {
                foreach (var kv in Program.ApiCallIdToPbxKeys)
                {
                    var recordedId = kv.Key;
                    var bag = kv.Value;
                    if (bag == null) continue;

                    if (! string.IsNullOrEmpty(channelPrefix) && bag.Any(k => ! string.IsNullOrEmpty(k) && (k. Equals(channelPrefix, StringComparison.OrdinalIgnoreCase) || k.IndexOf(channelPrefix + "-", StringComparison.OrdinalIgnoreCase) >= 0)))
                    {
                        Log.Logger.Debug("[Evidence] ApiCallIdToPbxKeys contains channelPrefix match for recorded={Recorded}", recordedId);
                        try { Program.PbxKeyToApiCallId.TryAdd(recordedId, pbx); } catch { }
                        return true;
                    }

                    if (!string.IsNullOrEmpty(amiUniqueId) && bag.Any(k => !string. IsNullOrEmpty(k) && (k.Equals(amiUniqueId, StringComparison.OrdinalIgnoreCase) || k.IndexOf(amiUniqueId, StringComparison.OrdinalIgnoreCase) >= 0)))
                    {
                        Log.Logger.Debug("[Evidence] ApiCallIdToPbxKeys contains amiUniqueId match ({Uid}) -> recorded={Recorded}", amiUniqueId, recordedId);
                        try { Program.PbxKeyToApiCallId.TryAdd(recordedId, pbx); } catch { }
                        return true;
                    }

                    if (!string.IsNullOrEmpty(linkedUniqueId) && bag.Any(k => !string.IsNullOrEmpty(k) && (k.Equals(linkedUniqueId, StringComparison.OrdinalIgnoreCase) || k.IndexOf(linkedUniqueId, StringComparison.OrdinalIgnoreCase) >= 0)))
                    {
                        Log.Logger.Debug("[Evidence] ApiCallIdToPbxKeys contains linkedUniqueId match ({Lid}) -> recorded={Recorded}", linkedUniqueId, recordedId);
                        try { Program. PbxKeyToApiCallId.TryAdd(recordedId, pbx); } catch { }
                        return true;
                    }
                }
            }
            catch { }

            try
            {
                if (! string.IsNullOrEmpty(normalizedTo) || !string.IsNullOrEmpty(extension))
                {
                    var now = DateTime.UtcNow;
                    foreach (var kv in Program.CallStartTimes)
                    {
                        var info = kv.Value;
                        if (info == null) continue;
                        bool extMatch = ! string.IsNullOrEmpty(extension) && string.Equals(info. Caller, extension, StringComparison. OrdinalIgnoreCase);
                        bool destMatch = !string.IsNullOrEmpty(normalizedTo) && string.Equals(info.Connected, normalizedTo, StringComparison.OrdinalIgnoreCase);
                        if ((extMatch && destMatch) && (now - info.StartUtc).TotalSeconds < 60)
                        {
                            Log.Logger.Debug("[Evidence] CallStartTimes heuristic matched recorded={Recorded}", kv.Key);
                            try { Program.PbxKeyToApiCallId.TryAdd(kv. Key, pbx); } catch { }
                            return true;
                        }
                    }
                }
            }
            catch { }

            try
            {
                if (!string.IsNullOrEmpty(amiUniqueId))
                {
                    if (Program.PbxKeyToApiCallId.TryGetValue(amiUniqueId, out var mapped) && ! string.IsNullOrEmpty(mapped))
                    {
                        if (string.Equals(mapped, pbx, StringComparison.OrdinalIgnoreCase))
                        {
                            Log.Logger.Debug("[Evidence] PbxKeyToApiCallId maps amiUniqueId={Uid} -> recorded={Rec}", amiUniqueId, mapped);
                            return true;
                        }
                    }
                }
                if (!string.IsNullOrEmpty(linkedUniqueId))
                {
                    if (Program.PbxKeyToApiCallId.TryGetValue(linkedUniqueId, out var mappedLinked) && !string.IsNullOrEmpty(mappedLinked))
                    {
                        if (string.Equals(mappedLinked, pbx, StringComparison.OrdinalIgnoreCase))
                        {
                            Log.Logger. Debug("[Evidence] PbxKeyToApiCallId maps linkedUniqueId={Lid} -> recorded={Rec}", linkedUniqueId, mappedLinked);
                            return true;
                        }
                    }
                }
            }
            catch { }

            return false;
        }

        // Added parameter zohoClickToDialErrorEndpoint so callers can control the exact Zoho endpoint
        // (matches Zoho PhoneBridge spec). Default kept for backward compatibility.
        private static async Task SendOrDeferClickToDialErrorAsync(
            Dictionary<string, string> errorFields,
            string? amiUniqueId,
            string pbxGuid,
            string?  normalizedTo,
            string? channelPrefix = null,
            string? extension = null,
            string zohoClickToDialErrorEndpoint = "clicktodialerror")
        {
            var canonical = pbxGuid ??  (errorFields.TryGetValue("id", out var idVal) ? idVal : "<none>");
            Log.Logger.Information("[ClickToDial] Defer-check: canonical={Canonical}, amiUniqueId={AmiUniqueId}, channelPrefix={ChannelPrefix}, extension={Extension}, normalizedTo={NormalizedTo}",
                canonical, amiUniqueId ??  "<null>", channelPrefix ?? "<null>", extension ?? "<null>", normalizedTo ?? "<null>");

            string? linkedUniqueId = null;
            var linkedKeys = new[] { "linkedid", "linked_id", "LinkedID", "LinkedId", "linkedID" };
            foreach (var lk in linkedKeys)
            {
                if (errorFields.TryGetValue(lk, out var lv) && !string.IsNullOrWhiteSpace(lv)) { linkedUniqueId = lv. Trim(); break; }
            }

            bool evidence = false;
            try
            {
                evidence = IsLogicalCallAlreadyCreatedByEvidence(pbxGuid, amiUniqueId, linkedUniqueId, channelPrefix, extension, normalizedTo);
            }
            catch (Exception ex)
            {
                Log.Logger.Warning(ex, "[ClickToDial] Evidence check threw; proceeding conservatively (no evidence).");
                evidence = false;
            }

            if (evidence)
            {
                Log.Logger.Information("[ClickToDial] Deferring clicktodialerror for {Canonical} because PBX/AMI evidence exists; AMI events will notify Zoho.", canonical);

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(10));
                        var stillHas = false;
                        try
                        {
                            stillHas = IsLogicalCallAlreadyCreatedByEvidence(pbxGuid, amiUniqueId, linkedUniqueId, channelPrefix, extension, normalizedTo);
                        }
                        catch (Exception ex2)
                        {
                            Log.Logger.Warning(ex2, "[ClickToDial] Fallback evidence check threw for {Canonical}", canonical);
                            stillHas = false;
                        }

                        if (! stillHas)
                        {
                            Log.Logger.Warning("[ClickToDial] Fallback:  no AMI evidence for {Canonical} after wait; sending clicktodialerror.", canonical);
                            if (errorFields.TryGetValue("message", out var rawMsg)) errorFields["message"] = SanitizeZohoMessage(rawMsg);
                            // Ensure Zoho sees the expected 'rejected' code for originate rejection. 
                            errorFields["code"] = "rejected";
                            Program.Tracking.EnqueueZohoNotification(errorFields, zohoClickToDialErrorEndpoint);
                        }
                        else
                        {
                            Log.Logger.Information("[ClickToDial] Fallback:  AMI evidence arrived for {Canonical}; skipping clicktodialerror.", canonical);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Logger.Error(ex, "[ClickToDial] Exception in fallback send for {Canonical}", canonical);
                    }
                });
            }
            else
            {
                const int QuickRecheckDelayMs = 5000;
                Log.Logger. Information("[ClickToDial] No PBX/AMI evidence for {Canonical}; waiting {DelayMs}ms before final send to allow transfer-linked legs to appear.", canonical, QuickRecheckDelayMs);

                try
                {
                    await Task.Delay(QuickRecheckDelayMs);

                    var stillHas = false;
                    try
                    {
                        stillHas = IsLogicalCallAlreadyCreatedByEvidence(pbxGuid, amiUniqueId, linkedUniqueId, channelPrefix, extension, normalizedTo);
                    }
                    catch (Exception ex2)
                    {
                        Log.Logger.Warning(ex2, "[ClickToDial] Evidence re-check threw for {Canonical}", canonical);
                        stillHas = false;
                    }

                    if (stillHas)
                    {
                        Log.Logger.Information("[ClickToDial] Evidence appeared during quick re-check for {Canonical}; skipping immediate clicktodialerror.", canonical);
                        return;
                    }

                    if (errorFields.TryGetValue("message", out var rawMsg)) errorFields["message"] = SanitizeZohoMessage(rawMsg);

                    Log.Logger.Information("[ClickToDial] Quick re-check: still no PBX/AMI evidence for {Canonical}; sending clicktodialerror immediately.", canonical);
                    errorFields["code"] = "rejected";
                    Program.Tracking.EnqueueZohoNotification(errorFields, zohoClickToDialErrorEndpoint);

                }
                catch (Exception ex)
                {
                    Log.Logger.Error(ex, "[ClickToDial] Exception during quick re-check/send for {Canonical}", canonical);
                    try
                    {
                        if (errorFields.TryGetValue("message", out var rawMsg)) errorFields["message"] = SanitizeZohoMessage(rawMsg);
                        errorFields["code"] = "rejected";
                        Program.Tracking.EnqueueZohoNotification(errorFields, zohoClickToDialErrorEndpoint);

                    }
                    catch (Exception inner)
                    {
                        Log.Logger.Error(inner, "[ClickToDial] Final fallback send also failed for {Canonical}", canonical);
                    }
                }
            }
        }

        /// <summary>
        /// Peer online check for click-to-dial. Soft-fails open: AMI down / exception / ambiguous
        /// parse ⇒ treat as "unknown" (caller should proceed). Only Found&amp;&amp;!Online is a real offline.
        /// Returns (online, confidence): online=true means proceed; online=false means Found and offline.
        /// </summary>
        private static async Task<(bool Online, bool Confident)> IsPeerOnlineAsync(
            IServiceProvider services,
            string peerName,
            CancellationToken ct)
        {
            try
            {
                var amiCh = services.GetRequiredService<IAmiChannelService>();

                if (!amiCh.IsConnected)
                {
                    Log.Logger.Warning(
                        "[AMI] Manager not available for peer status check; soft-fail proceed for {Peer}",
                        peerName);
                    return (true, false); // soft-fail open
                }

                var res = await amiCh.CheckPeerAsync(peerName, requiredAccountcode: null, ct: ct);

                Log.Logger.Information(
                    "[AMI] CheckPeerAsync result => Found={Found} Online={Online} Success={Success} Status={Status}",
                    res.Found, res.Online, res.Success, res.StatusText
                );

                // Check failed (exception / not connected / empty) — soft-fail open
                if (!res.Success)
                {
                    Log.Logger.Warning(
                        "[AMI] Peer check unsuccessful for {Peer} ({Err}); soft-fail proceed",
                        peerName, res.ErrorMessage ?? res.StatusText);
                    return (true, false);
                }

                // Peer not found in CLI — soft-fail open (might be PJSIP-only / name mismatch)
                if (!res.Found)
                {
                    Log.Logger.Warning(
                        "[AMI] Peer {Peer} not found in CLI; soft-fail proceed (Status={Status})",
                        peerName, res.StatusText);
                    return (true, false);
                }

                // Confident result: Found + Online or Found + Offline
                return (res.Online, true);
            }
            catch (Exception ex)
            {
                Log.Logger.Warning(ex, "[AMI] Exception in IsPeerOnlineAsync({Peer}); soft-fail proceed", peerName);
                return (true, false);
            }
        }
    }
}
