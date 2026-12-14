using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Serilog;
using Sufficit.Asterisk.Manager;
using Sufficit.Asterisk.Manager.Events;

namespace AsteriskZoho
{
    // Attended (warm) transfer entry points only. Do not add blind logic here.
    internal partial class AmiEventProcessor
    {
        private async Task HandleAttendedTransferAsync(AttendedTransferEvent evt)
        {
            var linkedIds = new[]
            {
                GetEventString(evt, "LinkedId", "Linkedid", "LinkedID"),
                GetEventString(evt, "OrigTransfererLinkedid", "OrigTransfererLinkedId", "TransfererLinkedid", "TransfererLinkedId"),
                GetEventString(evt, "SecondTransfererLinkedid", "SecondTransfererLinkedId"),
                GetEventString(evt, "TransfereeLinkedid", "TransfereeLinkedId"),
                GetEventString(evt, "TransferTargetLinkedid", "TransferTargetLinkedId")
            }.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            CallState? consultCall = null;
            CallState? primaryCall = null;
            foreach (var id in linkedIds)
            {
                if (consultCall == null)
                    _consultationCalls.TryGetValue(id!, out consultCall);
                if (primaryCall == null)
                    _primaryCalls.TryGetValue(id!, out primaryCall);
            }

            if (consultCall == null && primaryCall != null)
                consultCall = FindChildConsultation(primaryCall.ApiCallId);
            if (primaryCall == null && consultCall != null && !string.IsNullOrWhiteSpace(consultCall.ParentApiCallId))
                primaryCall = FindCallStateByApiCallId(consultCall.ParentApiCallId);

            var ateTarget = evt.TransferTargetExten ?? evt.SecondTransfererExten ?? "";
            Log.Information(
                "[Transfer] AttendedTransfer result={Result} target={Target} orig={Orig} second={Second}",
                evt.Result, ateTarget, evt.OrigTransfererChannel, evt.SecondTransfererChannel);

            if (primaryCall != null)
                MarkTransferInProgress(primaryCall.ApiCallId);
            if (consultCall != null)
                MarkTransferInProgress(consultCall.ApiCallId);

            if (consultCall == null)
            {
                // Phone *# / REFER completed without our NewChannel detector creating a consult.
                // Still keep the customer up and notify the target.
                var targetExt = await TryNormalizeExtensionAsync(ateTarget);
                if (primaryCall != null && !string.IsNullOrWhiteSpace(targetExt))
                {
                    var lid = linkedIds.FirstOrDefault() ?? primaryCall.LinkedId;
                    consultCall = await BeginTransferToAgentAsync(
                        lid, targetExt, evt.TransferTargetChannel ?? evt.TransfereeChannel, primaryCall.AccountCode,
                        kind: TransferKind.Attended);
                }
                if (consultCall == null)
                    return;
            }

            var result = GetEventString(evt, "Result", "result", "Status") ?? "";
            var destBridge = GetEventString(evt, "DestBridgeUniqueId", "DestBridgeUniqueid") ?? "";
            var success = result.Equals("Success", StringComparison.OrdinalIgnoreCase)
                          || result.Equals("True", StringComparison.OrdinalIgnoreCase)
                          || evt.Result;

            if (success)
            {
                if (primaryCall != null)
                {
                    IEnumerable<string>? members = null;
                    if (!string.IsNullOrWhiteSpace(destBridge) && _bridgeMembers.TryGetValue(destBridge, out var bag))
                        members = bag;
                    await CompleteAttendedTransferAsync(primaryCall, consultCall, destBridge, members);
                }
                else
                {
                    consultCall.TransferSucceeded = true;
                    Log.Information("[Transfer] AttendedTransfer Success for consult={Id} (no primary found)",
                        consultCall.ApiCallId);
                }
            }
            else if (result.Equals("Fail", StringComparison.OrdinalIgnoreCase))
            {
                Log.Information("[Transfer] AttendedTransfer Failed for consult={Id}", consultCall.ApiCallId);
            }
        }

        private async Task DetectTransferCompletionAsync(string linkedId, string bridgeId)
        {
            var (primaryCall, consultCall, members) = ResolveBridgeCalls(linkedId, bridgeId);

            if (primaryCall == null || consultCall == null || consultCall.TransferSucceeded)
                return;

            // This is a BridgeLeave heuristic for attended-transfer completion: customer +
            // Agent2 remain, Agent1 is gone, therefore "the transfer completed". A *0 n-way
            // is never an attended transfer, and Hold's own redirect of Agent1 out of the
            // n-way bridge produces exactly this membership shape (Agent1 leaves, customer +
            // invitee remain) while Agent1 is merely on hold, not gone. Confirmed live
            // 2026-08-16: clicking Hold on a live 3-way made this fire, wrongly marking the
            // n-way consult TransferSucceeded and sending Zoho a false "ended" for Agent1
            // while Asterisk itself had the call correctly on hold.
            if (consultCall.IsNway)
                return;

            if (members == null || members.Count == 0)
                return;

            var hasCustomer = members.Any(c => _channelRoles.TryGetValue(c, out var role) && role == ChannelRole.Customer)
                              || members.Any(c => IpInChannelPattern().IsMatch(c));
            var hasAgent2 = members.Any(c =>
            {
                if (_channelRoles.TryGetValue(c, out var role) && role == ChannelRole.Agent2) return true;
                var peer = Helpers.GetPeerFromChannel(c);
                return !string.IsNullOrWhiteSpace(peer) && peer.Equals(consultCall.Agent2Extension ?? "", StringComparison.OrdinalIgnoreCase);
            });
            var hasAgent1 = members.Any(c =>
            {
                if (_channelRoles.TryGetValue(c, out var role) && role == ChannelRole.Agent1) return true;
                var peer = Helpers.GetPeerFromChannel(c);
                return !string.IsNullOrWhiteSpace(peer) && peer.Equals(primaryCall.AnsweredExtension ?? "", StringComparison.OrdinalIgnoreCase);
            });

            if (!(hasCustomer && hasAgent2 && !hasAgent1))
                return;

            // Phone-warm: 101 steps out of the customer bridge to talk to 102. That
            // membership (customer + 102, no 101) is the consult, not the transfer.
            // End 101 only when their channel is actually gone; the hangup path completes it.
            if (consultCall.PhoneWarmConsult && Agent1ChannelStillLive(primaryCall))
            {
                Log.Information(
                    "[Transfer] Phone-warm: {Agent1} still up on {Primary}; not completing on bridge {Bridge}",
                    primaryCall.AnsweredExtension ?? "", primaryCall.ApiCallId, bridgeId);
                return;
            }

            await CompleteAttendedTransferAsync(primaryCall, consultCall, bridgeId, members);
        }

        /// <summary>
        /// True when Agent2's SIP/PJSIP channel is still in the channel map.
        /// A warm handoff must not open a popup onto a phone that has already left.
        /// </summary>
        private bool Agent2SipStillLive(CallState consult)
        {
            bool liveSip(string? ch) =>
                !string.IsNullOrWhiteSpace(ch)
                && (ch.StartsWith("SIP/", StringComparison.OrdinalIgnoreCase)
                    || ch.StartsWith("PJSIP/", StringComparison.OrdinalIgnoreCase))
                && _channelToLinkedId.ContainsKey(ch);

            var ext = consult.Agent2Extension;
            if (!string.IsNullOrWhiteSpace(ext)
                && consult.Legs.TryGetValue(ext, out var leg)
                && liveSip(leg.Channel))
                return true;

            return Program.ActiveAgentChannelByRecordedId.TryGetValue(consult.ApiCallId, out var mapped)
                   && liveSip(mapped);
        }

        /// <summary>
        /// True when Agent1's SIP/PJSIP channel is still tracked. Bridge membership alone
        /// is not enough: a warm consult moves 101 off the customer bridge while they stay on the call.
        /// </summary>
        private bool Agent1ChannelStillLive(CallState primary)
        {
            bool live(string? ch) =>
                !string.IsNullOrWhiteSpace(ch) && _channelToLinkedId.ContainsKey(ch);

            var ext = primary.AnsweredExtension;
            if (!string.IsNullOrWhiteSpace(ext)
                && primary.Legs.TryGetValue(ext, out var leg)
                && live(leg.Channel))
                return true;

            return Program.ActiveAgentChannelByRecordedId.TryGetValue(primary.ApiCallId, out var mapped)
                   && live(mapped);
        }

        /// <summary>
        /// Marks the consult as the surviving call, ends Agent1's Zoho primary, and
        /// moves the customer trunk onto callrefid2 so a later Agent1 HangupEvent
        /// cannot HangupRemaining the live carrier channel.
        /// </summary>
        private async Task CompleteAttendedTransferAsync(
            CallState primaryCall,
            CallState consultCall,
            string? bridgeId,
            IEnumerable<string>? members)
        {
            if (primaryCall == null || consultCall == null || consultCall.TransferSucceeded)
                return;

            consultCall.TransferSucceeded = true;
            if (!string.IsNullOrWhiteSpace(bridgeId))
                consultCall.PrimaryBridgeId = bridgeId;

            Log.Information("[Transfer] Completed: customer now bridged with {Agent2} (callrefid2={Id} parent={Parent})",
                consultCall.Agent2Extension ?? "unknown", consultCall.ApiCallId, primaryCall.ApiCallId);

            var agent1 = primaryCall.AnsweredExtension;
            // Nested phone consult (DeferAgent1Ended): the previous owner is still on the line, so their
            // "ended" waits for their own hangup instead of firing when the consult is answered.
            if (!string.IsNullOrWhiteSpace(agent1) && !consultCall.DeferAgent1Ended)
            {
                await NotifyZohoAsync(primaryCall, agent1, "ended");
                await TryNotifyWarmHandoffToAgent2Async(primaryCall, consultCall);
            }
            else if (consultCall.DeferAgent1Ended)
                Log.Information("[Transfer] Deferred {Agent} ended on {Primary}: still on the call until their channel hangs up",
                    agent1 ?? "", primaryCall.ApiCallId);

            try
            {
                MapParentExternalToConsult(primaryCall, consultCall);

                // Primary must not keep the trunk as "its" remaining leg.
                if (Program.ActiveExternalChannelByRecordedId.TryGetValue(consultCall.ApiCallId, out var consultExt)
                    && !string.IsNullOrWhiteSpace(consultExt)
                    && Program.ActiveExternalChannelByRecordedId.TryGetValue(primaryCall.ApiCallId, out var primaryExt)
                    && string.Equals(primaryExt, consultExt, StringComparison.OrdinalIgnoreCase))
                {
                    Program.ActiveExternalChannelByRecordedId.TryRemove(primaryCall.ApiCallId, out _);
                }

                var memberList = members?.ToList() ?? new List<string>();
                string? agent2Chan = memberList.FirstOrDefault(c =>
                        _channelRoles.TryGetValue(c, out var r) && r == ChannelRole.Agent2)
                    ?? memberList.FirstOrDefault(c =>
                    {
                        var peer = Helpers.GetPeerFromChannel(c);
                        return !string.IsNullOrWhiteSpace(peer)
                            && peer.Equals(consultCall.Agent2Extension ?? "", StringComparison.OrdinalIgnoreCase);
                    });

                if (string.IsNullOrWhiteSpace(agent2Chan)
                    && Program.ActiveAgentChannelByRecordedId.TryGetValue(consultCall.ApiCallId, out var mappedA2)
                    && !string.IsNullOrWhiteSpace(mappedA2))
                {
                    agent2Chan = mappedA2;
                }

                if (!string.IsNullOrWhiteSpace(agent2Chan))
                {
                    _channelToApiCallId[agent2Chan] = consultCall.ApiCallId;
                    if (!string.IsNullOrWhiteSpace(consultCall.LinkedId))
                        _channelToLinkedId[agent2Chan] = consultCall.LinkedId;
                    RegisterPbxKey(consultCall.ApiCallId, $"chan:{agent2Chan}");
                    RegisterPbxKey(consultCall.ApiCallId, agent2Chan);
                    Program.ActiveAgentChannelByRecordedId[consultCall.ApiCallId] = agent2Chan;
                    _channelRoles[agent2Chan] = ChannelRole.Agent2;

                    Log.Debug("[CallControl] Registered agent2 channel {Channel} for consult callrefid2={CallId}",
                        agent2Chan, consultCall.ApiCallId);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[CallControl] Failed to register consult channels for callrefid2={CallId}", consultCall.ApiCallId);
            }
        }

        /// <summary>
        /// Transferor is the agent who currently has the answered primary, not merely
        /// anyone who ever appeared in Legs (ring-group 101 is still in Legs after missed).
        /// </summary>
        private static bool TryResolveAttendedTransferRoles(
            CallState activePrimary,
            IReadOnlyList<string> extensions,
            out string callerExt,
            out string targetExt)
        {
            callerExt = "";
            targetExt = "";
            if (extensions.Count != 2)
                return false;

            static bool Same(string a, string b) =>
                a.Equals(b, StringComparison.OrdinalIgnoreCase);

            var answered = activePrimary.AnsweredExtension;
            string? transferor = null;
            if (!string.IsNullOrWhiteSpace(answered)
                && extensions.Any(e => Same(e, answered)))
            {
                transferor = answered;
            }
            else
            {
                transferor = extensions.FirstOrDefault(e =>
                    activePrimary.Legs.TryGetValue(e, out var leg) && leg.State == State.Answered);
                transferor ??= extensions.FirstOrDefault(e =>
                    activePrimary.Legs.TryGetValue(e, out var leg) && leg.AnsweredAt.HasValue);
            }

            if (string.IsNullOrWhiteSpace(transferor))
                return false;

            var other = extensions.FirstOrDefault(e => !Same(e, transferor));
            if (string.IsNullOrWhiteSpace(other))
                return false;

            callerExt = transferor;
            targetExt = other;
            return true;
        }

        /// <summary>
        /// After Agent1 hangs up to complete an attended consult, open Agent2's customer
        /// popup. callrefid1 cannot be reused: hunt-group already rang 102 on it, 101
        /// answered and ended it, and PhoneBridge will not reopen that id (SUCCESS, no UI).
        /// Close the consult (from=Agent1) popup first, then ringing+answered on a new id
        /// with from=customer. Asterisk consult legs stay live.
        /// </summary>
        private async Task TryNotifyWarmHandoffToAgent2Async(CallState primary, CallState consult)
        {
            if (consult.Kind != TransferKind.Attended || consult.IsNway || consult.WarmHandoffNotified)
                return;
            if (!primary.IsIncoming || primary.IsConsultation)
                return;

            var agent2 = consult.Agent2Extension;
            if (string.IsNullOrWhiteSpace(agent2))
                return;
            // 102 hung up after 101's phone was already gone (live 2026-10-24 09:22:13).
            // Opening ringing+answered left a popup Hangup could not close.
            if (!Agent2SipStillLive(consult))
            {
                Log.Information(
                    "[Transfer] Warm handoff skipped: {Agent2} has no live SIP channel consult={Consult}",
                    agent2, consult.ApiCallId);
                await NotifyZohoAsync(consult, agent2, "ended");
                return;
            }
            if (!string.IsNullOrWhiteSpace(primary.AnsweredExtension)
                && agent2.Equals(primary.AnsweredExtension, StringComparison.OrdinalIgnoreCase)
                && primary.Legs.TryGetValue(agent2, out var stillAgent1)
                && stillAgent1.State == State.Answered)
                return;

            consult.WarmHandoffNotified = true;
            consult.WarmHandoffAt = DateTime.UtcNow;

            await NotifyZohoAsync(consult, agent2, "ended");

            var notifyId = ApiCallIdGenerator.Generate(primary.LinkedId);
            if (!primary.Legs.TryGetValue(agent2, out var pLeg) || pLeg == null)
            {
                pLeg = new LegState { State = State.Ended };
                primary.Legs[agent2] = pLeg;
            }
            pLeg.NotifyId = notifyId;
            Program.LegNotifyIdToApiCallId[notifyId] = consult.ApiCallId;
            Program.LegNotifyIdToExtension[notifyId] = agent2;

            foreach (var state in new[] { "ringing", "answered" })
                _notificationsSent.TryRemove($"{primary.ApiCallId}:{agent2}:{state}", out _);

            Log.Information(
                "[Transfer] Warm handoff: {Agent2} new id={NotifyId} parent={Primary} consult={Consult} from={From}",
                agent2, notifyId, primary.ApiCallId, consult.ApiCallId, primary.ExternalNumber);

            await NotifyZohoAsync(primary, agent2, "ringing");
            await NotifyZohoAsync(primary, agent2, "answered");
        }

        /// <summary>
        /// Close Agent2's callrefid1 popup when the surviving consult ends.
        /// </summary>
        private async Task TryEndWarmHandoffOnPrimaryAsync(CallState? consult)
        {
            if (consult == null || !consult.WarmHandoffNotified)
                return;
            var agent2 = consult.Agent2Extension;
            if (string.IsNullOrWhiteSpace(agent2) || string.IsNullOrWhiteSpace(consult.ParentApiCallId))
                return;
            var primary = FindCallStateByApiCallId(consult.ParentApiCallId);
            if (primary == null)
                return;

            DateTime? saved = null;
            if (primary.Legs.TryGetValue(agent2, out var pLeg))
            {
                saved = pLeg.AnsweredAt;
                pLeg.AnsweredAt = consult.WarmHandoffAt ?? consult.StartedAt;
            }

            Log.Information(
                "[Transfer] Warm handoff: end {Agent2} on callrefid1={Primary} (consult={Consult})",
                agent2, primary.ApiCallId, consult.ApiCallId);
            await NotifyZohoAsync(primary, agent2, "ended");

            if (pLeg != null)
                pLeg.AnsweredAt = saved;
        }

        /// <summary>
        /// Phone warm consult on the original LinkedId: Agent1 is already answered
        /// on the primary, then Dial(102@ivr-*) rings Agent2. v3_WarmTransfer wants a
        /// new callrefid2 ringing notify for Agent2. Transfer-back off a consult stays
        /// on the existing NewState path (Unknown kind).
        /// </summary>
        private static bool IsFirstHopOffAnsweredPrimary(CallState? parent, string? ext)
        {
            if (parent == null || parent.IsConsultation || !parent.IsAnswered)
                return false;
            if (string.IsNullOrWhiteSpace(ext) || ext.Length > 4)
                return false;
            var live = LiveAgentOn(parent) ?? parent.AnsweredExtension;
            return !string.IsNullOrWhiteSpace(live)
                   && !ext.Equals(live, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Diagnostic only (no behavior change, reads state): when a NewState Ringing arrives on a
        /// LinkedId whose primary is already answered, record how the warm-consult decision sees it,
        /// so a warm transfer that creates no consult can be explained from the log.
        /// </summary>
        private void LogWarmConsultProbe(CallState? primary, string linkedId, string ext, string chan)
        {
            if (primary == null || primary.IsConsultation || !primary.IsAnswered)
                return;
            try
            {
                var parent = ResolveTransferParent(linkedId, chan);
                Log.Information(
                    "[Transfer] Warm-consult probe: chan={Chan} ext={Ext} linkedId={Lid} primary={Primary} incoming={In} " +
                    "legs=[{Legs}] ctdGuard={Ctd} liveCtx={Live} parent={Parent} parentConsult={PC} firstHop={First} existingConsult={Ex} reconsultParent={Re}",
                    chan, ext, linkedId, primary.ApiCallId, primary.IsIncoming,
                    string.Join(",", primary.Legs.Select(kv => $"{kv.Key}:{kv.Value.State}")),
                    IsOutgoingClickToDial(linkedId, chan), HasLiveTransferContext(linkedId, chan),
                    parent?.ApiCallId ?? "(null)", parent?.IsConsultation, IsFirstHopOffAnsweredPrimary(parent, ext),
                    FindConsultForLinkedId(linkedId)?.ApiCallId ?? "(none)",
                    ResolveWarmReconsultParent(parent, ext)?.ApiCallId ?? "(none)");
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[Transfer] Warm-consult probe failed for {Chan}", chan);
            }
        }

        /// <summary>
        /// Walks the consult's ParentApiCallId chain for the nearest ancestor whose leg for <paramref name="ext"/>
        /// is still Answered. Used so the deferred "ended" of the previous owner is sent on THEIR popup's call
        /// when their own channel hangs up (the hangup resolves to the newest consult, which has no leg for them).
        /// </summary>
        private (CallState Call, LegState Leg)? FindAnsweredAncestorLeg(CallState consult, string ext)
        {
            var cur = consult;
            for (var i = 0; i < 6 && cur != null && !string.IsNullOrWhiteSpace(cur.ParentApiCallId); i++)
            {
                var parent = FindCallStateByApiCallId(cur.ParentApiCallId);
                if (parent == null)
                    return null;
                if (parent.Legs.TryGetValue(ext, out var leg) && leg.State == State.Answered)
                    return (parent, leg);
                cur = parent;
            }
            return null;
        }

        /// <summary>
        /// True when <paramref name="parent"/> is a completed consult whose Agent2 (now the owner of the
        /// customer) is STILL on the call: answered leg and a live channel. If that agent now rings
        /// someone else it is a phone consultation (they stay on the line), not a blind hand-off
        /// (blind transfers are created by the BlindTransfer event, Kind.Blind, not this path).
        /// </summary>
        private bool IsOwnerStillOnCall(CallState? parent)
        {
            if (parent == null || !parent.IsConsultation || !parent.TransferSucceeded || parent.IsNway)
                return false;
            var owner = parent.Agent2Extension;
            if (string.IsNullOrWhiteSpace(owner)
                || !parent.Legs.TryGetValue(owner, out var leg)
                || leg.State != State.Answered)
                return false;
            var chan = !string.IsNullOrWhiteSpace(leg.Channel)
                ? leg.Channel
                : (Program.ActiveAgentChannelByRecordedId.TryGetValue(parent.ApiCallId, out var mapped) ? mapped : null);
            return !string.IsNullOrWhiteSpace(chan) && _channelToLinkedId.ContainsKey(chan);
        }

        /// <summary>
        /// A phone-warm consult whose every leg has ended (Agent2 hung up / denied). It lingers in
        /// _consultationCalls under its ApiCallId, so FindConsultForLinkedId still returns it; callers
        /// that match "ringing for the existing consult" must not treat it as the target of a NEW ring.
        /// Blind / other consults never match.
        /// </summary>
        private static bool IsFinishedPhoneWarmConsult(CallState? consult)
            => consult != null
               && consult.PhoneWarmConsult
               && !consult.TransferSucceeded
               && consult.Legs.Count > 0
               && consult.Legs.Values.All(l => l.State == State.Ended);

        /// <summary>
        /// Warm RE-consult: Agent1 consulted Agent2, Agent2 hung up, and Agent1 (still on the call)
        /// consults the SAME extension again. ResolveTransferParent keeps returning the finished
        /// consult (TransferSucceeded makes IsLiveConsultation true forever), so the new consult was
        /// ignored as "the live agent again" and nobody got a popup. Returns the original primary to
        /// consult from, or null (=> unchanged behavior) unless ALL of these hold: previous consult is
        /// Attended and not n-way, every leg of it Ended, same extension as its Agent2, its primary is
        /// answered, and Agent1 is still on the primary with a live channel. Blind/Unknown never match.
        /// </summary>
        private CallState? ResolveWarmReconsultParent(CallState? parent, string? ext)
        {
            if (parent == null || !parent.IsConsultation || parent.Kind != TransferKind.Attended || parent.IsNway)
                return null;
            if (string.IsNullOrWhiteSpace(ext)
                || !ext.Equals(parent.Agent2Extension, StringComparison.OrdinalIgnoreCase))
                return null;
            if (parent.Legs.Count == 0 || parent.Legs.Values.Any(l => l.State != State.Ended))
                return null;
            if (string.IsNullOrWhiteSpace(parent.ParentApiCallId))
                return null;

            var primary = FindCallStateByApiCallId(parent.ParentApiCallId);
            if (primary == null || primary.IsConsultation || !primary.IsAnswered)
                return null;

            var agent1 = primary.AnsweredExtension;
            if (string.IsNullOrWhiteSpace(agent1) || agent1.Equals(ext, StringComparison.OrdinalIgnoreCase))
                return null;
            if (!primary.Legs.TryGetValue(agent1, out var a1) || a1.State == State.Ended)
                return null;
            if (!Program.ActiveAgentChannelByRecordedId.TryGetValue(primary.ApiCallId, out var a1Chan)
                || string.IsNullOrWhiteSpace(a1Chan)
                || !_channelToLinkedId.ContainsKey(a1Chan))
                return null;

            return primary;
        }

        private async Task<CallState?> TryBeginWarmConsultFromNewStateAsync(
            CallState? parent, string linkedId, string ext, string chan)
        {
            var reconsultParent = ResolveWarmReconsultParent(parent, ext);
            if (reconsultParent != null)
            {
                Log.Information(
                    "[Transfer] Warm re-consult: previous consult {Prev} to {Ext} is over and {Agent1} is still on {Primary}; consulting again from the primary",
                    parent!.ApiCallId, ext, reconsultParent.AnsweredExtension ?? "", reconsultParent.ApiCallId);
                parent = reconsultParent;
            }

            if (!IsFirstHopOffAnsweredPrimary(parent, ext))
                return null;

            var created = await BeginTransferToAgentAsync(
                linkedId, ext, chan, parent!.AccountCode, kind: TransferKind.Attended,
                parentOverride: reconsultParent);
            if (created != null)
            {
                if (created.Kind == TransferKind.Attended)
                    created.PhoneWarmConsult = true;
                Log.Information(
                    "[AMI] Warm consult RINGING via NewState: {Agent1} → {Agent2} consult={Id} parent={Parent} linkedId={LinkedId}",
                    created.Agent1Extension ?? "", ext, created.ApiCallId, parent.ApiCallId, linkedId);
            }
            else
            {
                Log.Warning(
                    "[AMI] NewState RINGING {Ext} on answered primary {Parent} did not create consult (linkedId={LinkedId})",
                    ext, parent!.ApiCallId, linkedId);
            }
            return created;
        }

    }
}
