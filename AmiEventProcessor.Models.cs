using System;
using System.Collections. Concurrent;
using System.Collections. Generic;
using System.Linq;

namespace AsteriskZoho
{
    internal partial class AmiEventProcessor
    {
        internal class CallState
        {
            public string LinkedId { get; init; } = "";
            public string ApiCallId { get; init; } = "";
            public bool IsIncoming { get; init; }
            public string ExternalNumber { get; init; } = "";
            public DateTime StartedAt { get; init; } = DateTime.UtcNow;
            public string?  VoiceUri { get; set; }

            /// <summary>
            /// Zoho multi-tenant account (e.g. TENANT_A / TENANT_B). Prefer AMI CHANNEL(accountcode);
            /// falls back to zoho_users.accountcode when notifying if still empty.
            /// </summary>
            public string? AccountCode { get; set; }

            public string? ParentApiCallId { get; init; }
            public string? Agent1Extension { get; init; }
            public string? Agent2Extension { get; init; }
            public bool IsConsultation { get; init; }
            /// <summary>
            /// 3-way / n-way invite (*0): Agent2 is added to the existing bridge.
            /// Agent1 stays; do not complete-transfer or send Agent1 ended.
            /// </summary>
            public bool IsNway { get; set; }
            /// <summary>
            /// NWAY_HOST from conference.ael's nway-kickoff — the pressing party's own
            /// channel, i.e. the live member of the shared bridge that a later
            /// CallControl "answer" must BridgeAdd the invited extension's replacement
            /// leg onto (see AmiChannelService.AnswerNwayInviteAsync).
            /// </summary>
            public string? NwayHostChannel { get; set; }
            public bool TransferSucceeded { get; set; }
            /// <summary>
            /// Consult created by the phone-warm path (Transfers.Attended.cs, NewState Ringing on an
            /// answered primary). Answering such a consult is the CONSULTATION, not the transfer
            /// completing: Agent1's "ended" waits for a real completion signal (AttendedTransfer
            /// success, bridge heuristic, or Agent1 hanging up). Zoho-Answer-button flows are exempt.
            /// </summary>
            public bool PhoneWarmConsult { get; set; }
            /// <summary>
            /// SIP hangups of Agent2 during a phone-warm page. The first one is the
            /// auto-answer bridge collapsing; zoho-page dials the peer once more and
            /// the consult popup stays. The second one is a real end.
            /// </summary>
            public int PhoneWarmSipDrops { get; set; }
            /// <summary>
            /// Consult started by the agent who owns the customer and is still on the call (nested
            /// phone consultation). The call state machine is unchanged (completes at answer as before),
            /// but that agent's Zoho "ended" is NOT sent at consult start or at completion: it is sent
            /// when their channel actually hangs up (existing hangup paths).
            /// </summary>
            public bool DeferAgent1Ended { get; set; }
            /// <summary>
            /// Agent1 hung up to complete this attended consult, and Agent2 was notified on
            /// callrefid1 (the primary) so their CRM popup uses the original caller.
            /// </summary>
            public bool WarmHandoffNotified { get; set; }
            /// <summary>
            /// When Agent2's callrefid1 popup was opened (101 hangup). Used for that popup's
            /// ended duration; the primary's Agent2 hunt-group leg is not treated as answered.
            /// </summary>
            public DateTime? WarmHandoffAt { get; set; }
            /// <summary>
            /// How this consult/transfer call was started. Blind and attended (warm) transfers
            /// must not share behavior: new logic that only applies to one kind MUST check this,
            /// never infer the kind from IsConsultation/TransferSucceeded. Unknown = created by a
            /// path that cannot tell (e.g. transfer-back detected from NewChannel/NewState).
            /// </summary>
            public TransferKind Kind { get; set; } = TransferKind.Unknown;
            public string? PrimaryBridgeId { get; set; }

            public ConcurrentDictionary<string, LegState> Legs { get; } = new(StringComparer.OrdinalIgnoreCase);

            public IEnumerable<string> RingingExtensions =>
                Legs.Where(kv => kv.Value.State == State.Ringing).Select(kv => kv.Key);

            /// <summary>
            /// Extension that answered. Prefer live Answered state; fall back to any leg with AnsweredAt
            /// so cleanup after hangup (legs already State.Ended) still records completed, not missed.
            /// </summary>
            public string? AnsweredExtension =>
                Legs.FirstOrDefault(kv => kv.Value.State == State.Answered).Key
                ?? Legs.FirstOrDefault(kv => kv.Value.AnsweredAt.HasValue).Key;

            /// <summary>
            /// True if any leg was ever answered (AnsweredAt set) or is currently Answered.
            /// </summary>
            public bool IsAnswered =>
                Legs.Values.Any(l => l.State == State.Answered || l.AnsweredAt.HasValue);
        }

        internal enum ChannelRole { Unknown, Customer, Agent1, Agent2 }

        internal enum TransferKind { Unknown, Blind, Attended, NWay }

        internal enum State { Ringing, Answered, Ended }

        internal class LegState
        {
            public State State { get; set; } = State.Ringing;
            public DateTime StartedAt { get; init; } = DateTime.UtcNow;
            public DateTime?  AnsweredAt { get; set; }
            public string? Channel { get; set; }

            /// <summary>
            /// Per-leg id sent to Zoho as "id" instead of the parent call's ApiCallId.
            /// Zoho's callcontrol webhook posts back only this id with no agent identity
            /// (see mappost.cs HandleCallControl), so when a call rings multiple extensions
            /// at once (ring-group rounds), each leg needs its own id or Answer/Hangup can't
            /// tell which extension the click came from. Set once, on first notify for the leg.
            /// </summary>
            public string? NotifyId { get; set; }
        }
    }
}
