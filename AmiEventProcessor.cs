using System;
using System.Collections. Concurrent;
using System.Collections. Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading. Channels;
using System.Threading. Tasks;
using Microsoft.Extensions. Configuration;
using Serilog;
using Sufficit.Asterisk.Manager;
using Sufficit. Asterisk.Manager.Connection;
using Sufficit. Asterisk.Manager.Events;
namespace AsteriskZoho
{
    public interface IAmiEventProcessor
    {
        void WireAmiEvents(ManagerConnection manager);
        Task MarkAnsweredFromCallControlAsync(string apiCallId, string? oldAgentChannel, string? newAgentChannel);
    }

    internal partial class AmiEventProcessor : IAmiEventProcessor
    {
        private readonly IConfiguration _configuration;
        private readonly IHelpers _helpers;
        private readonly IDatabaseAccess _databaseAccess;
        private readonly IAmiChannelService _amiChannels;
        private readonly Microsoft.Extensions.Options.IOptions<AmiSettings> _amiOptions;

        // Backed by CallTrackingStore — single owner of live AMI + correlation state.
        private readonly ConcurrentDictionary<string, CallState> _primaryCalls;
        private readonly ConcurrentDictionary<string, CallState> _consultationCalls;
        private readonly ConcurrentDictionary<string, string> _channelToLinkedId;
        private readonly ConcurrentDictionary<string, string> _channelToApiCallId;
        private readonly ConcurrentDictionary<string, ConcurrentBag<string>> _bridgeMembers;
        private readonly ConcurrentDictionary<string, ChannelRole> _channelRoles;
        private readonly ConcurrentDictionary<string, DateTime> _pendingCleanup;
        private readonly ConcurrentDictionary<string, byte> _notificationsSent;
        private readonly ConcurrentDictionary<string, ConcurrentBag<(string Extension, DateTime Timestamp, string Channel)>> _pendingTransferBackChannels;
        /// <summary>
        /// apiCallId values for which hangup-while-held (or paired hangup) already emitted a single Zoho ended.
        /// Prevents the second leg's HangupEvent from double-ending.
        /// </summary>
        private readonly ConcurrentDictionary<string, byte> _hangupEndFinalized = new(StringComparer.OrdinalIgnoreCase);

        [GeneratedRegex(@"\b\d{1,3}(\.\d{1,3}){3}\b", RegexOptions. Compiled)]
        private static partial Regex IpInChannelPattern();

        public AmiEventProcessor(
            IConfiguration configuration,
            IHelpers helpers,
            IDatabaseAccess databaseAccess,
            IAmiChannelService amiChannels,
            CallTrackingStore tracking,
            Microsoft.Extensions.Options.IOptions<AmiSettings> amiOptions)
        {
            _configuration = configuration;
            _helpers = helpers;
            _databaseAccess = databaseAccess;
            _amiChannels = amiChannels;
            _amiOptions = amiOptions;

            _primaryCalls = tracking.PrimaryCalls;
            _consultationCalls = tracking.ConsultationCalls;
            _channelToLinkedId = tracking.ChannelToLinkedId;
            _channelToApiCallId = tracking.ChannelToApiCallId;
            _bridgeMembers = tracking.BridgeMembers;
            _channelRoles = tracking.ChannelRoles;
            _pendingCleanup = tracking.PendingCleanup;
            _notificationsSent = tracking.NotificationsSent;
            _pendingTransferBackChannels = tracking.PendingTransferBackChannels;
        }

        /// <summary>
        /// Find the live CallState for an apiCallId by scanning both call dictionaries — they're
        /// keyed by linkedId, not apiCallId, so there is no direct lookup. This was previously
        /// hand-duplicated at two call sites (AmiEventProcessor.Incoming.cs and
        /// AmiEventProcessor.AmiEvents.cs), which is how they'd silently gone out of sync if one
        /// were ever tweaked (e.g. adding a null/ordinal-case fix) without the other. Still O(n)
        /// over both dictionaries — fine at today's call volumes, but if this ever shows up in a
        /// profile, replace it with a proper apiCallId-&gt;CallState index maintained alongside
        /// _primaryCalls/_consultationCalls inserts and removals, not with another inline copy of
        /// this scan.
        /// </summary>
        private CallState? FindCallStateByApiCallId(string apiCallId)
        {
            return _primaryCalls.Values.FirstOrDefault(c =>
                       c != null && string.Equals(c.ApiCallId, apiCallId, StringComparison.OrdinalIgnoreCase))
                   ?? _consultationCalls.Values.FirstOrDefault(c =>
                       c != null && string.Equals(c.ApiCallId, apiCallId, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Attended transfer consultation often lands on a *new* LinkedId (chan_sip
        /// *2 / phone attended-xfer). Look up by ParentApiCallId, not the primary's LinkedId.
        /// </summary>
        private CallState? FindChildConsultation(string? parentApiCallId)
        {
            if (string.IsNullOrWhiteSpace(parentApiCallId))
                return null;

            CallState? newest = null;
            // Enumerate the dictionary directly: .Values would lock every bucket and copy all entries.
            foreach (var kv in _consultationCalls)
            {
                var candidate = kv.Value;
                if (candidate == null
                    || !string.Equals(candidate.ParentApiCallId, parentApiCallId, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (newest == null || candidate.StartedAt > newest.StartedAt)
                    newest = candidate;
            }

            return newest;
        }


        /// <summary>
        /// Agent who currently owns the customer. Agent2 of a succeeded consult
        /// that already ended (they transferred away) is not current.
        /// </summary>
        private static string? LiveAgentOn(CallState call)
        {
            if (call.IsConsultation && call.TransferSucceeded
                && !string.IsNullOrWhiteSpace(call.Agent2Extension)
                && call.Legs.TryGetValue(call.Agent2Extension, out var a2)
                && a2.State != State.Ended)
                return call.Agent2Extension;

            var answered = call.AnsweredExtension;
            if (!string.IsNullOrWhiteSpace(answered)
                && call.Legs.TryGetValue(answered, out var ans)
                && ans.State != State.Ended)
                return answered;

            if (call.IsConsultation && !call.TransferSucceeded
                && !string.IsNullOrWhiteSpace(call.Agent1Extension))
                return call.Agent1Extension;

            return call.Agent1Extension ?? answered;
        }

        /// <summary>
        /// True when a consult is still in progress or already completed — the customer
        /// trunk must not be hung up just because Agent1 left the original channel.
        /// </summary>
        private static bool IsLiveConsultation(CallState? consult)
        {
            if (consult == null)
                return false;
            if (consult.TransferSucceeded)
                return true;
            // Zoho Answer parks the customer and cancels the ringing INVITE, which
            // would otherwise make every leg look Ended and let Agent1 hangup
            // AMI-kill the parked trunk.
            if (IsAnswerInProgress(consult.ApiCallId))
                return true;
            if (consult.IsNway)
            {
                var nwayExt = consult.Agent2Extension;
                if (string.IsNullOrWhiteSpace(nwayExt) || !consult.Legs.TryGetValue(nwayExt, out var nleg))
                    return false;
                if (nleg.State == State.Answered)
                    return true;
                return nleg.State == State.Ringing
                    && !string.IsNullOrWhiteSpace(nleg.Channel)
                    && !nleg.Channel.StartsWith("Local/", StringComparison.OrdinalIgnoreCase);
            }
            return consult.Legs.Values.Any(l => l.State == State.Answered || l.State == State.Ringing);
        }

        private static bool IsAnswerInProgress(string? apiCallId) =>
            !string.IsNullOrWhiteSpace(apiCallId) && Program.AnswerInProgress.ContainsKey(apiCallId);

        private static bool IsAnswerParkingCustomer(string? channel) =>
            !string.IsNullOrWhiteSpace(channel)
            && Program.AnswerInProgress.Any(kv =>
                string.Equals(kv.Value, channel, StringComparison.OrdinalIgnoreCase));

        private static bool IsZohoPageChannel(string? channel) =>
            !string.IsNullOrWhiteSpace(channel)
            && channel.StartsWith("Local/s@zoho-page", StringComparison.OrdinalIgnoreCase);



        /// <summary>
        /// A zoho-page originate can spawn a nested consult on a new LinkedId. When the
        /// real call ends, close those children in Zoho too so 101 is not left with a
        /// second active popup.
        /// </summary>
        private async Task EndNestedConsultsAsync(CallState parent, string extension)
        {
            foreach (var child in _consultationCalls.Values)
            {
                if (child == null
                    || string.Equals(child.ApiCallId, parent.ApiCallId, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(child.ParentApiCallId, parent.ApiCallId, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (child.Legs.TryGetValue(extension, out var leg) && leg.State != State.Ended)
                {
                    leg.State = State.Ended;
                    Log.Information(
                        "[AMI] Ending nested consult {Child} for {Ext} (parent={Parent})",
                        child.ApiCallId, extension, parent.ApiCallId);
                    await NotifyZohoAsync(child, extension, "ended");
                }

                ScheduleCleanup(child.LinkedId);
            }
        }

        private CallState? FindConsultForLinkedId(string? linkedId)
        {
            if (string.IsNullOrWhiteSpace(linkedId))
                return null;

            var matches = _consultationCalls.Values
                .Where(c => c != null
                            && string.Equals(c.LinkedId, linkedId, StringComparison.OrdinalIgnoreCase))
                .GroupBy(c => c.ApiCallId, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderByDescending(c => c.StartedAt)
                .ToList();

            return matches.FirstOrDefault(c => IsLiveConsultation(c) || ConsultHasLiveChannels(c))
                   ?? matches.FirstOrDefault()
                   ?? (_consultationCalls.TryGetValue(linkedId, out var byKey) ? byKey : null);
        }

        /// <summary>
        /// Index by apiCallId so a later hop on the same LinkedId cannot drop the previous
        /// consult from Values (FindChildConsultation / leaf walk).
        /// </summary>
        private void RememberConsultation(CallState consult)
        {
            if (consult == null || string.IsNullOrWhiteSpace(consult.ApiCallId))
                return;

            _consultationCalls[consult.ApiCallId] = consult;
            if (string.IsNullOrWhiteSpace(consult.LinkedId))
                return;

            if (!_consultationCalls.TryGetValue(consult.LinkedId, out var cur)
                || cur == null
                || string.Equals(cur.ApiCallId, consult.ApiCallId, StringComparison.OrdinalIgnoreCase)
                || consult.StartedAt >= cur.StartedAt)
            {
                _consultationCalls[consult.LinkedId] = consult;
            }
        }

        private static bool ChannelIsPeer(string? channel, string? ext)
        {
            if (string.IsNullOrWhiteSpace(channel) || string.IsNullOrWhiteSpace(ext))
                return false;
            var peer = Helpers.GetPeerFromChannel(channel);
            return !string.IsNullOrWhiteSpace(peer)
                   && peer.Equals(ext, StringComparison.OrdinalIgnoreCase);
        }


        private CallState? FindInProgressConsultForAgent(string? ext)
        {
            if (string.IsNullOrWhiteSpace(ext))
                return null;

            // *0 n-way creates the consult with no channel yet (attached later on
            // NewState — see DealWithThreeWayInviteAsync), so IsLiveConsultation is
            // false for it in that brief window. Without this, a NewState "Ringing"
            // for the real SIP channel can't find the consult it belongs to and
            // spins up a duplicate one, double-notifying Zoho.
            bool isPendingNwayLeg(CallState c) =>
                c.IsNway
                && c.Legs.TryGetValue(ext, out var leg)
                && leg.State == State.Ringing
                && string.IsNullOrWhiteSpace(leg.Channel);

            return _consultationCalls.Values
                .Where(c => c != null
                            && c.IsConsultation
                            && !c.TransferSucceeded
                            && string.Equals(c.Agent2Extension, ext, StringComparison.OrdinalIgnoreCase)
                            && (IsLiveConsultation(c) || isPendingNwayLeg(c)))
                .OrderByDescending(c => c.StartedAt)
                .FirstOrDefault();
        }

        /// <summary>
        /// The live call that a new transfer should hang off. After 101→102 completes the
        /// surviving call is the consult (often on a *different* LinkedId than Asterisk
        /// reports on StartTransferIncoming). Fall back through primary, child consult,
        /// and the customer channel map so transfer-back to 101 can still notify Zoho
        /// after the original primary was cleaned.
        /// </summary>
        private bool IsOutgoingClickToDial(string? linkedId, string? channel)
        {
            // A later hop on an *already answered* outgoing CTD (101 dialed out, then
            // transferred to 102, then 102 blinds back to 101) is a transfer, not a
            // new click-to-dial. The original LinkedId stays outbound in
            // CallDirectionLookup, so without this guard ResolveTransferParent
            // returns null and 101 never gets a ringing popup.
            if (HasLiveTransferContext(linkedId, channel))
                return false;

            if (!string.IsNullOrWhiteSpace(linkedId)
                && (Program.PbxKeyToApiCallId.TryGetValue($"link:{linkedId}", out var id)
                    || Program.PbxKeyToApiCallId.TryGetValue(linkedId, out id))
                && !string.IsNullOrWhiteSpace(id))
            {
                if (FindCallStateByApiCallId(id) == null && Program.CallStartTimes.ContainsKey(id))
                    return true;
                if (Program.CallDirectionLookup.TryGetValue(id, out var dir) && dir == CallDirectionType.Out
                    && !_consultationCalls.Values.Any(c =>
                        c != null && string.Equals(c.ApiCallId, id, StringComparison.OrdinalIgnoreCase)))
                    return true;
            }

            if (!string.IsNullOrWhiteSpace(channel)
                && _channelToApiCallId.TryGetValue(channel, out var chanId)
                && !string.IsNullOrWhiteSpace(chanId)
                && FindCallStateByApiCallId(chanId) == null
                && Program.CallStartTimes.ContainsKey(chanId))
                return true;

            return false;
        }



        /// <summary>
        /// The answered call this agent currently owns (live channels required).
        /// Used so a new 101→102 consult does not attach to an old 102-as-Agent2 hop.
        /// </summary>
        private CallState? FindLiveCallForAgent(string? ext)
        {
            if (string.IsNullOrWhiteSpace(ext))
                return null;

            bool OwnedBy(CallState c)
            {
                if (!string.Equals(LiveAgentOn(c), ext, StringComparison.OrdinalIgnoreCase))
                    return false;
                return ConsultHasLiveChannels(c);
            }

            return _primaryCalls.Values
                .Where(c => c != null && !c.IsConsultation && c.IsAnswered && OwnedBy(c))
                .Concat(_consultationCalls.Values.Where(c =>
                    c != null && c.TransferSucceeded && OwnedBy(c)))
                .OrderByDescending(c => c.StartedAt)
                .FirstOrDefault();
        }

        /// <summary>
        /// A consult is only "still on the wire" if a channel is still mapped to it.
        /// TransferSucceeded + a stale Answered leg must not keep cleanup looping forever.
        /// </summary>
        /// <summary>
        /// Event trigger for cleanup: a Hangup that removed the last channel of a linkedId whose cleanup
        /// was postponed ("primary still has active channels") finishes it now, instead of the
        /// postpone branch polling every 1.5s.
        /// </summary>
        private void RunCleanupIfLastChannelGone(string? linkedId)
        {
            if (string.IsNullOrWhiteSpace(linkedId) || !_pendingCleanup.ContainsKey(linkedId))
                return;
            if (_channelToLinkedId.Any(kv => string.Equals(kv.Value, linkedId, StringComparison.OrdinalIgnoreCase)))
                return;
            CleanupCall(linkedId);
        }

        private bool ConsultHasLiveChannels(CallState? consult)
        {
            if (consult == null)
                return false;
            if (IsAnswerInProgress(consult.ApiCallId))
                return true;

            // Do not treat "any channel on this LinkedId" as live for *0 consults —
            // 101+customer stay on that LinkedId after a failed dest (1029).
            if (!consult.IsNway
                && !string.IsNullOrWhiteSpace(consult.LinkedId)
                && _channelToLinkedId.Any(kv =>
                    string.Equals(kv.Value, consult.LinkedId, StringComparison.OrdinalIgnoreCase)))
                return true;

            if (_channelToApiCallId.Any(kv =>
                string.Equals(kv.Value, consult.ApiCallId, StringComparison.OrdinalIgnoreCase)))
                return true;

            if (Program.ActiveAgentChannelByRecordedId.TryGetValue(consult.ApiCallId, out var agent)
                && !string.IsNullOrWhiteSpace(agent)
                && _channelToLinkedId.ContainsKey(agent))
                return true;

            if (Program.ActiveExternalChannelByRecordedId.TryGetValue(consult.ApiCallId, out var ext)
                && !string.IsNullOrWhiteSpace(ext)
                && _channelToLinkedId.ContainsKey(ext))
                return true;

            return false;
        }

        private bool HasLiveDescendantConsult(string? apiCallId)
        {
            if (string.IsNullOrWhiteSpace(apiCallId))
                return false;

            foreach (var child in _consultationCalls.Values)
            {
                if (child == null
                    || !string.Equals(child.ParentApiCallId, apiCallId, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (ConsultHasLiveChannels(child))
                    return true;
                if (HasLiveDescendantConsult(child.ApiCallId))
                    return true;
            }

            return false;
        }


        public void WireAmiEvents(ManagerConnection manager)
        {
            var mysqlConnectionString = _configuration["ConnectionStrings:MySql"]
                ?? throw new InvalidOperationException("Missing MySql connection string.");

            _databaseAccess.Init(mysqlConnectionString);

            var channel = Channel.CreateBounded<IManagerEvent>(new BoundedChannelOptions(1000)
            {
                SingleWriter = true,
                SingleReader = true,
                FullMode = BoundedChannelFullMode.Wait
            });

            var cts = new CancellationTokenSource();
            // One ordered dispatcher: AMI NewChannel must be applied before Hangup
            // for the same call, and UserEvent ringing before answered. Multiple
            // workers raced those mappings and Zoho notify order.
            _ = Task.Run(() => ProcessEventsAsync(channel.Reader, cts.Token));

            manager.Events.On<IManagerEvent>(async (_, e) =>
            {
                try { await channel.Writer.WriteAsync(e); }
                catch (Exception ex) { Log.Warning(ex, "[AMI] Failed to enqueue event"); }
            });

            Log.Information("[AMI] Event processor wired (1 ordered worker) — UserEvents via GenericUserEvent (forked Sufficit)");
        }

        private async Task ProcessEventsAsync(ChannelReader<IManagerEvent> reader, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && await reader.WaitToReadAsync(ct))
            {
                while (reader.TryRead(out var evt))
                {
                    try
                    {
                        switch (evt)
                        {
                            case GenericUserEvent gue:
                                await OnPeerUserEventAsync(UserEventMapper.FromGeneric(gue));
                                break;
                            case NewChannelEvent nce:
                                HandleNewChannel(nce);
                                break;
                            case NewStateEvent nse:
                                await HandleNewStateAsync(nse);
                                break;
                            case BridgeEnterEvent bee:
                                await HandleBridgeEnterAsync(bee);
                                break;
                            case BridgeLeaveEvent ble:
                                await HandleBridgeLeaveAsync(ble);
                                break;
                            case BridgeCreateEvent bce:
                                HandleBridgeCreate(bce);
                                break;
                            case BridgeDestroyEvent bde:
                                HandleBridgeDestroy(bde);
                                break;
                            case AttendedTransferEvent ate:
                                await HandleAttendedTransferAsync(ate);
                                break;
                            case BlindTransferEvent bte:
                                await HandleBlindTransferAsync(bte);
                                break;
                            case HangupEvent he:
                                // Capture before the handler removes the channel mapping.
                                var hungChan = UserEventMapper.Scalar(he.Channel) ?? "";
                                _channelToLinkedId.TryGetValue(hungChan, out var hungLinkedId);
                                await HandleHangupAsync(he);
                                RunCleanupIfLastChannelGone(hungLinkedId);
                                ArmOrphanWatch(hungChan, UserEventMapper.Scalar(he.UniqueId),
                                    hungLinkedId ?? UserEventMapper.Scalar(he.LinkedId));
                                break;
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "[AMI] Event handler error:  {Type}", evt?. GetType().Name);
                    }
                }
            }
        }

        private async Task OnPeerUserEventAsync(UserEventInfo info)
        {
            try
            {
                Log.Information("[PeerStatus] Received {Event} Caller={Caller} Callee={Callee} Channel={Channel} UniqueID={UniqueID} LinkedID={LinkedID}",
                    info.EventName, info.Caller, info. Callee, info.Channel, info.UniqueID, info. LinkedID);

                switch (info.EventName)
                {
                    case "StartExternalIncoming":
                        await DealWithIncomingStartExternalIncomingAsync(info);
                        break;
                    case "ExternalIncomingMissed":
                        await DealWithExternalIncomingMissedAsync(info);
                        break;
                    case "StartTransferIncoming":
                        await DealWithIncomingStartTransferIncomingAsync(info);
                        break;
                    case "ExternalCallAnswered": 
                        await OnExternalCallAnsweredAsync(info);
                        break;
                    case "ExternalCallEnded":
                        await DealWithOutgoingExternalCallEndedOrCleanupAsync(info);
                        break;
                    case "OutgoingMixMonitorStart":
                        await DealWithOutgoingMixMonitorStartAsync(info);
                        break;
                    case "InternalMixMonitorStart":
                        await DealWithInternalMixMonitorStartAsync(info);
                        break;
                    case "InternalCallEnded":
                        await DealWithInternalCallEndedAsync(info);
                        break;
                    case "ThreeWayInvite":
                        await DealWithThreeWayInviteAsync(info);
                        break;
                    default:
                        Log.Debug("[PeerStatus] Unhandled event: {Event}", info. EventName);
                        break;
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "[PeerStatus] Error handling user event {Event}", info.EventName);
            }
        }

        private async Task OnExternalCallAnsweredAsync(UserEventInfo info)
        {
            var linkedId = info.LinkedID;
            if (string.IsNullOrWhiteSpace(linkedId))
            {
                Log.Warning("[OnExternalCallAnswered] Missing linkedId - skipping");
                return;
            }

            // First attempt: treat as incoming/consult if callee normalizes to an extension
            if (await DealWithIncomingExternalCallAnsweredAsync(info))
                return;

            // Otherwise handle as outgoing click-to-dial answer
            await DealWithOutgoingExternalCallAnsweredAsync(info);
        }
    }
}
