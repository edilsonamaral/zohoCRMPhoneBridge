using System;
using System. Collections.Generic;
using System. Linq;
using System.Threading.Tasks;

namespace AsteriskZoho
{
    internal partial class AmiEventProcessor
    {
        private async Task<string? > TryExtractExtensionAsync(string?  channel)
        {
            if (string.IsNullOrWhiteSpace(channel) || IpInChannelPattern().IsMatch(channel))
                return null;

            var peer = Helpers.GetPeerFromChannel(channel);
            return await TryNormalizeExtensionAsync(peer);
        }

        private async Task<string?> TryNormalizeExtensionAsync(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            try
            {
                return await Helpers.NormalizeExtensionAsync(_databaseAccess, value);
            }
            catch
            {
                return null;
            }
        }

        private List<string> ParseExtensions(string? input) =>
            (input ??  "")
                .Split('&', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                . Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();


        /// <summary>
        /// True when this extension should get a new ringing notify. Reopens a missed/ended
        /// ring-group leg (new NotifyId + cleared dedupe keys) so Zoho can popup again.
        /// </summary>
        private bool TryPrepareLegForIncomingRing(CallState call, string ext)
        {
            if (call.Legs.TryGetValue(ext, out var leg))
            {
                if (leg.State == State.Ringing || leg.State == State.Answered)
                    return false;

                leg.State = State.Ringing;
                leg.AnsweredAt = null;
                leg.Channel = null;
                leg.NotifyId = null;
                foreach (var state in new[] { "ringing", "answered", "ended", "missed", "busy", "rejected", "noanswer" })
                    _notificationsSent.TryRemove($"{call.ApiCallId}:{ext}:{state}", out _);
                return true;
            }

            call.Legs[ext] = new LegState { State = State.Ringing };
            return true;
        }

        /// <summary>
        /// True when this offline ring-group member should get a missed notify.
        /// A leg that is already ringing, answered, or finished is left alone.
        /// </summary>
        private bool TryPrepareLegForOfflineMissed(CallState call, string ext)
        {
            if (call.Legs.ContainsKey(ext))
                return false;

            call.Legs[ext] = new LegState { State = State.Ended };
            return true;
        }
    }
}
