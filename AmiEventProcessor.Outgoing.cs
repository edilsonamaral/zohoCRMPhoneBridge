using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System. Linq;
using System.Threading. Tasks;
using Serilog;

namespace AsteriskZoho
{
    internal partial class AmiEventProcessor
    {
private async Task DealWithOutgoingExternalCallAnsweredAsync(UserEventInfo info)
{
    var linkedId = info. LinkedID;
    var rawCallee = info.Callee;
    var rawCaller = info.Caller;
    var channel = info.Channel;

    // ⭐ Add null check for linkedId
    if (string. IsNullOrWhiteSpace(linkedId))
    {
        Log.Warning("[DealWithOutgoingExternalCallAnswered] Missing linkedId - skipping");
        return;
    }

    var agentExt = await TryNormalizeExtensionAsync(rawCaller) ?? await TryExtractExtensionAsync(channel);
    if (string.IsNullOrWhiteSpace(agentExt))
    {
        Log.Warning("[OnExternalCallAnswered] Unable to determine agent extension for outgoing answer (linkedId={LinkedId}) - skipping", linkedId);
        return;
    }

    string?  pbxCallId = null;

    if (! string.IsNullOrWhiteSpace(channel) && _channelToApiCallId.TryGetValue(channel, out var fromChan))
        pbxCallId = fromChan;

    if (string.IsNullOrWhiteSpace(pbxCallId))
    {
        if (Program.PbxKeyToApiCallId.TryGetValue($"link:{linkedId}", out var byLink))
            pbxCallId = byLink;
        else if (Program.PbxKeyToApiCallId.TryGetValue(linkedId, out var byLink2))
            pbxCallId = byLink2;
    }
            if (string.IsNullOrWhiteSpace(pbxCallId))
            {
                try
                {
                    var match = Program.ApiCallIdToPbxKeys
                        .FirstOrDefault(kv => kv.Value != null && kv.Value.Any(k =>
                            string.Equals(k, linkedId, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(k, $"link:{linkedId}", StringComparison.OrdinalIgnoreCase)));
                    if (! string.IsNullOrWhiteSpace(match.Key))
                        pbxCallId = match.Key;
                }
                catch { /* best effort */ }
            }

            if (string.IsNullOrWhiteSpace(pbxCallId))
            {
                pbxCallId = ApiCallIdGenerator.Generate(linkedId);
                RegisterPbxKey(pbxCallId, $"link:{linkedId}");
                RegisterPbxKey(pbxCallId, linkedId);
                if (!string.IsNullOrWhiteSpace(channel))
                {
                    _channelToApiCallId[channel] = pbxCallId;
                    RegisterPbxKey(pbxCallId, $"chan:{channel}");
                    RegisterPbxKey(pbxCallId, channel);
                }
                Log.Information("[OnExternalCallAnswered] Generated pbxCallId for direct-dial outgoing: linkedId={LinkedId} pbxCallId={PbxCallId}", linkedId, pbxCallId);
            }

            Log.Information("[OnExternalCallAnswered] Outgoing answer: agent={Agent} to={To} pbxCallId={PbxCallId}", agentExt, rawCallee, pbxCallId);

            Program.CallDirectionLookup[pbxCallId] = CallDirectionType.Out;

            string? outgoingAgentChannel = null;
            try
            {
                outgoingAgentChannel = _channelToLinkedId
                    .Where(kv => string.Equals(kv.Value, linkedId, StringComparison.OrdinalIgnoreCase))
                    .Select(kv => kv.Key)
                    . FirstOrDefault(ch =>
                    {
                        if (! IsAgentChannel(ch)) return false;
                        var peer = Helpers.GetPeerFromChannel(ch);
                        return ! string.IsNullOrWhiteSpace(peer) &&
                               (peer.Equals(agentExt, StringComparison.OrdinalIgnoreCase) ||
                                peer.EndsWith(agentExt, StringComparison.OrdinalIgnoreCase));
                    });
            }
            catch { /* best effort */ }

            if (! string.IsNullOrWhiteSpace(outgoingAgentChannel))
            {
                Program.ActiveAgentChannelByRecordedId[pbxCallId] = outgoingAgentChannel;

                RegisterPbxKey(pbxCallId, $"chan:{outgoingAgentChannel}");
                RegisterPbxKey(pbxCallId, outgoingAgentChannel);

                Log.Information("[CallControl] Outgoing mapped agent channel:  callrefid={Id} agent={Ext} chan={Chan}",
                    pbxCallId, agentExt, outgoingAgentChannel);
            }
            else
            {
                Log.Warning("[CallControl] Outgoing could not resolve agent channel: callrefid={Id} linkedId={LinkedId} agent={Ext}",
                    pbxCallId, linkedId, agentExt);
            }

            string? outgoingExternalChannel = null;
            try
            {
                outgoingExternalChannel = _channelToLinkedId
                    .Where(kv => string.Equals(kv.Value, linkedId, StringComparison.OrdinalIgnoreCase))
                    .Select(kv => kv.Key)
                    .FirstOrDefault(ch => ! IsAgentChannel(ch));
            }
            catch { /* best effort */ }

            if (!string.IsNullOrWhiteSpace(outgoingExternalChannel))
            {
                Program.ActiveExternalChannelByRecordedId[pbxCallId] = outgoingExternalChannel;

                RegisterPbxKey(pbxCallId, $"chan:{outgoingExternalChannel}");
                RegisterPbxKey(pbxCallId, outgoingExternalChannel);

                _channelRoles[outgoingExternalChannel] = ChannelRole.Customer;

                Log.Information("[CallControl] Outgoing mapped external channel: callrefid={Id} chan={Chan}",
                    pbxCallId, outgoingExternalChannel);
            }
            else
            {
                Log.Warning("[CallControl] Outgoing could not resolve external channel: callrefid={Id} linkedId={LinkedId}",
                    pbxCallId, linkedId);
            }

            string? outgoingVoiceUri = null;
            if (Program.LinkedIdToVoiceUri.TryGetValue(linkedId, out var voiceUriFromMap))
            {
                outgoingVoiceUri = voiceUriFromMap;
                Log.Debug("[OnExternalCallAnswered] Found VoiceUri for outgoing LinkedId {LinkedId} -> {VoiceUri}",
                    linkedId, outgoingVoiceUri);
            }

            var outgoingAccountCode = await ResolveAndRememberAccountCodeAsync(
                amiAccountCode: info.AccountCode,
                channel: channel,
                extension: agentExt,
                linkedId: linkedId,
                apiCallId: pbxCallId);

            var outgoingCall = new CallState
            {
                LinkedId = linkedId,
                ApiCallId = pbxCallId,
                IsIncoming = false,
                IsConsultation = false,
                ExternalNumber = rawCallee ??  "",
                StartedAt = DateTime.UtcNow,
                VoiceUri = outgoingVoiceUri,
                AccountCode = string.IsNullOrWhiteSpace(outgoingAccountCode) ? null : outgoingAccountCode.Trim()
            };

            outgoingCall.Legs[agentExt] = new LegState
            {
                State = State.Answered,
                Channel = channel,
                AnsweredAt = DateTime.UtcNow,
                // Click-to-dial already sent ringing/answered with this pbxCallId.
                NotifyId = pbxCallId
            };
            Program.LegNotifyIdToApiCallId[pbxCallId] = pbxCallId;
            Program.LegNotifyIdToExtension[pbxCallId] = agentExt;

            if (_primaryCalls.TryAdd(linkedId, outgoingCall))
            {
                CallAlert.Notify(linkedId, incoming: false, from: agentExt, to: outgoingCall.ExternalNumber);
                Log.Information("[OnExternalCallAnswered] Created primary CallState for outgoing call linkedId={LinkedId} apiCallId={ApiCallId} accountCode={AccountCode}",
                    linkedId, pbxCallId, outgoingAccountCode ?? "(none)");
            }
            else
            {
                Log.Information("[OnExternalCallAnswered] Primary CallState already exists for linkedId={LinkedId} (desk-phone ringing)", linkedId);
                if (_primaryCalls.TryGetValue(linkedId, out var existing) && existing != null)
                {
                    if (string.IsNullOrWhiteSpace(existing.AccountCode) && !string.IsNullOrWhiteSpace(outgoingAccountCode))
                        existing.AccountCode = outgoingAccountCode;
                    if (existing.Legs.TryGetValue(agentExt, out var existingLeg))
                    {
                        existingLeg.State = State.Answered;
                        existingLeg.AnsweredAt = DateTime.UtcNow;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(outgoingAccountCode))
            {
                Log.Error("[OnExternalCallAnswered] No authoritative accountCode for agent {Agent} pbxCallId={PbxCallId} — skipping answered notify",
                    agentExt, pbxCallId);
                return;
            }

            var zohoUser = await _helpers.GetZohoUserForExtensionAsync(agentExt, outgoingAccountCode);
            if (string.IsNullOrWhiteSpace(zohoUser))
            {
                Log.Warning("[OnExternalCallAnswered] No Zoho user for agent {Agent} accountCode={AccountCode} - skipping notification",
                    agentExt, outgoingAccountCode);
                return;
            }

            // Prefer the CTD destination we stored at originate (CallStartTimes.Connected /
            // PendingOriginates). Dialplan ExternalCall* Callee is often wrong (CID, ANI, etc.).
            var toNumber = ResolveOutgoingDestination(pbxCallId, rawCallee);

            var fields = new Dictionary<string, string>
            {
                ["type"] = "dialed",
                ["state"] = "answered",
                ["id"] = pbxCallId,
                ["from"] = agentExt,
                ["to"] = toNumber,
                ["zohouser"] = zohoUser,
                ["accountcode"] = outgoingAccountCode.Trim()
            };

            Program.Tracking.EnqueueZohoNotification(fields, "callnotify");
            Log.Information(
                "[Zoho] Enqueued outgoing answered notification for agent {Agent} pbxCallId={PbxCallId} to={To} accountCode={AccountCode}",
                agentExt, pbxCallId, toNumber, outgoingAccountCode);
        }

        /// <summary>
        /// Destination for outgoing PhoneBridge notify. Must stay consistent across ringing /
        /// answered / ended for the same call id — Zoho correlates on id + to.
        /// Prefer the click-to-dial / FormatPhoneNumber value (now E.164, e.g. +14072526262).
        /// </summary>
        private static string ResolveOutgoingDestination(string? pbxCallId, string? eventCallee)
        {
            if (!string.IsNullOrWhiteSpace(pbxCallId))
            {
                if (Program.CallStartTimes.TryGetValue(pbxCallId, out var cst) &&
                    !string.IsNullOrWhiteSpace(cst.Connected) &&
                    !cst.Connected.Equals("~~s~~", StringComparison.OrdinalIgnoreCase))
                {
                    var stored = cst.Connected.Trim();
                    if (!string.IsNullOrWhiteSpace(eventCallee) &&
                        !eventCallee.Equals("~~s~~", StringComparison.OrdinalIgnoreCase) &&
                        !DestinationsMatch(stored, eventCallee))
                    {
                        Log.Warning(
                            "[Zoho] Outgoing destination mismatch for {PbxCallId}: eventCallee={Event} stored={Stored} — using stored CTD destination",
                            pbxCallId, eventCallee, stored);
                    }
                    return stored;
                }

                if (Program.PendingOriginates.TryGetValue(pbxCallId, out var pending) &&
                    !string.IsNullOrWhiteSpace(pending.Destination))
                {
                    return ToE164Destination(pending.Destination);
                }
            }

            if (!string.IsNullOrWhiteSpace(eventCallee) &&
                !eventCallee.Equals("~~s~~", StringComparison.OrdinalIgnoreCase))
            {
                return ToE164Destination(eventCallee);
            }

            return "";
        }

        /// <summary>PhoneBridge customer destination: E.164 (+1 for NANP 10-digit).</summary>
        private static string ToE164Destination(string raw)
        {
            var e164 = Helpers.NormalizeNumber(raw);
            return string.IsNullOrEmpty(e164) ? raw.Trim() : e164;
        }

        private static bool DestinationsMatch(string a, string b)
        {
            var na = Helpers.NormalizeNumber(a) ?? a;
            var nb = Helpers.NormalizeNumber(b) ?? b;
            if (string.Equals(na, nb, StringComparison.OrdinalIgnoreCase))
                return true;
            // Allow 10-digit vs 11-digit NANP (407… vs 1407…)
            var da = new string(na.Where(char.IsDigit).ToArray());
            var db = new string(nb.Where(char.IsDigit).ToArray());
            if (da.Length >= 10 && db.Length >= 10)
            {
                var ta = da.Length > 10 ? da[^10..] : da;
                var tb = db.Length > 10 ? db[^10..] : db;
                return ta == tb;
            }
            return false;
        }

        private Task DealWithOutgoingExternalCallEndedOrCleanupAsync(UserEventInfo info)
        {
            var linkedId = info.LinkedID;

            if (string.IsNullOrWhiteSpace(linkedId))
                return Task.CompletedTask;

            Log.Information("[PeerStatus] ExternalCallEnded for linkedId={LinkedId}", linkedId);

            _consultationCalls.TryGetValue(linkedId, out var consultCall);
            _primaryCalls.TryGetValue(linkedId, out var primaryCall);

            if (primaryCall == null && consultCall == null)
            {
                Log.Information("[OnExternalCallEnded] No CallState found for outgoing linkedId={LinkedId}, deferring cleanup for transfer detection", linkedId);

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(3));

                        if (_primaryCalls.ContainsKey(linkedId) || _consultationCalls.ContainsKey(linkedId))
                        {
                            Log.Information("[OnExternalCallEnded] Transfer event created CallState for linkedId={LinkedId}, skipping outgoing ended notification", linkedId);
                            return;
                        }

                        var agentExt = await TryNormalizeExtensionAsync(info.Caller) ?? await TryExtractExtensionAsync(info.Channel);
                        if (string.IsNullOrWhiteSpace(agentExt))
                        {
                            Log.Warning("[OnExternalCallEnded] Unable to determine agent extension for outgoing ended (linkedId={LinkedId}) - skipping", linkedId);
                            ScheduleCleanup(linkedId);
                            return;
                        }

                        string? pbxCallId = null;
                        if (!string.IsNullOrWhiteSpace(info. Channel) && _channelToApiCallId.TryGetValue(info.Channel, out var fromChan))
                            pbxCallId = fromChan;

                        if (string.IsNullOrWhiteSpace(pbxCallId))
                        {
                            if (Program.PbxKeyToApiCallId.TryGetValue($"link:{linkedId}", out var byLink))
                                pbxCallId = byLink;
                            else if (Program.PbxKeyToApiCallId. TryGetValue(linkedId, out var byLink2))
                                pbxCallId = byLink2;
                        }

                        if (string.IsNullOrWhiteSpace(pbxCallId))
                        {
                            try
                            {
                                var match = Program.ApiCallIdToPbxKeys
                                    .FirstOrDefault(kv => kv.Value != null && kv.Value.Any(k =>
                                        string.Equals(k, linkedId, StringComparison.OrdinalIgnoreCase) ||
                                        string.Equals(k, $"link:{linkedId}", StringComparison.OrdinalIgnoreCase)));
                                if (!string. IsNullOrWhiteSpace(match.Key))
                                    pbxCallId = match.Key;
                            }
                            catch { }
                        }

                        if (string.IsNullOrWhiteSpace(pbxCallId))
                        {
                            Log.Warning("[OnExternalCallEnded] Could not resolve pbxCallId for outgoing ended (linkedId={LinkedId}) - skipping PhoneBridge notification", linkedId);
                            ScheduleCleanup(linkedId);
                            return;
                        }

                        // Prefer stored CTD destination over dialplan ExternalCallEnded.Callee
                        // (that field was wrong in production: ringing to=4072526262, ended to=14073570007).
                        var callee = ResolveOutgoingDestination(pbxCallId, info.Callee);
                        if (string.IsNullOrWhiteSpace(callee) ||
                            callee.Equals("~~s~~", StringComparison.OrdinalIgnoreCase))
                        {
                            Log.Warning(
                                "[OnExternalCallEnded] Invalid destination for outgoing unattended (linkedId={LinkedId} pbxCallId={PbxCallId} eventCallee={Event}) - skipping notification",
                                linkedId, pbxCallId, info.Callee);
                            ScheduleCleanup(linkedId);
                            return;
                        }

                        // No CallState after the transfer-detection delay means the customer
                        // never answered (click-to-dial ringing was already sent). PhoneBridge
                        // unattended states are busy/rejected/noanswer — "ended" here does not
                        // show the customer-busy popup.
                        Log.Information(
                            "[OnExternalCallEnded] Outgoing unanswered: agent={Agent} pbxCallId={PbxCallId} to={To} (eventCallee={Event})",
                            agentExt, pbxCallId, callee, info.Callee);

                        await NotifyZohoOutgoingUnattendedAsync(
                            pbxCallId, linkedId, agentExt, info.Channel, cause: 0, causeTxt: null);

                        ScheduleCleanup(linkedId);
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex, "[OnExternalCallEnded] Exception in outgoing ended handler for linkedId={LinkedId}", linkedId);
                        ScheduleCleanup(linkedId);
                    }
                });

                return Task.CompletedTask;
            }

            // 101 hanging up to complete an attended transfer fires ExternalCallEnded on the
            // consult LinkedId (and on the primary). The surviving consult (102 + customer)
            // must stay mapped so a later transfer-back can notify Zoho.
            if (consultCall != null
                && (consultCall.TransferSucceeded || IsLiveConsultation(consultCall))
                && consultCall.Legs.Values.Any(l => l.State == State.Answered || l.State == State.Ringing))
            {
                Log.Information(
                    "[OnExternalCallEnded] Ignoring ended for live consult {Id} linkedId={LinkedId} succeeded={Succeeded}",
                    consultCall.ApiCallId, linkedId, consultCall.TransferSucceeded);
                return Task.CompletedTask;
            }

            if (primaryCall != null)
            {
                var child = FindChildConsultation(primaryCall.ApiCallId);
                if (IsLiveConsultation(child)
                    && child!.Legs.Values.Any(l => l.State == State.Answered || l.State == State.Ringing))
                {
                    Log.Information(
                        "[OnExternalCallEnded] Ignoring ended for primary {Id} — child consult {Child} still live",
                        primaryCall.ApiCallId, child.ApiCallId);
                    return Task.CompletedTask;
                }

                if (primaryCall.IsIncoming && !primaryCall.IsAnswered)
                    return NotifyIncomingUnansweredMissedThenCleanupAsync(linkedId, primaryCall);
            }

            ScheduleCleanup(linkedId);
            return Task.CompletedTask;
        }

        private async Task NotifyIncomingUnansweredMissedThenCleanupAsync(string linkedId, CallState call)
        {
            await NotifyIncomingRingingLegsMissedAsync(call).ConfigureAwait(false);
            ScheduleCleanup(linkedId);
        }

        /// <summary>
        /// Newest click-to-dial request for <paramref name="ext"/> that started in the last 30s and
        /// has no agent channel bound yet. clicktodial.cs registers the request (PbxKeyToApiCallId
        /// [id]=id, CallStartTimes) only after the ~3s AMI originate returns, so the agent's
        /// NewChannel often arrives before it and the channel matcher finds nothing.
        /// </summary>
        private static string? FindUnmatchedClickToDialFor(string? ext)
        {
            if (string.IsNullOrWhiteSpace(ext))
                return null;
            var now = DateTime.UtcNow;
            return Program.CallStartTimes
                .Where(kv => kv.Value != null
                             && string.Equals(kv.Value.Caller, ext, StringComparison.OrdinalIgnoreCase)
                             && (now - kv.Value.StartUtc).TotalSeconds >= 0
                             && (now - kv.Value.StartUtc).TotalSeconds < 30
                             && Program.PbxKeyToApiCallId.TryGetValue(kv.Key, out var self)
                             && string.Equals(self, kv.Key, StringComparison.OrdinalIgnoreCase)
                             && !Program.ActiveAgentChannelByRecordedId.ContainsKey(kv.Key))
                .OrderByDescending(kv => kv.Value.StartUtc)
                .Select(kv => kv.Key)
                .FirstOrDefault();
        }

        /// <summary>
        /// Desk-phone outbound (not click-to-dial): record() fires OutgoingMixMonitorStart
        /// as soon as the agent dials. CTD already sent ringing — skip those. Consult
        /// record() uses DestNum=~~s~~ and must not invent a second popup.
        /// </summary>
        private async Task DealWithOutgoingMixMonitorStartAsync(UserEventInfo info)
        {
            var linkedId = info.LinkedID;
            var voiceUri = info.MixMonitorID;

            if (!string.IsNullOrWhiteSpace(linkedId) && !string.IsNullOrWhiteSpace(voiceUri))
            {
                Program.LinkedIdToVoiceUri[linkedId] = voiceUri;
                Log.Debug("[PeerStatus] Stored VoiceUri for LinkedId {LinkedId} -> {VoiceUri}", linkedId, voiceUri);

                if (_primaryCalls.TryGetValue(linkedId, out var existing) && existing != null)
                {
                    existing.VoiceUri = voiceUri;
                    Log.Debug("[PeerStatus] Set voiceUri on primary CallState for {LinkedId}", linkedId);
                }
            }

            if (string.IsNullOrWhiteSpace(linkedId))
                return;

            if (_primaryCalls.ContainsKey(linkedId) || _consultationCalls.ContainsKey(linkedId)
                || FindConsultForLinkedId(linkedId) != null)
                return;

            if (Program.PbxKeyToApiCallId.ContainsKey($"link:{linkedId}")
                || Program.PbxKeyToApiCallId.ContainsKey(linkedId)
                || IsOutgoingClickToDial(linkedId, info.Channel))
                return;

            var destRaw = info.Values.GetValueOrDefault("DestNum")
                ?? info.Values.GetValueOrDefault("destnum")
                ?? info.Callee;
            if (string.IsNullOrWhiteSpace(destRaw)
                || destRaw.Contains("~~", StringComparison.Ordinal)
                || destRaw.Equals("s", StringComparison.OrdinalIgnoreCase))
                return;

            var agentExt = await TryExtractExtensionAsync(info.Channel);
            if (string.IsNullOrWhiteSpace(agentExt))
            {
                var callerRaw = info.Values.GetValueOrDefault("CallerNum")
                    ?? info.Values.GetValueOrDefault("callernum")
                    ?? info.Caller;
                agentExt = await TryNormalizeExtensionAsync(callerRaw);
            }
            if (string.IsNullOrWhiteSpace(agentExt))
            {
                Log.Debug("[Outgoing] MixMonitorStart: no agent extension for linkedId={Lid} chan={Chan}",
                    linkedId, info.Channel);
                return;
            }

            // This is a click-to-dial call whose request registered after the channel appeared (see
            // FindUnmatchedClickToDialFor). Bind it to the request, exactly as the NewChannel matcher
            // would have, instead of creating a second popup under a new id that then receives the
            // answered/ended while the request's popup stays open forever.
            var pendingCtdId = FindUnmatchedClickToDialFor(agentExt);
            if (!string.IsNullOrWhiteSpace(pendingCtdId))
            {
                RegisterPbxKey(pendingCtdId, $"link:{linkedId}");
                RegisterPbxKey(pendingCtdId, linkedId);
                if (!string.IsNullOrWhiteSpace(info.Channel))
                {
                    _channelToApiCallId[info.Channel] = pendingCtdId;
                    RegisterPbxKey(pendingCtdId, $"chan:{info.Channel}");
                    RegisterPbxKey(pendingCtdId, info.Channel);
                    Program.ActiveAgentChannelByRecordedId[pendingCtdId] = info.Channel;
                }
                Program.CallDirectionLookup[pendingCtdId] = CallDirectionType.Out;
                Log.Information(
                    "[Outgoing] MixMonitorStart: bound click-to-dial request {Id} to linkedId={Lid} chan={Chan} ext={Ext} (no second popup)",
                    pendingCtdId, linkedId, info.Channel, agentExt);
                return;
            }

            var destIsInternal = destRaw.Length <= 4 && destRaw.All(char.IsDigit);
            var toNumber = destIsInternal
                ? destRaw
                : (Helpers.FormatPhoneNumber(destRaw) ?? destRaw.Trim());

            var pbxCallId = ApiCallIdGenerator.Generate(linkedId);
            RegisterPbxKey(pbxCallId, $"link:{linkedId}");
            RegisterPbxKey(pbxCallId, linkedId);
            if (!string.IsNullOrWhiteSpace(info.Channel))
            {
                _channelToApiCallId[info.Channel] = pbxCallId;
                RegisterPbxKey(pbxCallId, $"chan:{info.Channel}");
                RegisterPbxKey(pbxCallId, info.Channel);
                Program.ActiveAgentChannelByRecordedId[pbxCallId] = info.Channel;
            }

            Program.CallDirectionLookup[pbxCallId] = CallDirectionType.Out;
            Program.CallStartTimes[pbxCallId] = new CallStartTime
            {
                IsIncoming = false,
                Caller = agentExt,
                Connected = toNumber,
                StartUtc = DateTime.UtcNow,
                StartTimeStr = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss")
            };

            var accountCode = await ResolveAndRememberAccountCodeAsync(
                amiAccountCode: info.AccountCode,
                channel: info.Channel,
                extension: agentExt,
                linkedId: linkedId,
                apiCallId: pbxCallId);

            var outgoingCall = new CallState
            {
                LinkedId = linkedId,
                ApiCallId = pbxCallId,
                IsIncoming = false,
                IsConsultation = false,
                ExternalNumber = toNumber,
                StartedAt = DateTime.UtcNow,
                VoiceUri = voiceUri,
                AccountCode = string.IsNullOrWhiteSpace(accountCode) ? null : accountCode.Trim()
            };
            outgoingCall.Legs[agentExt] = new LegState
            {
                State = State.Ringing,
                Channel = info.Channel,
                NotifyId = pbxCallId
            };
            Program.LegNotifyIdToApiCallId[pbxCallId] = pbxCallId;
            Program.LegNotifyIdToExtension[pbxCallId] = agentExt;

            if (!_primaryCalls.TryAdd(linkedId, outgoingCall))
                return;

            CallAlert.Notify(linkedId, incoming: false, from: agentExt, to: toNumber);

            if (string.IsNullOrWhiteSpace(accountCode))
            {
                Log.Warning("[Outgoing] Desk-phone dial: no accountCode for {Agent} linkedId={Lid}",
                    agentExt, linkedId);
                return;
            }

            var zohoUser = await _helpers.GetZohoUserForExtensionAsync(agentExt, accountCode);
            if (string.IsNullOrWhiteSpace(zohoUser))
            {
                Log.Warning("[Outgoing] Desk-phone dial: no Zoho user for {Agent} account={Ac}",
                    agentExt, accountCode);
                return;
            }

            Program.Tracking.EnqueueZohoNotification(new Dictionary<string, string>
            {
                ["type"] = "dialed",
                ["state"] = "ringing",
                ["id"] = pbxCallId,
                ["from"] = agentExt,
                ["to"] = toNumber,
                ["zohouser"] = zohoUser,
                ["accountcode"] = accountCode.Trim()
            }, "callnotify");

            Log.Information(
                "[Outgoing] Desk-phone ringing notify: agent={Agent} to={To} pbxCallId={Id} linkedId={Lid}",
                agentExt, toNumber, pbxCallId, linkedId);
        }

        /// <summary>
        /// PhoneBridge outgoing unattended states: customer never answered.
        /// https://www.zoho.com/phonebridge/developer/v3/outgoing-unattended.html
        /// </summary>
        internal static bool IsZohoOutgoingUnattendedState(string? state)
        {
            if (string.IsNullOrWhiteSpace(state))
                return false;

            switch (state.Trim().ToLowerInvariant())
            {
                case "busy":
                case "rejected":
                case "noanswer":
                case "invalid":
                case "blocked":
                case "notavailable":
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Map AMI hangup cause to a PhoneBridge unattended state. Agent disconnect
        /// while the customer is still ringing is cause 16 (Normal Clearing) — send
        /// busy so Zoho shows the customer-busy popup (rejected is also accepted).
        /// </summary>
        private static string MapOutgoingUnattendedState(int cause, string? causeTxt)
        {
            var txt = causeTxt ?? "";
            if (cause == 17 || txt.Contains("busy", StringComparison.OrdinalIgnoreCase))
                return "busy";
            if (cause == 21
                || txt.Contains("reject", StringComparison.OrdinalIgnoreCase))
                return "rejected";
            if (cause == 19 || cause == 18
                || txt.Contains("no answer", StringComparison.OrdinalIgnoreCase)
                || txt.Contains("no-answer", StringComparison.OrdinalIgnoreCase))
                return "noanswer";
            return "busy";
        }

        private bool IsUnansweredOutgoing(string? apiCallId, CallState? call)
        {
            if (call != null)
                return !call.IsIncoming && !call.IsConsultation && !call.IsAnswered;

            if (string.IsNullOrWhiteSpace(apiCallId))
                return false;

            if (Program.CallDirectionLookup.TryGetValue(apiCallId, out var dir)
                && dir == CallDirectionType.Out)
                return true;

            return Program.CallStartTimes.TryGetValue(apiCallId, out var start)
                   && start != null
                   && !start.IsIncoming;
        }

        /// <summary>
        /// Notify Zoho that an outbound click-to-dial (or desk-phone dial) ended
        /// before the customer answered. Deduped via TryFinalizeHangupEnd so Hangup
        /// and the delayed ExternalCallEnded fallback cannot both fire.
        /// </summary>
        private async Task NotifyZohoOutgoingUnattendedAsync(
            string apiCallId,
            string? linkedId,
            string? agentExt,
            string? channel,
            int cause,
            string? causeTxt)
        {
            if (string.IsNullOrWhiteSpace(apiCallId))
                return;

            if (!TryFinalizeHangupEnd(apiCallId))
            {
                Log.Information(
                    "[Zoho] Outgoing unattended notify suppressed (already finalized): {Id}",
                    apiCallId);
                return;
            }

            var state = MapOutgoingUnattendedState(cause, causeTxt);
            var ext = agentExt;
            if (string.IsNullOrWhiteSpace(ext)
                && Program.CallStartTimes.TryGetValue(apiCallId, out var start)
                && !string.IsNullOrWhiteSpace(start.Caller))
            {
                ext = start.Caller;
            }

            if (string.IsNullOrWhiteSpace(ext))
            {
                Log.Warning(
                    "[Zoho] Outgoing unattended: no agent extension for {Id} — cannot notify",
                    apiCallId);
                return;
            }

            var call = FindCallStateByApiCallId(apiCallId);
            if (call == null)
            {
                var to = ResolveOutgoingDestination(apiCallId, null);
                if (string.IsNullOrWhiteSpace(to)
                    || to.Equals("~~s~~", StringComparison.OrdinalIgnoreCase))
                {
                    Log.Warning(
                        "[Zoho] Outgoing unattended: no destination for {Id} — cannot notify",
                        apiCallId);
                    return;
                }

                var started = DateTime.UtcNow;
                if (Program.CallStartTimes.TryGetValue(apiCallId, out var cst) && cst.StartUtc != default)
                    started = cst.StartUtc;

                call = new CallState
                {
                    LinkedId = linkedId ?? "",
                    ApiCallId = apiCallId,
                    IsIncoming = false,
                    ExternalNumber = to,
                    StartedAt = started
                };
                call.Legs[ext] = new LegState
                {
                    State = State.Ended,
                    Channel = channel,
                    NotifyId = apiCallId
                };
                Program.LegNotifyIdToApiCallId[apiCallId] = apiCallId;
                Program.LegNotifyIdToExtension[apiCallId] = ext;
            }
            else if (call.Legs.TryGetValue(ext, out var leg))
            {
                leg.State = State.Ended;
            }
            else
            {
                call.Legs[ext] = new LegState
                {
                    State = State.Ended,
                    Channel = channel,
                    NotifyId = apiCallId
                };
            }

            Log.Information(
                "[Zoho] Outgoing unattended {State} for {Ext} callrefid={Id} linkedId={LinkedId} cause={Cause} {CauseTxt}",
                state, ext, apiCallId, linkedId ?? "", cause, causeTxt ?? "");

            await NotifyZohoAsync(call, ext, state);
        }

        /// <summary>
        /// Dialplan InternalMixMonitorStart: the originating channel (SIP/EVOLVE102)
        /// with Caller=dialer, Callee=dialed dest. This pair is the source of truth.
        /// </summary>
        private readonly ConcurrentDictionary<string, (string Caller, string Callee)> _internalCallParties =
            new(StringComparer.OrdinalIgnoreCase);

        private async Task<(string Caller, string Callee)?> TryResolveInternalPartiesAsync(UserEventInfo info)
        {
            // Prefer the dialplan UserEvent body (Caller/Callee/CallerNum/DestNum), not AMI
            // channel identity — hangup can fire on either leg.
            var callerRaw = info.Values.GetValueOrDefault("Caller")
                ?? info.Values.GetValueOrDefault("CallerNum")
                ?? info.Values.GetValueOrDefault("callernum")
                ?? info.Caller
                ?? "";
            var calleeRaw = info.Values.GetValueOrDefault("Callee")
                ?? info.Values.GetValueOrDefault("DestNum")
                ?? info.Values.GetValueOrDefault("destnum")
                ?? info.Callee
                ?? "";

            var caller = await TryNormalizeExtensionAsync(callerRaw)
                         ?? new string(callerRaw.Where(char.IsDigit).ToArray());
            var callee = await TryNormalizeExtensionAsync(calleeRaw)
                         ?? new string(calleeRaw.Where(char.IsDigit).ToArray());

            if (string.IsNullOrWhiteSpace(caller) || string.IsNullOrWhiteSpace(callee))
                return null;
            return (caller, callee);
        }

        private async Task DealWithInternalMixMonitorStartAsync(UserEventInfo info)
        {
            var linkedId = info.LinkedID;
            var voiceUri = info.MixMonitorID
                ?? info.Values.GetValueOrDefault("MixMonitorID")
                ?? info.Values.GetValueOrDefault("mixmonitorid");

            if (string.IsNullOrWhiteSpace(linkedId) || string.IsNullOrWhiteSpace(voiceUri))
            {
                Log.Debug("[Internal] MixMonitorStart missing linkedId/MixMonitorID chan={Chan}", info.Channel);
                return;
            }

            Program.LinkedIdToVoiceUri[linkedId] = voiceUri;
            if (!string.IsNullOrWhiteSpace(info.AccountCode))
                _helpers.RememberAccountCode(info.AccountCode, linkedId: linkedId);

            var parties = await TryResolveInternalPartiesAsync(info);
            if (parties != null)
            {
                _internalCallParties[linkedId] = parties.Value;
                Log.Information(
                    "[Internal] Direction locked at record start: {Caller} called {Callee} linkedId={Lid} mixId={Mix} chan={Chan} account={Ac}",
                    parties.Value.Caller, parties.Value.Callee, linkedId, voiceUri, info.Channel, info.AccountCode ?? "");
            }
            else
            {
                Log.Warning(
                    "[Internal] MixMonitorStart could not resolve parties linkedId={Lid} Caller={Caller} Callee={Callee} keys={Keys}",
                    linkedId, info.Caller, info.Callee, string.Join(",", info.Values.Keys));
            }
        }

        /// <summary>
        /// Internal 102→101 hung up. CRM Calls row + recording URL only — no callnotify.
        /// </summary>
        private async Task DealWithInternalCallEndedAsync(UserEventInfo info)
        {
            var linkedId = info.LinkedID;
            if (string.IsNullOrWhiteSpace(linkedId))
            {
                Log.Warning("[Internal] CallEnded missing linkedId — skipping CRM log");
                return;
            }

            string caller;
            string callee;
            if (_internalCallParties.TryGetValue(linkedId, out var locked))
            {
                caller = locked.Caller;
                callee = locked.Callee;
                Log.Information(
                    "[Internal] Using direction locked at MixMonitorStart: {Caller} called {Callee} linkedId={Lid}",
                    caller, callee, linkedId);
            }
            else
            {
                var parties = await TryResolveInternalPartiesAsync(info);
                if (parties == null)
                {
                    Log.Warning("[Internal] CallEnded missing caller/callee linkedId={Lid} Caller={Caller} Callee={Callee}",
                        linkedId, info.Caller, info.Callee);
                    return;
                }
                caller = parties.Value.Caller;
                callee = parties.Value.Callee;
                Log.Warning(
                    "[Internal] No MixMonitorStart lock; hangup parties {Caller} called {Callee} linkedId={Lid}",
                    caller, callee, linkedId);
            }

            var mixId = info.MixMonitorID
                ?? info.Values.GetValueOrDefault("MixMonitorID")
                ?? info.Values.GetValueOrDefault("mixmonitorid");
            if (!string.IsNullOrWhiteSpace(mixId))
                Program.LinkedIdToVoiceUri[linkedId] = mixId;

            if (!string.IsNullOrWhiteSpace(info.AccountCode))
                _helpers.RememberAccountCode(info.AccountCode, linkedId: linkedId);

            int.TryParse(info.CallDuration, out var duration);
            DateTime.TryParse(info.CallStartTimeGMT, out var parsedStart);
            var start = parsedStart != default ? parsedStart : DateTime.UtcNow.AddSeconds(-duration);

            Log.Information(
                "[Internal] Call ended {Caller}->{Callee} duration={Dur}s linkedId={Lid} mixId={Mix} — CRM only, no PhoneBridge",
                caller, callee, duration, linkedId, mixId ?? "");

            var accountCode = info.AccountCode;
            if (string.IsNullOrWhiteSpace(accountCode))
            {
                var resolution = await _helpers.ResolveAccountCodeAsync(
                    extension: caller, stickyLinkedId: linkedId);
                accountCode = resolution.AccountCode;
            }
            if (string.IsNullOrWhiteSpace(accountCode))
            {
                Log.Warning("[Internal] No accountCode for CRM log {Caller}->{Callee} linkedId={Lid}",
                    caller, callee, linkedId);
                _internalCallParties.TryRemove(linkedId, out _);
                return;
            }

            string? voiceUrl = null;
            if (!string.IsNullOrWhiteSpace(mixId) && duration > 0)
            {
                var baseUri = _configuration["Zoho:RecordingBaseUri"] ?? "https://phonebridge.example.com";
                voiceUrl = $"{baseUri.TrimEnd('/')}/audio/{accountCode.Trim()}/{mixId}";
            }

            var logKey = $"internal:{linkedId}";
            if (!_crmCallsLogged.TryAdd(logKey, 0))
            {
                Log.Information("[Internal] Call log already written for linkedId={Lid}", linkedId);
                _internalCallParties.TryRemove(linkedId, out _);
                return;
            }

            var ac = accountCode.Trim();
            // CRM only. Never PhoneBridge callnotify on internal (no popup).
            // Same function twice: 102 outbound, 101 inbound.
            await _helpers.CreateCallLogForUserAsync(
                ac, caller, isIncoming: false, callee, start, duration, voiceUrl);
            await _helpers.CreateCallLogForUserAsync(
                ac, callee, isIncoming: true, caller, start, duration, voiceUrl);

            _internalCallParties.TryRemove(linkedId, out _);
        }
    }
}
