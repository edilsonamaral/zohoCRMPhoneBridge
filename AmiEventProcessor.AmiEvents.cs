using System;
using System. Collections;
using System.Collections.Concurrent;
using System. Linq;
using System. Reflection;
using System.Threading. Tasks;
using Serilog;
using Sufficit.Asterisk.Manager. Events;

namespace AsteriskZoho
{
    internal partial class AmiEventProcessor
    {
        private static string?  GetEventString(object? evt, params string[] names)
        {
            if (evt == null || names == null || names.Length == 0) return null;
            var t = evt.GetType();

            foreach (var n in names)
            {
                var p = t.GetProperty(n, BindingFlags.Public | BindingFlags.Instance | BindingFlags. IgnoreCase);
                if (p != null)
                {
                    var val = p.GetValue(evt) as string;
                    if (! string.IsNullOrWhiteSpace(val)) return UserEventMapper.Scalar(val);
                }
            }

            var attribs = t.GetProperty("Attributes", BindingFlags.Public | BindingFlags. Instance | BindingFlags. IgnoreCase)
                          ?.GetValue(evt) as IDictionary;
            if (attribs != null)
            {
                foreach (DictionaryEntry de in attribs)
                {
                    if (de.Key is string key)
                    {
                        foreach (var n in names)
                        {
                            if (string.Equals(key, n, StringComparison.OrdinalIgnoreCase))
                            {
                                var v = de.Value as string;
                                if (!string.IsNullOrWhiteSpace(v)) return UserEventMapper.Scalar(v);
                            }
                        }
                    }
                }
            }

            return null;
        }

        private void HandleBridgeCreate(BridgeCreateEvent evt)
        {
            var bridgeId = GetEventString(evt, "BridgeUniqueid", "BridgeUniqueId", "BridgeUniqueID", "BridgeId", "BridgeUnique");
            if (string.IsNullOrWhiteSpace(bridgeId)) return;

            _bridgeMembers.TryAdd(bridgeId, new ConcurrentBag<string>());
            Log.Debug("[AMI] BridgeCreate: {BridgeId}", bridgeId);
        }

        private void HandleBridgeDestroy(BridgeDestroyEvent evt)
        {
            var bridgeId = GetEventString(evt, "BridgeUniqueid", "BridgeUniqueId", "BridgeUniqueID", "BridgeId", "BridgeUnique");
            if (string. IsNullOrWhiteSpace(bridgeId)) return;

            _bridgeMembers.TryRemove(bridgeId, out _);
            Log.Debug("[AMI] BridgeDestroy: {BridgeId}", bridgeId);
        }

        private async Task HandleBridgeEnterAsync(BridgeEnterEvent evt)
        {
            var linkedId = GetEventString(evt, "LinkedId", "Linkedid", "LinkedID") ?? evt.LinkedId ??  "";
            var chan = evt.Channel ??  "";
            var bridgeId = GetEventString(evt, "BridgeUniqueid", "BridgeUniqueId", "BridgeUniqueID", "BridgeId", "BridgeUnique") ?? "";

            if (string.IsNullOrWhiteSpace(linkedId) || string.IsNullOrWhiteSpace(chan))
                return;

            if (! string.IsNullOrWhiteSpace(bridgeId))
            {
                var members = _bridgeMembers.GetOrAdd(bridgeId, _ => new ConcurrentBag<string>());
                if (!members.Contains(chan))
                    members.Add(chan);
            }

            if (_primaryCalls.TryGetValue(linkedId, out var primaryCall) && string.IsNullOrWhiteSpace(primaryCall.PrimaryBridgeId))
            {
                primaryCall.PrimaryBridgeId = bridgeId;
            }

            var (resolvedPrimary, consultCall, _) = ResolveBridgeCalls(linkedId, bridgeId);
            if (consultCall != null && ! string.IsNullOrWhiteSpace(consultCall.Agent2Extension))
            {
                var chanExt = await TryExtractExtensionAsync(chan);
                if (! string.IsNullOrWhiteSpace(chanExt) &&
                    chanExt. Equals(consultCall.Agent2Extension, StringComparison.OrdinalIgnoreCase))
                {
                    if (! Program.ActiveAgentChannelByRecordedId.ContainsKey(consultCall.ApiCallId))
                    {
                        try
                        {
                            _channelToApiCallId[chan] = consultCall.ApiCallId;
                            _channelToLinkedId[chan] = linkedId;

                            Program.PbxKeyToApiCallId[$"chan:{chan}"] = consultCall.ApiCallId;
                            Program. PbxKeyToApiCallId[chan] = consultCall.ApiCallId;

                            Program.ActiveAgentChannelByRecordedId[consultCall.ApiCallId] = chan;
                            _channelRoles[chan] = ChannelRole. Agent2;

                            Log.Information("[CallControl] Registered Agent2 channel {Channel} for consultation callrefid2={CallId} (via BridgeEnter)",
                                chan, consultCall. ApiCallId);

                            if (!Program.ActiveExternalChannelByRecordedId.TryGetValue(consultCall.ApiCallId, out var mappedExt) ||
                                string.IsNullOrWhiteSpace(mappedExt))
                            {
                                if (!string.IsNullOrWhiteSpace(consultCall.ParentApiCallId))
                                {
                                    var parent = _primaryCalls.Values.FirstOrDefault(p =>
                                        p != null &&
                                        string.Equals(p.ApiCallId, consultCall.ParentApiCallId, StringComparison.OrdinalIgnoreCase));
                                    if (parent != null)
                                        MapParentExternalToConsult(parent, consultCall);
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            Log.Error(ex, "[CallControl] Failed to register Agent2 channel {Channel}", chan);
                        }
                    }
                }
            }

            await DetectTransferCompletionAsync(linkedId, bridgeId);

            var enterExt = await TryExtractExtensionAsync(chan);
            // Local/<ext>@ivr-* halves enter a bridge as soon as the dialplan starts, before
            // the phone answers. That is not Agent2 answering (live 2026-10-24 10:29:26:
            // answered sent in the same ms as ringing on 101 → 102). The SIP/PJSIP channel
            // joining is the real answer. Blind keeps today's behavior.
            if (!string.IsNullOrWhiteSpace(enterExt)
                && chan.StartsWith("Local/", StringComparison.OrdinalIgnoreCase)
                && consultCall?.Kind != TransferKind.Blind)
            {
                Log.Debug("[AMI] BridgeEnter ignored for answer (Local half): chan={Chan} ext={Ext}", chan, enterExt);
                return;
            }
            if (!string.IsNullOrWhiteSpace(enterExt))
            {
                if (consultCall != null
                    && consultCall.Legs.TryGetValue(enterExt, out var consultLeg)
                    && consultLeg.State == State.Ringing)
                {
                    consultLeg.Channel ??= chan;
                    await AnswerLegAsync(consultCall, enterExt);
                }
                else if (consultCall == null
                         && (resolvedPrimary ?? (_primaryCalls.TryGetValue(linkedId, out var byLinkedId) ? byLinkedId : null)) is { } call
                         && call.Legs.TryGetValue(enterExt, out var leg)
                         && leg.State == State.Ringing)
                {
                    await AnswerLegAsync(call, enterExt);
                }
            }
        }

        /// <summary>
        /// Resolves the primary/consult CallState pair for a bridge event. Native bridging
        /// can reassign a joining channel's LinkedId to the bridge's "surviving" linkedid
        /// (e.g. the consult agent's channel inherits the customer trunk's linkedid once it
        /// joins the bridge), so a plain by-LinkedId lookup silently fails after that point.
        /// Falls back to walking the bridge's member channels through _channelToApiCallId,
        /// which stays correct regardless of which linkedid Asterisk reports on the event.
        /// </summary>
        private (CallState? Primary, CallState? Consult, IReadOnlyCollection<string>? Members) ResolveBridgeCalls(
            string linkedId, string bridgeId)
        {
            _primaryCalls.TryGetValue(linkedId, out var primaryCall);
            _consultationCalls.TryGetValue(linkedId, out var consultCall);

            // Attended xfer consult is often on a *new* LinkedId; resolve via parent/child.
            if (consultCall == null && primaryCall != null)
                consultCall = FindChildConsultation(primaryCall.ApiCallId);
            if (primaryCall == null && consultCall != null && !string.IsNullOrWhiteSpace(consultCall.ParentApiCallId))
                primaryCall = FindCallStateByApiCallId(consultCall.ParentApiCallId);

            IReadOnlyCollection<string>? members = null;
            if (!string.IsNullOrWhiteSpace(bridgeId) && _bridgeMembers.TryGetValue(bridgeId, out var bag))
                members = bag.ToArray();

            if ((primaryCall == null || consultCall == null) && members != null)
            {
                foreach (var member in members)
                {
                    if (!_channelToApiCallId.TryGetValue(member, out var mid) || string.IsNullOrWhiteSpace(mid))
                        continue;
                    var cs = FindCallStateByApiCallId(mid);
                    if (cs == null) continue;
                    if (cs.IsConsultation)
                        consultCall ??= cs;
                    else
                        primaryCall ??= cs;
                }

                if (consultCall != null && primaryCall == null && !string.IsNullOrWhiteSpace(consultCall.ParentApiCallId))
                    primaryCall = FindCallStateByApiCallId(consultCall.ParentApiCallId);
                if (primaryCall != null && consultCall == null)
                    consultCall = FindChildConsultation(primaryCall.ApiCallId);
            }

            return (primaryCall, consultCall, members);
        }





        private async Task HandleBridgeLeaveAsync(BridgeLeaveEvent evt)
        {
            var chan = evt.Channel ?? "";
            var bridgeId = GetEventString(evt, "BridgeUniqueid", "BridgeUniqueId", "BridgeUniqueID", "BridgeId", "BridgeUnique") ?? "";

            if (string.IsNullOrWhiteSpace(bridgeId)) return;

            if (!string.IsNullOrWhiteSpace(chan)
                && _channelRoles.TryGetValue(chan, out var role)
                && role == ChannelRole.Agent2
                && !IsZohoPageChannel(chan))
            {
                // Zoho Answer pages Agent2 through Local/s@zoho-page. They leave the
                // staging bridges while the call is still live — that is not an end.
                // A real Agent2 hangup is handled in HandleHangupAsync.
                var mappedId = _channelToApiCallId.TryGetValue(chan, out var mid) ? mid : null;
                var activeConsult = !string.IsNullOrWhiteSpace(mappedId)
                    ? FindCallStateByApiCallId(mappedId)
                    : null;
                if (activeConsult is not { IsConsultation: true, TransferSucceeded: true })
                    activeConsult = null;

                var suppress = activeConsult == null
                    || Program.HeldCalls.ContainsKey(activeConsult.ApiCallId)
                    || IsAnswerInProgress(activeConsult.ApiCallId)
                    || IsTransferInProgress(activeConsult.ApiCallId)
                    || _channelToLinkedId.ContainsKey(chan);

                if (activeConsult != null && !suppress)
                {
                    var ext = activeConsult.Agent2Extension;
                    if (!string.IsNullOrWhiteSpace(ext)
                        && activeConsult.Legs.TryGetValue(ext, out var leg2)
                        && leg2.State == State.Answered)
                    {
                        leg2.State = State.Ended;
                        Log.Information("[AMI] Agent2 left bridge after attended transfer-back: {Ext} for callrefid2={Id}",
                            ext, activeConsult.ApiCallId);
                        await NotifyZohoAsync(activeConsult, ext, "ended");
                        await TryEndWarmHandoffOnPrimaryAsync(activeConsult);
                        await EndNestedConsultsAsync(activeConsult, ext);
                    }
                }
                else if (activeConsult != null)
                {
                    Log.Debug(
                        "[AMI] Ignoring Agent2 BridgeLeave during live call/answer: chan={Chan} consult={Id}",
                        chan, activeConsult.ApiCallId);
                }
            }

            if (_bridgeMembers.TryGetValue(bridgeId, out var members))
            {
                var newBag = new ConcurrentBag<string>(members. Where(c => !string. Equals(c, chan, StringComparison.OrdinalIgnoreCase)));
                _bridgeMembers[bridgeId] = newBag;
            }

            Log.Debug("[AMI] BridgeLeave: {Chan} left {BridgeId}", chan, bridgeId);

            // Agent1 leaving the consult/primary bridge is often the last step of attended
            // complete — re-check remaining members (customer + Agent2, no Agent1).
            var leaveLinkedId = GetEventString(evt, "LinkedId", "Linkedid", "LinkedID") ?? "";
            if (string.IsNullOrWhiteSpace(leaveLinkedId))
                _channelToLinkedId.TryGetValue(chan, out leaveLinkedId);
            await DetectTransferCompletionAsync(leaveLinkedId ?? "", bridgeId);
        }



private void HandleNewChannel(NewChannelEvent evt)
{
    var chan = UserEventMapper.Scalar(evt.Channel);
    var linkedId = UserEventMapper.Scalar(evt.LinkedId);

    var uniqueId = UserEventMapper.Scalar(evt.UniqueId);

    if (string.IsNullOrWhiteSpace(chan))
        return;

    if (TryBindPendingAnswerChannel(chan, linkedId, uniqueId))
        return;

    if (string.IsNullOrWhiteSpace(linkedId))
        return;

    _channelToLinkedId[chan!] = linkedId!;

    if (_channelToApiCallId.TryGetValue(chan, out var existingApiCallId))
    {
        if (_consultationCalls.Values.Any(c => c. ApiCallId. Equals(existingApiCallId, StringComparison.OrdinalIgnoreCase)))
        {
            Log.Debug("[AMI] NewChannel: {Chan} already mapped to consult {ApiCallId}, skipping re-registration", chan, existingApiCallId);
            return;
        }
    }

    _primaryCalls.TryGetValue(linkedId, out var primaryCall);
    _consultationCalls.TryGetValue(linkedId, out var consultCall);

    // ========== UNKNOWN LINKEDID LOGIC (no primary or consultation exists) ==========
    if (primaryCall == null && consultCall == null)
    {
        var hasActiveConsultation = _consultationCalls.Values.Any(c =>
            c != null &&
            string.Equals(c. LinkedId, linkedId, StringComparison.OrdinalIgnoreCase));

        if (hasActiveConsultation)
        {
            Log.Debug("[AMI] Skipping outgoing click-to-dial match for linkedId={LinkedId} - active consultation exists", linkedId);
            return;
        }

        var chanExt = Helpers.GetPeerFromChannel(chan);

        // ========== OUTGOING CLICK-TO-DIAL LOGIC (check FIRST) ==========
        if (! string.IsNullOrWhiteSpace(chanExt))
        {
            try
            {
                var candidates = Program.ApiCallIdToPbxKeys
                    .Where(kv => kv.Value != null &&
                                 !kv.Value. Any(k => k.StartsWith("link:", StringComparison. OrdinalIgnoreCase)) &&
                                 kv.Value.Any(k => k.Contains(chanExt, StringComparison.OrdinalIgnoreCase)))
                    .Select(kv => kv.Key)
                    .ToList();

                var activeConsultIds = _consultationCalls.Values
                    .Where(c => c != null)
                    .Select(c => c.ApiCallId)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                // Exclude already-answered calls — a new channel on an active call is a transfer, not a fresh click-to-dial.
                var answeredPrimaryIds = _primaryCalls.Values
                    .Where(c => c != null && c.IsAnswered)
                    .Select(c => c.ApiCallId)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var now = DateTime.UtcNow;
                candidates = candidates
                    .Where(id => !activeConsultIds.Contains(id) && !answeredPrimaryIds.Contains(id))
                    // Unmatched CTD bags used to live forever. A later desk-phone dial from
                    // the same peer (e.g. 9c3430dd ~5 min after originate) was tagged as that
                    // CTD, MixMonitorStart skipped ringing, and Zoho only got busy.
                    .Where(id => Program.CallStartTimes.TryGetValue(id, out var st)
                                 && st != null
                                 && (now - st.StartUtc).TotalSeconds >= 0
                                 && (now - st.StartUtc).TotalSeconds < 30)
                    .ToList();

                var recentStarts = Program.CallStartTimes
                    .Where(kv => kv.Value != null &&
                                 (now - kv.Value.StartUtc).TotalSeconds < 30 &&
                                 string.Equals(kv.Value.Caller, chanExt, StringComparison.OrdinalIgnoreCase))
                    .Select(kv => kv.Key)
                    .ToList();

                recentStarts = recentStarts
                    .Where(id => !activeConsultIds.Contains(id) && !answeredPrimaryIds.Contains(id))
                    .ToList();

                candidates.AddRange(recentStarts);

                if (candidates.Count > 0)
                {
                    var pbxCallId = candidates. OrderByDescending(c =>
                        Program.CallStartTimes.TryGetValue(c, out var info) ? info.StartUtc : DateTime.MinValue)
                        .FirstOrDefault();

                    if (!string.IsNullOrWhiteSpace(pbxCallId))
                    {
                        Log.Debug("[AMI] [DIAGNOSTIC] Outgoing click-to-dial matched:  linkedId={LinkedId} -> pbxCallId={PbxCallId} channel={Chan} extension={Ext}",
                            linkedId, pbxCallId, chan, chanExt);

                        RegisterPbxKey(pbxCallId, $"link:{linkedId}");
                        RegisterPbxKey(pbxCallId, linkedId);
                        _channelToApiCallId[chan] = pbxCallId;

                        // Register agent channel immediately so hangup works before the external party answers.
                        Program.ActiveAgentChannelByRecordedId[pbxCallId] = chan;

                        Log.Information("[AMI] Registered outgoing click-to-dial:  linkedId={LinkedId} -> pbxCallId={PbxCallId} for channel {Chan}",
                            linkedId, pbxCallId, chan);

                        // Note: bag-only (chan:/bare chan aren't written into PbxKeyToApiCallId
                        // here — pre-existing behavior, kept as-is).
                        var bag = Program.ApiCallIdToPbxKeys.GetOrAdd(pbxCallId, _ => new ConcurrentBag<string>());
                        bag. Add($"chan:{chan}");
                        bag.Add(chan);

                        return; // ⭐ MATCHED CLICK-TO-DIAL - don't check transfer-back
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "[AMI] Failed to match outgoing click-to-dial for channel {Chan}", chan);
            }
        }

        // If this is a non-agent channel (carrier/external leg) arriving on a linkedId that was
        // already matched to an outgoing click-to-dial, register it as the external channel now.
        if (!IsAgentChannel(chan) &&
            (Program.PbxKeyToApiCallId.TryGetValue($"link:{linkedId}", out var outboundId) ||
             Program.PbxKeyToApiCallId.TryGetValue(linkedId, out outboundId)) &&
            Program.ActiveAgentChannelByRecordedId.ContainsKey(outboundId))
        {
            _channelToApiCallId[chan] = outboundId;
            RegisterPbxKey(outboundId, $"chan:{chan}");
            RegisterPbxKey(outboundId, chan);
            Program.ActiveExternalChannelByRecordedId[outboundId] = chan;
            _channelRoles[chan] = ChannelRole.Customer;
            Log.Debug("[AMI] Registered external carrier channel {Chan} for outgoing call {CallId}", chan, outboundId);
            return;
        }

        // ========== ATTENDED TRANSFER-BACK DETECTION (only if click-to-dial didn't match) ==========
        if (!string.IsNullOrWhiteSpace(chanExt) && IsAgentChannel(chan))
        {
            // Add to pending channels for this linkedId
            var pendingBag = _pendingTransferBackChannels. GetOrAdd(linkedId, _ => new ConcurrentBag<(string, DateTime, string)>());
            pendingBag. Add((chanExt, DateTime. UtcNow, chan));

            Log.Debug("[AMI] NewChannel: {Chan} ext={Ext} → LinkedID {LinkedId} - tracked for potential attended transfer-back",
                chan, chanExt, linkedId);

            // Schedule attended transfer-back detection after delay (to collect both agent channels)
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(800); // Wait for both agent channels to appear

                    // Get all agent extensions seen for this linkedId
                    if (! _pendingTransferBackChannels.TryGetValue(linkedId, out var bag))
                        return;

                    if (_consultationCalls.TryGetValue(linkedId, out var already)
                        && already != null)
                        return;

                    var recentChannels = bag
                        .Where(x => (DateTime.UtcNow - x. Timestamp).TotalSeconds < 5)
                        .ToList();

                    var extensions = recentChannels
                        .Select(x => x.Extension)
                        . Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    // Attended transfer creates exactly 2 agent channels on new linkedId
                    if (extensions. Count == 2)
                    {
                        // Live call owned by one of these two agents — not a leftover
                        // succeeded consult that merely lists one of them as historical Agent2.
                        CallState? recentTransfer = null;
                        foreach (var ext in extensions)
                        {
                            var live = FindLiveCallForAgent(ext);
                            if (live == null
                                || string.Equals(live.LinkedId, linkedId, StringComparison.OrdinalIgnoreCase))
                                continue;
                            if (recentTransfer == null || live.StartedAt > recentTransfer.StartedAt)
                                recentTransfer = live;
                        }

                        if (recentTransfer != null)
                        {
                            var currentAgent = LiveAgentOn(recentTransfer);
                            if (string.IsNullOrWhiteSpace(currentAgent)
                                || !extensions.Contains(currentAgent, StringComparer.OrdinalIgnoreCase))
                                recentTransfer = null;
                        }

                        if (recentTransfer != null)
                        {
                            var currentAgent = LiveAgentOn(recentTransfer)!;
                            var targetAgent = extensions.First(e => ! e. Equals(currentAgent, StringComparison.OrdinalIgnoreCase));

                            Log.Information("[AMI] Attended consult detected: {Transferor} → {Target} on new LinkedID={LinkedId}",
                                currentAgent, targetAgent, linkedId);

                            // Create new consultation for attended transfer-back
                            var newConsultId = ApiCallIdGenerator.Generate(linkedId);

                            var newConsultCall = BuildConsultationCallState(
                                linkedId: linkedId,
                                apiCallId: newConsultId,
                                parentApiCallId: recentTransfer.ParentApiCallId ?? recentTransfer.ApiCallId,
                                agent1Ext: currentAgent,
                                agent2Ext: targetAgent,
                                isIncoming: true,
                                externalNumber: recentTransfer.ExternalNumber,
                                startedAt: recentTransfer.StartedAt,
                                voiceUri: recentTransfer.VoiceUri,
                                accountCode: recentTransfer.AccountCode,
                                kind: TransferKind.Attended);

                            // Register new consultation with NEW LinkedID
                            if (_consultationCalls.TryAdd(linkedId, newConsultCall))
                            {
                                RememberConsultation(newConsultCall);
                                try
                                {
                                    var chToExt = recentChannels.ToDictionary(t => t.Channel, t => t.Extension, StringComparer.OrdinalIgnoreCase);

                                    RegisterConsultation(
                                        consult: newConsultCall,
                                        linkKeys: new[] { $"link:{linkedId}", linkedId },
                                        linkKeyOverwrite: true,
                                        channelsToBackfill: chToExt.Keys,
                                        channelKeyOverwrite: true,
                                        classifyChannel: ch =>
                                        {
                                            var ext = chToExt[ch];
                                            if (ext.Equals(targetAgent, StringComparison.OrdinalIgnoreCase))
                                            {
                                                Program.ActiveAgentChannelByRecordedId[newConsultId] = ch;
                                                _channelRoles[ch] = ChannelRole.Agent2;
                                            }
                                            else if (ext.Equals(currentAgent, StringComparison.OrdinalIgnoreCase))
                                            {
                                                _channelRoles[ch] = ChannelRole.Agent1;
                                            }
                                        },
                                        inheritDirectionFrom: recentTransfer.ApiCallId,
                                        // recentTransfer's own LinkedId (not the new linkedId) is where the
                                        // customer channel is still indexed at this point.
                                        mapExternalFrom: recentTransfer,
                                        mapExternalOnlyIfMissing: false);

                                    Log.Information("[CallControl] Created new consultation for attended transfer-back: callrefid2={NewId} linkedId={LinkedId} from {Agent1} to {Agent2}",
                                        newConsultId, linkedId, currentAgent, targetAgent);
                                }
                                catch (Exception ex)
                                {
                                    Log.Warning(ex, "[CallControl] Failed to register new consultation for attended transfer-back");
                                }

                                // Add ringing leg for target agent
                                newConsultCall. Legs[targetAgent] = new LegState { State = State.Ringing, Channel = null };

                                // Send ringing notification
                                await NotifyZohoAsync(newConsultCall, targetAgent, "ringing");

                                Log.Information("[AMI] Attended transfer-back RINGING:  {TargetAgent} for new consultation on LinkedId={LinkedId}",
                                    targetAgent, linkedId);
                            }
                            else
                            {
                                Log.Warning("[AMI] Failed to add attended transfer-back consultation for linkedId={LinkedId}", linkedId);
                            }

                            // Cleanup pending channels for this linkedId
                            _pendingTransferBackChannels. TryRemove(linkedId, out _);
                        }
                        else
                        {
                            // No completed transfer — check if this is a fresh attended transfer consultation
                            // (one of the two agents is already in an active answered primary call).
                            var activePrimary = _primaryCalls.Values
                                .FirstOrDefault(c => c != null && !c.IsConsultation && c.IsAnswered &&
                                                     extensions.Any(ext => c.Legs.ContainsKey(ext)));

                            if (activePrimary != null
                                && TryResolveAttendedTransferRoles(activePrimary, extensions, out var callerExt, out var targetExt))
                            {
                                    var consultId = ApiCallIdGenerator.Generate(linkedId);
                                    var newConsult = BuildConsultationCallState(
                                        linkedId: linkedId,
                                        apiCallId: consultId,
                                        parentApiCallId: activePrimary.ApiCallId,
                                        agent1Ext: callerExt,
                                        agent2Ext: targetExt,
                                        isIncoming: true, // agent2 is always receiving the transferred call
                                        externalNumber: activePrimary.ExternalNumber,
                                        startedAt: DateTime.UtcNow,
                                        voiceUri: activePrimary.VoiceUri,
                                        accountCode: activePrimary.AccountCode,
                                        kind: TransferKind.Attended);

                                    if (_consultationCalls.TryAdd(linkedId, newConsult))
                                    {
                                        RememberConsultation(newConsult);
                                        Program.CallDirectionLookup[consultId] =
                                            activePrimary.IsIncoming ? CallDirectionType.In : CallDirectionType.Out;

                                        var chToExt = recentChannels.ToDictionary(t => t.Channel, t => t.Extension, StringComparer.OrdinalIgnoreCase);

                                        // Hold/unhold need BOTH agent + external. Agent legs live on the
                                        // consult LinkedID; the customer stays on the primary until transfer
                                        // completes — inherit the parent's external channel now so Zoho
                                        // callcontrol works on callrefid2 during consultation.
                                        RegisterConsultation(
                                            consult: newConsult,
                                            linkKeys: new[] { $"link:{linkedId}", linkedId },
                                            linkKeyOverwrite: true,
                                            channelsToBackfill: chToExt.Keys,
                                            channelKeyOverwrite: true,
                                            classifyChannel: ch =>
                                            {
                                                if (chToExt[ch].Equals(targetExt, StringComparison.OrdinalIgnoreCase))
                                                {
                                                    Program.ActiveAgentChannelByRecordedId[consultId] = ch;
                                                    _channelRoles[ch] = ChannelRole.Agent2;
                                                }
                                                else
                                                {
                                                    _channelRoles[ch] = ChannelRole.Agent1;
                                                }
                                            },
                                            inheritDirectionFrom: null,
                                            mapExternalFrom: activePrimary,
                                            mapExternalOnlyIfMissing: false);

                                        newConsult.Legs[targetExt] = new LegState { State = State.Ringing };
                                        await NotifyZohoAsync(newConsult, targetExt, "ringing");

                                        Log.Information("[AMI] Attended transfer consultation created: {Agent1} -> {Agent2} callrefid2={Id} linkedId={LinkedId}",
                                            callerExt, targetExt, consultId, linkedId);
                                    }

                                    _pendingTransferBackChannels.TryRemove(linkedId, out _);
                            }
                            else
                            {
                                Log.Debug("[AMI] Two agent channels on linkedId={LinkedId} but no matching active transfer found", linkedId);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "[AMI] Error in attended transfer-back detection for linkedId={LinkedId}", linkedId);
                }
            });

            // Don't proceed to click-to-dial matching for agent channels in transfer-back scenario
            return;
        }
    }

    // ========== EXISTING INCOMING/CONSULT LOGIC ==========
    if (consultCall != null)
    {
        var chanExt = Helpers.GetPeerFromChannel(chan);
        if (!string.IsNullOrWhiteSpace(chanExt) &&
            chanExt.Equals(consultCall.Agent2Extension, StringComparison.OrdinalIgnoreCase))
        {
            _channelToApiCallId[chan] = consultCall.ApiCallId;
            RegisterChannelForCallControl(chan, consultCall);
            AssignChannelRole(chan, primaryCall, consultCall);
            Log.Debug("[AMI] NewChannel: {Chan} → consult apiCallId {ApiCallId} (agent2)", chan, consultCall.ApiCallId);
            return;
        }

        if (!string.IsNullOrWhiteSpace(chanExt) &&
            ! string.IsNullOrWhiteSpace(consultCall.Agent2Extension) &&
            ! chanExt.Equals(consultCall.Agent2Extension, StringComparison.OrdinalIgnoreCase))
        {
            Log.Debug("[AMI] NewChannel: {Chan} ext={Ext} is different from current Agent2={Agent2}, deferring to transfer-back detection",
                chan, chanExt, consultCall.Agent2Extension);
            return;
        }
    }

    if (primaryCall != null)
    {
        _channelToApiCallId[chan] = primaryCall.ApiCallId;
        RegisterChannelForCallControl(chan, primaryCall);
        AssignChannelRole(chan, primaryCall, consultCall);
    }

    if (consultCall != null && ! _channelToApiCallId.ContainsKey(chan))
    {
        _channelToApiCallId[chan] = consultCall.ApiCallId;
        RegisterChannelForCallControl(chan, consultCall);
        AssignChannelRole(chan, primaryCall, consultCall);
    }

    Log.Debug("[AMI] NewChannel: {Chan} → LinkedID {LinkedId}", chan, linkedId);
}














        /// <summary>
        /// After Zoho Answer, AMI may omit the new originate Channel. Bind a later
        /// NewChannel/NewState only when peer plus linkedid/uniqueid/channel guards match.
        /// </summary>
        private bool TryBindPendingAnswerChannel(string chan, string? eventLinkedId, string? eventUniqueId)
        {
            if (string.IsNullOrWhiteSpace(chan)
                || !AmiChannelService.TryGetEndpointFromChannel(chan, out var ep))
                return false;

            var slash = ep.IndexOf('/');
            var peer = slash >= 0 ? ep[(slash + 1)..] : ep;
            if (string.IsNullOrWhiteSpace(peer))
                return false;

            string? apiCallId = null;
            PendingAnswerBind? chosen = null;
            var peerMatches = 0;
            var confirmedMatches = 0;

            foreach (var kv in Program.Tracking.PendingAnswerPeer.ToArray())
            {
                var bind = kv.Value;
                if (bind == null || !string.Equals(bind.Peer, peer, StringComparison.OrdinalIgnoreCase))
                    continue;

                peerMatches++;

                if (!string.IsNullOrWhiteSpace(bind.CustomerChannel)
                    && chan.Equals(bind.CustomerChannel, StringComparison.OrdinalIgnoreCase))
                {
                    Log.Debug("[AMI] Pending Answer skip {Chan} for {Id}: customer channel", chan, kv.Key);
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(bind.CancelledAgentChannel)
                    && chan.Equals(bind.CancelledAgentChannel, StringComparison.OrdinalIgnoreCase))
                {
                    Log.Debug("[AMI] Pending Answer skip {Chan} for {Id}: cancelled ringing leg", chan, kv.Key);
                    continue;
                }

                if (_channelToApiCallId.TryGetValue(chan, out var existingId)
                    && !string.IsNullOrWhiteSpace(existingId)
                    && !existingId.Equals(kv.Key, StringComparison.OrdinalIgnoreCase))
                {
                    Log.Debug("[AMI] Pending Answer skip {Chan} for {Id}: already mapped to {Other}",
                        chan, kv.Key, existingId);
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(bind.OriginateUniqueId)
                    && !string.IsNullOrWhiteSpace(eventUniqueId)
                    && !eventUniqueId.Equals(bind.OriginateUniqueId, StringComparison.OrdinalIgnoreCase))
                {
                    Log.Debug("[AMI] Pending Answer skip {Chan} for {Id}: uniqueid {EventUid} != originate {OrigUid}",
                        chan, kv.Key, eventUniqueId, bind.OriginateUniqueId);
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(eventLinkedId))
                {
                    _primaryCalls.TryGetValue(eventLinkedId, out var eventPrimary);
                    _consultationCalls.TryGetValue(eventLinkedId, out var eventConsult);
                    var eventCall = eventConsult ?? eventPrimary;
                    if (eventCall != null
                        && !string.IsNullOrWhiteSpace(eventCall.ApiCallId)
                        && !eventCall.ApiCallId.Equals(kv.Key, StringComparison.OrdinalIgnoreCase))
                    {
                        Log.Debug("[AMI] Pending Answer skip {Chan} for {Id}: linkedId {LinkedId} belongs to {Other}",
                            chan, kv.Key, eventLinkedId, eventCall.ApiCallId);
                        continue;
                    }
                }

                var uniqueMatch = !string.IsNullOrWhiteSpace(bind.OriginateUniqueId)
                    && !string.IsNullOrWhiteSpace(eventUniqueId)
                    && eventUniqueId.Equals(bind.OriginateUniqueId, StringComparison.OrdinalIgnoreCase);
                var linkedMatch = !string.IsNullOrWhiteSpace(bind.LinkedId)
                    && !string.IsNullOrWhiteSpace(eventLinkedId)
                    && eventLinkedId.Equals(bind.LinkedId, StringComparison.OrdinalIgnoreCase);
                var freshOriginate = !string.IsNullOrWhiteSpace(eventLinkedId)
                    && !string.IsNullOrWhiteSpace(eventUniqueId)
                    && eventLinkedId.Equals(eventUniqueId, StringComparison.OrdinalIgnoreCase);

                if (!uniqueMatch && !linkedMatch && !freshOriginate
                    && !string.IsNullOrWhiteSpace(bind.LinkedId)
                    && !string.IsNullOrWhiteSpace(eventLinkedId)
                    && !eventLinkedId.Equals(bind.LinkedId, StringComparison.OrdinalIgnoreCase))
                {
                    Log.Debug("[AMI] Pending Answer skip {Chan} for {Id}: linkedId {EventLid} != call {CallLid}",
                        chan, kv.Key, eventLinkedId, bind.LinkedId);
                    continue;
                }

                if (uniqueMatch || linkedMatch)
                    confirmedMatches++;

                if (chosen == null || uniqueMatch || linkedMatch)
                {
                    chosen = bind;
                    apiCallId = kv.Key;
                    if (uniqueMatch)
                        break;
                }
            }

            if (string.IsNullOrWhiteSpace(apiCallId) || chosen == null)
                return false;

            if (peerMatches > 1 && confirmedMatches == 0)
            {
                Log.Warning("[AMI] Refusing ambiguous pending Answer bind for {Chan} peer={Peer} ({Count} waiters)",
                    chan, peer, peerMatches);
                return false;
            }

            Program.Tracking.PendingAnswerPeer.TryRemove(apiCallId, out _);
            // Same reasoning as AmiChannelService.RememberNewAgentChannel's synchronous path:
            // record the new agent channel's identity as soon as it's known so the Hangup
            // handler's AnswerInProgress suppression can exempt it from the cancelled-ringing
            // catch-all instead of swallowing a genuine hangup of this leg.
            Program.Tracking.AnswerNewAgentChannel[apiCallId] = chan;
            Program.ActiveAgentChannelByRecordedId[apiCallId] = chan;
            _channelToApiCallId[chan] = apiCallId;
            RegisterPbxKey(apiCallId, $"chan:{chan}");
            RegisterPbxKey(apiCallId, chan);

            var call = FindCallStateByApiCallId(apiCallId);
            if (call != null)
            {
                _channelToLinkedId[chan] = call.LinkedId;
                var ext = Helpers.GetPeerFromChannel(chan);
                if (!string.IsNullOrWhiteSpace(ext) && call.Legs.TryGetValue(ext, out var leg))
                    leg.Channel = chan;
                else
                {
                    var match = call.Legs.Keys.FirstOrDefault(k =>
                    {
                        if (string.IsNullOrWhiteSpace(ext)) return false;
                        if (k.Equals(ext, StringComparison.OrdinalIgnoreCase)) return true;
                        if (!k.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) return false;
                        var b = k.Length - ext.Length;
                        return b == 0 || !char.IsDigit(k[b - 1]);
                    });
                    if (!string.IsNullOrWhiteSpace(match) && call.Legs.TryGetValue(match, out var matchLeg))
                        matchLeg.Channel = chan;
                }
            }

            Log.Information("[AMI] Bound pending Answer originate {Chan} to {Id} (peer={Peer})",
                chan, apiCallId, peer);
            return true;
        }

        private void RegisterChannelForCallControl(string chan, CallState call)
        {
            try
            {
                // overwrite:false preserves this method's original TryAdd (don't clobber an
                // already-registered key) — RegisterPbxKey adds the missing ApiCallIdToPbxKeys
                // bag entry, which /callcontrol's channel resolution (mappost.cs) depends on.
                RegisterPbxKey(call.ApiCallId, $"chan:{chan}", overwrite: false);
                RegisterPbxKey(call.ApiCallId, chan, overwrite: false);

                if (IsAgentChannel(chan))
                {
                    if (! Program.ActiveAgentChannelByRecordedId.ContainsKey(call.ApiCallId) ||
                        string.IsNullOrWhiteSpace(Program.ActiveAgentChannelByRecordedId[call.ApiCallId]))
                    {
                        Program.ActiveAgentChannelByRecordedId[call. ApiCallId] = chan;
                        Log.Debug("[Compat] Registered agent channel {Chan} for call {ApiCallId}", chan, call.ApiCallId);
                    }
                }
                else
                {
                    if (!Program.ActiveExternalChannelByRecordedId.ContainsKey(call.ApiCallId) ||
                        string.IsNullOrWhiteSpace(Program.ActiveExternalChannelByRecordedId[call.ApiCallId]))
                    {
                        Program.ActiveExternalChannelByRecordedId[call.ApiCallId] = chan;
                        Log. Debug("[Compat] Registered external channel {Chan} for call {ApiCallId}", chan, call. ApiCallId);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "[Compat] Failed to update Program maps for channel {Chan}", chan);
            }
        }

        /// <summary>
        /// Copies the customer/external channel from a primary call onto a consultation callrefid2.
        /// Without this, hold/unhold on the consult Zoho id fails with "No active external channel"
        /// even though mute still works (agent-only).
        /// </summary>
        private void MapParentExternalToConsult(CallState primary, CallState consult)
        {
            if (primary == null || consult == null || string.IsNullOrWhiteSpace(consult.ApiCallId))
                return;

            try
            {
                string? customerChan = null;

                if (Program.ActiveExternalChannelByRecordedId.TryGetValue(primary.ApiCallId, out var fromPrimary) &&
                    !string.IsNullOrWhiteSpace(fromPrimary))
                {
                    customerChan = fromPrimary;
                }

                if (string.IsNullOrWhiteSpace(customerChan) && !string.IsNullOrWhiteSpace(primary.LinkedId))
                {
                    customerChan = _channelToLinkedId
                        .Where(kv => string.Equals(kv.Value, primary.LinkedId, StringComparison.OrdinalIgnoreCase))
                        .Select(kv => kv.Key)
                        .FirstOrDefault(ch => !IsAgentChannel(ch));
                }

                if (string.IsNullOrWhiteSpace(customerChan))
                {
                    Log.Warning(
                        "[CallControl] Could not map customer channel from primary {Primary} to consult {Consult}",
                        primary.ApiCallId, consult.ApiCallId);
                    return;
                }

                // Advance the channel's LinkedId to the consult's — a no-op when consult shares
                // the parent's LinkedId, but required when the consult landed on a new one
                // (e.g. attended transfer-back), so future lookups keyed by the new LinkedId still
                // find this channel.
                if (!string.IsNullOrWhiteSpace(consult.LinkedId))
                    _channelToLinkedId[customerChan] = consult.LinkedId;

                _channelToApiCallId[customerChan] = consult.ApiCallId;
                RegisterPbxKey(consult.ApiCallId, $"chan:{customerChan}");
                RegisterPbxKey(consult.ApiCallId, customerChan);

                Program.ActiveExternalChannelByRecordedId[consult.ApiCallId] = customerChan;
                if (Program.ActiveExternalChannelByRecordedId.TryGetValue(primary.ApiCallId, out var prevExt)
                    && string.Equals(prevExt, customerChan, StringComparison.OrdinalIgnoreCase))
                {
                    Program.ActiveExternalChannelByRecordedId.TryRemove(primary.ApiCallId, out _);
                }
                _channelRoles[customerChan] = ChannelRole.Customer;

                Log.Information(
                    "[CallControl] Mapped parent external {Channel} to consult callrefid2={Consult} (from primary {Primary})",
                    customerChan, consult.ApiCallId, primary.ApiCallId);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[CallControl] Failed to map parent external to consult {Consult}", consult.ApiCallId);
            }
        }

        /// <summary>
        /// Writes one PbxKeyToApiCallId entry and mirrors it into the ApiCallIdToPbxKeys reverse-lookup
        /// bag. <paramref name="overwrite"/> preserves each call site's existing TryAdd-vs-assignment
        /// semantics — sites that guarded against clobbering an existing key keep doing so.
        /// </summary>
        private void RegisterPbxKey(string apiCallId, string key, bool overwrite = true)
        {
            if (overwrite)
                Program.PbxKeyToApiCallId[key] = apiCallId;
            else
                Program.PbxKeyToApiCallId.TryAdd(key, apiCallId);

            var bag = Program.ApiCallIdToPbxKeys.GetOrAdd(apiCallId, _ => new ConcurrentBag<string>());
            bag.Add(key);
        }

        /// <summary>
        /// The part of consult-channel backfill that's identical and unconditional at every call
        /// site: map the channel to the call and register its chan:/bare-channel keys. Role
        /// classification (agent vs external, Agent1 vs Agent2, overwrite-vs-guard on Active*)
        /// differs per scenario and stays at each call site.
        /// </summary>
        private void RegisterConsultChannelKeys(string apiCallId, string chan, bool overwrite = true)
        {
            _channelToApiCallId[chan] = apiCallId;
            RegisterPbxKey(apiCallId, $"chan:{chan}", overwrite);
            RegisterPbxKey(apiCallId, chan, overwrite);
        }

        /// <summary>
        /// Shared consult/transfer registration body: link key(s), direction inheritance,
        /// channel backfill (role classification delegated to the caller via
        /// <paramref name="classifyChannel"/> — it differs per scenario: site #1 is a plain
        /// agent/external split, transfer-back sites split Agent1 vs Agent2 by extension match),
        /// and conditional parent-external inheritance.
        /// Does not catch exceptions and does not touch ringing legs / Zoho notify — callers keep
        /// their own try/catch and ringing logic, since resilience differs per site (e.g. site #1
        /// still rings even if this call throws).
        /// </summary>
        private void RegisterConsultation(
            CallState consult,
            IReadOnlyList<string> linkKeys,
            bool linkKeyOverwrite,
            IEnumerable<string> channelsToBackfill,
            bool channelKeyOverwrite,
            Action<string> classifyChannel,
            string? inheritDirectionFrom,
            CallState? mapExternalFrom,
            bool mapExternalOnlyIfMissing)
        {
            foreach (var key in linkKeys)
                RegisterPbxKey(consult.ApiCallId, key, linkKeyOverwrite);

            if (!string.IsNullOrWhiteSpace(inheritDirectionFrom))
                InheritCallDirection(inheritDirectionFrom, consult.ApiCallId);

            foreach (var ch in channelsToBackfill)
            {
                RegisterConsultChannelKeys(consult.ApiCallId, ch, channelKeyOverwrite);
                classifyChannel(ch);
            }

            if (mapExternalFrom != null)
            {
                var alreadyMapped = mapExternalOnlyIfMissing &&
                    Program.ActiveExternalChannelByRecordedId.TryGetValue(consult.ApiCallId, out var ext) &&
                    !string.IsNullOrWhiteSpace(ext);

                if (!alreadyMapped)
                    MapParentExternalToConsult(mapExternalFrom, consult);
            }
        }


        /// <summary>
        /// Copies the parent/primary call's resolved media direction onto a new consult/transfer id,
        /// falling back to <paramref name="fallback"/> when the source has no entry yet.
        /// </summary>
        private void InheritCallDirection(string? fromApiCallId, string toApiCallId, CallDirectionType fallback = CallDirectionType.In)
        {
            var direction = fallback;
            if (!string.IsNullOrWhiteSpace(fromApiCallId) && Program.CallDirectionLookup.TryGetValue(fromApiCallId, out var dir))
            {
                direction = dir;
            }
            Program.CallDirectionLookup[toApiCallId] = direction;
        }

        private void AssignChannelRole(string chan, CallState?  primary, CallState? consult)
        {
            if (! string.IsNullOrWhiteSpace(chan) && IpInChannelPattern().IsMatch(chan))
            {
                _channelRoles[chan] = ChannelRole. Customer;
                return;
            }

            if (primary != null && ! string.IsNullOrWhiteSpace(primary. AnsweredExtension))
            {
                var agent1Peer = Helpers.GetPeerFromChannel(chan);
                if (! string.IsNullOrWhiteSpace(agent1Peer) && agent1Peer.Equals(primary.AnsweredExtension, StringComparison.OrdinalIgnoreCase))
                {
                    _channelRoles[chan] = ChannelRole. Agent1;
                    return;
                }
            }

            if (consult != null && ! string.IsNullOrWhiteSpace(consult.Agent2Extension))
            {
                var agent2Peer = Helpers.GetPeerFromChannel(chan);
                if (!string.IsNullOrWhiteSpace(agent2Peer) && agent2Peer.Equals(consult. Agent2Extension, StringComparison.OrdinalIgnoreCase))
                {
                    _channelRoles[chan] = ChannelRole.Agent2;
                    return;
                }
            }

            _channelRoles[chan] = ChannelRole.Unknown;
        }

        private static bool IsAgentChannel(string channel)
        {
            if (string.IsNullOrWhiteSpace(channel)) return false;

            return channel.StartsWith("SIP/EVOLVE", StringComparison.OrdinalIgnoreCase)
                || channel.StartsWith("PJSIP/EVOLVE", StringComparison.OrdinalIgnoreCase)
                || channel.StartsWith("Local/", StringComparison.OrdinalIgnoreCase)
                || Helpers.InternalExtRegex().IsMatch(channel);
        }

private async Task HandleNewStateAsync(NewStateEvent evt)
{
    var state = evt. ChannelStateDesc?. Trim() ?? "";
    var chan = UserEventMapper.Scalar(evt.Channel) ??  "";
    var linkedId = UserEventMapper.Scalar(evt.LinkedId) ?? "";

    if (string.IsNullOrWhiteSpace(chan) || string.IsNullOrWhiteSpace(linkedId))
        return;

    if (IsZohoPageChannel(chan))
        return;

    _consultationCalls.TryGetValue(linkedId, out var consultCall);
    _primaryCalls.TryGetValue(linkedId, out var primaryCall);
    consultCall ??= FindConsultForLinkedId(linkedId);

    // Zoho Answer pages via Local/s@zoho-page, which gets a *new* LinkedId.
    // The SIP/EVOLVE101 originate is then bound to the real consult; if we
    // only key off the page LinkedId we invent a second callrefid and 101
    // is left with a popup that never ends.
    if (consultCall == null && primaryCall == null
        && _channelToApiCallId.TryGetValue(chan, out var mappedFromChan)
        && !string.IsNullOrWhiteSpace(mappedFromChan))
    {
        var mappedCall = FindCallStateByApiCallId(mappedFromChan);
        if (mappedCall != null)
        {
            if (mappedCall.IsConsultation)
                consultCall = mappedCall;
            else
                primaryCall = mappedCall;
        }
    }

    CallState? callContext = consultCall ??  primaryCall;

    async Task<string?> ResolveExtAndPreferConsultHopAsync()
    {
        var extHop = await TryExtractExtensionAsync(chan);
        if (string.IsNullOrWhiteSpace(extHop))
            return extHop;

        var hop = FindInProgressConsultForAgent(extHop);
        if (hop != null
            && (callContext == null
                || !string.Equals(hop.ApiCallId, callContext.ApiCallId, StringComparison.OrdinalIgnoreCase)))
        {
            consultCall = hop;
            callContext = hop;
            AttachTransferChannel(hop, extHop, chan);
            Log.Debug(
                "[AMI] Bound {Chan} ext={Ext} to in-progress consult {Id}",
                chan, extHop, hop.ApiCallId);
        }

        return extHop;
    }

    if (state. Equals("Ringing", StringComparison.OrdinalIgnoreCase))
    {
        var ext = await ResolveExtAndPreferConsultHopAsync();
        if (string.IsNullOrWhiteSpace(ext)) return;

        if (consultCall != null
            && !string.IsNullOrWhiteSpace(consultCall.Agent2Extension)
            && ext.Equals(consultCall.Agent2Extension, StringComparison.OrdinalIgnoreCase)
            && !consultCall.TransferSucceeded
            && !IsFinishedPhoneWarmConsult(consultCall))
        {
            if (consultCall.Legs.TryAdd(ext, new LegState { State = State.Ringing, Channel = chan }))
            {
                Log.Information("[AMI] Transfer RINGING (consult): {Ext} for call {LinkedId}", ext, linkedId);
                await NotifyZohoAsync(consultCall, ext, "ringing");
            }
            else if (consultCall.Legs.TryGetValue(ext, out var existingLeg) && string.IsNullOrWhiteSpace(existingLeg.Channel))
            {
                existingLeg.Channel = chan;
            }
            return;
        }

        LogWarmConsultProbe(primaryCall, linkedId, ext, chan);

        // Never invent a callrefid2 on the original CTD/inbound ring (101 ringing
        // before answer). An *answered* CTD that then Dials 102 is a warm consult.
        if (IsOutgoingClickToDial(linkedId, chan))
            return;

        var parent = ResolveTransferParent(linkedId, chan);
        var created = await TryBeginWarmConsultFromNewStateAsync(parent, linkedId, ext, chan);
        if (created == null)
        {
            var liveAgent = parent is { IsConsultation: true }
                ? (parent.TransferSucceeded ? parent.Agent2Extension : parent.Agent1Extension)
                : null;
            var transferBack = parent is { IsConsultation: true }
                && !string.IsNullOrWhiteSpace(ext)
                && !ext.Equals(liveAgent, StringComparison.OrdinalIgnoreCase);
            if (transferBack)
            {
                var ownerConsulting = IsOwnerStillOnCall(parent);
                created = await BeginTransferToAgentAsync(linkedId, ext, chan, null,
                    kind: ownerConsulting ? TransferKind.Attended : TransferKind.Unknown,
                    deferPreviousAgentEnded: ownerConsulting);
                if (created != null)
                {
                    Log.Information("[AMI] Transfer-back RINGING via NewState: {Ext} consult={Id} linkedId={LinkedId}",
                        ext, created.ApiCallId, linkedId);
                }
            }
        }
        return;
    }

    if (state.Equals("Up", StringComparison.OrdinalIgnoreCase))
    {
        if (TryBindPendingAnswerChannel(chan, linkedId, UserEventMapper.Scalar(evt.UniqueId)))
            return;

        var ext = await ResolveExtAndPreferConsultHopAsync();
        if (string.IsNullOrWhiteSpace(ext)) return;

        // A Local/<ext>@ivr-* half goes Up the instant the dialplan runs, long before
        // the phone answers. Treating that as Agent2 answering sent "answered" together
        // with "ringing" on a 101→102 consult (live 2026-10-24 10:25:32). The real answer
        // is the SIP/PJSIP channel going Up. Blind keeps today's behavior.
        if (chan.StartsWith("Local/", StringComparison.OrdinalIgnoreCase)
            && callContext?.Kind != TransferKind.Blind)
        {
            Log.Debug("[AMI] NewState Up ignored (Local half is not an answer): chan={Chan} ext={Ext}", chan, ext);
            return;
        }

        if (callContext == null || IsFirstHopOffAnsweredPrimary(callContext, ext))
        {
            if (IsOutgoingClickToDial(linkedId, chan))
                return;

            var parentUp = ResolveTransferParent(linkedId, chan) ?? callContext;
            var fromWarm = await TryBeginWarmConsultFromNewStateAsync(parentUp, linkedId, ext, chan);
            if (fromWarm != null)
            {
                callContext = fromWarm;
            }
            else
            {
                var liveUp = parentUp is { IsConsultation: true }
                    ? (parentUp.TransferSucceeded ? parentUp.Agent2Extension : parentUp.Agent1Extension)
                    : null;
                if (parentUp is { IsConsultation: true }
                    && !string.IsNullOrWhiteSpace(ext)
                    && !ext.Equals(liveUp, StringComparison.OrdinalIgnoreCase))
                {
                    var ownerConsultingUp = IsOwnerStillOnCall(parentUp);
                    callContext = await BeginTransferToAgentAsync(linkedId, ext, chan, null,
                        kind: ownerConsultingUp ? TransferKind.Attended : TransferKind.Unknown,
                        deferPreviousAgentEnded: ownerConsultingUp);
                    if (callContext != null)
                        Log.Information("[AMI] Created transfer consult on Up for {Ext} {Id}", ext, callContext.ApiCallId);
                }
            }
        }

        if (callContext != null && callContext.Legs.TryGetValue(ext, out var leg))
        {
            if (leg.State == State.Ringing)
            {
                await AnswerLegAsync(callContext, ext);
            }
            else if (leg.State == State.Answered && string.IsNullOrWhiteSpace(leg.Channel))
            {
                leg.Channel = chan;
                RegisterPbxKey(callContext.ApiCallId, $"chan:{chan}");
                RegisterPbxKey(callContext.ApiCallId, chan);
                Program.ActiveAgentChannelByRecordedId[callContext.ApiCallId] = chan;
                Log.Information("[AMI] Attached originated agent channel {Chan} to answered {Ext} {Id}",
                    chan, ext, callContext.ApiCallId);
            }
        }
    }
}
        private async Task HandleHangupAsync(HangupEvent evt)
        {
            var chan = UserEventMapper.Scalar(evt.Channel) ?? "";
            var cause = evt.Cause;
            var causeTxt = UserEventMapper.Scalar(evt.CauseTxt) ?? "";
            var uniqueId = UserEventMapper.Scalar(evt.UniqueId) ?? "";

            Log.Debug(
                "[AMI] Hangup channel={Chan} uniqueId={UniqueId} cause={Cause} causeTxt={CauseTxt}",
                chan, uniqueId, cause, causeTxt);

            if (string.IsNullOrWhiteSpace(chan))
                return;

            if (chan.StartsWith("Surrogate/", StringComparison.OrdinalIgnoreCase))
            {
                Log.Debug("[AMI] Hangup ignored (surrogate): channel={Chan} cause={Cause}", chan, cause);
                return;
            }

            if (! _channelToLinkedId.TryGetValue(chan, out var linkedId))
            {
                Log.Debug("[AMI] Hangup ignored (no linkedId map): channel={Chan} cause={Cause}", chan, cause);
                return;
            }

            if (! _channelToApiCallId.TryGetValue(chan, out var apiCallId))
            {
                Log.Debug("[AMI] Hangup ignored (no apiCallId map): channel={Chan} linkedId={LinkedId} cause={Cause}",
                    chan, linkedId, cause);
                // The channel is gone. Leaving its linkedId entry made ConsultHasLiveChannels
                // (any channel on the consult LinkedId) report live forever, so cleanup of a
                // succeeded consult postponed every 1.5s after the call had hung up.
                _channelToLinkedId.TryRemove(chan, out _);
                return;
            }

            // Second leg after hangup-while-held already finalized: drop maps, no second Zoho ended
            if (_hangupEndFinalized.ContainsKey(apiCallId)
                && !await IsDeferredNestedLeaveAsync(chan, apiCallId).ConfigureAwait(false))
            {
                Log.Information(
                    "[AMI] Hangup suppressed (call already finalized): channel={Chan} callrefid={Id} linkedId={LinkedId} cause={Cause} causeTxt={CauseTxt}",
                    chan, apiCallId, linkedId, cause, causeTxt);
                _channelToLinkedId.TryRemove(chan, out _);
                _channelToApiCallId.TryRemove(chan, out _);
                return;
            }

            _primaryCalls.TryGetValue(linkedId, out var primaryCall);
            _consultationCalls. TryGetValue(linkedId, out var consultCall);

            // Consult created by phone attended-xfer lives on a different LinkedId.
            if (consultCall == null)
                consultCall = FindChildConsultation(primaryCall?.ApiCallId ?? apiCallId);

            CallState? targetCall = FindCallStateByApiCallId(apiCallId);
            // Host/customer hung up while their channel was still stamped with the
            // n-way consult id — attribute that to the parent, not to 101's invite.
            if (targetCall is { IsNway: true, IsConsultation: true })
            {
                var hungExt = await TryExtractExtensionAsync(chan).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(hungExt)
                    && !hungExt.Equals(targetCall.Agent2Extension, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(targetCall.ParentApiCallId))
                {
                    var parent = FindCallStateByApiCallId(targetCall.ParentApiCallId);
                    if (parent != null)
                        targetCall = parent;
                }
            }
            if (targetCall == null
                && consultCall != null
                && consultCall.ApiCallId.Equals(apiCallId, StringComparison.OrdinalIgnoreCase))
                targetCall = consultCall;
            else if (targetCall == null
                && primaryCall != null
                && primaryCall.ApiCallId.Equals(apiCallId, StringComparison.OrdinalIgnoreCase))
                targetCall = primaryCall;

            if (targetCall == null)
            {
                // Customer trunk remapped to a consult id while Hangup still carries
                // the primary mapping (or the reverse). Resolve by who owns this channel.
                if (Program.ActiveExternalChannelByRecordedId.Any(kv =>
                        string.Equals(kv.Value, chan, StringComparison.OrdinalIgnoreCase)))
                {
                    var ownerId = Program.ActiveExternalChannelByRecordedId
                        .First(kv => string.Equals(kv.Value, chan, StringComparison.OrdinalIgnoreCase)).Key;
                    targetCall = FindCallStateByApiCallId(ownerId);
                }

                if (targetCall == null)
                {
                    // Click-to-dial does not create CallState until the customer answers.
                    // Agent hangup while the customer is still ringing used to be ignored
                    // here, and the delayed ExternalCallEnded path sent "ended" — Zoho
                    // never showed the customer-busy popup.
                    if (IsUnansweredOutgoing(apiCallId, null))
                    {
                        var hungExt = await TryExtractExtensionAsync(chan).ConfigureAwait(false);
                        Log.Information(
                            "[AMI] Outgoing unanswered hangup (no CallState): channel={Chan} ext={Ext} callrefid={Id} linkedId={LinkedId} cause={Cause} causeTxt={CauseTxt}",
                            chan, hungExt ?? "", apiCallId, linkedId, cause, causeTxt);
                        await NotifyZohoOutgoingUnattendedAsync(
                            apiCallId, linkedId, hungExt, chan, cause, causeTxt);
                        await HangupRemainingCallLegsAsync(chan, apiCallId, new CallState { ApiCallId = apiCallId })
                            .ConfigureAwait(false);
                        ScheduleCleanup(linkedId);
                    }
                    else
                    {
                        Log.Debug(
                            "[AMI] Hangup ignored (no CallState): channel={Chan} linkedId={LinkedId} callrefid={Id}",
                            chan, linkedId, apiCallId);
                    }
                    _channelToLinkedId.TryRemove(chan, out _);
                    _channelToApiCallId.TryRemove(chan, out _);
                    return;
                }
            }

            // Zoho Answer parks the customer and cancels every ringing INVITE (ring group).
            // AnswerInProgress holds the parked *customer* channel. Any hangup that is not
            // that customer is a cancelled ringing/Local leg — do not missed/ended/HangupRemaining.
            // A hangup of the parked customer is real and is processed below.
            //
            // BUG FIXED HERE: this used to treat ANY non-customer hangup as an ignorable
            // cancelled-ringing leg — including the brand-new agent channel AnswerIncomingAsync
            // just originated. AnswerInProgress is only cleared by mappost.cs's Answer handler
            // up to ~3s after the originate completes, so a genuine hangup of that new agent leg
            // in that window (e.g. the phone rejects the auto-answer INVITE) was silently
            // swallowed: no ended/missed notification ever reached Zoho. AnswerNewAgentChannel is
            // set the instant that channel's identity becomes known (see
            // AmiChannelService.RememberNewAgentChannel and TryBindPendingAnswerChannel above) —
            // exempt it here explicitly instead of relying on "not the customer" as a proxy for
            // "safe to ignore".
            if (Program.AnswerInProgress.TryGetValue(apiCallId, out var parkedCustomer)
                && !string.Equals(chan, parkedCustomer, StringComparison.OrdinalIgnoreCase)
                && !(Program.AnswerNewAgentChannel.TryGetValue(apiCallId, out var newAgentChan)
                     && string.Equals(chan, newAgentChan, StringComparison.OrdinalIgnoreCase)))
            {
                var answerExt = await TryExtractExtensionAsync(chan).ConfigureAwait(false);
                // Leave the ringing leg as Ringing. Marking it Ended here made
                // IsLiveConsultation false, so Agent1 leaving the primary bridge
                // (expected when Answer parks the customer) HangupRemaining'd the trunk.

                // Transfer-back (nested phone consult): the Answer aborts the previous owner's own channels
                // (e.g. 102's phone, which was consulting the agent now answering). That hangup IS the
                // "channel hangs up" their withheld ended waits for; ignoring it left their Zoho popup
                // answered forever (live 2026-10-14: 102 End did nothing). Same notification-only send as
                // the Nested hangup path below. Attended + DeferAgent1Ended only.
                if (!string.IsNullOrWhiteSpace(answerExt)
                    && targetCall.IsConsultation && targetCall.Kind == TransferKind.Attended
                    && targetCall.DeferAgent1Ended && !targetCall.Legs.ContainsKey(answerExt)
                    && FindAnsweredAncestorLeg(targetCall, answerExt) is { } deferredOwner)
                {
                    deferredOwner.Leg.State = State.Ended;
                    Log.Information(
                        "[AMI] Answer aborted {Ext}'s channel {Chan}; sending its deferred ended on {AncestorId} (answering consult {ConsultId})",
                        answerExt, chan, deferredOwner.Call.ApiCallId, targetCall.ApiCallId);
                    if (TryFinalizeHangupEnd(deferredOwner.Call.ApiCallId + ":" + answerExt))
                        await NotifyZohoAsync(deferredOwner.Call, answerExt, "ended");
                }

                Log.Information(
                    "[AMI] Hangup during Zoho Answer (cancelled ringing/local, ignored): chan={Chan} ext={Ext} callrefid={Id}",
                    chan, answerExt ?? "", apiCallId);
                _channelToLinkedId.TryRemove(chan, out _);
                _channelToApiCallId.TryRemove(chan, out _);
                return;
            }

            // Hold: channels leave the bridge and sit in moh-*. A hangup on one held leg must not
            // leave the other leg stranded on MOH while Zoho already shows "ended".
            if (await TryHandleHangupWhileHeldAsync(chan, linkedId, apiCallId, targetCall, cause, causeTxt)
                    .ConfigureAwait(false))
                return;

            var ext = await TryExtractExtensionAsync(chan);
            if (string.IsNullOrWhiteSpace(ext))
            {
                var knownCustomer =
                    (Program.ActiveExternalChannelByRecordedId.TryGetValue(apiCallId, out var mappedCust)
                     && string.Equals(chan, mappedCust, StringComparison.OrdinalIgnoreCase))
                    || (Program.AnswerInProgress.TryGetValue(apiCallId, out var parked)
                        && string.Equals(chan, parked, StringComparison.OrdinalIgnoreCase));

                if (!knownCustomer)
                {
                    Log.Information(
                        "[AMI] Hangup with no extension ignored (not the customer trunk): chan={Chan} callrefid={Id}",
                        chan, apiCallId);
                    _channelToLinkedId.TryRemove(chan, out _);
                    _channelToApiCallId.TryRemove(chan, out _);
                    return;
                }

                if (targetCall. IsConsultation && targetCall.TransferSucceeded)
                {
                    var stillAnswered = targetCall.Legs
                        .Where(kv => kv.Value.State == State.Answered || kv.Value.State == State.Ringing)
                        .Select(kv => kv.Key)
                        .ToList();

                    Log.Information(
                        "[AMI] Customer hung up after transfer: callrefid2={Id} hanging remaining (agent still up)",
                        targetCall.ApiCallId);
                    await HangupRemainingCallLegsAsync(chan, apiCallId, targetCall)
                        .ConfigureAwait(false);

                    foreach (var ext1 in stillAnswered)
                    {
                        if (targetCall.Legs.TryGetValue(ext1, out var endedLeg))
                            endedLeg.State = State.Ended;
                        Log.Information("[AMI] Call ended (transfer succeeded): {Ext} for callrefid2={Id}", ext1, targetCall.ApiCallId);
                        await NotifyZohoAsync(targetCall, ext1, "ended");
                        await TryEndWarmHandoffOnPrimaryAsync(targetCall);
                        await EndNestedConsultsAsync(targetCall, ext1);
                    }

                    foreach (var kv in targetCall.Legs)
                    {
                        if (kv.Value.State != State.Ended)
                            kv.Value.State = State.Ended;
                    }

                    ScheduleCleanup(linkedId);
                }
                else if (targetCall.IsConsultation && ! targetCall.TransferSucceeded)
                {
                    if (targetCall.IsNway
                        && await TryKeepNwayRemainderAsync(chan, targetCall, primaryCall)
                            .ConfigureAwait(false))
                    {
                        Log.Information(
                            "[Nway] Customer left 3-way {Id}; remaining parties kept",
                            targetCall.ApiCallId);
                        return;
                    }

                    // Answer may have Bridged the customer onto ringing 102 without
                    // marking TransferSucceeded yet. Drop 102 so they do not keep ringing.
                    Log.Information("[AMI] Customer hung up during consultation: callrefid2={Id}", targetCall.ApiCallId);
                    await HangupRemainingCallLegsAsync(chan, apiCallId, targetCall)
                        .ConfigureAwait(false);

                    var agent2 = targetCall.Agent2Extension;
                    if (! string.IsNullOrWhiteSpace(agent2))
                    {
                        if (targetCall.Legs.TryGetValue(agent2, out var a2))
                            a2.State = State.Ended;
                        if (targetCall.IsAnswered)
                            await NotifyZohoAsync(targetCall, agent2, "ended");
                    }

                    if (primaryCall != null && ! string.IsNullOrWhiteSpace(primaryCall. AnsweredExtension))
                    {
                        Log.Information("[AMI] Customer hangup also ends primary:  callrefid1={Id}", primaryCall.ApiCallId);
                        await NotifyZohoAsync(primaryCall, primaryCall.AnsweredExtension, "ended");
                    }

                    foreach (var kv in targetCall.Legs)
                    {
                        if (kv.Value.State != State.Ended)
                            kv.Value.State = State.Ended;
                    }

                    ScheduleCleanup(linkedId);
                }
                else if (!targetCall.IsConsultation)
                {
                    var answeredExt = targetCall.AnsweredExtension;
                    if (! string.IsNullOrWhiteSpace(answeredExt))
                    {
                        if (!TryFinalizeHangupEnd(apiCallId))
                        {
                            Log.Information(
                                "[AMI] Customer hangup suppressed (already finalized): linkedId={LinkedId} channel={Chan} cause={Cause}",
                                linkedId, chan, cause);
                        }
                        else
                        {
                            var nwayChild = consultCall is { IsNway: true }
                                ? consultCall
                                : FindChildConsultation(targetCall.ApiCallId);
                            if (nwayChild is { IsNway: true }
                                && await TryKeepNwayRemainderAsync(chan, nwayChild, targetCall)
                                    .ConfigureAwait(false))
                            {
                                Log.Information(
                                    "[Nway] Customer left primary {Id}; remaining parties kept",
                                    targetCall.ApiCallId);
                                return;
                            }

                            Log.Information(
                                "[AMI] Customer hung up on primary call: linkedId={LinkedId} channel={Chan} cause={Cause} causeTxt={CauseTxt}",
                                linkedId, chan, cause, causeTxt);
                            // After Bridge (unhold) or normal answer, customer hangup does not
                            // auto-drop the agent SIP peer — hang remaining legs so EVOLVE101 clears.
                            await HangupRemainingCallLegsAsync(chan, apiCallId, targetCall)
                                .ConfigureAwait(false);
                            if (targetCall.Legs.TryGetValue(answeredExt, out var legEnded))
                                legEnded.State = State.Ended;
                            foreach (var kv in targetCall.Legs)
                            {
                                if (kv.Value.State != State.Ended)
                                    kv.Value.State = State.Ended;
                            }
                            await NotifyZohoAsync(targetCall, answeredExt, "ended");
                        }
                    }
                    else
                    {
                        // Not yet answered — still drop any ringing agent channels for this call
                        await HangupRemainingCallLegsAsync(chan, apiCallId, targetCall)
                            .ConfigureAwait(false);
                        if (IsUnansweredOutgoing(apiCallId, targetCall))
                        {
                            var agentExt = targetCall.Legs.Keys.FirstOrDefault();
                            Log.Information(
                                "[AMI] Outgoing unanswered customer hangup: callrefid={Id} linkedId={LinkedId} cause={Cause} causeTxt={CauseTxt}",
                                apiCallId, linkedId, cause, causeTxt);
                            await NotifyZohoOutgoingUnattendedAsync(
                                apiCallId, linkedId, agentExt, chan, cause, causeTxt);
                        }
                        else if (targetCall.IsIncoming)
                        {
                            await NotifyIncomingRingingLegsMissedAsync(targetCall)
                                .ConfigureAwait(false);
                        }
                    }

                    ScheduleCleanup(linkedId);
                }

                _channelToLinkedId.TryRemove(chan, out _);
                _channelToApiCallId.TryRemove(chan, out _);
                return;
            }

            // Diagnostic only (no behavior change): record what this hangup resolved to, so a hangup
            // that matches no leg / an already-Ended leg (and therefore sends nothing) is visible.
            Log.Information(
                "[AMI] Hangup resolved: chan={Chan} ext={Ext} callrefid={Id} targetCall={TargetId} consult={IsConsult} kind={Kind} legs=[{Legs}]",
                chan, ext, apiCallId, targetCall.ApiCallId, targetCall.IsConsultation, targetCall.Kind,
                string.Join(",", targetCall.Legs.Select(kv => $"{kv.Key}:{kv.Value.State}")));

            // Agent1's own channel can end up resolving to the attended-transfer consult it started
            // (confirmed live 2026-10-12: chan=101 -> consult with legs=[102:Ringing]). The consult has
            // no leg for Agent1, so the hangup fell through and Agent1's "ended" was only sent when
            // the customer hung up. Re-attribute it to the parent call's answered Agent1 leg.
            // Strictly gated: attended consults only, ext not a consult leg, ext answered on the parent.
            // Blind (Kind.Blind) and unknown consults are untouched.
            if (targetCall.IsConsultation && targetCall.Kind == TransferKind.Attended && !targetCall.IsNway
                && !targetCall.Legs.ContainsKey(ext)
                && !string.IsNullOrWhiteSpace(targetCall.ParentApiCallId)
                && FindCallStateByApiCallId(targetCall.ParentApiCallId) is { IsConsultation: false } a1Primary
                && a1Primary.Legs.TryGetValue(ext, out var a1Leg)
                && a1Leg.State == State.Answered)
            {
                Log.Information(
                    "[AMI] Agent1 hangup resolved to attended consult {ConsultId}; re-attributing {Ext} to primary {PrimaryId}",
                    targetCall.ApiCallId, ext, a1Primary.ApiCallId);
                targetCall = a1Primary;
                apiCallId = a1Primary.ApiCallId;
            }

            // Nested phone consult (DeferAgent1Ended): the previous owner's "ended" was withheld, and their own
            // channel now resolves to the NEWEST consult, which has no leg for them. Send it on the ancestor
            // consult where they were the answered agent. Notification only: nothing is torn down.
            if (targetCall.IsConsultation && targetCall.DeferAgent1Ended && !targetCall.Legs.ContainsKey(ext)
                && FindAnsweredAncestorLeg(targetCall, ext) is { } ancestor)
            {
                ancestor.Leg.State = State.Ended;
                Log.Information(
                    "[AMI] Nested hangup: {Ext} left the call; sending its deferred ended on {AncestorId} (resolved to consult {ConsultId})",
                    ext, ancestor.Call.ApiCallId, targetCall.ApiCallId);
                if (TryFinalizeHangupEnd(ancestor.Call.ApiCallId + ":" + ext))
                {
                    await NotifyZohoAsync(ancestor.Call, ext, "ended");
                    await TryNotifyWarmHandoffToAgent2Async(ancestor.Call, targetCall);
                }
                _channelToLinkedId.TryRemove(chan, out _);
                _channelToApiCallId.TryRemove(chan, out _);
                return;
            }

            if (targetCall. Legs.TryGetValue(ext, out var leg))
            {
                if (leg.State == State.Ringing)
                {
                    if (! targetCall.IsConsultation && _consultationCalls.TryGetValue(linkedId, out var existingConsult))
                    {
                        if (existingConsult.Legs.ContainsKey(ext) || existingConsult.IsAnswered || existingConsult.TransferSucceeded)
                        {
                            Log.Debug("[AMI] Suppressing missed for primary {LinkedId}/{Ext} because consult exists", linkedId, ext);
                            leg.State = State.Ended;
                        }
                        else if (IsUnansweredOutgoing(apiCallId, targetCall))
                        {
                            Log.Information(
                                "[AMI] Outgoing unanswered (customer still ringing): {Ext} for call {ApiCallId} cause={Cause} causeTxt={CauseTxt}",
                                ext, targetCall.ApiCallId, cause, causeTxt);
                            leg.State = State.Ended;
                            await NotifyZohoOutgoingUnattendedAsync(
                                targetCall.ApiCallId, linkedId, ext, chan, cause, causeTxt);
                            await HangupRemainingCallLegsAsync(chan, apiCallId, targetCall)
                                .ConfigureAwait(false);
                            ScheduleCleanup(linkedId);
                        }
                        else
                        {
                            Log.Information("[AMI] Leg MISSED/REJECTED:  {Ext} for call {ApiCallId}", ext, targetCall. ApiCallId);
                            leg.State = State.Ended;
                            await NotifyIncomingHuntLegUnansweredAsync(targetCall, ext);
                        }
                    }
                    else
                    {
                        if (targetCall.IsConsultation && targetCall.TransferSucceeded)
                        {
                            // 102 never 200 OK'd (customer already gone, or ring timed out).
                            // Do not leave the other leg stranded.
                            Log.Information(
                                "[AMI] Consult ring ended after transfer: {Ext} callrefid2={Id} hanging remaining",
                                ext, targetCall.ApiCallId);
                            leg.State = State.Ended;
                            await HangupRemainingCallLegsAsync(chan, apiCallId, targetCall)
                                .ConfigureAwait(false);
                            await NotifyZohoAsync(targetCall, ext, "ended");
                            ScheduleCleanup(linkedId);
                        }
                        else if (IsUnansweredOutgoing(apiCallId, targetCall))
                        {
                            Log.Information(
                                "[AMI] Outgoing unanswered (customer still ringing): {Ext} for call {ApiCallId} cause={Cause} causeTxt={CauseTxt}",
                                ext, targetCall.ApiCallId, cause, causeTxt);
                            leg.State = State.Ended;
                            await NotifyZohoOutgoingUnattendedAsync(
                                targetCall.ApiCallId, linkedId, ext, chan, cause, causeTxt);
                            await HangupRemainingCallLegsAsync(chan, apiCallId, targetCall)
                                .ConfigureAwait(false);
                            ScheduleCleanup(linkedId);
                        }
                        else
                        {
                            Log.Information("[AMI] Leg MISSED/REJECTED: {Ext} for call {ApiCallId}", ext, targetCall.ApiCallId);
                            leg.State = State. Ended;
                            await NotifyIncomingHuntLegUnansweredAsync(targetCall, ext);
                        }
                    }
                }
                else if (leg.State == State. Answered)
                {
                    if (targetCall.IsConsultation && targetCall.IsNway)
                    {
                        leg.State = State.Ended;
                        Log.Information(
                            "[Nway] Party ENDED: {Ext} callrefid2={Id} channel={Chan}",
                            ext, targetCall.ApiCallId, chan);
                        if (TryFinalizeHangupEnd(apiCallId + ":" + ext))
                            await NotifyZohoAsync(targetCall, ext, "ended");

                        // ConsultHasLiveChannels treats *any* channel still mapped to this
                        // consult's ApiCallId as "still live" — leaving chan's mappings
                        // behind here made HasLiveDescendantConsult report this dead
                        // consult as live forever, permanently blocking CleanupCall
                        // ("Deferring cleanup ... descendant consultation still active"
                        // looping indefinitely). Confirmed live 2026-08-16: the primary's
                        // linkedId never finalized after the invitee's leg ended this way,
                        // leaving a stale call the CRM tile could no longer hang up (401 on
                        // retry once the callrefid aged out of the live-callrefid auth path).
                        _channelToLinkedId.TryRemove(chan, out _);
                        _channelToApiCallId.TryRemove(chan, out _);
                        if (Program.ActiveAgentChannelByRecordedId.TryGetValue(targetCall.ApiCallId, out var endedAgent)
                            && string.Equals(endedAgent, chan, StringComparison.OrdinalIgnoreCase))
                            Program.ActiveAgentChannelByRecordedId.TryRemove(targetCall.ApiCallId, out _);
                        if (Program.ActiveExternalChannelByRecordedId.TryGetValue(targetCall.ApiCallId, out var endedExt)
                            && string.Equals(endedExt, chan, StringComparison.OrdinalIgnoreCase))
                            Program.ActiveExternalChannelByRecordedId.TryRemove(targetCall.ApiCallId, out _);
                    }
                    else if (targetCall.IsConsultation && ! targetCall.TransferSucceeded)
                    {
                        // Phone-warm auto-answer: the first SIP hangup of Agent2 is the
                        // page bridge collapsing while the handset is still the consult.
                        // zoho-page Dial option g keeps Local/;2 up and dials the peer
                        // once more. Sending ended here is what closed 101's popup
                        // (live 2026-10-24 09:21:32). Blind and Unknown never match.
                        if (IsPhoneWarmPageRetry(targetCall, chan, ext))
                        {
                            targetCall.PhoneWarmSipDrops++;
                            Log.Information(
                                "[AMI] Phone-warm page drop {N} ignored, zoho-page retries: {Ext} chan={Chan} callrefid2={Id}",
                                targetCall.PhoneWarmSipDrops, ext, chan, targetCall.ApiCallId);
                            if (leg.Channel != null
                                && leg.Channel.Equals(chan, StringComparison.OrdinalIgnoreCase))
                                leg.Channel = null;
                            if (Program.ActiveAgentChannelByRecordedId.TryGetValue(targetCall.ApiCallId, out var mapped)
                                && mapped.Equals(chan, StringComparison.OrdinalIgnoreCase))
                                Program.ActiveAgentChannelByRecordedId.TryRemove(targetCall.ApiCallId, out _);
                            if (Program.AnswerNewAgentChannel.TryGetValue(targetCall.ApiCallId, out var neu)
                                && neu.Equals(chan, StringComparison.OrdinalIgnoreCase))
                                Program.AnswerNewAgentChannel.TryRemove(targetCall.ApiCallId, out _);
                            _channelToLinkedId.TryRemove(chan, out _);
                            _channelToApiCallId.TryRemove(chan, out _);
                            return;
                        }

                        Log.Information("[AMI] Consultation DENIED/CANCELED: {Ext} for callrefid2={Id}", ext, targetCall.ApiCallId);
                        leg.State = State. Ended;
                        await NotifyZohoAsync(targetCall, ext, "ended");

                        _consultationCalls.TryRemove(linkedId, out var removedConsult);
                        // The consult is also registered under its own ApiCallId. Leaving that entry made
                        // FindChildConsultation/ConsultHasLiveChannels still see a live consult, so Agent1
                        // ending later was treated as completing a transfer to the Agent2 who had already
                        // left, spawning a warm-handoff popup for 102 that never ended
                        // (live 2026-10-25 09:54:20). Attended only; Blind and Unknown keep today's behavior.
                        if (targetCall.Kind == TransferKind.Attended)
                        {
                            _consultationCalls.TryRemove(targetCall.ApiCallId, out _);

                            // Agent1's channel and the customer trunk were stamped with the consult id when
                            // it started. With the consult gone they resolve to no CallState, so Agent1's
                            // later End was ignored and its popup never closed (live 2026-10-25 10:12:50).
                            // Hand them back to the parent; Agent2's own channels just drop their mapping.
                            foreach (var kv in _channelToApiCallId.ToArray())
                            {
                                if (!string.Equals(kv.Value, targetCall.ApiCallId, StringComparison.OrdinalIgnoreCase))
                                    continue;
                                if (!string.IsNullOrWhiteSpace(targetCall.ParentApiCallId)
                                    && !kv.Key.Contains(ext + "-", StringComparison.OrdinalIgnoreCase)
                                    && !kv.Key.Contains("/" + ext + "@", StringComparison.OrdinalIgnoreCase))
                                    _channelToApiCallId[kv.Key] = targetCall.ParentApiCallId;
                                else
                                    _channelToApiCallId.TryRemove(kv.Key, out _);
                            }
                        }
                        ScheduleCleanup(linkedId); // ensure Program.* dictionaries are wiped
                        if (removedConsult != null) TriggerParentCleanup(removedConsult);
                    }
                    else if (targetCall.IsConsultation && targetCall.TransferSucceeded)
                    {
                        // Agent2 hung up the surviving call. If the customer is still up this
                        // is a blind transfer-away (102→101) — do not AMI-hang the trunk.
                        leg.State = State.Ended;
                        var customerStays = CustomerStillBridgedOrTransferring(targetCall, chan);
                        if (!TryFinalizeHangupEnd(apiCallId))
                        {
                            Log.Information(
                                "[AMI] Transferee hangup suppressed (already finalized): {Ext} callrefid2={Id} channel={Chan}",
                                ext, targetCall.ApiCallId, chan);
                        }
                        else
                        {
                            Log.Information(
                                "[AMI] Transferee ENDED after transfer: {Ext} callrefid2={Id} channel={Chan} cause={Cause} causeTxt={CauseTxt} customerStays={Stays}",
                                ext, targetCall.ApiCallId, chan, cause, causeTxt, customerStays);
                            if (!customerStays)
                            {
                                await HangupRemainingCallLegsAsync(chan, apiCallId, targetCall)
                                    .ConfigureAwait(false);
                            }
                            await NotifyZohoAsync(targetCall, ext, "ended");
                            await TryEndWarmHandoffOnPrimaryAsync(targetCall);
                        }
                        if (!customerStays)
                            ScheduleCleanup(linkedId);
                    }
                    else if (! targetCall.IsConsultation)
                    {
                        // Live consult (same LinkedId *or* child on a new LinkedId): Agent1 hanging
                        // up the original channel *completes* the transfer. Do not hang the
                        // customer trunk — Asterisk is about to (or already did) bridge it to Agent2.
                        // Previously `consultCall == null || TransferSucceeded` treated a completed
                        // transfer (and a consult on another LinkedId) as a normal hangup and
                        // AMI-hung the carrier leg, killing 102's call.
                        if (IsLiveConsultation(consultCall)
                            || HasLiveDescendantConsult(targetCall.ApiCallId)
                            || IsTransferInProgress(targetCall.ApiCallId)
                            || IsTransferInProgress(apiCallId)
                            || (consultCall != null && IsAnswerInProgress(consultCall.ApiCallId))
                            || Program.AnswerInProgress.ContainsKey(targetCall.ApiCallId))
                        {
                            Log.Information(
                                "[AMI] Agent1 hangup during transfer (expected): {Ext} consult={ConsultId} succeeded={Succeeded} answerInProgress={Answer}",
                                ext, consultCall?.ApiCallId ?? "", consultCall?.TransferSucceeded ?? false,
                                consultCall != null && IsAnswerInProgress(consultCall.ApiCallId));

                            if (consultCall != null && consultCall.IsNway)
                            {
                                // BridgeAdd (AnswerNwayInviteAsync auto-answering the invited
                                // party) upgrades the bridge from simple_bridge to softmix and
                                // can fire a transient Hangup for the host's own channel as part
                                // of that churn — not a real phone hangup. Distinguish it from a
                                // genuine host hangup by checking whether this event landed
                                // *because* that specific answer is still in flight: if so, the
                                // host has not actually left, so do not pull the customer off
                                // onto the invitee alone (that collapses the 3-way and, once the
                                // resulting 2-way ends, drops the whole call).
                                if (IsAnswerInProgress(consultCall.ApiCallId))
                                {
                                    Log.Information(
                                        "[Nway] Host hangup event during in-flight invitee answer, treating as churn (ignored): {Ext} consult={ConsultId} channel={Chan}",
                                        ext, consultCall.ApiCallId, chan);
                                    return;
                                }

                                // A deliberate /callcontrol Hangup "Nway End from host" (mappost.cs)
                                // already parks the customer onto the invitee itself and pins this
                                // consult in TransferInProgress before hanging up the host — the
                                // Hangup event that action produces must not ALSO run
                                // TryKeepNwayRemainderAsync here, which would redundantly redo (and
                                // race with) the same "keep the survivors together" work the
                                // deliberate action already did. Confirmed live 2026-08-16: the
                                // duplicate redirect collaterally hung up the invitee and left the
                                // primary call's tracking permanently stuck ("descendant
                                // consultation still active" looping forever).
                                if (IsTransferInProgress(consultCall.ApiCallId))
                                {
                                    Log.Information(
                                        "[Nway] Host hangup event during in-flight Nway End, remainder already handled (ignored): {Ext} consult={ConsultId} channel={Chan}",
                                        ext, consultCall.ApiCallId, chan);
                                    if (TryFinalizeHangupEnd(apiCallId + ":" + ext))
                                        await NotifyZohoAsync(targetCall, ext, "ended");

                                    // Same stale-mapping leak as the invitee's own "Party ENDED"
                                    // branch: leaving chan's mappings behind here made
                                    // TryKeepNwayRemainderAsync's live() check count this
                                    // already-gone host as a phantom "survivor" once the customer
                                    // itself later hung up, permanently blocking cleanup for the
                                    // whole linkedId. Confirmed live 2026-08-16.
                                    _channelToLinkedId.TryRemove(chan, out _);
                                    _channelToApiCallId.TryRemove(chan, out _);
                                    if (Program.ActiveAgentChannelByRecordedId.TryGetValue(targetCall.ApiCallId, out var endedHostAgent)
                                        && string.Equals(endedHostAgent, chan, StringComparison.OrdinalIgnoreCase))
                                        Program.ActiveAgentChannelByRecordedId.TryRemove(targetCall.ApiCallId, out _);
                                    if (Program.ActiveExternalChannelByRecordedId.TryGetValue(targetCall.ApiCallId, out var endedHostExt)
                                        && string.Equals(endedHostExt, chan, StringComparison.OrdinalIgnoreCase))
                                        Program.ActiveExternalChannelByRecordedId.TryRemove(targetCall.ApiCallId, out _);

                                    return;
                                }

                                Log.Information(
                                    "[Nway] Agent1 phone hangup during 3-way: {Ext} consult={ConsultId} channel={Chan}",
                                    ext, consultCall.ApiCallId, chan);
                                if (TryFinalizeHangupEnd(apiCallId + ":" + ext))
                                    await NotifyZohoAsync(targetCall, ext, "ended");
                                await TryKeepNwayRemainderAsync(chan, consultCall, targetCall)
                                    .ConfigureAwait(false);
                                return;
                            }

                            if (consultCall != null && !consultCall.TransferSucceeded && consultCall.IsAnswered)
                            {
                                var parent = primaryCall ?? targetCall;
                                await CompleteAttendedTransferAsync(parent, consultCall, consultCall.PrimaryBridgeId, null)
                                    .ConfigureAwait(false);
                            }

                            leg.State = State.Ended;
                            if (TryFinalizeHangupEnd(apiCallId))
                            {
                                await NotifyZohoAsync(targetCall, ext, "ended");
                                if (consultCall != null)
                                    await TryNotifyWarmHandoffToAgent2Async(targetCall, consultCall);
                            }

                            if (targetCall.Legs.Values.All(l => l.State == State.Ended))
                                ScheduleCleanup(linkedId);
                        }
                        else
                        {
                            // Held primary: hangup agent while on MOH — end pair cleanly via held helper path
                            if (Program.HeldCalls.ContainsKey(targetCall.ApiCallId))
                            {
                                if (await TryHandleHangupWhileHeldAsync(chan, linkedId, apiCallId, targetCall, cause, causeTxt)
                                        .ConfigureAwait(false))
                                    return;
                            }

                            leg.State = State.Ended;
                            if (!TryFinalizeHangupEnd(apiCallId))
                            {
                                Log.Information(
                                    "[AMI] Leg ENDED suppressed (already finalized): {Ext} callrefid={Id} channel={Chan} cause={Cause}",
                                    ext, targetCall.ApiCallId, chan, cause);
                            }
                            else
                            {
                                Log.Information(
                                    "[AMI] Leg ENDED: {Ext} for call {ApiCallId} channel={Chan} cause={Cause} causeTxt={CauseTxt}",
                                    ext, targetCall.ApiCallId, chan, cause, causeTxt);
                                // Agent hangup: also drop external so trunk is not left bridged alone
                                await HangupRemainingCallLegsAsync(chan, apiCallId, targetCall)
                                    .ConfigureAwait(false);
                                foreach (var kv in targetCall.Legs)
                                {
                                    if (kv.Value.State != State.Ended)
                                        kv.Value.State = State.Ended;
                                }
                                await NotifyZohoAsync(targetCall, ext, "ended");
                            }

                            if (targetCall. Legs.Values.All(l => l.State == State.Ended))
                            {
                                ScheduleCleanup(linkedId);
                            }
                        }
                    }
                }
            }

            _channelToLinkedId.TryRemove(chan, out _);
            _channelToApiCallId.TryRemove(chan, out _);
        }

        /// <summary>
        /// Claims sole ownership of Zoho "ended" for this apiCallId (hangup paths).
        /// Returns false if another hangup already finalized the call.
        /// </summary>
        /// <summary>
        /// Chain of phone consults (102 consults 101, then 101 consults 102): a channel's hangup resolves to the
        /// newest consult, which the OTHER agent's hangup may already have finalized. That second hangup is not
        /// a duplicate when it belongs to an agent whose "ended" was deferred on an ancestor consult; suppressing
        /// it left that agent's popup open (live 2026-10-25 10:33:02). Attended only.
        /// </summary>
        private async Task<bool> IsDeferredNestedLeaveAsync(string chan, string apiCallId)
        {
            if (FindCallStateByApiCallId(apiCallId) is not { IsConsultation: true, DeferAgent1Ended: true, Kind: TransferKind.Attended } consult)
                return false;
            var ext = await TryExtractExtensionAsync(chan).ConfigureAwait(false);
            return !string.IsNullOrWhiteSpace(ext)
                   && !consult.Legs.ContainsKey(ext)
                   && FindAnsweredAncestorLeg(consult, ext) != null;
        }

        private bool TryFinalizeHangupEnd(string apiCallId)
        {
            if (string.IsNullOrWhiteSpace(apiCallId))
                return false;
            return _hangupEndFinalized.TryAdd(apiCallId, 0);
        }

        /// <summary>
        /// Phone hangup of one n-way member: pull the other two out of the dying
        /// Dial() so they can keep talking. Zoho End from the host still hangs the
        /// customer and is not this path.
        /// </summary>
        private async Task<bool> TryKeepNwayRemainderAsync(
            string leavingChannel,
            CallState nway,
            CallState? parent)
        {
            if (nway == null || !nway.IsNway)
                return false;

            var owner = parent ?? nway;
            Program.ActiveAgentChannelByRecordedId.TryGetValue(owner.ApiCallId, out var host);
            Program.ActiveExternalChannelByRecordedId.TryGetValue(owner.ApiCallId, out var customer);
            string? invitee = null;
            var invExt = nway.Agent2Extension;
            if (!string.IsNullOrWhiteSpace(invExt)
                && nway.Legs.TryGetValue(invExt, out var invLeg)
                && !string.IsNullOrWhiteSpace(invLeg.Channel))
                invitee = invLeg.Channel;
            if (string.IsNullOrWhiteSpace(invitee))
                Program.ActiveAgentChannelByRecordedId.TryGetValue(nway.ApiCallId, out invitee);

            bool live(string? c) =>
                !string.IsNullOrWhiteSpace(c)
                && !c.StartsWith("Local/", StringComparison.OrdinalIgnoreCase)
                && !c.StartsWith("Surrogate/", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(c, leavingChannel, StringComparison.OrdinalIgnoreCase)
                && _channelToLinkedId.ContainsKey(c);

            var remain = new[] { host, invitee, customer }
                .Where(live)
                .OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(c => IsAgentChannel(c) ? 1 : 0)
                .ToList();

            if (remain.Count < 2)
            {
                // Returning true here told the caller "handled, remainder kept" and made
                // it skip its own normal HangupRemainingCallLegsAsync/ScheduleCleanup —
                // but with fewer than 2 survivors there is no remainder to keep (0 means
                // everyone is already gone, 1 means there is no one left to bridge that
                // party with). Confirmed live 2026-08-16: this returning true with 0
                // survivors left the primary call's tracking permanently stuck
                // ("descendant consultation still active" looping forever) because
                // cleanup was never scheduled. Let the caller run its normal path instead.
                Log.Information(
                    "[Nway] Phone leave {Left}: {N} survivor(s) on {Id} — nothing to keep, falling through to normal cleanup",
                    leavingChannel, remain.Count, nway.ApiCallId);
                return false;
            }

            var a = remain[0];
            var b = remain[1];
            await _amiChannels.SetVarAsync(a, "NWAY_STAY_PEER", b).ConfigureAwait(false);
            await _amiChannels.SetVarAsync(a, "__NWAY_STAY_PEER", b).ConfigureAwait(false);
            var (ok, err) = await _amiChannels.RedirectAsync(a, "nway-stay", "s", "1").ConfigureAwait(false);
            Log.Information(
                "[Nway] Phone leave {Left}: redirect {A} to Bridge {B} ok={Ok} err={Err}",
                leavingChannel, a, b, ok, err ?? "");
            return ok;
        }

        /// <summary>
        /// After one primary leg hangs up, Asterisk often leaves the peer channel up
        /// (especially after AMI Bridge unhold). Hang up every other channel still
        /// associated with this apiCallId so the agent peer is not stranded.
        /// Call only after <see cref="TryFinalizeHangupEnd"/> so the peer's HangupEvent
        /// is suppressed (no double Zoho ended).
        /// </summary>
        private async Task HangupRemainingCallLegsAsync(
            string hungChannel,
            string apiCallId,
            CallState targetCall)
        {
            var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (Program.ActiveAgentChannelByRecordedId.TryGetValue(apiCallId, out var agent)
                && !string.IsNullOrWhiteSpace(agent))
                candidates.Add(agent.Trim());

            if (Program.ActiveExternalChannelByRecordedId.TryGetValue(apiCallId, out var external)
                && !string.IsNullOrWhiteSpace(external))
                candidates.Add(external.Trim());

            foreach (var leg in targetCall.Legs.Values)
            {
                if (!string.IsNullOrWhiteSpace(leg.Channel) && leg.State != State.Ended)
                    candidates.Add(leg.Channel.Trim());
            }

            foreach (var kv in _channelToApiCallId.ToArray())
            {
                if (string.Equals(kv.Value, apiCallId, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(kv.Key))
                    candidates.Add(kv.Key.Trim());
            }

            candidates.RemoveWhere(c =>
                string.IsNullOrWhiteSpace(c)
                || string.Equals(c, hungChannel, StringComparison.OrdinalIgnoreCase));

            var liveChild = FindChildConsultation(apiCallId);

            // Invitee left a *0 conference — do not AMI-hang 102 or the trunk.
            if (liveChild is { IsNway: true }
                && !string.IsNullOrWhiteSpace(liveChild.Agent2Extension))
            {
                var inviteeExt = liveChild.Agent2Extension;
                var hungIsInvitee =
                    liveChild.Legs.TryGetValue(inviteeExt, out var invLeg)
                    && !string.IsNullOrWhiteSpace(invLeg.Channel)
                    && string.Equals(invLeg.Channel, hungChannel, StringComparison.OrdinalIgnoreCase);
                if (!hungIsInvitee)
                {
                    var hungPeer = Helpers.GetPeerFromChannel(hungChannel);
                    hungIsInvitee = string.Equals(hungPeer, inviteeExt, StringComparison.OrdinalIgnoreCase);
                }
                if (hungIsInvitee)
                {
                    Log.Information(
                        "[Nway] Invitee {Ext} left {ConsultId}; not hanging remaining after {Hung}",
                        inviteeExt, liveChild.ApiCallId, hungChannel);
                    return;
                }
            }

            foreach (var other in candidates)
            {
                // Zoho Answer has parked this trunk — Agent1 leaving the old bridge
                // must not hang it while we originate the auto-answer to Agent2.
                if (IsAnswerParkingCustomer(other))
                {
                    Log.Information(
                        "[AMI] Not hanging remaining leg {Other} after hangup of {Hung} — Zoho Answer has it parked",
                        other, hungChannel);
                    continue;
                }

                // Defense: never AMI-hang the customer/Agent2 of a live child consult.
                // Phone attended-xfer remaps the trunk onto callrefid2 while the primary
                // ActiveExternalChannelByRecordedId entry can still point at it.
                if (IsLiveConsultation(liveChild)
                    && ((Program.ActiveExternalChannelByRecordedId.TryGetValue(liveChild!.ApiCallId, out var childExt)
                         && string.Equals(childExt, other, StringComparison.OrdinalIgnoreCase))
                        || (_channelToApiCallId.TryGetValue(other, out var otherId)
                            && string.Equals(otherId, liveChild.ApiCallId, StringComparison.OrdinalIgnoreCase))))
                {
                    Log.Information(
                        "[AMI] Not hanging remaining leg {Other} after hangup of {Hung} — live consult {ConsultId} still owns it",
                        other, hungChannel, liveChild.ApiCallId);
                    continue;
                }

                Log.Information(
                    "[AMI] Hanging up remaining leg {Other} after hangup of {Hung} (callrefid={Id})",
                    other, hungChannel, apiCallId);
                try
                {
                    // HangupAsync reports failure via its (Success, ErrorMessage) return, not by
                    // throwing — a genuine AMI failure (as opposed to the benign already-gone
                    // "No such channel" race) must be checked explicitly here or it is silently
                    // lost and the stale leg never gets flagged.
                    var (hungOk, hungErr) = await _amiChannels.HangupAsync(other).ConfigureAwait(false);
                    if (!hungOk && !string.Equals(hungErr, "No such channel", StringComparison.OrdinalIgnoreCase))
                        Log.Warning("[AMI] Failed to hangup remaining leg {Other} for {Id}: {Error}", other, apiCallId, hungErr);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "[AMI] Failed to hangup remaining leg {Other} for {Id}", other, apiCallId);
                }

                _channelToLinkedId.TryRemove(other, out _);
                _channelToApiCallId.TryRemove(other, out _);
            }
        }

        /// <summary>
        /// First SIP/PJSIP hangup of Agent2 on a phone-warm attended consult.
        /// Local glue and a second SIP hangup are a real deny. Blind, n-way,
        /// and Unknown do not match.
        /// </summary>
        private static bool IsPhoneWarmPageRetry(CallState call, string chan, string ext)
        {
            if (!call.PhoneWarmConsult || call.IsNway || call.Kind != TransferKind.Attended)
                return false;
            if (call.PhoneWarmSipDrops >= 1)
                return false;
            if (string.IsNullOrWhiteSpace(call.Agent2Extension)
                || !ext.Equals(call.Agent2Extension, StringComparison.OrdinalIgnoreCase))
                return false;
            return chan.StartsWith("SIP/", StringComparison.OrdinalIgnoreCase)
                || chan.StartsWith("PJSIP/", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// While a call is on hold (moh-dispatch), hangups on one leg must hang up the other
        /// parked channel and only then notify Zoho — otherwise Zoho ends and Asterisk keeps MOH.
        /// Only the first hangup of the pair may emit Zoho ended (race-safe).
        /// Returns true if hangup was fully handled (caller should return).
        /// </summary>
        private async Task<bool> TryHandleHangupWhileHeldAsync(
            string hungChannel,
            string linkedId,
            string apiCallId,
            CallState targetCall,
            int cause = 0,
            string? causeTxt = null)
        {
            if (!Program.HeldCalls.TryGetValue(apiCallId, out var held) || held == null)
                return false;

            var external = held.ExternalChannel;
            var agent = held.AgentChannel;

            if (string.IsNullOrWhiteSpace(external) || string.IsNullOrWhiteSpace(agent))
                return false;

            if (!held.InvolvesChannel(hungChannel))
            {
                // Phone-warm answer leaves Agent2 inside Local/;2 Dial(). Hold
                // redirects the SIP phone and the trunk into moh-dispatch, and
                // that Local half then hangs up. It is not the agent or the
                // customer leaving. The transferee-ended path sent ended on the
                // warm-handoff popup (live 2026-10-24 09:16:50, 101 pressed Pause).
                if (hungChannel.StartsWith("Local/", StringComparison.OrdinalIgnoreCase))
                {
                    Log.Information(
                        "[AMI] Hangup while HELD ignored (Local bridge after hold redirect): chan={Chan} callrefid={Id} agent={Agent} external={External}",
                        hungChannel, apiCallId, agent, external);
                    _channelToLinkedId.TryRemove(hungChannel, out _);
                    _channelToApiCallId.TryRemove(hungChannel, out _);
                    return true;
                }

                return false;
            }

            var other = held.OtherChannel(hungChannel);

            // Race: both legs hang up (or we hang the other and its HangupEvent races back).
            // First winner finalizes; second only cleans maps.
            if (!TryFinalizeHangupEnd(apiCallId))
            {
                Log.Information(
                    "[AMI] Hangup while HELD suppressed (already finalized): chan={Chan} other={Other} callrefid={Id} linkedId={LinkedId} cause={Cause} causeTxt={CauseTxt}",
                    hungChannel, other, apiCallId, linkedId, cause, causeTxt);
                _channelToLinkedId.TryRemove(hungChannel, out _);
                _channelToApiCallId.TryRemove(hungChannel, out _);
                return true;
            }

            Log.Information(
                "[AMI] Hangup while HELD (finalizing): chan={Chan} other={Other} callrefid={Id} linkedId={LinkedId} heldAt={HeldAt} cause={Cause} causeTxt={CauseTxt}",
                hungChannel, other, apiCallId, linkedId, held.HeldAtUtc, cause, causeTxt);

            // Drop maps for the channel that already hung up
            _channelToLinkedId.TryRemove(hungChannel, out _);
            _channelToApiCallId.TryRemove(hungChannel, out _);

            // Tear down the other MOH leg so Asterisk matches Zoho
            if (!string.IsNullOrWhiteSpace(other)
                && (_channelToLinkedId.ContainsKey(other)
                    || Program.ActiveAgentChannelByRecordedId.Values.Any(c => string.Equals(c, other, StringComparison.OrdinalIgnoreCase))
                    || Program.ActiveExternalChannelByRecordedId.Values.Any(c => string.Equals(c, other, StringComparison.OrdinalIgnoreCase))))
            {
                try
                {
                    // Same as HangupRemainingCallLegsAsync: HangupAsync returns failure rather
                    // than throwing, so it must be checked explicitly or a real error here is
                    // silently dropped and the parked leg can linger untracked.
                    var (hungOk, hungErr) = await _amiChannels.HangupAsync(other).ConfigureAwait(false);
                    if (!hungOk && !string.Equals(hungErr, "No such channel", StringComparison.OrdinalIgnoreCase))
                        Log.Warning("[AMI] Failed to hangup other held leg {Other}: {Error}", other, hungErr);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "[AMI] Failed to hangup other held leg {Other}", other);
                }
                _channelToLinkedId.TryRemove(other, out _);
                _channelToApiCallId.TryRemove(other, out _);
            }

            Program.HeldCalls.TryRemove(apiCallId, out _);
            Program.ActiveAgentChannelByRecordedId.TryRemove(apiCallId, out _);
            Program.ActiveExternalChannelByRecordedId.TryRemove(apiCallId, out _);

            var answeredExt = targetCall.AnsweredExtension
                ?? targetCall.Legs.FirstOrDefault(kv => kv.Value.State == State.Answered).Key;
            if (!string.IsNullOrWhiteSpace(answeredExt))
            {
                if (targetCall.Legs.TryGetValue(answeredExt, out var leg))
                    leg.State = State.Ended;
                // Mark all legs ended so cleanup does not resurrect
                foreach (var kv in targetCall.Legs)
                {
                    if (kv.Value.State != State.Ended)
                        kv.Value.State = State.Ended;
                }
                Log.Information(
                    "[AMI] Held call ended after leg hangup: {Ext} callrefid={Id} firstChan={Chan} cause={Cause}",
                    answeredExt, apiCallId, hungChannel, cause);
                await NotifyZohoAsync(targetCall, answeredExt, "ended");
                // The visible popup after a warm handoff is a new id on the
                // primary, not this consult. A real hangup of the held SIP leg
                // has to close that popup too. Local glue above must not.
                if (targetCall.WarmHandoffNotified)
                    await TryEndWarmHandoffOnPrimaryAsync(targetCall);
            }

            ScheduleCleanup(linkedId);
            return true;
        }

        private void ScheduleCleanup(string linkedId)
        {
            _pendingCleanup[linkedId] = DateTime.UtcNow;

            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromMilliseconds(1500));

                if (_pendingCleanup.TryGetValue(linkedId, out var scheduledTime) &&
                    (DateTime.UtcNow - scheduledTime) >= TimeSpan.FromMilliseconds(1400))
                {
                    CleanupCall(linkedId);
                }
            });
        }

        private void CleanupCall(string linkedId)
        {
            _primaryCalls.TryGetValue(linkedId, out var primary);
            _consultationCalls.TryGetValue(linkedId, out var consult);

            var hasActiveChannels = _channelToLinkedId.Any(kv =>
                string.Equals(kv.Value, linkedId, StringComparison.OrdinalIgnoreCase));

            // TriggerParentCleanup re-fires this for the parent's own linkedId whenever ANY
            // consult under it finishes — including a failed/cancelled attempt (e.g. agent2
            // never answered), where the primary call between agent1 and the customer is
            // still very much live. The consult-specific guards above/below only look at the
            // consult's own state, so without this check a live primary with no consult
            // tracked at this linkedId would fall straight through to removal below and get
            // wrongly finalized as "completed" — leaving nothing for the next transfer
            // attempt to find via _primaryCalls.
            if (primary != null && consult == null && hasActiveChannels)
            {
                // No re-arm: the Hangup that removes the last channel triggers RunCleanupIfLastChannelGone.
                Log.Debug("[Cleanup] Postponing cleanup for linkedId={LinkedId} — primary still has active channels", linkedId);
                return;
            }

            // An n-way *0 consult is deliberately registered under the *same* linkedId as
            // its primary (so *0 does not steal the trunk onto a new id — see
            // BeginTransferToAgentAsync's isNway branch). That means a finished n-way
            // consult occupies the exact map slot the guard above checks, so "consult ==
            // null" never holds even though the consult itself is fully dead — this used to
            // fall straight through to removing the still-live primary along with it.
            // Confirmed live 2026-08-16: primary (agent1+customer) survives *0 invitee
            // hangup, but the *next* *0 press found no primary and silently failed to
            // notify Zoho for the new invitee. Drop only the dead consult slot here and
            // let the primary-only guard above keep postponing on the next pass.
            if (primary != null && consult is { IsNway: true } && !ConsultHasLiveChannels(consult) && hasActiveChannels)
            {
                Log.Debug(
                    "[Cleanup] Dropping dead n-way consult {Id} for linkedId={LinkedId} — primary still has active channels",
                    consult.ApiCallId, linkedId);
                _consultationCalls.TryRemove(linkedId, out _);
                ScheduleCleanup(linkedId);
                return;
            }

            // After attended complete the consult is TransferSucceeded with 102 still
            // Answered — keep it only while a channel is actually mapped. A stale
            // Answered leg with no channels used to reschedule this forever.
            if (consult != null && consult.TransferSucceeded && ConsultHasLiveChannels(consult))
            {
                Log.Debug("[Cleanup] Postponing cleanup for linkedId={LinkedId} — succeeded consult {Id} still live (channels: {Chans})",
                    linkedId, consult.ApiCallId,
                    string.Join(", ", _channelToLinkedId.Where(kv => string.Equals(kv.Value, linkedId, StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Key)
                        .Concat(_channelToApiCallId.Where(kv => string.Equals(kv.Value, consult.ApiCallId, StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Key))
                        .Distinct()));
                ScheduleCleanup(linkedId);
                return;
            }

            if (consult != null && !consult.TransferSucceeded && consult.Legs.Values.Any(l => l.State != State.Ended))
            {
                var young = (DateTime.UtcNow - consult.StartedAt).TotalSeconds < 8;
                if (hasActiveChannels || young)
                {
                    Log.Debug("[Cleanup] Postponing cleanup for linkedId={LinkedId} because consultation still active", linkedId);
                    ScheduleCleanup(linkedId);
                    return;
                }

                Log.Debug("[Cleanup] Forcing cleanup for linkedId={LinkedId} — no active channels remain", linkedId);
            }

            // Child/grandchild consult on a *different* linkedId still live (101→102, then
            // transfer-back). Keep the primary so StartTransferIncoming can find a parent.
            if (primary != null && HasLiveDescendantConsult(primary.ApiCallId))
            {
                Log.Debug("[Cleanup] Deferring cleanup for linkedId={LinkedId} — descendant consultation still active",
                    linkedId);
                ScheduleCleanup(linkedId);
                return;
            }

            var apiCallIds = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (primary != null) apiCallIds.Add(primary. ApiCallId);
            if (consult != null) apiCallIds.Add(consult.ApiCallId);

            _primaryCalls.TryRemove(linkedId, out var removedPrimary);
            _consultationCalls.TryRemove(linkedId, out var removedConsult);
            _pendingCleanup.TryRemove(linkedId, out _);

            // Persist final call record(s) before maps are wiped (CallRecordWorker → MySQL).
            try
            {
                foreach (var finished in new[] { removedPrimary, removedConsult })
                {
                    if (finished == null || string.IsNullOrWhiteSpace(finished.ApiCallId))
                        continue;

                    // Prefer AnsweredAt even after legs moved to Ended (hold hangup path)
                    var answered = finished.Legs.Values
                        .Where(l => l.AnsweredAt.HasValue)
                        .OrderBy(l => l.AnsweredAt)
                        .FirstOrDefault();
                    var duration = answered?.AnsweredAt is DateTime ans
                        ? Math.Max(0, (int)(DateTime.UtcNow - ans).TotalSeconds)
                        : 0;
                    var agent = finished.AnsweredExtension
                        ?? finished.Agent1Extension
                        ?? finished.Legs.Keys.FirstOrDefault()
                        ?? "";
                    // Was answered if any leg has AnsweredAt or was Answered — not "currently Answered"
                    var wasAnswered = finished.IsAnswered || answered != null || duration > 0;
                    var status = wasAnswered ? "completed" : "missed";
                    var dir = finished.IsIncoming ? "in" : "out";
                    Log.Debug(
                        "[CallRecord] Finalize {Id}: wasAnswered={Ans} duration={Dur} status={Status} agent={Agent}",
                        finished.ApiCallId, wasAnswered, duration, status, agent);
                    var record = new CallRecord(
                        finished.ApiCallId,
                        agent,
                        finished.ExternalNumber ?? "",
                        dir,
                        finished.StartedAt,
                        duration,
                        string.IsNullOrWhiteSpace(finished.VoiceUri) ? 0 : 1,
                        "pending",
                        status);

                    if (!Program.CallRecordChannel.Writer.TryWrite(record))
                        Log.Warning("[CallRecord] Failed to enqueue final record for {Id}", finished.ApiCallId);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[CallRecord] Failed to enqueue final records for linkedId={LinkedId}", linkedId);
            }

            var channelsToRemove = _channelToLinkedId
                .Where(kv => kv.Value. Equals(linkedId, StringComparison.OrdinalIgnoreCase))
                .Select(kv => kv.Key)
                .ToList();

            foreach (var chan in channelsToRemove)
            {
                _channelToLinkedId.TryRemove(chan, out _);
                _channelToApiCallId.TryRemove(chan, out _);
                _channelRoles.TryRemove(chan, out _);

                var notifKeysToRemove = _notificationsSent.Keys
                    .Where(k => k.Contains(chan, StringComparison. OrdinalIgnoreCase))
                    .ToList();
                foreach (var nk in notifKeysToRemove)
                    _notificationsSent.TryRemove(nk, out _);
            }

            try
            {
                Program.PbxKeyToApiCallId.TryRemove(linkedId, out _);
                Program.PbxKeyToApiCallId.TryRemove($"link:{linkedId}", out _);
                Program.PbxKeyToApiCallId.TryRemove($"uid:{linkedId}", out _);
                Program.LinkedIdToVoiceUri.TryRemove(linkedId, out _);
                Program.LinkedIdToAccountCode.TryRemove(linkedId, out _);

                foreach (var apiCallId in apiCallIds)
                {
                    Program.TransferInProgress.TryRemove(apiCallId, out _);
                    Program.CallDirectionLookup.TryRemove(apiCallId, out _);
                    Program.CallStartTimes.TryRemove(apiCallId, out _);
                    Program.ApiCallIdToAccountCode.TryRemove(apiCallId, out _);

                    if (Program.ApiCallIdToPbxKeys.TryRemove(apiCallId, out var pbxKeys) && pbxKeys != null)
                    {
                        foreach (var key in pbxKeys)
                        {
                            if (! string.IsNullOrWhiteSpace(key))
                                Program. PbxKeyToApiCallId.TryRemove(key, out _);
                        }
                    }
                }

                foreach (var chan in channelsToRemove)
                {
                    Program.PbxKeyToApiCallId. TryRemove(chan, out _);
                    Program.PbxKeyToApiCallId. TryRemove($"chan:{chan}", out _);
                }

                foreach (var apiCallId in apiCallIds)
                {
                    var notifKeysForCall = _notificationsSent. Keys
                        .Where(k => k.StartsWith($"{apiCallId}:", StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    foreach (var nk in notifKeysForCall)
                        _notificationsSent.TryRemove(nk, out _);

                    // Allow a future call with a recycled id (unlikely) to finalize again
                    _hangupEndFinalized.TryRemove(apiCallId, out _);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[Cleanup] Exception while cleaning Program dictionaries for linkedId={LinkedId}", linkedId);
            }

            Log.Information("[Cleanup] Fully cleaned linkedId={LinkedId} (primary={P}, consult={C}, channels={ChannelCount}, apiCallIds={ApiCallIds})",
                linkedId,
                removedPrimary?.ApiCallId ??  "none",
                removedConsult?. ApiCallId ?? "none",
                channelsToRemove.Count,
                string.Join(",", apiCallIds));

            // When a consultation is cleaned here, re-trigger the parent primary that was deferring on it.
            if (removedConsult != null)
                TriggerParentCleanup(removedConsult);
        }

        private void TriggerParentCleanup(CallState cleanedConsult)
        {
            if (string.IsNullOrWhiteSpace(cleanedConsult.ParentApiCallId)) return;
            var parentEntry = _primaryCalls.FirstOrDefault(kv =>
                string.Equals(kv.Value?.ApiCallId, cleanedConsult.ParentApiCallId, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(parentEntry.Key))
            {
                Log.Debug("[Cleanup] Triggering parent primary cleanup for linkedId={ParentLinked}", parentEntry.Key);
                ScheduleCleanup(parentEntry.Key);
            }
        }
    }
}
