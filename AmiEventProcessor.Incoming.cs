using System;
using System. Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System. Threading. Tasks;
using Serilog;

namespace AsteriskZoho
{
    internal partial class AmiEventProcessor
    {
        private async Task DealWithIncomingStartExternalIncomingAsync(UserEventInfo info)
        {
            var linkedId = info.LinkedID;
            var caller = Helpers.FormatPhoneNumber(info. Caller);
            var targets = ParseExtensions(info.peersToRing);

            if (string.IsNullOrWhiteSpace(linkedId) || string.IsNullOrWhiteSpace(caller) || !targets.Any())
            {
                Log.Warning("[PeerStatus] StartExternalIncoming: missing data");
                return;
            }

            // Ring-group fallback rounds (order-of-failure 1..3) fire a fresh
            // StartExternalIncoming per round for the SAME LinkedID, each carrying
            // that round's peersToRing. Reuse the existing primary call instead of
            // bailing out, so later rounds' extensions still get notified.
            if (_primaryCalls.TryGetValue(linkedId, out var existingCall))
            {
                var notified = 0;
                foreach (var ext in targets)
                {
                    if (!TryPrepareLegForIncomingRing(existingCall, ext))
                        continue;
                    await NotifyZohoAsync(existingCall, ext, "ringing");
                    notified++;
                }

                Log.Information("[PeerStatus] Incoming call {LinkedId} (apiCallId={ApiCallId}) additional ring round: {Count} extensions notified",
                    linkedId, existingCall.ApiCallId, notified);
                return;
            }

            var apiCallId = ApiCallIdGenerator.Generate(linkedId);

            var incomingAccountCode = await ResolveAndRememberAccountCodeAsync(
                amiAccountCode: info.AccountCode,
                channel: info.Channel,
                extension: targets.FirstOrDefault(),
                linkedId: linkedId,
                apiCallId: apiCallId);

            var call = new CallState
            {
                LinkedId = linkedId,
                ApiCallId = apiCallId,
                IsIncoming = true,
                IsConsultation = false,
                ExternalNumber = caller,
                StartedAt = DateTime.UtcNow,
                VoiceUri = info.MixMonitorID,
                AccountCode = string.IsNullOrWhiteSpace(incomingAccountCode) ? null : incomingAccountCode.Trim()
            };

            if (! _primaryCalls.TryAdd(linkedId, call))
            {
                // Lost the race against a concurrent round; fall back to notifying on the winner.
                if (_primaryCalls.TryGetValue(linkedId, out var raceWinner))
                {
                    foreach (var ext in targets)
                    {
                        if (!TryPrepareLegForIncomingRing(raceWinner, ext))
                            continue;
                        await NotifyZohoAsync(raceWinner, ext, "ringing");
                    }
                }
                else
                {
                    Log.Warning("[PeerStatus] Primary call {LinkedId} already exists", linkedId);
                }
                return;
            }

            CallAlert.Notify(linkedId, incoming: true, from: caller, to: string.Join(", ", targets));

            // Store VoiceUri globally
            if (!string.IsNullOrWhiteSpace(info.MixMonitorID))
            {
                Program.LinkedIdToVoiceUri[linkedId] = info.MixMonitorID;
            }

            try
            {
                Program.PbxKeyToApiCallId.TryAdd($"link:{linkedId}", apiCallId);
                Program.PbxKeyToApiCallId.TryAdd(linkedId, apiCallId);

                if (! string.IsNullOrWhiteSpace(info.UniqueID))
                    Program.PbxKeyToApiCallId.TryAdd($"uid:{info.UniqueID}", apiCallId);

                if (!string.IsNullOrWhiteSpace(info.Channel))
                {
                    _channelToApiCallId[info.Channel] = apiCallId;
                    RegisterPbxKey(apiCallId, $"chan:{info.Channel}");
                    RegisterPbxKey(apiCallId, info.Channel);
                    Program.ActiveExternalChannelByRecordedId[apiCallId] = info.Channel;
                    _channelRoles[info.Channel] = ChannelRole.Customer;
                }

                Program.CallDirectionLookup[apiCallId] = CallDirectionType.In;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[CallControl] Failed to register PBX keys for apiCallId {ApiCallId}", apiCallId);
            }

            try
            {
                var earlyChannels = _channelToLinkedId
                    .Where(kv => string. Equals(kv.Value, linkedId, StringComparison.OrdinalIgnoreCase))
                    .Select(kv => kv.Key)
                    . Where(k => !string.IsNullOrWhiteSpace(k))
                    . Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                foreach (var ch in earlyChannels)
                {
                    _channelToApiCallId[ch] = apiCallId;
                    RegisterChannelForCallControl(ch, call);
                }

                if (earlyChannels.Count > 0)
                {
                    Log.Debug("[CallControl] Backfilled {Count} early channels for apiCallId={ApiCallId}",
                        earlyChannels.Count, apiCallId);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[CallControl] Failed to backfill early channels for linkedId={LinkedId}", linkedId);
            }

            foreach (var ext in targets)
            {
                call.Legs[ext] = new LegState { State = State.Ringing, Channel = null };
                await NotifyZohoAsync(call, ext, "ringing");
            }

            Log.Information("[PeerStatus] Incoming call {LinkedId} (apiCallId={ApiCallId}) from {Caller} ringing {Count} extensions",
                linkedId, apiCallId, caller, targets.Count);
        }

        /// <summary>
        /// Ring-group member is logged out, so the dialplan never Dial()s them and never
        /// emits StartExternalIncoming. Zoho still expects callnotify state=missed.
        /// </summary>
        private async Task DealWithExternalIncomingMissedAsync(UserEventInfo info)
        {
            var linkedId = info.LinkedID;
            var caller = Helpers.FormatPhoneNumber(info.Caller);
            var targets = ParseExtensions(info.peersToRing);
            if (targets.Count == 0 && !string.IsNullOrWhiteSpace(info.Callee))
                targets = ParseExtensions(info.Callee.Replace(';', '&'));

            if (string.IsNullOrWhiteSpace(linkedId) || string.IsNullOrWhiteSpace(caller) || targets.Count == 0)
            {
                Log.Warning("[PeerStatus] ExternalIncomingMissed: missing data linkedId={LinkedId} caller={Caller} peers={Peers}",
                    linkedId, caller, info.peersToRing);
                return;
            }

            if (!_primaryCalls.TryGetValue(linkedId, out var call))
            {
                var apiCallId = ApiCallIdGenerator.Generate(linkedId);
                var incomingAccountCode = await ResolveAndRememberAccountCodeAsync(
                    amiAccountCode: info.AccountCode,
                    channel: info.Channel,
                    extension: targets.FirstOrDefault(),
                    linkedId: linkedId,
                    apiCallId: apiCallId);

                call = new CallState
                {
                    LinkedId = linkedId,
                    ApiCallId = apiCallId,
                    IsIncoming = true,
                    IsConsultation = false,
                    ExternalNumber = caller,
                    StartedAt = DateTime.UtcNow,
                    VoiceUri = info.MixMonitorID,
                    AccountCode = string.IsNullOrWhiteSpace(incomingAccountCode) ? null : incomingAccountCode.Trim()
                };

                if (!_primaryCalls.TryAdd(linkedId, call))
                {
                    if (!_primaryCalls.TryGetValue(linkedId, out call) || call == null)
                    {
                        Log.Warning("[PeerStatus] Primary call {LinkedId} already exists", linkedId);
                        return;
                    }
                }
                else
                {
                    CallAlert.Notify(linkedId, incoming: true, from: caller, to: string.Join(", ", targets),
                        extra: "Not answered (no agent available)");

                    if (!string.IsNullOrWhiteSpace(info.MixMonitorID))
                        Program.LinkedIdToVoiceUri[linkedId] = info.MixMonitorID;

                    try
                    {
                        Program.PbxKeyToApiCallId.TryAdd($"link:{linkedId}", apiCallId);
                        Program.PbxKeyToApiCallId.TryAdd(linkedId, apiCallId);

                        if (!string.IsNullOrWhiteSpace(info.UniqueID))
                            Program.PbxKeyToApiCallId.TryAdd($"uid:{info.UniqueID}", apiCallId);

                        if (!string.IsNullOrWhiteSpace(info.Channel))
                        {
                            _channelToApiCallId[info.Channel] = apiCallId;
                            RegisterPbxKey(apiCallId, $"chan:{info.Channel}");
                            RegisterPbxKey(apiCallId, info.Channel);
                            Program.ActiveExternalChannelByRecordedId[apiCallId] = info.Channel;
                            _channelRoles[info.Channel] = ChannelRole.Customer;
                        }

                        Program.CallDirectionLookup[apiCallId] = CallDirectionType.In;
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "[CallControl] Failed to register PBX keys for apiCallId {ApiCallId}", apiCallId);
                    }

                    try
                    {
                        var earlyChannels = _channelToLinkedId
                            .Where(kv => string.Equals(kv.Value, linkedId, StringComparison.OrdinalIgnoreCase))
                            .Select(kv => kv.Key)
                            .Where(k => !string.IsNullOrWhiteSpace(k))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList();

                        foreach (var ch in earlyChannels)
                        {
                            _channelToApiCallId[ch] = apiCallId;
                            RegisterChannelForCallControl(ch, call);
                        }

                        if (earlyChannels.Count > 0)
                        {
                            Log.Debug("[CallControl] Backfilled {Count} early channels for apiCallId={ApiCallId}",
                                earlyChannels.Count, apiCallId);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "[CallControl] Failed to backfill early channels for linkedId={LinkedId}", linkedId);
                    }
                }
            }

            var notified = 0;
            foreach (var ext in targets)
            {
                // Duplicate ExternalIncomingMissed rounds (do-FORWARDTO x2, group orders)
                // must not reopen the leg — that would mint a new ringing popup.
                if (call.Legs.ContainsKey(ext))
                    continue;

                call.Legs[ext] = new LegState { State = State.Ringing };
                await NotifyZohoAsync(call, ext, "ringing");
                notified++;
            }

            Log.Information("[PeerStatus] Incoming call {LinkedId} (apiCallId={ApiCallId}) from {Caller}: {Count} offline extension(s) notified ringing; missed on hangup",
                linkedId, call.ApiCallId, caller, notified);
        }

        /// <summary>
        /// Caller hung up before anyone answered. Close PhoneBridge ringing popups as missed.
        /// </summary>
        private async Task NotifyIncomingRingingLegsMissedAsync(CallState call)
        {
            if (!call.IsIncoming || call.IsAnswered)
                return;

            // Zoho spec (ring group, nobody answered): the legs share one id, and ONE "missed"
            // to a single agent closes every popup and creates exactly one missed activity.
            // Sequential: the last agent rung; parallel: any (same rule picks the latest).
            // Consult/transfer calls keep the old per-leg behavior.
            if (call.IsConsultation)
            {
                foreach (var kv in call.Legs.ToList())
                {
                    if (kv.Value.State != State.Ringing)
                        continue;
                    kv.Value.State = State.Ended;
                    Log.Information("[AMI] Incoming unanswered hangup -> missed: {Ext} for call {ApiCallId}",
                        kv.Key, call.ApiCallId);
                    await NotifyZohoAsync(call, kv.Key, "missed");
                }
                return;
            }

            var ringing = call.Legs.Where(kv => kv.Value.State == State.Ringing).ToList();
            if (ringing.Count == 0)
                return;

            foreach (var kv in ringing)
                kv.Value.State = State.Ended;

            var missedExt = ringing.OrderByDescending(kv => kv.Value.StartedAt).First().Key;
            Log.Information("[AMI] Incoming unanswered hangup -> single missed: {Ext} for call {ApiCallId} (ringing legs={Count})",
                missedExt, call.ApiCallId, ringing.Count);
            await NotifyZohoAsync(call, missedExt, "missed");
        }

        /// <summary>
        /// A ringing inbound hunt/ring-group leg hung up (timeout, reject, cancel).
        /// Parallel: if another agent is still ringing, send nothing — a missed on the
        /// shared id would close every popup. Sequential/last-of-wave: one missed.
        /// Consult/transfer and outbound keep per-leg missed.
        /// </summary>
        private async Task NotifyIncomingHuntLegUnansweredAsync(CallState call, string ext)
        {
            if (!call.IsIncoming || call.IsConsultation)
            {
                await NotifyZohoAsync(call, ext, "missed");
                return;
            }

            // Answer already notified on the shared id; cancelled siblings must not missed.
            if (call.IsAnswered)
            {
                Log.Information("[AMI] Hunt leg unanswered after answer, no missed: {Ext} for call {ApiCallId}",
                    ext, call.ApiCallId);
                return;
            }

            var stillRinging = call.Legs.Any(kv =>
                kv.Value.State == State.Ringing
                && !kv.Key.Equals(ext, StringComparison.OrdinalIgnoreCase));
            if (stillRinging)
            {
                Log.Information("[AMI] Hunt leg unanswered, siblings still ringing: {Ext} for call {ApiCallId} (no missed)",
                    ext, call.ApiCallId);
                return;
            }

            Log.Information("[AMI] Hunt last ringing leg unanswered -> missed: {Ext} for call {ApiCallId}",
                ext, call.ApiCallId);
            await NotifyZohoAsync(call, ext, "missed");
        }


        /// <summary>
        /// Dialplan *0 n-way: 101 invites 102 onto the live bridge (BridgeAdd).
        /// Notify 102 of incoming ringing; keep 101 on the original call.
        /// </summary>
        private async Task DealWithThreeWayInviteAsync(UserEventInfo info)
        {
            var destRaw = info.Values.GetValueOrDefault("Dest")
                ?? info.Values.GetValueOrDefault("dest")
                ?? info.Callee;
            var destDigits = new string((destRaw ?? "").Where(char.IsDigit).ToArray());
            var destExt = await TryNormalizeExtensionAsync(destRaw)
                ?? await TryNormalizeExtensionAsync(destDigits);
            var dest = !string.IsNullOrWhiteSpace(destExt)
                ? destExt
                : destDigits.Length >= 7 ? destDigits : null;
            if (string.IsNullOrWhiteSpace(dest) || dest.Equals("s", StringComparison.OrdinalIgnoreCase))
            {
                Log.Warning(
                    "[Nway] ThreeWayInvite missing dest linkedId={Lid} callee={Callee} keys={Keys}",
                    info.LinkedID, info.Callee, string.Join(",", info.Values.Keys));
                return;
            }

            var hostExt = await TryExtractExtensionAsync(info.Channel);
            if (!string.IsNullOrWhiteSpace(hostExt)
                && dest.Equals(hostExt, StringComparison.OrdinalIgnoreCase))
            {
                Log.Warning(
                    "[Nway] Refusing self-invite dest={Dest} host={Chan} linkedId={Lid}",
                    dest, info.Channel, info.LinkedID);
                return;
            }

            var account = info.AccountCode
                ?? info.Values.GetValueOrDefault("accountCode")
                ?? info.Values.GetValueOrDefault("accountcode");

            Log.Information(
                "[Nway] Invite {Dest} onto linkedId={Lid} host={Chan} account={Ac}",
                dest, info.LinkedID, info.Channel, account ?? "");

            // A mistyped dest (1029) leaves a ringing consult with no SIP channel.
            // Kill it so the next *0 (102) is not nested under that ghost.
            foreach (var stale in _consultationCalls.Values.Where(c =>
                         c is { IsNway: true }
                         && string.Equals(c.LinkedId, info.LinkedID, StringComparison.OrdinalIgnoreCase)
                         && c.Legs.Values.All(l =>
                             l.State != State.Answered
                             && (string.IsNullOrWhiteSpace(l.Channel)
                                 || l.Channel.StartsWith("Local/", StringComparison.OrdinalIgnoreCase)))).ToList())
            {
                foreach (var leg in stale.Legs.Values)
                    leg.State = State.Ended;
                Log.Information(
                    "[Nway] Dropped failed invite {Id} dest={Dest} before new *0",
                    stale.ApiCallId, stale.Agent2Extension ?? "");
            }

            // External (10-digit) dest has no Zoho user — dialplan nway-launch
            // still BridgeAdd's them. Internal dest gets a ringing popup.
            if (dest.Length > 4)
            {
                Log.Information("[Nway] External dest {Dest} — no Zoho popup", dest);
                return;
            }

            // Do not pass the host (101) as the target channel — that would stamp
            // Agent1 as the customer. 102's SIP channel is attached on NewState.
            var consult = await BeginTransferToAgentAsync(
                    info.LinkedID ?? "", dest, channel: null, account, isNway: true)
                .ConfigureAwait(false);
            if (consult == null)
            {
                Log.Warning("[Nway] No live parent for dest={Dest} linkedId={Lid}", dest, info.LinkedID);
                return;
            }

            consult.IsNway = true;
            consult.NwayHostChannel = info.Channel;
            Log.Information(
                "[Nway] Consult {Id} {Agent1} + {Dest} (parent={Parent})",
                consult.ApiCallId, consult.Agent1Extension ?? "", dest, consult.ParentApiCallId ?? "");
        }
















        /// <summary>
        /// Returns true if it handled the event as incoming/consult. 
        /// Returns false if it didn't match and caller should try outgoing.
        /// </summary>
private async Task<bool> DealWithIncomingExternalCallAnsweredAsync(UserEventInfo info)
{
    var linkedId = info.LinkedID;
    var rawCallee = info.Callee;
    var channel = info.Channel;

    // ⭐ Add null check for linkedId
    if (string. IsNullOrWhiteSpace(linkedId))
        return false;

    var ext = await TryNormalizeExtensionAsync(rawCallee);
    if (string.IsNullOrWhiteSpace(ext))
        return false; // Not incoming, let caller try outgoing

    Log.Debug("[OnExternalCallAnswered] Normalized callee -> {Ext}", ext);

    _consultationCalls.TryGetValue(linkedId, out var consultCall);
    _primaryCalls.TryGetValue(linkedId, out var primaryCall);
    consultCall ??= FindConsultForLinkedId(linkedId);
    if (consultCall == null && primaryCall != null)
        consultCall = FindChildConsultation(primaryCall.ApiCallId);


            if (consultCall != null && ! string.IsNullOrWhiteSpace(consultCall.Agent2Extension) &&
                ext.Equals(consultCall.Agent2Extension, StringComparison. OrdinalIgnoreCase))
            {
                Log.Information("[OnExternalCallAnswered] Matched CONSULTATION Agent2: ext={Ext}, Agent2Ext={Agent2}",
                    ext, consultCall.Agent2Extension);

                if (! string.IsNullOrWhiteSpace(channel))
                {
                    try
                    {
                        RegisterAnsweredAgentChannel(consultCall, linkedId, channel, ext, ChannelRole.Agent2);

                        // Ensure customer external is on callrefid2 so hold works after Agent2 answers
                        if (!Program.ActiveExternalChannelByRecordedId.TryGetValue(consultCall.ApiCallId, out var extChan) ||
                            string.IsNullOrWhiteSpace(extChan))
                        {
                            if (!string.IsNullOrWhiteSpace(consultCall.ParentApiCallId) &&
                                _primaryCalls.Values.FirstOrDefault(p =>
                                    p != null &&
                                    string.Equals(p.ApiCallId, consultCall.ParentApiCallId, StringComparison.OrdinalIgnoreCase))
                                    is { } parentPrimary)
                            {
                                MapParentExternalToConsult(parentPrimary, consultCall);
                            }
                            else if (_primaryCalls.TryGetValue(linkedId, out var sameLinkPrimary) && sameLinkPrimary != null)
                            {
                                MapParentExternalToConsult(sameLinkPrimary, consultCall);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex, "[Compat] Failed to register consult channel {Channel} for call {CallId}",
                            channel, consultCall.ApiCallId);
                    }
                }
                else
                {
                    Log.Warning("[OnExternalCallAnswered] No channel in PeerStatus event for Agent2");
                }

                await AnswerLegAsync(consultCall, ext);
                return true;
            }

            if (primaryCall != null)
            {
                Log.Information("[OnExternalCallAnswered] Matched PRIMARY call: ext={Ext}", ext);

                if (!string. IsNullOrWhiteSpace(channel))
                {
                    try
                    {
                        RegisterAnsweredAgentChannel(primaryCall, linkedId, channel, ext, ChannelRole.Agent1);
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "[Compat] Failed to register primary channel {Channel} for call {CallId}",
                            channel, primaryCall.ApiCallId);
                    }
                }

                await AnswerLegAsync(primaryCall, ext);
                return true;
            }

            Log.Warning("[OnExternalCallAnswered] Extension {Ext} normalized but no matching call found for linkedId={LinkedId}",
                ext, linkedId);
            return true;
        }

        /// <summary>
        /// Shared answered-agent registration for the consult (Agent2) and primary (Agent1)
        /// branches of DealWithIncomingExternalCallAnsweredAsync: leg upsert plus channel
        /// registration. Goes through RegisterConsultChannelKeys so the keys also land in
        /// ApiCallIdToPbxKeys, which /callcontrol's channel resolution (mappost.cs) depends
        /// on — the previous inlined copies wrote PbxKeyToApiCallId directly and skipped it.
        /// </summary>
        private void RegisterAnsweredAgentChannel(CallState call, string linkedId, string channel, string ext, ChannelRole role)
        {
            if (call.Legs.TryGetValue(ext, out var leg))
                leg.Channel = channel;
            else
                call.Legs[ext] = new LegState { State = State.Answered, Channel = channel, AnsweredAt = DateTime.UtcNow };

            // overwrite:false keeps the original TryAdd don't-clobber semantics.
            RegisterConsultChannelKeys(call.ApiCallId, channel, overwrite: false);
            _channelToLinkedId[channel] = linkedId;
            Program.ActiveAgentChannelByRecordedId[call.ApiCallId] = channel;
            _channelRoles[channel] = role;

            Log.Information("[CallControl] Registered {Role} channel {Channel} for callrefid={CallId}",
                role, channel, call.ApiCallId);
        }

        public async Task MarkAnsweredFromCallControlAsync(string apiCallId, string? oldAgentChannel, string? newAgentChannel)
        {
            var call = FindCallStateByApiCallId(apiCallId);
            if (call == null)
            {
                Log.Warning("[CallControl] MarkAnswered: no CallState for {Id}", apiCallId);
                return;
            }

            var ext = Helpers.GetPeerFromChannel(newAgentChannel)
                      ?? Helpers.GetPeerFromChannel(oldAgentChannel);

            string? matched = null;
            if (!string.IsNullOrWhiteSpace(ext) && call.Legs.ContainsKey(ext))
                matched = ext;
            else if (!string.IsNullOrWhiteSpace(ext))
            {
                matched = call.Legs.Keys.FirstOrDefault(k =>
                {
                    if (k.Equals(ext, StringComparison.OrdinalIgnoreCase))
                        return true;
                    if (!k.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                        return false;
                    var b = k.Length - ext.Length;
                    return b == 0 || !char.IsDigit(k[b - 1]);
                });
            }

            if (string.IsNullOrWhiteSpace(matched))
            {
                matched = call.Legs.FirstOrDefault(kv => kv.Value.State == State.Ringing).Key;
            }

            if (string.IsNullOrWhiteSpace(matched))
            {
                Log.Warning("[CallControl] MarkAnswered: no ringing/ended leg for {Id} ext={Ext}", apiCallId, ext ?? "");
                return;
            }

            if (!call.Legs.TryGetValue(matched, out var existing))
                return;

            // Never write the cancelled ringing INVITE back as the live channel.
            // If AMI did not name the new originate channel, leave Channel empty
            // and wait for NewChannel/NewState to attach it.
            var liveNew = !string.IsNullOrWhiteSpace(newAgentChannel)
                && !string.Equals(newAgentChannel, oldAgentChannel, StringComparison.OrdinalIgnoreCase);
            existing.Channel = liveNew ? newAgentChannel : null;

            if (existing.State == State.Answered)
            {
                Log.Debug("[CallControl] MarkAnswered: {Ext} already answered on {Id}", matched, apiCallId);
                return;
            }

            // Hangup of the cancelled ringing INVITE sets this leg to Ended while Answer
            // is in progress. AnswerLegAsync only promotes Ringing → Answered, so rewind.
            if (existing.State == State.Ended)
            {
                existing.State = State.Ringing;
                Log.Information(
                    "[CallControl] MarkAnswered: rewound Ended→Ringing for {Ext} on {Id} (cancelled INVITE)",
                    matched, apiCallId);
            }

            await AnswerLegAsync(call, matched).ConfigureAwait(false);
        }

        private async Task AnswerLegAsync(CallState call, string extension)
        {
            if (! call. Legs.TryGetValue(extension, out var leg) || leg.State != State. Ringing)
                return;

            leg.State = State.Answered;
            leg.AnsweredAt = DateTime.UtcNow;

            if (!string.IsNullOrWhiteSpace(leg.Channel))
            {
                try
                {
                    RegisterPbxKey(call.ApiCallId, $"chan:{leg.Channel}");
                    RegisterPbxKey(call.ApiCallId, leg.Channel);
                    Program.ActiveAgentChannelByRecordedId[call.ApiCallId] = leg.Channel;
                }
                catch { /* best-effort */ }
            }

            Log.Information("[Call] Leg ANSWERED: {Ext} for call {LinkedId}", extension, call.LinkedId);
            await NotifyZohoAsync(call, extension, "answered");

            if (call.IsNway)
            {
                Log.Information(
                    "[Nway] {Ext} joined 3-way on {Id}; Agent1 {Agent1} stays",
                    extension, call.ApiCallId, call.Agent1Extension ?? "");
                return;
            }

            // Zoho Answer parks Agent1 and pages Agent2 — DetectTransferCompletion
            // often never sees customer+Agent2 without Agent1. Mark the hop done so
            // a later Agent2 hangup is not "DENIED" and a transfer-back can notify.
            // Phone-warm consults stay consultation until Agent1 hangs up, including when
            // 102 clicks Zoho Answer (that used to abort 101 and send 101 ended immediately).
            if (call.IsConsultation
                && !call.TransferSucceeded
                && !call.PhoneWarmConsult
                && !string.IsNullOrWhiteSpace(call.Agent2Extension)
                && extension.Equals(call.Agent2Extension, StringComparison.OrdinalIgnoreCase))
            {
                var parent = !string.IsNullOrWhiteSpace(call.ParentApiCallId)
                    ? FindCallStateByApiCallId(call.ParentApiCallId)
                    : null;
                if (parent != null)
                    await CompleteAttendedTransferAsync(parent, call, call.PrimaryBridgeId, null);
                else
                    call.TransferSucceeded = true;
            }

            foreach (var (ext, otherLeg) in call.Legs. Where(kv => kv. Value.State == State.Ringing && ! kv.Key.Equals(extension, StringComparison.OrdinalIgnoreCase)))
            {
                otherLeg.State = State. Ended;
                Log.Information("[Call] Auto-ended ringing leg:  {Ext} for call {LinkedId}", ext, call.LinkedId);
                // Zoho spec (parallel ring): the other agents' popups close on their own once the
                // answering agent's "answered" arrives on the shared id; no per-agent "ended".
                if (call.IsIncoming && !call.IsConsultation)
                    continue;
                await NotifyZohoAsync(call, ext, "ended");
            }
        }
    }
}
