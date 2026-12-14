using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Channels;

using Serilog;

namespace AsteriskZoho
{
    /// <summary>
    /// Single in-process owner of call correlation state, live AMI call graphs,
    /// click-to-dial dedupe maps, and background channels.
    /// Replaces the previous split between Program statics and AmiEventProcessor privates.
    /// </summary>
    internal sealed class CallTrackingStore
    {
        // ------------------------------------------------------------
        // Correlation / HTTP / click-to-dial maps (formerly Program.*)
        // ------------------------------------------------------------
        public ConcurrentDictionary<string, CallStartTime> CallStartTimes { get; } = new();
        public ConcurrentDictionary<string, string> PbxKeyToApiCallId { get; } = new();
        public ConcurrentDictionary<string, ConcurrentBag<string>> ApiCallIdToPbxKeys { get; } = new();
        public ConcurrentDictionary<string, string> LinkedIdToVoiceUri { get; } = new();
        public ConcurrentDictionary<string, string> LinkedIdToAccountCode { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, string> ApiCallIdToAccountCode { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, string> ApiCallIdState { get; } = new();
        public ConcurrentDictionary<string, (string Extension, string Destination, DateTime RequestedAtUtc)> PendingOriginates { get; } = new();
        /// <summary>Active holds: agent + external + HeldAtUtc (sole hold state).</summary>
        public ConcurrentDictionary<string, HeldCallInfo> HeldCalls { get; } =
            new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, bool> ReceivedCallNotify { get; } = new();
        public ConcurrentDictionary<string, UserEventInfo> CallMetadata { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, bool> AnswerSent { get; } = new();
        public ConcurrentDictionary<string, HashSet<string>> RingingPeers { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, CallDirectionType> CallDirectionLookup { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, DateTime> PendingAmiRinging { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, string> ActiveAgentChannelByRecordedId { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, string> ActiveExternalChannelByRecordedId { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, DateTime> RecentClickToDialRequests { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, DateTime> ClickToDialInFlight { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, DateTime> ClickToDialRecentlyAccepted { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>
        /// Exclusive Answer lock: apiCallId → parked customer channel.
        /// TryAdd fails if another Answer is already running for this call.
        /// While present, hangups of any channel except this customer (cancelled ring-group
        /// INVITEs, Local/ legs) must not become Zoho missed/ended or HangupRemaining.
        /// A hangup of the parked customer is real and is processed normally.
        /// </summary>
        public ConcurrentDictionary<string, string> AnswerInProgress { get; } =
            new(StringComparer.OrdinalIgnoreCase);
        /// <summary>
        /// apiCallId → the freshly-originated agent channel for an in-progress Answer, set as
        /// soon as AmiChannelService.RememberNewAgentChannel learns its name.
        /// AnswerInProgress alone only tells the Hangup handler which channel is the parked
        /// customer — everything else used to be treated as an ignorable cancelled-ringing leg,
        /// which wrongly swallowed a genuine hangup of this NEW agent channel too (e.g. the
        /// phone rejects the auto-answer INVITE) if it arrived before mappost.cs's Answer
        /// handler released the AnswerInProgress lock. This dictionary lets the Hangup handler
        /// exempt that specific channel from suppression. Cleared together with AnswerInProgress.
        /// </summary>
        public ConcurrentDictionary<string, string> AnswerNewAgentChannel { get; } =
            new(StringComparer.OrdinalIgnoreCase);
        /// <summary>
        /// apiCallId → pending Answer bind (peer + customer/cancelled/linked/uniqueid)
        /// after AMI did not name the new originate channel.
        /// </summary>
        public ConcurrentDictionary<string, PendingAnswerBind> PendingAnswerPeer { get; } =
            new(StringComparer.OrdinalIgnoreCase);
        /// <summary>
        /// apiCallId → when a blind/attended transfer was seen. Agent hangup must not
        /// AMI-hang the customer while this is fresh (Asterisk is moving the trunk).
        /// </summary>
        public ConcurrentDictionary<string, DateTime> TransferInProgress { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        // ------------------------------------------------------------
        // Live AMI call graph (formerly AmiEventProcessor private fields)
        // ------------------------------------------------------------
        public ConcurrentDictionary<string, AmiEventProcessor.CallState> PrimaryCalls { get; } =
            new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, AmiEventProcessor.CallState> ConsultationCalls { get; } =
            new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, string> ChannelToLinkedId { get; } =
            new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, string> ChannelToApiCallId { get; } =
            new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, ConcurrentBag<string>> BridgeMembers { get; } =
            new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, AmiEventProcessor.ChannelRole> ChannelRoles { get; } =
            new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, DateTime> PendingCleanup { get; } =
            new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, byte> NotificationsSent { get; } =
            new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, ConcurrentBag<(string Extension, DateTime Timestamp, string Channel)>> PendingTransferBackChannels { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        // Per-leg Zoho notification id -> parent ApiCallId / extension. Zoho's callcontrol
        // webhook posts back only the id it was given with no agent identity, so when a call
        // rings multiple extensions at once (ring-group rounds) each leg gets its own id here
        // to unambiguously resolve which extension an Answer/Hangup click was for.
        public ConcurrentDictionary<string, string> LegNotifyIdToApiCallId { get; } =
            new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, string> LegNotifyIdToExtension { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        // ------------------------------------------------------------
        // Background channels
        // ------------------------------------------------------------
        public Channel<CallRecord> CallRecordChannel { get; } = Channel.CreateUnbounded<CallRecord>();
        public Channel<VoicemailRecord> VoicemailRecordChannel { get; } = Channel.CreateUnbounded<VoicemailRecord>();
        /// <summary>
        /// Unbounded spike buffer for PhoneBridge notifies. AMI/HTTP producers enqueue;
        /// <see cref="ZohoNotificationWorker"/> drains with N parallel consumers.
        /// </summary>
        public Channel<ZohoNotification> ZohoNotificationChannel { get; } =
            Channel.CreateUnbounded<ZohoNotification>(new UnboundedChannelOptions
            {
                SingleReader = false,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            });

        /// <summary>
        /// Snapshot fields and enqueue a Zoho PhoneBridge notification (non-blocking for unbounded channel).
        /// Prefer this over awaiting HTTP on the AMI event path so spikes do not stall call processing.
        /// </summary>
        public bool EnqueueZohoNotification(IDictionary<string, string> fields, string relativePath = "callnotify")
        {
            if (fields == null)
                throw new ArgumentNullException(nameof(fields));

            var snapshot = new Dictionary<string, string>(fields, StringComparer.OrdinalIgnoreCase);
            var path = string.IsNullOrWhiteSpace(relativePath) ? "callnotify" : relativePath.Trim();
            var notif = new ZohoNotification(snapshot, path);

            if (ZohoNotificationChannel.Writer.TryWrite(notif))
            {
                var depth = ZohoNotificationChannel.Reader.Count;
                if (depth >= 50 && depth % 50 == 0)
                {
                    Log.Logger.Warning(
                        "[Zoho] Notification queue depth={Depth} path={Path} id={Id}",
                        depth, path, snapshot.GetValueOrDefault("id") ?? "");
                }
                else
                {
                    Log.Logger.Debug(
                        "[Zoho] Enqueued {Path} id={Id} state={State} depth={Depth}",
                        path,
                        snapshot.GetValueOrDefault("id") ?? "",
                        snapshot.GetValueOrDefault("state") ?? "",
                        depth);
                }
                return true;
            }

            Log.Logger.Error(
                "[Zoho] Failed to enqueue {Path} id={Id} (channel completed?)",
                path, snapshot.GetValueOrDefault("id") ?? "");
            return false;
        }

        /// <summary>
        /// Unified periodic cleanup for correlation maps, call control state, and click-to-dial trackers.
        /// Live AMI graphs are primarily cleaned on hangup; this only sweeps orphaned TTL entries.
        /// </summary>
        public int CleanupStale(TimeSpan callTtl, TimeSpan clickToDialTtl)
        {
            var now = DateTime.UtcNow;
            var callCutoff = now - callTtl;
            var removed = 0;

            // ConcurrentDictionary supports enumeration while other threads update it. Sweep
            // it directly instead of allocating a LINQ list of every stale call each minute.
            foreach (var kv in CallStartTimes)
            {
                if (kv.Value == null || kv.Value.StartUtc >= callCutoff)
                    continue;

                var key = kv.Key;
                if (CallStartTimes.TryRemove(key, out _))
                    removed++;

                // key is apiCallId in CallStartTimes — reverse-map all PBX keys for that id
                if (ApiCallIdToPbxKeys.TryRemove(key, out var pbxKeys) && pbxKeys != null)
                {
                    foreach (var pbxKey in pbxKeys)
                    {
                        if (!string.IsNullOrWhiteSpace(pbxKey))
                            PbxKeyToApiCallId.TryRemove(pbxKey, out _);
                    }
                }

                // Also try direct key (some paths store apiCallId as a pbx key)
                PbxKeyToApiCallId.TryRemove(key, out _);
                CallDirectionLookup.TryRemove(key, out _);
                ApiCallIdState.TryRemove(key, out _);
                ApiCallIdToAccountCode.TryRemove(key, out _);
                HeldCalls.TryRemove(key, out _);
                ReceivedCallNotify.TryRemove(key, out _);
                ActiveAgentChannelByRecordedId.TryRemove(key, out _);
                ActiveExternalChannelByRecordedId.TryRemove(key, out _);
                AnswerSent.TryRemove(key, out _);
                AnswerInProgress.TryRemove(key, out _);
                AnswerNewAgentChannel.TryRemove(key, out _);
                PendingAnswerPeer.TryRemove(key, out _);
                TransferInProgress.TryRemove(key, out _);
                CallMetadata.TryRemove(key, out _);
            }

            // Orphan HeldCalls whose apiCallId is no longer in CallStartTimes
            foreach (var kv in HeldCalls)
            {
                if (!CallStartTimes.ContainsKey(kv.Key) && HeldCalls.TryRemove(kv.Key, out _))
                    removed++;
            }

            // Stale pending originates (same TTL as calls)
            foreach (var kv in PendingOriginates)
            {
                if (kv.Value.RequestedAtUtc < callCutoff && PendingOriginates.TryRemove(kv.Key, out _))
                    removed++;
            }

            // Stale pending AMI ringing markers
            foreach (var kv in PendingAmiRinging)
            {
                if (kv.Value < callCutoff && PendingAmiRinging.TryRemove(kv.Key, out _))
                    removed++;
            }

            // Click-to-dial short-lived maps
            var c2dCutoff = now - clickToDialTtl;
            foreach (var kv in RecentClickToDialRequests)
            {
                if (kv.Value >= c2dCutoff)
                    continue;

                var key = kv.Key;
                RecentClickToDialRequests.TryRemove(key, out _);
                ClickToDialInFlight.TryRemove(key, out _);
                ClickToDialRecentlyAccepted.TryRemove(key, out _);
                removed++;
            }

            // Orphan live AMI graph entries older than 2x call TTL (hangup path should have cleaned them)
            var amiCutoff = now - callTtl - callTtl;
            foreach (var kv in PrimaryCalls)
            {
                if (kv.Value.StartedAt < amiCutoff &&
                    !kv.Value.Legs.Values.Any(l => l.State != AmiEventProcessor.State.Ended) &&
                    PrimaryCalls.TryRemove(kv.Key, out _))
                {
                    removed++;
                }
            }

            foreach (var kv in ConsultationCalls)
            {
                if (kv.Value.StartedAt < amiCutoff &&
                    !kv.Value.Legs.Values.Any(l => l.State != AmiEventProcessor.State.Ended) &&
                    ConsultationCalls.TryRemove(kv.Key, out _))
                {
                    removed++;
                }
            }

            if (removed > 0)
                Log.Logger.Information("[Cleanup] Unified cleanup removed {Count} stale entries", removed);

            return removed;
        }
    }
}
