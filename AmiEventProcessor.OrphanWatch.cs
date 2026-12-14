using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Serilog;

namespace AsteriskZoho
{
    /// <summary>
    /// Observe-only safety net: after an agent's SIP channel hangs up on an inbound call, ask Asterisk
    /// (not our maps) whether the customer trunk is still up with nobody on its bridge. It only logs
    /// "[OrphanWatch] WOULD HANG"; it never hangs anything up. Inbound only: the trunk is the channel
    /// whose Uniqueid equals the call's Linkedid.
    /// </summary>
    internal partial class AmiEventProcessor
    {
        private static readonly TimeSpan OrphanWatchGrace = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan OrphanWatchRecheck = TimeSpan.FromSeconds(2);

        private readonly ConcurrentDictionary<string, byte> _orphanWatchArmed = new(StringComparer.OrdinalIgnoreCase);

        private enum OrphanVerdict { Unknown, TrunkGone, Unbridged, HasAgent, LocalOnly, NoAgent }

        private void ArmOrphanWatch(string? hungChannel, string? hungUniqueId, string? linkedId)
        {
            if (string.IsNullOrWhiteSpace(hungChannel) || string.IsNullOrWhiteSpace(linkedId))
                return;
            if (!hungChannel.StartsWith("SIP/", StringComparison.OrdinalIgnoreCase)
                && !hungChannel.StartsWith("PJSIP/", StringComparison.OrdinalIgnoreCase))
                return;
            // The trunk itself hanging up is the normal end of call, not an orphan.
            if (string.Equals(hungUniqueId, linkedId, StringComparison.OrdinalIgnoreCase))
                return;
            if (!_orphanWatchArmed.TryAdd(linkedId, 0))
                return;

            _ = Task.Run(() => RunOrphanWatchAsync(linkedId, hungChannel));
        }

        private async Task RunOrphanWatchAsync(string linkedId, string hungChannel)
        {
            try
            {
                await Task.Delay(OrphanWatchGrace).ConfigureAwait(false);
                var first = await EvaluateOrphanAsync(linkedId).ConfigureAwait(false);
                Log.Information(
                    "[OrphanWatch] after {Hung} left linkedId={LinkedId}: verdict={Verdict} trunk={Trunk} bridgeMates=[{Mates}] guards=[{Guards}]",
                    hungChannel, linkedId, first.Verdict, first.Trunk ?? "", first.Mates, first.Guards);

                if (first.Verdict is not (OrphanVerdict.NoAgent or OrphanVerdict.LocalOnly) || first.Guards.Length > 0)
                    return;

                await Task.Delay(OrphanWatchRecheck).ConfigureAwait(false);
                var second = await EvaluateOrphanAsync(linkedId).ConfigureAwait(false);
                if (second.Verdict is OrphanVerdict.NoAgent or OrphanVerdict.LocalOnly && second.Guards.Length == 0)
                {
                    Log.Warning(
                        "[OrphanWatch] WOULD HANG (observe-only, nothing done): linkedId={LinkedId} trunk={Trunk} verdict={Verdict} bridgeMates=[{Mates}] lastAgentChannel={Hung}",
                        linkedId, second.Trunk ?? "", second.Verdict, second.Mates, hungChannel);
                }
                else
                {
                    Log.Information(
                        "[OrphanWatch] cleared on recheck: linkedId={LinkedId} verdict={Verdict} guards=[{Guards}]",
                        linkedId, second.Verdict, second.Guards);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[OrphanWatch] check failed for linkedId={LinkedId}", linkedId);
            }
            finally
            {
                _orphanWatchArmed.TryRemove(linkedId, out _);
            }
        }

        private async Task<(OrphanVerdict Verdict, string? Trunk, string Mates, string Guards)> EvaluateOrphanAsync(string linkedId)
        {
            var live = await _amiChannels.GetLiveChannelsAsync().ConfigureAwait(false);
            if (live == null)
                return (OrphanVerdict.Unknown, null, "", "");

            var trunk = live.FirstOrDefault(c => string.Equals(c.UniqueId, linkedId, StringComparison.OrdinalIgnoreCase));
            if (trunk == null)
                return (OrphanVerdict.TrunkGone, null, "", "");
            if (string.IsNullOrWhiteSpace(trunk.BridgeId))
                return (OrphanVerdict.Unbridged, trunk.Channel, "", "");

            var mates = live
                .Where(c => !ReferenceEquals(c, trunk)
                            && string.Equals(c.BridgeId, trunk.BridgeId, StringComparison.OrdinalIgnoreCase))
                .Select(c => c.Channel)
                .ToList();

            var verdict = mates.Count == 0 ? OrphanVerdict.NoAgent
                : mates.All(m => m.StartsWith("Local/", StringComparison.OrdinalIgnoreCase)) ? OrphanVerdict.LocalOnly
                : OrphanVerdict.HasAgent;

            return (verdict, trunk.Channel, string.Join(",", mates), string.Join(",", OrphanGuards(linkedId, trunk.Channel)));
        }

        /// <summary>Our own state saying "this gap is expected" (transfer, answer, hold, live consult).</summary>
        private string[] OrphanGuards(string linkedId, string trunkChannel)
        {
            var guards = new List<string>();
            _primaryCalls.TryGetValue(linkedId, out var primary);
            _consultationCalls.TryGetValue(linkedId, out var consult);
            if (primary != null)
                consult ??= FindChildConsultation(primary.ApiCallId);

            foreach (var id in new[] { primary?.ApiCallId, consult?.ApiCallId })
            {
                if (string.IsNullOrWhiteSpace(id)) continue;
                if (Program.HeldCalls.ContainsKey(id)) guards.Add("held");
                if (IsTransferInProgress(id)) guards.Add("transfer-in-progress");
                if (IsAnswerInProgress(id)) guards.Add("answer-in-progress");
            }
            if (IsAnswerParkingCustomer(trunkChannel)) guards.Add("answer-parking");
            if (consult != null && (IsLiveConsultation(consult) || ConsultHasLiveChannels(consult))) guards.Add("live-consult");
            if (primary != null && HasLiveDescendantConsult(primary.ApiCallId)) guards.Add("descendant-consult");
            if (consult is { PhoneWarmConsult: true }) guards.Add("phone-warm");

            return guards.Distinct().ToArray();
        }
    }
}
