using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Serilog;

namespace AsteriskZoho
{
    internal partial class AmiEventProcessor
    {
        private readonly ConcurrentDictionary<string, byte> _crmCallsLogged = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Customer (external) number for a consult/transfer notify. Prefer the original
        /// click-to-dial destination (E.164, same value Zoho already has on callrefid1), then
        /// the consult/parent ExternalNumber. Never return an internal extension.
        /// </summary>
        private string ResolveConsultCustomerNumber(CallState call)
        {
            var candidates = new List<string>();

            void consider(string? value)
            {
                if (string.IsNullOrWhiteSpace(value)
                    || value.Equals("~~s~~", StringComparison.OrdinalIgnoreCase))
                    return;
                var formatted = Helpers.FormatPhoneNumber(value) ?? value.Trim();
                if (string.IsNullOrWhiteSpace(formatted))
                    return;
                var digits = new string(formatted.Where(char.IsDigit).ToArray());
                if (digits.Length <= 6)
                    return;
                candidates.Add(formatted);
            }

            if (!string.IsNullOrWhiteSpace(call.ParentApiCallId))
                consider(ResolveOutgoingDestination(call.ParentApiCallId, null));
            consider(ResolveOutgoingDestination(call.ApiCallId, null));
            consider(call.ExternalNumber);

            if (!string.IsNullOrWhiteSpace(call.ParentApiCallId))
            {
                var parent = FindCallStateByApiCallId(call.ParentApiCallId);
                consider(parent?.ExternalNumber);
            }

            return candidates
                .OrderByDescending(c => new string(c.Where(char.IsDigit).ToArray()).Length)
                .FirstOrDefault() ?? "";
        }

        private async Task NotifyZohoAsync(CallState call, string extension, string state)
        {
            var key = $"{call.ApiCallId}:{extension}:{state}";
            if (!_notificationsSent.TryAdd(key, 0))
            {
                Log.Debug("[Zoho] Skipping duplicate notification:  {Key}", key);
                return;
            }

            // Resolve tenant with authority ladder; stamp sticky maps for the rest of the call.
            var resolution = await _helpers.ResolveAccountCodeAsync(
                amiAccountCode: call.AccountCode,
                channel: call.Legs.TryGetValue(extension, out var legForAc) ? legForAc.Channel : null,
                extension: extension,
                stickyLinkedId: call.LinkedId,
                stickyApiCallId: call.ApiCallId);

            var accountCode = resolution.AccountCode;
            if (string.IsNullOrWhiteSpace(accountCode) || !resolution.Authoritative)
            {
                Log.Error(
                    "[Zoho] Skipping {State} for {Ext} call {ApiCallId}: no authoritative accountCode (source={Source}). Refusing wrong-tenant token.",
                    state, extension, call.ApiCallId, resolution.Source);
                // Allow a later retry if account becomes known (e.g. AMI event arrives after CTD ringing).
                _notificationsSent.TryRemove(key, out _);
                return;
            }

            call.AccountCode = accountCode;
            _helpers.RememberAccountCode(accountCode, linkedId: call.LinkedId, apiCallId: call.ApiCallId);

            var zohoUser = await _helpers.GetZohoUserForExtensionAsync(extension, accountCode);
            if (string.IsNullOrWhiteSpace(zohoUser))
            {
                Log.Warning("[Zoho] No Zoho user for extension {Ext} accountCode={AccountCode}", extension, accountCode);
                return;
            }

            // Zoho's callcontrol webhook posts back only the "id" it was given, with no agent
            // identity attached. Reusing call.ApiCallId across multiple simultaneously-ringing
            // legs (ring-group rounds) makes Answer/Hangup ambiguous — mint a distinct id per
            // leg here, the first time that leg is notified, and remember how to translate it
            // back to (call.ApiCallId, extension) in HandleCallControl.
            if (call.IsIncoming && !call.IsConsultation)
            {
                // Zoho spec (parallel/sequential ring groups): every ringing, answered, ended and
                // missed notify for one incoming call uses the SAME id on every agent. No per-leg
                // map is registered; Answer resolves the agent from the ringing legs (mappost.cs).
                // Consult/transfer calls keep their own per-leg ids (callrefid2 in the warm-transfer doc).
                if (legForAc != null && string.IsNullOrWhiteSpace(legForAc.NotifyId))
                    legForAc.NotifyId = call.ApiCallId;
            }
            else if (string.IsNullOrWhiteSpace(legForAc?.NotifyId))
            {
                // Outgoing click-to-dial already notified Zoho with call.ApiCallId.
                // Minting a new id here opens a second popup on hangup.
                var notifyId = !call.IsIncoming
                    ? call.ApiCallId
                    : ApiCallIdGenerator.Generate(call.LinkedId);
                if (legForAc != null) legForAc.NotifyId = notifyId;
                Program.LegNotifyIdToApiCallId[notifyId] = call.ApiCallId;
                Program.LegNotifyIdToExtension[notifyId] = extension;
            }
            var legNotifyId = legForAc?.NotifyId ?? call.ApiCallId;

            var fields = new Dictionary<string, string>
            {
                ["type"] = call.IsIncoming ? "received" : "dialed",
                ["state"] = state,
                ["id"] = legNotifyId,
                ["zohouser"] = zohoUser,
                ["accountcode"] = accountCode.Trim()
            };

            if (call.IsConsultation)
            {
                bool isAgent2Leg = !string.IsNullOrWhiteSpace(call.Agent2Extension) &&
                                   extension.Equals(call.Agent2Extension, StringComparison.OrdinalIgnoreCase);

                // docs/v3_WarmTransfer.pdf Agent2:
                // ringing/answered, and denied ended (!TransferSucceeded): from=Agent1 to=Agent2.
                // After TransferSucceeded, surviving ended: from=customer E.164 to=Agent2.
                // Blind / n-way / unknown stay from=customer. No transferredcallid.
                var customer = ResolveConsultCustomerNumber(call);
                if (!isAgent2Leg)
                {
                    fields["from"] = customer;
                    fields["to"] = extension;
                }
                else
                {
                    var useAgent1AsFrom = call.Kind == TransferKind.Attended
                        && !call.TransferSucceeded
                        && !call.IsNway
                        && !string.IsNullOrWhiteSpace(call.Agent1Extension);
                    fields["from"] = useAgent1AsFrom ? call.Agent1Extension! : customer;
                    fields["to"] = call.Agent2Extension ?? extension;
                }
            }
            else
            {
                fields["from"] = call.IsIncoming ? call.ExternalNumber : extension;
                fields["to"] = call.IsIncoming ? extension : call.ExternalNumber;
            }

            switch (state.ToLowerInvariant())
            {
                case "ringing":
                    break;

                case "answered":
                    break;

                case "busy":
                case "rejected":
                case "noanswer":
                case "invalid":
                case "blocked":
                case "notavailable":
                    fields["start_time"] = call.StartedAt.ToString("yyyy-MM-dd HH:mm:ss");
                    break;

                case "missed":
                case "ended":
                    fields["start_time"] = call.StartedAt.ToString("yyyy-MM-dd HH:mm:ss");

                    var durationSeconds = 0;
                    if (state.Equals("ended", StringComparison.OrdinalIgnoreCase))
                    {
                        if (call.Legs.TryGetValue(extension, out var leg) && leg.AnsweredAt.HasValue)
                            durationSeconds = (int)(DateTime.UtcNow - leg.AnsweredAt.Value).TotalSeconds;
                        fields["duration"] = durationSeconds.ToString();
                    }

                    // MixMonitor starts at ring, so missed/unanswered calls still have an
                    // API_CALL_ID. saveMixMonitorToDatabase.agi then drops the empty WAV
                    // (header-only, < 5KB) and never inserts audiofiles — advertising
                    // voiceuri here makes Zoho fetch /audio/... and 404.
                    var shouldAttachVoiceUri = state.Equals("ended", StringComparison.OrdinalIgnoreCase)
                                               && durationSeconds > 0;

                    if (!shouldAttachVoiceUri)
                    {
                        Log.Debug("[Zoho] Skipping voiceuri for {State} apiCallId={ApiCallId} duration={Duration}",
                            state, call.ApiCallId, durationSeconds);
                        break;
                    }

                    var resolvedVoiceUri = call.VoiceUri;

                    if (string.IsNullOrWhiteSpace(resolvedVoiceUri) && !string.IsNullOrWhiteSpace(call.LinkedId))
                    {
                        Program.LinkedIdToVoiceUri.TryGetValue(call.LinkedId, out resolvedVoiceUri);
                    }

                    if (!string.IsNullOrWhiteSpace(resolvedVoiceUri))
                    {
                        if (!resolvedVoiceUri.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                        {
                            try
                            {
                                var baseUri = _configuration["Zoho:RecordingBaseUri"] ?? "https://phonebridge.example.com";
                                fields["voiceuri"] = $"{baseUri.TrimEnd('/')}/audio/{accountCode}/{resolvedVoiceUri}";
                                Log.Information("[Zoho] Added voiceuri to {State} notification: {VoiceUri}", state, fields["voiceuri"]);
                            }
                            catch (Exception ex)
                            {
                                Log.Warning(ex, "[Zoho] Failed to construct voiceuri for call {ApiCallId}", call.ApiCallId);
                            }
                        }
                        else
                        {
                            fields["voiceuri"] = resolvedVoiceUri;
                        }
                    }
                    else
                    {
                        Log.Warning("[Zoho] No VoiceUri available for {State} notification: apiCallId={ApiCallId} linkedId={LinkedId}",
                            state, call.ApiCallId, call.LinkedId);
                    }

                    break;
            }

            // Enqueue so AMI event workers never block on Zoho HTTP under spike load.
            Program.Tracking.EnqueueZohoNotification(fields, "callnotify");

            Log.Information(
                "[Zoho] Enqueued {State} notification for {Ext} on call {ApiCallId} (LinkedId={LinkedId}, accountCode={AccountCode}, source={Source}, IsConsult={IsConsult}, from={From}, to={To})",
                state, extension, call.ApiCallId, call.LinkedId, accountCode, resolution.Source, call.IsConsultation,
                fields.GetValueOrDefault("from"), fields.GetValueOrDefault("to"));
        }

        /// <summary>
        /// Resolve + stamp tenant for a call. Prefer AMI AccountCode, then channel, then unique extension.
        /// </summary>
        private async Task<string?> ResolveAndRememberAccountCodeAsync(
            string? amiAccountCode,
            string? channel,
            string? extension,
            string? linkedId,
            string? apiCallId,
            string? zohoUser = null)
        {
            var resolution = await _helpers.ResolveAccountCodeAsync(
                amiAccountCode: amiAccountCode,
                channel: channel,
                extension: extension,
                zohoUser: zohoUser,
                stickyLinkedId: linkedId,
                stickyApiCallId: apiCallId);

            if (string.IsNullOrWhiteSpace(resolution.AccountCode) || !resolution.Authoritative)
            {
                Log.Warning(
                    "[Zoho] Could not authoritatively resolve accountCode (source={Source}, ami={Ami}, channel={Channel}, ext={Ext})",
                    resolution.Source, amiAccountCode ?? "", channel ?? "", extension ?? "");
                return null;
            }

            _helpers.RememberAccountCode(resolution.AccountCode, linkedId: linkedId, apiCallId: apiCallId);
            Log.Debug("[Zoho] Resolved accountCode={AccountCode} via {Source} (linkedId={LinkedId}, apiCallId={ApiCallId})",
                resolution.AccountCode, resolution.Source, linkedId ?? "", apiCallId ?? "");
            return resolution.AccountCode;
        }
    }
}
