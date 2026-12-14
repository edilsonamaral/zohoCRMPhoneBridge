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
    // Shared transfer plumbing used by BOTH blind and attended (warm) transfers. Keep kind-specific logic out of here; check call.Kind instead.
    internal partial class AmiEventProcessor
    {
        /// <summary>
        /// Creates (or reuses) a consultation for <paramref name="targetExt"/> hanging off
        /// whichever call is actually live — the original primary, or the succeeded 101→102
        /// consult after the primary was already ended/cleaned. Sends Zoho ringing for the
        /// new agent. Used by StartTransferIncoming (blind transfer-back) and NewState.
        /// </summary>
        private async Task<CallState?> BeginTransferToAgentAsync(
            string linkedId,
            string targetExt,
            string? channel,
            string? amiAccountCode,
            bool isNway = false,
            TransferKind kind = TransferKind.Unknown,
            CallState? parentOverride = null,
            bool deferPreviousAgentEnded = false)
        {
            if (string.IsNullOrWhiteSpace(linkedId) || string.IsNullOrWhiteSpace(targetExt))
                return null;

            var already = FindInProgressConsultForAgent(targetExt);
            if (already != null)
            {
                AttachTransferChannel(already, targetExt, channel);
                Log.Information(
                    "[Transfer] Reusing in-progress consult {Id} for {Target} (blind/start arrived on linkedId={LinkedId})",
                    already.ApiCallId, targetExt, linkedId);
                return already;
            }

            // parentOverride is passed only by the attended re-consult path (Transfers.Attended.cs);
            // null (every other caller) keeps the original resolution.
            var parent = parentOverride ?? ResolveTransferParent(linkedId, channel);
            if (parent == null)
                return null;

            // Only suppress while THIS consult is still being answered (zoho-page
            // Up on a new LinkedId). After TransferSucceeded, a later hop back to
            // the same Agent2 is a real transfer-back and needs a new popup.
            if (parent.IsConsultation
                && !parent.TransferSucceeded
                && IsLiveConsultation(parent)
                && string.Equals(parent.Agent2Extension, targetExt, StringComparison.OrdinalIgnoreCase))
            {
                Log.Debug(
                    "[Transfer] {Ext} is already Agent2 of in-progress consult {Id}; not nesting a new consult",
                    targetExt, parent.ApiCallId);
                return parent;
            }

            if (_consultationCalls.TryGetValue(linkedId, out var existing)
                && existing != null
                && string.Equals(existing.Agent2Extension, targetExt, StringComparison.OrdinalIgnoreCase)
                && IsLiveConsultation(existing)
                && !existing.TransferSucceeded)
            {
                if (!existing.Legs.ContainsKey(targetExt))
                    existing.Legs[targetExt] = new LegState { State = State.Ringing, Channel = channel };
                await NotifyZohoAsync(existing, targetExt, "ringing");
                Log.Information(
                    "[Transfer] Reusing in-progress consult {Id} for {Target} on linkedId={LinkedId}",
                    existing.ApiCallId, targetExt, linkedId);
                return existing;
            }

            if (parent.IsConsultation
                && !ConsultHasLiveChannels(parent)
                && !IsAnswerInProgress(parent.ApiCallId))
            {
                var leaf = FindLiveTransferLeaf(parent);
                if (leaf != null && leaf != parent
                    && (ConsultHasLiveChannels(leaf) || IsLiveConsultation(leaf)))
                {
                    parent = leaf;
                }
                else
                {
                    Log.Debug("[Transfer] Ignoring transfer off stale consult {Id}", parent.ApiCallId);
                    return null;
                }
            }

            var currentAgent = LiveAgentOn(parent) ?? "";

            if (!string.IsNullOrWhiteSpace(currentAgent)
                && currentAgent.Equals(targetExt, StringComparison.OrdinalIgnoreCase))
            {
                Log.Debug("[Transfer] Ignoring self-consult {Ext} on linkedId={LinkedId}", targetExt, linkedId);
                return parent.IsConsultation && !parent.TransferSucceeded ? parent : null;
            }

            // Transfer-back off a completed consult: close the previous agent in Zoho first.
            // *0 n-way is not a transfer — 102 stays on the live call with the customer.
            if (!isNway
                && parent.IsConsultation
                && parent.TransferSucceeded
                && !string.IsNullOrWhiteSpace(currentAgent)
                && !currentAgent.Equals(targetExt, StringComparison.OrdinalIgnoreCase))
            {
                if (deferPreviousAgentEnded)
                {
                    // Phone consultation by the agent who owns the customer (Transfers.Attended.cs):
                    // they are still on the call, so their popup must not end until the transfer completes.
                    Log.Information(
                        "[Transfer] {Agent} started a consult to {Target} while still on {Parent}; ended deferred until the transfer completes",
                        currentAgent, targetExt, parent.ApiCallId);
                }
                else
                {
                    if (parent.Legs.TryGetValue(currentAgent, out var prev) && prev.State != State.Ended)
                        prev.State = State.Ended;
                    await NotifyZohoAsync(parent, currentAgent, "ended");
                }
            }

            var callrefid = ApiCallIdGenerator.Generate(linkedId);
            var accountCode = parent.AccountCode;
            if (string.IsNullOrWhiteSpace(accountCode))
            {
                accountCode = await ResolveAndRememberAccountCodeAsync(
                    amiAccountCode: amiAccountCode,
                    channel: channel,
                    extension: targetExt,
                    linkedId: linkedId,
                    apiCallId: callrefid);
            }
            else
            {
                _helpers.RememberAccountCode(accountCode, linkedId: linkedId, apiCallId: callrefid);
            }

            var consult = BuildConsultationCallState(
                linkedId: linkedId,
                apiCallId: callrefid,
                parentApiCallId: parent.ApiCallId,
                agent1Ext: currentAgent,
                agent2Ext: targetExt,
                isIncoming: true,
                externalNumber: parent.ExternalNumber,
                startedAt: DateTime.UtcNow,
                voiceUri: parent.VoiceUri,
                accountCode: accountCode,
                kind: isNway ? TransferKind.NWay : kind);
            if (deferPreviousAgentEnded)
                consult.DeferAgent1Ended = true;

            RememberConsultation(consult);
            try { _pendingCleanup.TryRemove(linkedId, out _); } catch { }

            // *0 must not steal 102 or the trunk onto the new consult. That made
            // 102's hangup unfindable (wrong LinkedId vs n-way apiCallId) and
            // customer hangup look like "during consultation".
            if (!isNway)
            {
                try
                {
                    var existingChannels = _channelToLinkedId
                        .Where(kv => string.Equals(kv.Value, linkedId, StringComparison.OrdinalIgnoreCase)
                                     || string.Equals(kv.Value, parent.LinkedId, StringComparison.OrdinalIgnoreCase))
                        .Select(kv => kv.Key)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    RegisterConsultation(
                        consult: consult,
                        linkKeys: new[] { $"link:{linkedId}:consult", $"link:{linkedId}", linkedId },
                        linkKeyOverwrite: true,
                        channelsToBackfill: existingChannels,
                        channelKeyOverwrite: true,
                        classifyChannel: ch =>
                        {
                            var peer = Helpers.GetPeerFromChannel(ch);
                            if (!string.IsNullOrWhiteSpace(peer)
                                && peer.Equals(targetExt, StringComparison.OrdinalIgnoreCase))
                            {
                                Program.ActiveAgentChannelByRecordedId[callrefid] = ch;
                                _channelRoles[ch] = ChannelRole.Agent2;
                            }
                            else if (!IsAgentChannel(ch))
                            {
                                Program.ActiveExternalChannelByRecordedId[callrefid] = ch;
                                _channelRoles[ch] = ChannelRole.Customer;
                            }
                            else
                            {
                                _channelRoles[ch] = ChannelRole.Agent1;
                            }
                        },
                        inheritDirectionFrom: parent.ApiCallId,
                        mapExternalFrom: parent,
                        mapExternalOnlyIfMissing: false);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "[CallControl] Failed to register transfer-back consult {Id}", callrefid);
                }
            }

            var agentChan = ChannelIsPeer(channel, targetExt) ? channel : null;
            consult.Legs[targetExt] = new LegState { State = State.Ringing, Channel = agentChan };
            AttachTransferChannel(consult, targetExt, channel);
            MarkTransferInProgress(consult.ApiCallId);
            MarkTransferInProgress(parent.ApiCallId);
            await NotifyZohoAsync(consult, targetExt, "ringing");

            Log.Information(
                "[Transfer] Consultation {Id} from {Agent1} to {Agent2} (parent={Parent} linkedId={LinkedId} parentLinked={ParentLinked})",
                callrefid, currentAgent, targetExt, parent.ApiCallId, linkedId, parent.LinkedId);

            return consult;
        }

        private CallState? ResolveTransferParent(string? linkedId, string? channel)
        {
            if (IsOutgoingClickToDial(linkedId, channel))
                return null;

            CallState? primary = null;
            if (!string.IsNullOrWhiteSpace(linkedId))
                _primaryCalls.TryGetValue(linkedId, out primary);

            var consult = FindConsultForLinkedId(linkedId);

            if (primary != null)
            {
                var leaf = FindLiveTransferLeaf(primary);
                if (leaf != null && leaf != primary)
                    return leaf;
            }

            if (consult != null && (consult.TransferSucceeded || IsLiveConsultation(consult)))
                return FindLiveTransferLeaf(consult) ?? consult;

            if (!string.IsNullOrWhiteSpace(channel)
                && _channelToApiCallId.TryGetValue(channel, out var byChanId)
                && !string.IsNullOrWhiteSpace(byChanId))
            {
                var byChan = FindCallStateByApiCallId(byChanId);
                if (byChan != null)
                    return byChan;
            }

            if (primary != null)
            {
                // FindChildConsultation returns the newest-started child regardless of
                // whether it's still live — unlike FindLiveTransferLeaf's own use of it a
                // few lines above, which already filters on TransferSucceeded/IsLiveConsultation.
                // A finished *0 n-way consult (registered under this same primary's ApiCallId
                // as ParentApiCallId) was being returned here as "the parent" for the *next*
                // *0 press, which then saw it as a dead, non-live consult with no channels and
                // bailed out with "No live parent" — even though the primary itself was still
                // fully live. Apply the same liveness check FindLiveTransferLeaf uses.
                var child = FindChildConsultation(primary.ApiCallId);
                if (child != null && (child.TransferSucceeded || IsLiveConsultation(child)))
                    return child;
                return primary;
            }

            // New consult LinkedId: hang off the live call of the *other* agent already
            // seen on this hop (the transferor), not a leftover succeeded consult whose
            // Agent2 happens to be the ringing target (that flipped 101→102 into 102→101).
            if (!string.IsNullOrWhiteSpace(linkedId)
                && _pendingTransferBackChannels.TryGetValue(linkedId, out var pending))
            {
                foreach (var ext in pending.Select(p => p.Extension)
                             .Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (ChannelIsPeer(channel, ext))
                        continue;
                    var other = FindLiveCallForAgent(ext);
                    if (other != null)
                        return FindLiveTransferLeaf(other) ?? other;
                }
            }

            var peer = Helpers.GetPeerFromChannel(channel);
            var byAgent = FindLiveCallForAgent(peer);
            if (byAgent != null)
                return FindLiveTransferLeaf(byAgent) ?? byAgent;

            return null;
        }

        /// <summary>
        /// True when this LinkedId/channel already belongs to an answered call or a
        /// live/succeeded consult — i.e. a transfer-back, not a brand-new CTD.
        /// </summary>
        private bool HasLiveTransferContext(string? linkedId, string? channel)
        {
            if (!string.IsNullOrWhiteSpace(linkedId))
            {
                if (_primaryCalls.TryGetValue(linkedId, out var primary) && primary != null)
                {
                    if (HasLiveDescendantConsult(primary.ApiCallId))
                        return true;
                    var leaf = FindLiveTransferLeaf(primary);
                    if (leaf != null && leaf != primary)
                        return true;
                    if (primary.IsAnswered && ConsultHasLiveChannels(primary))
                        return true;
                    if (primary.IsAnswered || primary.Legs.Values.Any(l =>
                            l.State == State.Answered || l.State == State.Ringing))
                    {
                        var child = FindChildConsultation(primary.ApiCallId);
                        if (child != null)
                            return true;
                    }
                }

                var consult = FindConsultForLinkedId(linkedId);
                if (consult != null && (consult.TransferSucceeded || IsLiveConsultation(consult)))
                    return true;
            }

            if (!string.IsNullOrWhiteSpace(channel)
                && _channelToApiCallId.TryGetValue(channel, out var mappedId)
                && !string.IsNullOrWhiteSpace(mappedId))
            {
                var mapped = FindCallStateByApiCallId(mappedId);
                if (mapped != null)
                {
                    if (mapped.IsConsultation && (mapped.TransferSucceeded || IsLiveConsultation(mapped)))
                        return true;
                    if (HasLiveDescendantConsult(mapped.ApiCallId))
                        return true;
                }
            }

            return false;
        }

        /// <summary>
        /// After 102→101→102 the live party is the newest succeeded/in-progress
        /// descendant, not the first child of the original primary.
        /// </summary>
        private CallState? FindLiveTransferLeaf(CallState? start)
        {
            var current = start;
            var guard = 0;
            while (current != null && guard++ < 8)
            {
                var child = FindChildConsultation(current.ApiCallId);
                if (child == null || !(child.TransferSucceeded || IsLiveConsultation(child)))
                    break;
                current = child;
            }
            return current;
        }

        private static void MarkTransferInProgress(string? apiCallId)
        {
            if (!string.IsNullOrWhiteSpace(apiCallId))
                Program.TransferInProgress[apiCallId] = DateTime.UtcNow;
        }

        private static bool IsTransferInProgress(string? apiCallId)
        {
            if (string.IsNullOrWhiteSpace(apiCallId))
                return false;
            return Program.TransferInProgress.TryGetValue(apiCallId, out var at)
                   && (DateTime.UtcNow - at).TotalSeconds < 60;
        }

        /// <summary>
        /// BlindTransfer's transferee channel is the customer trunk, not Agent2.
        /// Only stamp Agent2 / ActiveAgent when the channel is actually that extension.
        /// </summary>
        private void AttachTransferChannel(CallState consult, string targetExt, string? channel)
        {
            if (string.IsNullOrWhiteSpace(channel))
                return;

            _channelToApiCallId[channel] = consult.ApiCallId;
            if (!string.IsNullOrWhiteSpace(consult.LinkedId))
                _channelToLinkedId[channel] = consult.LinkedId;
            RegisterPbxKey(consult.ApiCallId, $"chan:{channel}");
            RegisterPbxKey(consult.ApiCallId, channel);

            if (ChannelIsPeer(channel, targetExt))
            {
                if (consult.Legs.TryGetValue(targetExt, out var lg))
                    lg.Channel = channel;
                else
                    consult.Legs[targetExt] = new LegState { State = State.Ringing, Channel = channel };
                Program.ActiveAgentChannelByRecordedId[consult.ApiCallId] = channel;
                _channelRoles[channel] = ChannelRole.Agent2;
            }
            else
            {
                Program.ActiveExternalChannelByRecordedId[consult.ApiCallId] = channel;
                _channelRoles[channel] = ChannelRole.Customer;
            }
        }

        /// <summary>
        /// True when the customer trunk is still mapped — Agent2 hanging up is then a
        /// blind transfer-away, not the end of the call. Do not AMI-hang the customer.
        /// </summary>
        private bool CustomerStillBridgedOrTransferring(CallState ending, string hungChannel)
        {
            if (_consultationCalls.Values.Any(c =>
                c != null
                && !string.Equals(c.ApiCallId, ending.ApiCallId, StringComparison.OrdinalIgnoreCase)
                && IsLiveConsultation(c)
                && !c.TransferSucceeded
                && (string.Equals(c.ParentApiCallId, ending.ApiCallId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(c.LinkedId, ending.LinkedId, StringComparison.OrdinalIgnoreCase))))
            {
                return true;
            }

            if (Program.ActiveExternalChannelByRecordedId.TryGetValue(ending.ApiCallId, out var ext)
                && !string.IsNullOrWhiteSpace(ext)
                && !string.Equals(ext, hungChannel, StringComparison.OrdinalIgnoreCase)
                && _channelToLinkedId.ContainsKey(ext))
            {
                return true;
            }

            return false;
        }

        /// <summary>
        /// Builds a new consultation CallState with the fields common to every transfer/consult
        /// creation site, and remembers its account code. Caller still owns registration
        /// (_consultationCalls), PbxKeyToApiCallId link-key writes, and channel backfill —
        /// those differ per scenario (overwrite vs TryAdd, different source channel collections).
        /// </summary>
        private CallState BuildConsultationCallState(
            string linkedId,
            string apiCallId,
            string? parentApiCallId,
            string? agent1Ext,
            string? agent2Ext,
            bool isIncoming,
            string? externalNumber,
            DateTime startedAt,
            string? voiceUri,
            string? accountCode,
            TransferKind kind = TransferKind.Unknown)
        {
            var consult = new CallState
            {
                LinkedId = linkedId,
                ApiCallId = apiCallId,
                IsIncoming = isIncoming,
                IsConsultation = true,
                ParentApiCallId = parentApiCallId,
                Agent1Extension = agent1Ext,
                Agent2Extension = agent2Ext,
                ExternalNumber = externalNumber ?? "",
                StartedAt = startedAt,
                TransferSucceeded = false,
                Kind = kind,
                VoiceUri = voiceUri,
                AccountCode = string.IsNullOrWhiteSpace(accountCode) ? null : accountCode.Trim()
            };

            if (!string.IsNullOrWhiteSpace(consult.AccountCode))
                _helpers.RememberAccountCode(consult.AccountCode, linkedId: linkedId, apiCallId: apiCallId);

            return consult;
        }

    }
}
