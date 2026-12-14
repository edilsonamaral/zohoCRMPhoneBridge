using System;
using System.Collections.Generic;

namespace AsteriskZoho
{
    /// <summary>
    /// Call media direction (was PeerStatusLib.CallDirectionType).
    /// </summary>
    public enum CallDirectionType
    {
        NotSet = 0,
        In = 1,
        Out = 2
    }

    /// <summary>
    /// Parsed AMI UserEvent payload (was PeerStatusService.UserEventInfo).
    /// Populated from Sufficit GenericUserEvent.
    /// </summary>
    public sealed class UserEventInfo
    {
        public string? Channel { get; set; }
        public string? EventName { get; set; }
        public string? AccountCode { get; set; }
        public string? Callee { get; set; }
        public string? Caller { get; set; }
        public string? UniqueID { get; set; }
        public string? LinkedID { get; set; }
        public string? CallDuration { get; set; }
        public string? CallStartTimeGMT { get; set; }
        public string? CallDirection { get; set; }
        public string? peersToRing { get; set; }
        public string? MixMonitorID { get; set; }
        public string? RawMessage { get; set; }

        public IDictionary<string, string> Values { get; set; }
            = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public override string ToString()
            => $"UserEventInfo EventName={EventName} Channel={Channel} AccountCode={AccountCode} Callee={Callee} Caller={Caller} UniqueID={UniqueID} LinkedID={LinkedID} CallDuration={CallDuration} CallStartTimeGMT={CallStartTimeGMT} CallDirection={CallDirection} peersToRing={peersToRing} MixMonitorID={MixMonitorID}";
    }

    /// <summary>
    /// Result of a peer online check (was PeerStatusService.PeerStatusResult).
    /// </summary>
    public sealed class PeerCheckResult
    {
        public bool Found { get; init; }
        public bool Online { get; init; }
        public bool Lagged { get; init; }
        public int? RttMs { get; init; }
        public string? StatusText { get; init; }
        public bool Success { get; init; }
        public string? ErrorMessage { get; init; }
        /// <summary>REGISTER User-Agent from sip show peer / pjsip show endpoint, if present.</summary>
        public string? UserAgent { get; init; }

        public override string ToString()
            => $"PeerCheckResult Found={Found} Online={Online} Lagged={Lagged} RttMs={RttMs?.ToString() ?? "<null>"} StatusText={StatusText} Success={Success} ErrorMessage={ErrorMessage} UserAgent={UserAgent ?? "<null>"}";
    }

    /// <summary>
    /// Waiting bind after Zoho Answer when AMI did not name the new originate channel.
    /// </summary>
    internal sealed class PendingAnswerBind
    {
        public required string Peer { get; init; }
        public string? CustomerChannel { get; init; }
        public string? CancelledAgentChannel { get; init; }
        public string? LinkedId { get; init; }
        public string? OriginateUniqueId { get; init; }
        public DateTime StartedUtc { get; init; } = DateTime.UtcNow;
    }

    /// <summary>
    /// Single record for a call on hold (agent + external + timestamps).
    /// Sole hold state — no parallel CallStates / parked-slot maps.
    /// </summary>
    public sealed class HeldCallInfo
    {
        public required string ApiCallId { get; init; }
        public required string AgentChannel { get; set; }
        public required string ExternalChannel { get; set; }
        public DateTime HeldAtUtc { get; init; } = DateTime.UtcNow;

        /// <summary>Live *0 n-way invitee parked alongside Agent/External, if any.</summary>
        public string? InviteeChannel { get; set; }

        public bool InvolvesChannel(string channel) =>
            !string.IsNullOrWhiteSpace(channel)
            && (string.Equals(channel, AgentChannel, StringComparison.OrdinalIgnoreCase)
                || string.Equals(channel, ExternalChannel, StringComparison.OrdinalIgnoreCase));

        public string? OtherChannel(string hungChannel)
        {
            if (string.Equals(hungChannel, ExternalChannel, StringComparison.OrdinalIgnoreCase))
                return AgentChannel;
            if (string.Equals(hungChannel, AgentChannel, StringComparison.OrdinalIgnoreCase))
                return ExternalChannel;
            return null;
        }
    }
}
