using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Serilog;
using Sufficit.Asterisk.Manager.Action;
using Sufficit.Asterisk.Manager.Connection;
using Sufficit.Asterisk.Manager.Events;
using Sufficit.Asterisk.Manager.Events.Abstracts;
using Sufficit.Asterisk.Manager.Response;

namespace AsteriskZoho
{
    /// <summary>
    /// AMI channel operations on the single Sufficit ManagerConnection.
    /// Replaces PeerStatusService call sites without touching /asternet.
    /// </summary>
    public interface IAmiChannelService
    {
        bool IsConnected { get; }

        /// <summary>
        /// Asterisk channel technology detected at startup (and re-detected on reconnect):
        /// "chan_sip" or "pjsip". Null/empty until <see cref="DetectTechnologyAsync"/> has
        /// successfully identified one — peer/auto-answer methods refuse to run while unknown
        /// rather than guessing.
        /// </summary>
        string? Technology { get; }

        /// <summary>
        /// Probes the Asterisk CLI to determine whether this box is running chan_sip or PJSIP
        /// (chan_sip is tried first). Sets <see cref="Technology"/> on success, or leaves/resets
        /// it to null if neither responds — callers should retry later (e.g. after a reconnect).
        /// </summary>
        Task<string?> DetectTechnologyAsync(CancellationToken ct = default);

        Task<(bool Success, string? ErrorMessage)> MuteAsync(string channel, CancellationToken ct = default);
        Task<(bool Success, string? ErrorMessage)> UnmuteAsync(string channel, CancellationToken ct = default);
        Task<(bool Success, string? ErrorMessage)> HoldAsync(string externalChannel, string? agentChannel = null, CancellationToken ct = default);
        Task<(bool Success, string? ErrorMessage)> UnholdAsync(string externalChannel, string? agentChannel = null, CancellationToken ct = default);
        Task<(bool Success, string? ErrorMessage)> SetVarAsync(string channel, string variable, string value, CancellationToken ct = default);
        Task<(bool Success, string? ErrorMessage)> RedirectAsync(
            string channel, string context, string exten, string priority, CancellationToken ct = default);
        Task<(bool Success, string? ErrorMessage)> HangupAsync(string channel, CancellationToken ct = default);
        /// <summary>
        /// Live channel list straight from Asterisk (<c>core show channels concise</c>), independent of the
        /// processor's own maps. Null when AMI is down or the output is not in the expected format.
        /// </summary>
        Task<IReadOnlyList<LiveChannel>?> GetLiveChannelsAsync(CancellationToken ct = default);
        /// <summary>
        /// Zoho callcontrol Answer: only for known desk phones (Cisco / Polycom / Yealink).
        /// Parks the customer, cancels the ringing INVITE, originates with the vendor
        /// auto-answer header, and Bridges. Softphones are a no-op (AutoAnswered=false).
        /// </summary>
        Task<(bool Success, string? ErrorMessage, bool AutoAnswered)> AnswerIncomingAsync(
            string customerChannel,
            string ringingAgentChannel,
            string? callerId = null,
            string? apiCallId = null,
            string? consultDialerChannel = null,
            string? accountCode = null,
            CancellationToken ct = default);
        /// <summary>
        /// Zoho callcontrol Answer for a *0 n-way invite (conference.ael nway-kickoff /
        /// nway-invite). Unlike AnswerIncomingAsync, the customer and the host who pressed
        /// *0 are never touched — only the invited extension's own ringing leg is cancelled
        /// and replaced with an auto-answered one, BridgeAdd'd back onto the host's channel
        /// the same way nway-kickoff's own Originate does.
        /// </summary>
        Task<(bool Success, string? ErrorMessage, bool AutoAnswered)> AnswerNwayInviteAsync(
            string ringingAgentChannel,
            string hostChannel,
            string destExtension,
            string? callerId,
            string apiCallId,
            CancellationToken ct = default);
        Task<PeerCheckResult> CheckPeerAsync(string peer, string? requiredAccountcode = null, CancellationToken ct = default);
    }

    /// <summary>One row of <c>core show channels concise</c>; BridgeId is empty when not bridged.</summary>
    public sealed record LiveChannel(string Channel, string State, string Application, string BridgeId, string UniqueId);

    public sealed class AmiChannelService : IAmiChannelService
    {
        private readonly ManagerConnection _manager;

        /// <summary>
        /// Tenant prefix used to reconstruct a SIP peer name from a Local/ channel's bare
        /// extension (e.g. "101" -> "SIP/EVOLVE101"). Set once at startup from
        /// config:Pbx:LocalChannelPeerPrefix (see Program.cs, which also logs a startup warning
        /// when the key is missing). Defaults to "DEFAULTED", NOT a real-looking tenant name like
        /// the previous "EVOLVE" default — a plausible-looking wrong prefix silently produces a
        /// plausible-looking wrong SIP peer (e.g. SIP/EVOLVE101 for a non-EVOLVE tenant), which
        /// then fails downstream as an ordinary "peer not found" with no link back to the missing
        /// config. "DEFAULTED" fails obviously and greppably instead.
        /// </summary>
        internal static string LocalChannelPeerPrefix { get; set; } = "DEFAULTED";

        private volatile string? _technology;

        public AmiChannelService(ManagerConnection manager)
        {
            _manager = manager ?? throw new ArgumentNullException(nameof(manager));
        }

        public bool IsConnected
        {
            get
            {
                try { return _manager.IsConnected; }
                catch { return false; }
            }
        }

        public string? Technology => _technology;

        /// <summary>
        /// Detects chan_sip vs PJSIP by probing the Asterisk CLI, chan_sip first. Whichever
        /// technology responds with real output (as opposed to Asterisk's "No such command"
        /// for a module that isn't loaded) wins. If neither responds, <see cref="Technology"/>
        /// is reset to null so gated methods (e.g. <see cref="CheckPeerAsync"/>) keep refusing
        /// to run until this is called again successfully (startup retry / reconnect).
        /// </summary>
        public async Task<string?> DetectTechnologyAsync(CancellationToken ct = default)
        {
            if (!IsConnected)
            {
                Log.Warning("[AMI] DetectTechnologyAsync: manager not connected, technology remains unknown");
                return null;
            }

            var sip = await RunCliAsync("sip show peers", ct).ConfigureAwait(false);
            if (IsKnownTechnologyOutput(sip))
            {
                _technology = "chan_sip";
                Log.Information("[AMI] Detected Asterisk channel technology: chan_sip");
                return _technology;
            }

            var pjsip = await RunCliAsync("pjsip show endpoints", ct).ConfigureAwait(false);
            if (IsKnownTechnologyOutput(pjsip))
            {
                _technology = "pjsip";
                Log.Information("[AMI] Detected Asterisk channel technology: pjsip");
                return _technology;
            }

            _technology = null;
            Log.Warning(
                "[AMI] Could not detect Asterisk channel technology (neither chan_sip nor pjsip responded). " +
                "Peer/auto-answer methods will refuse to run until re-detected.");
            return null;
        }

        /// <summary>
        /// Distinguishes real CLI output from Asterisk's "No such command ..." reply when the
        /// corresponding module (chan_sip.so / res_pjsip.so + friends) isn't loaded at all.
        /// </summary>
        private static bool IsKnownTechnologyOutput(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return false;
            if (text.Contains("No such command", StringComparison.OrdinalIgnoreCase))
                return false;
            if (text.Contains("command not found", StringComparison.OrdinalIgnoreCase))
                return false;
            return true;
        }

        /// <summary>
        /// The vendored Sufficit ActionDispatcher.SendActionAsync has no timeout of its own — it
        /// completes only when a matching response arrives or the passed CancellationToken fires.
        /// Every AMI action in this class MUST go through here (never call
        /// _manager.SendActionAsync directly) so a wedged channel or a dropped AMI socket read
        /// fails after <paramref name="timeoutMs"/> instead of hanging the caller (e.g. an HTTP
        /// request thread in mapget/mappost) forever.
        /// </summary>
        private async Task<ManagerResponseEvent?> SendActionAsync(ManagerAction action, int timeoutMs, CancellationToken ct)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeoutMs);
            try
            {
                return await _manager.SendActionAsync(action, timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"AMI action {action.GetType().Name} timed out after {timeoutMs}ms");
            }
        }

        public async Task<(bool Success, string? ErrorMessage)> MuteAsync(
            string channel,
            CancellationToken ct = default)
        {
            if (!IsConnected) return (false, "Manager not connected");
            if (string.IsNullOrWhiteSpace(channel)) return (false, "Channel required");

            // PeerStatus always mutes both directions.
            return await MuteBothAsync(channel, state: "on", ct).ConfigureAwait(false);
        }

        public async Task<(bool Success, string? ErrorMessage)> UnmuteAsync(
            string channel,
            CancellationToken ct = default)
        {
            if (!IsConnected) return (false, "Manager not connected");
            if (string.IsNullOrWhiteSpace(channel)) return (false, "Channel required");

            return await MuteBothAsync(channel, state: "off", ct).ConfigureAwait(false);
        }

        private async Task<(bool Success, string? ErrorMessage)> MuteBothAsync(string channel, string state, CancellationToken ct)
        {
            try
            {
                var errOut = await SendMuteAsync(channel, "out", state, ct).ConfigureAwait(false);
                var errIn = await SendMuteAsync(channel, "in", state, ct).ConfigureAwait(false);

                if (errOut != null && errIn != null)
                {
                    // Surface the canonical "No such channel" sentinel (not the verbose
                    // composite) when BOTH directions failed for that reason, so callers doing
                    // an exact-match stale-channel retry (e.g. mappost.cs's SetMuteStateAsync)
                    // can actually detect it instead of always seeing a wrapped, non-matching string.
                    if (IsNoSuchChannelMessage(errOut, channel) && IsNoSuchChannelMessage(errIn, channel))
                        return (false, "No such channel");

                    return (false, $"MuteAudio failed for both directions: out={errOut}; in={errIn}");
                }

                return (true, null);
            }
            catch (Exception ex)
            {
                if (IsNoSuchChannelException(ex, channel))
                    return (false, "No such channel");

                return (false, ex.Message);
            }
        }

        private async Task<string?> SendMuteAsync(string channel, string direction, string state, CancellationToken ct)
        {
            try
            {
                var action = new MuteAudioAction
                {
                    Channel = channel,
                    Direction = direction,
                    State = state
                };
                var resp = await SendActionAsync(action, 8000, ct).ConfigureAwait(false);
                if (IsError(resp, out var msg))
                {
                    Log.Warning("[AMI] MuteAudio({Dir},{State}) failed for {Channel}: {Error}", direction, state, channel, msg);
                    return IsNoSuchChannelMessage(msg, channel) ? "No such channel" : (msg ?? "error");
                }
                return null;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[AMI] MuteAudio({Dir},{State}) exception for {Channel}", direction, state, channel);
                return IsNoSuchChannelException(ex, channel) ? "No such channel" : ex.Message;
            }
        }

        public async Task<(bool Success, string? ErrorMessage)> HoldAsync(
            string externalChannel,
            string? agentChannel = null,
            CancellationToken ct = default)
        {
            if (!IsConnected) return (false, "Manager not connected");

            externalChannel = (externalChannel ?? "").Trim();
            agentChannel = agentChannel?.Trim();

            if (string.IsNullOrWhiteSpace(externalChannel))
                return (false, "External channel required");
            if (string.IsNullOrWhiteSpace(agentChannel))
                return (false, "Agent channel required (to keep agent connected)");

            try
            {
                Log.Information("[AMI] Hold: tagging Agent={Agent}, External={External}", agentChannel, externalChannel);

                await SetVarAsync(agentChannel, "IS_AGENT", "1", ct).ConfigureAwait(false);
                await SetVarAsync(externalChannel, "IS_AGENT", "0", ct).ConfigureAwait(false);

                Log.Information("[AMI] Hold: atomic redirect both channels to moh-dispatch");

                var redirect = new RedirectAction(
                    externalChannel, "moh-dispatch", "s", "1",
                    agentChannel, "moh-dispatch", "s", "1");

                var resp = await SendActionAsync(redirect, 8000, ct).ConfigureAwait(false);
                if (IsError(resp, out var msg))
                {
                    Log.Error("[AMI] Hold redirect failed: {Error}", msg);
                    return (false, $"Redirect failed: {msg}");
                }

                Log.Information("[AMI] Hold: both channels redirected successfully");
                return (true, null);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "[AMI] Hold exception");
                return (false, ex.Message);
            }
        }

        public async Task<(bool Success, string? ErrorMessage)> UnholdAsync(
            string externalChannel,
            string? agentChannel = null,
            CancellationToken ct = default)
        {
            if (!IsConnected) return (false, "Manager not connected");

            if (string.IsNullOrWhiteSpace(agentChannel))
            {
                try
                {
                    var getVar = new GetVarAction(externalChannel, "CHANNEL_HOLD_AGENT");
                    var resp = await SendActionAsync(getVar, 8000, ct).ConfigureAwait(false);
                    if (resp is GetVarResponse gvr)
                        agentChannel = gvr.Value;
                    else if (resp is ManagerResponseEvent mre)
                        agentChannel = mre.Attributes != null && mre.Attributes.TryGetValue("value", out var v) ? v : mre.Message;
                }
                catch (Exception ex)
                {
                    Log.Debug(ex, "[AMI] Unhold GetVar CHANNEL_HOLD_AGENT failed");
                }
            }

            if (string.IsNullOrWhiteSpace(agentChannel))
                return (false, "Agent channel lost - cannot unhold/bridge");

            Log.Information("[AMI] Unhold: bridging Caller={Caller} + Agent={Agent}", externalChannel, agentChannel);

            try
            {
                var bridge = new BridgeAction(externalChannel, agentChannel, tone: true);
                var resp = await SendActionAsync(bridge, 8000, ct).ConfigureAwait(false);
                if (IsError(resp, out var msg))
                    return (false, "Bridge failed: " + msg);

                return (true, null);
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        public async Task<(bool Success, string? ErrorMessage)> RedirectAsync(
            string channel,
            string context,
            string exten,
            string priority,
            CancellationToken ct = default)
        {
            if (!IsConnected) return (false, "Manager not connected");
            if (string.IsNullOrWhiteSpace(channel)) return (false, "Channel required");
            try
            {
                var redirect = new RedirectAction(channel.Trim(), context, exten, priority);
                var resp = await SendActionAsync(redirect, 8000, ct).ConfigureAwait(false);
                if (IsError(resp, out var msg))
                    return (false, msg);
                return (true, null);
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        /// <summary>
        /// Parked/host party lost Dial() T/t when Redirected out of the original
        /// Dial. Restore featuremap (** / *#) so they can still transfer after
        /// callcontrol Answer bridges them. Value must be uppercase "T": Asterisk
        /// rejects "Tt" for CHANNEL(dtmf_features) (see conference.ael).
        /// </summary>
        private async Task StampBridgePeerDtmfFeaturesAsync(string targetChannel, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(targetChannel))
                return;
            var (ok, err) = await SetVarAsync(targetChannel, "CHANNEL(dtmf_features)", "T", ct)
                .ConfigureAwait(false);
            if (!ok)
                Log.Warning("[AMI] Could not set dtmf_features=T on {Chan}: {Error}", targetChannel, err);
        }

        public async Task<(bool Success, string? ErrorMessage)> SetVarAsync(
            string channel,
            string variable,
            string value,
            CancellationToken ct = default)
        {
            if (!IsConnected) return (false, "Manager not connected");
            if (string.IsNullOrWhiteSpace(channel)) return (false, "Channel required");
            if (string.IsNullOrWhiteSpace(variable)) return (false, "Variable name required");

            try
            {
                var action = new SetVarAction(channel, variable, value ?? "");
                var resp = await SendActionAsync(action, 5000, ct).ConfigureAwait(false);
                if (IsError(resp, out var msg))
                {
                    Log.Error("[AMI] SetVar FAILED for {Variable} on {Channel}: {Error}", variable, channel, msg);
                    return (false, msg);
                }

                if (resp is ManagerResponseEvent mre)
                {
                    Log.Information("[AMI] SetVar response: Response={Response}, Message={Message}",
                        mre.Response, mre.Message);
                }

                return (true, null);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "[AMI] Exception setting {Variable} on {Channel}", variable, channel);
                return (false, ex.Message);
            }
        }

        public async Task<(bool Success, string? ErrorMessage)> HangupAsync(
            string channel,
            CancellationToken ct = default)
        {
            if (!IsConnected) return (false, "Manager not connected");
            if (string.IsNullOrWhiteSpace(channel)) return (false, "Channel required");

            try
            {
                var action = new HangupAction(channel.Trim());
                var resp = await SendActionAsync(action, 5000, ct).ConfigureAwait(false);
                if (IsError(resp, out var msg))
                {
                    // Same race as the catch path: peer already hung up / bridge destroyed.
                    if (IsNoSuchChannelMessage(msg, channel))
                    {
                        Log.Debug("[AMI] Hangup no-op, channel already gone: {Channel}", channel);
                        return (false, "No such channel");
                    }
                    Log.Warning("[AMI] Hangup failed for {Channel}: {Error}", channel, msg);
                    return (false, msg);
                }
                Log.Information("[AMI] Hangup sent for {Channel}", channel);
                return (true, null);
            }
            catch (Exception ex)
            {
                // Benign race: the channel already tore down naturally (e.g. the other party
                // hung up first) before our proactive hangup reached Asterisk.
                // Sufficit wraps AMI errors: outer Message is often "the manager response
                // indicates a failure" while InnerException carries "No such channel".
                if (IsNoSuchChannelException(ex, channel))
                {
                    Log.Debug("[AMI] Hangup no-op, channel already gone: {Channel}", channel);
                    return (false, "No such channel");
                }

                Log.Warning(ex, "[AMI] Hangup exception for {Channel}", channel);
                return (false, ex.Message);
            }
        }

        /// <summary>
        /// Walk exception chain for AMI "No such channel" (often nested under
        /// AsteriskManagerResponseFailedException / AsteriskManagerActionException).
        /// <paramref name="channel"/>, when given, guards against misclassifying an unrelated
        /// error as this operation's own benign already-gone race (see IsNoSuchChannelMessage).
        /// </summary>
        private static bool IsNoSuchChannelException(Exception? ex, string? channel = null)
        {
            for (var e = ex; e != null; e = e.InnerException)
            {
                if (IsNoSuchChannelMessage(e.Message, channel))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Asterisk's AMI error text for a missing channel is normally "No such channel: &lt;name&gt;".
        /// When <paramref name="channel"/> is supplied and the message does embed a channel
        /// identifier (contains '/'), require it to match — otherwise a message that happens to
        /// mention "No such channel" about a DIFFERENT channel (e.g. bubbled up from an unrelated
        /// nested exception) would be silently swallowed as this operation's own benign race
        /// instead of surfaced as the real error it is. A bare "No such channel" with no embedded
        /// identifier is still accepted, since it is the direct response to the single action we
        /// just sent for that channel.
        ///
        /// The match is NOT a plain exact-substring check against the full channel string: Asterisk
        /// sometimes reports the channel without its "-&lt;uniqueid&gt;" suffix (or with it
        /// truncated), so requiring the full string to appear caused genuine "already gone" races
        /// to be missed and fall into the caller's fail-closed path (e.g. AnswerIncomingAsync
        /// hanging up a customer channel that didn't need it). Falling back to the channel's base
        /// name (tech/peer, uniqueid stripped) keeps the same DIFFERENT-channel guard while
        /// tolerating that formatting difference.
        /// </summary>
        private static bool IsNoSuchChannelMessage(string? message, string? channel = null)
        {
            if (string.IsNullOrWhiteSpace(message))
                return false;
            if (!message.Contains("No such channel", StringComparison.OrdinalIgnoreCase)
                && !message.Contains("Channel does not exist", StringComparison.OrdinalIgnoreCase))
                return false;
            if (string.IsNullOrWhiteSpace(channel) || !message.Contains('/'))
                return true;
            if (message.Contains(channel, StringComparison.OrdinalIgnoreCase))
                return true;

            var baseName = ChannelBaseName(channel);
            return !string.Equals(baseName, channel, StringComparison.OrdinalIgnoreCase)
                && message.Contains(baseName, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Strip the "-&lt;uniqueid&gt;" suffix (and any trailing ";n" dialplan priority) from a
        /// channel name, e.g. "SIP/EVOLVE101-000000a1" -&gt; "SIP/EVOLVE101". Used only to loosen
        /// the "No such channel" match above — never for identity/lookup purposes, since two
        /// distinct channels on the same peer share the same base name.
        /// </summary>
        private static string ChannelBaseName(string channel)
        {
            var slash = channel.IndexOf('/');
            if (slash <= 0)
                return channel;

            var rest = channel[(slash + 1)..];
            var dash = rest.LastIndexOf('-');
            var basePart = dash > 0 ? rest[..dash] : rest;
            var semi = basePart.IndexOf(';');
            if (semi > 0)
                basePart = basePart[..semi];

            return channel[..(slash + 1)] + basePart;
        }

        public async Task<(bool Success, string? ErrorMessage, bool AutoAnswered)> AnswerIncomingAsync(
            string customerChannel,
            string ringingAgentChannel,
            string? callerId = null,
            string? apiCallId = null,
            string? consultDialerChannel = null,
            string? accountCode = null,
            CancellationToken ct = default)
        {
            if (!IsConnected) return (false, "Manager not connected", false);

            customerChannel = (customerChannel ?? "").Trim();
            ringingAgentChannel = (ringingAgentChannel ?? "").Trim();

            if (string.IsNullOrWhiteSpace(customerChannel))
                return (false, "Customer channel required", false);
            if (string.IsNullOrWhiteSpace(ringingAgentChannel))
                return (false, "Agent channel required", false);
            if (string.Equals(customerChannel, ringingAgentChannel, StringComparison.OrdinalIgnoreCase))
                return (false, "Customer and agent resolved to the same channel", false);

            if (!TryGetEndpointFromChannel(ringingAgentChannel, out var endpoint))
                return (false, $"Cannot derive SIP peer from agent channel {ringingAgentChannel}", false);

            var slash = endpoint.IndexOf('/');
            var peerName = slash >= 0 ? endpoint[(slash + 1)..] : endpoint;
            var peerInfo = await CheckPeerAsync(peerName, requiredAccountcode: null, ct).ConfigureAwait(false);
            var userAgent = peerInfo.UserAgent;
            var header = AutoAnswerHeaderForUserAgent(userAgent);
            if (string.IsNullOrWhiteSpace(header))
            {
                // Distinguish *why* no auto-answer header was sent — these look identical to the
                // Zoho caller (still HTTP 200 "success", ring left alone) but mean very different
                // things: an unsupported-but-known phone is expected/benign, while "technology
                // unknown" or "peer not found" points at an actual configuration/timing problem.
                var skipReason = string.Equals(peerInfo.StatusText, "technology unknown", StringComparison.OrdinalIgnoreCase)
                    ? "Asterisk channel technology not yet detected"
                    : !peerInfo.Success
                        ? $"peer check failed: {peerInfo.ErrorMessage ?? "unknown error"}"
                        : !peerInfo.Found
                            ? "peer not found"
                            : !peerInfo.Online
                                ? $"peer offline ({peerInfo.StatusText ?? "offline"})"
                                : string.IsNullOrWhiteSpace(userAgent)
                                    ? "peer reported no User-Agent"
                                    : $"unsupported phone vendor (User-Agent={userAgent})";

                Log.Information(
                    "[AMI] Answer skipped: peer {Peer} — {Reason}. Leaving existing ring.",
                    peerName, skipReason);
                return (true, skipReason, false);
            }

            // Fail-closed rollback for the parked customer: bounded by its own timeout so a
            // stalled (not fully disconnected) AMI connection can never hang this indefinitely —
            // the caller's ct may itself be cancelled/faulted at this point (e.g. ctx.RequestAborted
            // from an aborted HTTP request), so this always uses its own short-lived token.
            async Task<(bool Success, string? ErrorMessage)> RollbackHangupCustomerAsync()
            {
                using var rollbackCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try
                {
                    var (rollbackOk, rollbackErr) = await HangupAsync(customerChannel, rollbackCts.Token).ConfigureAwait(false);
                    if (!rollbackOk && !string.Equals(rollbackErr, "No such channel", StringComparison.OrdinalIgnoreCase))
                        Log.Warning("[AMI] Answer rollback: failed to hang up parked customer {Customer}: {Error}", customerChannel, rollbackErr);
                    else
                        Log.Information("[AMI] Answer rollback: hung up parked customer {Customer}", customerChannel);
                    return (rollbackOk, rollbackErr);
                }
                catch (OperationCanceledException)
                {
                    Log.Warning("[AMI] Answer rollback: hangup of parked customer {Customer} timed out after 5s", customerChannel);
                    return (false, "Rollback hangup timed out");
                }
            }

            try
            {
                // Attended-transfer consult: 101 is Dial(102)@ivr-* (fail → do-VM).
                // AMI Hangup of that Dialer lets Dial() return and VoiceMail run.
                // Redirect the Dialer to zoho-abort first, hang the ringing INVITE,
                // park the customer, then page SIP/peer with Call-Info and no VM.
                consultDialerChannel = (consultDialerChannel ?? "").Trim();
                var consultDialers = CollectConsultDialers(
                    customerChannel, ringingAgentChannel, consultDialerChannel);
                var isConsult = consultDialers.Count > 0;

                if (isConsult)
                {
                    if (IsNwayInviteCall(apiCallId))
                    {
                        Log.Information(
                            "[AMI] Answer: n-way invite {Id} — not aborting host Dialers [{Dialers}]",
                            apiCallId, string.Join(", ", consultDialers));
                        return (true, "n-way invite: leave existing ring", false);
                    }

                    // Phone-warm: Agent1 is still on this LinkedId, Dial()ing Agent2 from
                    // the handset. The old consult-answer path aborts every dialer here,
                    // and that set includes Agent1's own SIP channel — dropping them and
                    // sending Agent1 ended at Agent2's Zoho Answer. Agent1 must stay until
                    // they hang up to complete.
                    //
                    // Agent2 clicked Answer. Asterisk cannot 200 OK the phone's existing
                    // INVITE. Redirect only the dialplan half (Local/;2, the channel
                    // running Dial) into zoho-page so the same peer is re-invited with
                    // Call-Info answer-after=0. Local/;1 stays bridged to Agent1, and
                    // the customer stays on hold.
                    if (IsPhoneWarmConsultCall(apiCallId))
                    {
                        var dialplanHalf = FindPhoneWarmDialplanHalf(consultDialers, peerName);
                        if (string.IsNullOrWhiteSpace(dialplanHalf))
                        {
                            Log.Information(
                                "[AMI] Answer: phone-warm consult {Id} — no Local;2 dialer, leave existing ring [{Dialers}]",
                                apiCallId, string.Join(", ", consultDialers));
                            return (true, "phone-warm consult: no dialplan half", false);
                        }

                        Log.Information(
                            "[AMI] Answer: phone-warm consult {Id} — re-dial {Peer} from {Dialer}, leave Agent1 [{Dialers}]",
                            apiCallId, peerName, dialplanHalf, string.Join(", ", consultDialers));

                        var (setOk, setErr) = await SetVarAsync(dialplanHalf, "ZOHO_PAGE_PEER", peerName, ct)
                            .ConfigureAwait(false);
                        if (!setOk)
                        {
                            Log.Warning(
                                "[AMI] Answer: phone-warm SetVar ZOHO_PAGE_PEER failed on {Dialer}: {Error}; leaving ring",
                                dialplanHalf, setErr);
                            return (true, "phone-warm consult: could not set page peer", false);
                        }

                        await SetVarAsync(dialplanHalf, "__ZOHO_PAGE_PEER", peerName, ct).ConfigureAwait(false);
                        // zoho-page dials this peer once more if the first auto-answer
                        // bridge ends. Zoiper pages do not set this and still Hangup.
                        await SetVarAsync(dialplanHalf, "ZOHO_PAGE_RETRY", "1", ct).ConfigureAwait(false);
                        await SetVarAsync(dialplanHalf, "__ZOHO_PAGE_RETRY", "1", ct).ConfigureAwait(false);

                        var (redirOk, redirErr) = await RedirectAsync(dialplanHalf, "zoho-page", "s", "1", ct)
                            .ConfigureAwait(false);
                        if (!redirOk)
                        {
                            Log.Warning(
                                "[AMI] Answer: phone-warm redirect of {Dialer} to zoho-page failed: {Error}; leaving ring",
                                dialplanHalf, redirErr);
                            return (true, "phone-warm consult: redirect failed", false);
                        }

                        return (true, null, true);
                    }

                    if (string.IsNullOrWhiteSpace(peerName))
                        return (false, "Cannot derive SIP peer to page from " + ringingAgentChannel, false);

                    Log.Information(
                        "[AMI] Answer: consult — park {Customer}, cancel ring on {Agent}, page {Peer}, abort Dialers [{Dialers}]",
                        customerChannel, ringingAgentChannel, peerName, string.Join(", ", consultDialers));

                    var parkCustomer = new RedirectAction(customerChannel, "moh-dispatch", "s", "1");
                    var parkCustomerResp = await SendActionAsync(parkCustomer, 8000, ct).ConfigureAwait(false);
                    if (IsError(parkCustomerResp, out var parkCustomerErr))
                    {
                        Log.Error("[AMI] Answer: park customer failed: {Error}", parkCustomerErr);
                        return (false, $"Failed to park customer: {parkCustomerErr}", false);
                    }

                    // ringingAgentChannel is Asterisk's *outbound* leg toward 102's phone —
                    // Asterisk is the UAC here, so it cannot fabricate a genuine SIP answer on
                    // the phone's behalf (only the phone can send that 200 OK). Answering this
                    // leg locally just makes Asterisk's internal state pretend it's up while the
                    // physical phone keeps ringing untouched. The only real way to make the
                    // phone pick up without a manual button press is to cancel this ringing
                    // INVITE and place a fresh call carrying an auto-answer header (Call-Info:
                    // answer-after=0), which the phone's firmware itself acts on.
                    foreach (var dialer in consultDialers)
                        await AbortConsultDialerAsync(dialer, ct).ConfigureAwait(false);

                    await WaitPeerIdleAsync(endpoint, 800, ct).ConfigureAwait(false);

                    if (!string.IsNullOrWhiteSpace(apiCallId) && !string.IsNullOrWhiteSpace(peerName))
                        StampPendingAnswerPeer(apiCallId, peerName, customerChannel, ringingAgentChannel,
                            inheritLinkedId: false);

                    var (pageOk, pageErr, pageChan, pageUid) = await OriginatePageBridgeAsync(
                        peerName, customerChannel, callerId, header, ct).ConfigureAwait(false);
                    RememberNewAgentChannel(apiCallId, customerChannel, ringingAgentChannel, pageChan, pageUid,
                        inheritLinkedId: false);
                    if (!pageOk)
                    {
                        Log.Warning(
                            "[AMI] Answer: page originate did not complete ({Error}); leaving {Customer} on hold",
                            pageErr, customerChannel);
                    }

                    return (true, null, true);
                }

                // Ring-group / inbound pickup: detach the customer from Dial() so hanging
                // the ringing SPA does not complete inbound Dial() and drop the trunk.
                Log.Information(
                    "[AMI] Answer: parking customer {Customer} then auto-answer originate {Endpoint} (was {Agent})",
                    customerChannel, endpoint, ringingAgentChannel);

                var park = new RedirectAction(customerChannel, "moh-dispatch", "s", "1");
                var parkResp = await SendActionAsync(park, 8000, ct).ConfigureAwait(false);
                if (IsError(parkResp, out var parkErr))
                {
                    Log.Error("[AMI] Answer park redirect failed for {Customer}: {Error}", customerChannel, parkErr);
                    return (false, $"Failed to hold caller while answering: {parkErr}", false);
                }

                var (hangOk, hangErr) = await HangupAsync(ringingAgentChannel, ct).ConfigureAwait(false);
                if (!hangOk && !string.Equals(hangErr, "No such channel", StringComparison.OrdinalIgnoreCase))
                {
                    // A genuine hangup failure (not the benign already-gone race) leaves the
                    // ringing peer still ringing on its original INVITE — originating a second
                    // INVITE to the same peer now risks a busy/conflict rejection and a stale
                    // leg neither side can recover. Fail closed instead of proceeding.
                    Log.Error("[AMI] Answer: failed to hang up ringing agent {Agent}, aborting: {Error}", ringingAgentChannel, hangErr);
                    await RollbackHangupCustomerAsync().ConfigureAwait(false);
                    return (false, $"Failed to cancel ringing agent leg: {hangErr}", false);
                }

                // Softphones (Zoiper) often 486 the replacement INVITE if the cancelled
                // ringing dialog is still tearing down. 200ms was not enough.
                try { await Task.Delay(800, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }

                if (!string.IsNullOrWhiteSpace(apiCallId) && !string.IsNullOrWhiteSpace(peerName))
                    StampPendingAnswerPeer(apiCallId, peerName, customerChannel, ringingAgentChannel);

                Log.Information(
                    "[AMI] Answer: peer User-Agent={UserAgent} autoAnswerHeader={Header}",
                    userAgent ?? "(none)", header);

                var (ok, err, newAgentChannel, originateUid) = await OriginateAutoAnswerBridgeAsync(
                    endpoint, customerChannel, callerId, header, ct).ConfigureAwait(false);

                if (!ok)
                {
                    // Desk-phone auto-answer failed. Do not retry as a plain ring — that
                    // path is for softphones, which we no longer park/re-originate.
                    if (!string.IsNullOrWhiteSpace(apiCallId))
                        Program.Tracking.PendingAnswerPeer.TryRemove(apiCallId, out _);
                    await RollbackHangupCustomerAsync().ConfigureAwait(false);
                    return (false, err ?? "Originate to agent failed", false);
                }

                RememberNewAgentChannel(apiCallId, customerChannel, ringingAgentChannel, newAgentChannel, originateUid);

                Log.Information(
                    "[AMI] Answer: bridged {Endpoint} to customer {Customer} newAgent={NewAgent}",
                    endpoint, customerChannel, newAgentChannel ?? "(pending AMI)");
                return (true, null, true);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "[AMI] Answer exception for customer={Customer} agent={Agent}",
                    customerChannel, ringingAgentChannel);

                // Same fail-closed rollback as the originate-failure path above, including
                // cancellation (ctx.RequestAborted) — an aborted request must not leave the
                // customer silently parked forever.
                if (!string.IsNullOrWhiteSpace(apiCallId))
                    Program.Tracking.PendingAnswerPeer.TryRemove(apiCallId, out _);
                await RollbackHangupCustomerAsync().ConfigureAwait(false);

                return (false, ex.Message, false);
            }
        }

        public async Task<(bool Success, string? ErrorMessage, bool AutoAnswered)> AnswerNwayInviteAsync(
            string ringingAgentChannel,
            string hostChannel,
            string destExtension,
            string? callerId,
            string apiCallId,
            CancellationToken ct = default)
        {
            if (!IsConnected) return (false, "Manager not connected", false);

            ringingAgentChannel = (ringingAgentChannel ?? "").Trim();
            hostChannel = (hostChannel ?? "").Trim();
            destExtension = (destExtension ?? "").Trim();

            if (string.IsNullOrWhiteSpace(ringingAgentChannel))
                return (false, "Ringing agent channel required", false);
            if (string.IsNullOrWhiteSpace(hostChannel))
                return (false, "Host channel required", false);
            if (string.IsNullOrWhiteSpace(destExtension))
                return (false, "Destination extension required", false);

            if (!TryGetEndpointFromChannel(ringingAgentChannel, out var endpoint))
                return (false, $"Cannot derive SIP peer from agent channel {ringingAgentChannel}", false);

            var slash = endpoint.IndexOf('/');
            var peerName = slash >= 0 ? endpoint[(slash + 1)..] : endpoint;
            var peerInfo = await CheckPeerAsync(peerName, requiredAccountcode: null, ct).ConfigureAwait(false);
            var userAgent = peerInfo.UserAgent;
            var header = AutoAnswerHeaderForUserAgent(userAgent);
            if (string.IsNullOrWhiteSpace(header))
            {
                // Same "leave the existing ring alone" behavior as AnswerIncomingAsync for
                // an unsupported phone — still HTTP success, just no auto-answer performed.
                var skipReason = !peerInfo.Success
                    ? $"peer check failed: {peerInfo.ErrorMessage ?? "unknown error"}"
                    : !peerInfo.Found
                        ? "peer not found"
                        : !peerInfo.Online
                            ? $"peer offline ({peerInfo.StatusText ?? "offline"})"
                            : string.IsNullOrWhiteSpace(userAgent)
                                ? "peer reported no User-Agent"
                                : $"unsupported phone vendor (User-Agent={userAgent})";

                Log.Information(
                    "[AMI] Nway Answer skipped: peer {Peer} — {Reason}. Leaving existing ring.",
                    peerName, skipReason);
                return (true, skipReason, false);
            }

            try
            {
                // The host (who pressed *0) and the customer stay exactly where they are —
                // only the invited extension's own ringing leg is cancelled. Unlike the
                // consult-answer path, conference.ael's nway-invite context has no voicemail
                // fallback (just Dial() then Hangup()), so a plain Hangup is enough here; no
                // zoho-abort redirect dance needed.
                var (hangOk, hangErr) = await HangupAsync(ringingAgentChannel, ct).ConfigureAwait(false);
                if (!hangOk && !string.Equals(hangErr, "No such channel", StringComparison.OrdinalIgnoreCase))
                {
                    Log.Error("[AMI] Nway Answer: failed to hang up ringing {Agent}, aborting: {Error}",
                        ringingAgentChannel, hangErr);
                    return (false, $"Failed to cancel ringing leg: {hangErr}", false);
                }

                // Softphones can 486 a fresh INVITE to the same peer if the cancelled dialog
                // is still tearing down — confirmed live: a MicroSIP peer 486'd the replacement
                // leg here (cause=17 User busy). Poll for the peer to actually go idle instead
                // of a blind sleep, same as the consult/page path above (WaitPeerIdleAsync).
                await WaitPeerIdleAsync(endpoint, 800, ct).ConfigureAwait(false);

                // Not inheriting LinkedId: the replacement originate gets its own fresh
                // LinkedId, same as the original nway-kickoff Originate does.
                StampPendingAnswerPeer(apiCallId, peerName, customerChannel: hostChannel,
                    cancelledAgentChannel: ringingAgentChannel, inheritLinkedId: false);

                // Originate straight to the SIP peer (same endpoint the two-party
                // OriginateAutoAnswerBridgeAsync uses) instead of nway-kickoff's own
                // Local/<dest>*<account>*<cid>@nway-invite indirection. Confirmed live:
                // going through that Local channel's Dial() did not reliably carry
                // SIPADDHEADER51 onto the real SIP leg (peer rang normally for 12s with
                // no auto-answer, on a phone that auto-answers fine via the direct
                // two-party path) — setting the header directly on the channel that
                // actually sends the INVITE is the mechanism already proven to work.
                // BridgeAdd(hostChannel) joins this leg into the host's existing bridge,
                // same as nway-kickoff's own Originate(...,app,BridgeAdd,${NWAY_HOST},...).
                var originate = new OriginateAction
                {
                    // Land in zoho-agent-bridge (conference.ael) instead of Application=
                    // BridgeAdd directly — see OriginateAutoAnswerBridgeAsync for why a
                    // dialplan-less leg breaks Hold's Redirect.
                    Channel = endpoint,
                    Context = "zoho-agent-bridge",
                    Exten = "s",
                    Priority = "1",
                    Timeout = 45000,
                    Async = true,
                    CallerId = string.IsNullOrWhiteSpace(callerId) ? null : callerId
                };

                originate.SetVariable("ZOHO_BRIDGE_MODE", "add");
                originate.SetVariable("ZOHO_BRIDGE_TARGET", hostChannel);

                await StampBridgePeerDtmfFeaturesAsync(hostChannel, ct).ConfigureAwait(false);

                // Same DYNAMIC_FEATURES gap as OriginateAutoAnswerBridgeAsync: this leg
                // never runs through the dialplan, so it needs "threeway" set directly
                // for the invited party to be able to press *0 for a further invite.
                originate.SetVariable("DYNAMIC_FEATURES", "threeway");
                originate.SetVariable("__DYNAMIC_FEATURES", "threeway");

                var escaped = header.Replace(";", "\\;", StringComparison.Ordinal);
                originate.SetVariable("SIPADDHEADER51", escaped);
                originate.SetVariable("__SIPADDHEADER51", escaped);
                if (header.StartsWith("Call-Info", StringComparison.OrdinalIgnoreCase))
                {
                    originate.SetVariable("SIPADDHEADER52", "Alert-Info: info=alert-autoanswer");
                    originate.SetVariable("__SIPADDHEADER52", "Alert-Info: info=alert-autoanswer");
                }

                Log.Information(
                    "[AMI] Nway Answer: replacing ring for {Ext} — originate {Endpoint} BridgeAdd host={Host} header={Header}",
                    destExtension, endpoint, hostChannel, header);

                var resp = await SendActionAsync(originate, 8000, ct).ConfigureAwait(false);
                if (IsError(resp, out var err))
                {
                    // Nothing to roll back to — the old ring is already cancelled and cannot
                    // be un-hung-up. Fails closed: caller ends up with no ring at all, logged
                    // loudly so it is visible rather than silently swallowed.
                    Program.Tracking.PendingAnswerPeer.TryRemove(apiCallId, out _);
                    Log.Error("[AMI] Nway Answer: originate failed for {Endpoint}: {Error}", endpoint, err);
                    return (false, err ?? "Originate to invited extension failed", false);
                }

                var newChan = TryGetResponseField(resp, "channel");
                RememberNewAgentChannel(apiCallId, hostChannel, ringingAgentChannel, newChan,
                    TryGetResponseField(resp, "uniqueid", "uniqueId", "uniqueID"), inheritLinkedId: false);

                Log.Information("[AMI] Nway Answer: originated replacement for {Ext} channel={Chan}",
                    destExtension, newChan ?? "(pending AMI)");
                return (true, null, true);
            }
            catch (Exception ex)
            {
                Program.Tracking.PendingAnswerPeer.TryRemove(apiCallId, out _);
                Log.Error(ex, "[AMI] Nway Answer exception for ext={Ext} host={Host}", destExtension, hostChannel);
                return (false, ex.Message, false);
            }
        }

        private static bool IsNwayInviteCall(string? apiCallId)
        {
            if (string.IsNullOrWhiteSpace(apiCallId))
                return false;
            foreach (var c in Program.Tracking.ConsultationCalls.Values)
            {
                if (c != null && c.IsNway
                    && string.Equals(c.ApiCallId, apiCallId, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static bool IsPhoneWarmConsultCall(string? apiCallId)
        {
            if (string.IsNullOrWhiteSpace(apiCallId))
                return false;
            foreach (var c in Program.Tracking.ConsultationCalls.Values)
            {
                if (c != null && c.PhoneWarmConsult && !c.IsNway
                    && c.Kind == AmiEventProcessor.TransferKind.Attended
                    && string.Equals(c.ApiCallId, apiCallId, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Dialplan half of a phone attended-transfer Dial(): Local/&lt;ext&gt;@ivr-*;2.
        /// ;1 is bridged to Agent1 and must not be redirected. Peer name is
        /// EVOLVE101; the Local extension is 101.
        /// </summary>
        private static string? FindPhoneWarmDialplanHalf(IReadOnlyList<string> dialers, string peerName)
        {
            var ext = peerName ?? "";
            if (!string.IsNullOrEmpty(LocalChannelPeerPrefix)
                && ext.StartsWith(LocalChannelPeerPrefix, StringComparison.OrdinalIgnoreCase)
                && ext.Length > LocalChannelPeerPrefix.Length)
                ext = ext[LocalChannelPeerPrefix.Length..];

            if (string.IsNullOrWhiteSpace(ext))
                return null;

            foreach (var ch in dialers)
            {
                if (string.IsNullOrWhiteSpace(ch)
                    || !ch.StartsWith("Local/", StringComparison.OrdinalIgnoreCase)
                    || !ch.EndsWith(";2", StringComparison.Ordinal))
                    continue;

                var localExt = Helpers.GetPeerFromChannel(ch);
                if (!string.IsNullOrWhiteSpace(localExt)
                    && localExt.Equals(ext, StringComparison.OrdinalIgnoreCase))
                    return ch;
            }

            return null;
        }

        /// <summary>
        /// Consult Dialers live on the ringing agent's LinkedId (new consult LinkedId).
        /// Do not include the original 101 still bridged to the customer (primary LinkedId) —
        /// aborting that before the customer is parked can tear down the trunk.
        /// </summary>
        private static List<string> CollectConsultDialers(
            string customerChannel,
            string ringingAgentChannel,
            string? hintedDialer)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void add(string? ch)
            {
                if (string.IsNullOrWhiteSpace(ch))
                    return;
                if (string.Equals(ch, customerChannel, StringComparison.OrdinalIgnoreCase))
                    return;
                if (string.Equals(ch, ringingAgentChannel, StringComparison.OrdinalIgnoreCase))
                    return;
                if (seen.Add(ch))
                    result.Add(ch);
            }

            var lids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (Program.Tracking.ChannelToLinkedId.TryGetValue(ringingAgentChannel, out var agentLid)
                && !string.IsNullOrWhiteSpace(agentLid))
                lids.Add(agentLid);

            if (!string.IsNullOrWhiteSpace(hintedDialer))
            {
                if (lids.Count == 0
                    || !Program.Tracking.ChannelToLinkedId.TryGetValue(hintedDialer, out var hintLid)
                    || string.IsNullOrWhiteSpace(hintLid)
                    || lids.Contains(hintLid))
                    add(hintedDialer);
            }

            if (lids.Count > 0)
            {
                foreach (var kv in Program.Tracking.ChannelToLinkedId)
                {
                    if (!lids.Contains(kv.Value))
                        continue;
                    var ch = kv.Key;
                    if (ch.StartsWith("SIP/EVOLVE", StringComparison.OrdinalIgnoreCase)
                        || ch.StartsWith("PJSIP/EVOLVE", StringComparison.OrdinalIgnoreCase)
                        || ch.StartsWith("Local/", StringComparison.OrdinalIgnoreCase))
                        add(ch);
                }
            }

            return result;
        }

        /// <summary>
        /// Redirect the consult Dial() caller off 102@ivr-* so Dial() cannot fall through
        /// to do-VM. AMI Hangup alone does not stop that fallthrough.
        /// </summary>
        private async Task AbortConsultDialerAsync(string channel, CancellationToken ct)
        {
            Log.Information(
                "[AMI] Answer: abort consult Dialer {Dialer} via zoho-abort (Redirect, not Hangup)",
                channel);

            try
            {
                var redirect = new RedirectAction(channel, "zoho-abort", "s", "1");
                var resp = await SendActionAsync(redirect, 8000, ct).ConfigureAwait(false);
                if (!IsError(resp, out var err))
                    return;

                // Stale dialer (e.g. a prior leg's channel still lingering in our own
                // linkedid-based tracking after it already tore down naturally) — nothing to
                // abort, and this must not fail the whole Answer over a no-op.
                if (IsNoSuchChannelMessage(err, channel))
                {
                    Log.Debug("[AMI] Answer: consult Dialer {Dialer} already gone, nothing to abort", channel);
                    return;
                }

                Log.Warning(
                    "[AMI] Answer: zoho-abort redirect failed for {Dialer}: {Error}; falling back to moh-dispatch + Hangup",
                    channel, err);
                var fallback = new RedirectAction(channel, "moh-dispatch", "s", "1");
                await SendActionAsync(fallback, 8000, ct).ConfigureAwait(false);
                await HangupAsync(channel, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (IsNoSuchChannelException(ex, channel))
                {
                    Log.Debug("[AMI] Answer: consult Dialer {Dialer} already gone, nothing to abort", channel);
                    return;
                }

                Log.Warning(ex, "[AMI] Answer: exception aborting consult Dialer {Dialer}", channel);
            }
        }

        /// <summary>
        /// Call-Info page of the SIP peer via zoho-page (Dial + Hangup, no voicemail).
        /// 2102@ivr-* jumps to 102@ivr-* which Gosub(do-VM) and would Bridge VM onto the customer.
        /// </summary>
        private async Task<(bool Success, string? ErrorMessage, string? NewChannel, string? UniqueId)> OriginatePageBridgeAsync(
            string peerName,
            string customerChannel,
            string? callerId,
            string? extraHeader,
            CancellationToken ct)
        {
            const string local = "Local/s@zoho-page";

            Log.Information(
                "[AMI] Answer: paging {Local} peer={Peer} (Call-Info, no voicemail) to Bridge {Customer}",
                local, peerName, customerChannel);

            var originate = new OriginateAction
            {
                // Land in zoho-agent-bridge (conference.ael) instead of Application=Bridge
                // directly — see OriginateAutoAnswerBridgeAsync for why a dialplan-less
                // leg breaks Hold's Redirect.
                Channel = local,
                Context = "zoho-agent-bridge",
                Exten = "s",
                Priority = "1",
                Timeout = 45000,
                Async = true,
                CallerId = string.IsNullOrWhiteSpace(callerId) ? null : callerId
            };

            originate.SetVariable("ZOHO_BRIDGE_MODE", "bridge");
            originate.SetVariable("ZOHO_BRIDGE_TARGET", customerChannel);

            await StampBridgePeerDtmfFeaturesAsync(customerChannel, ct).ConfigureAwait(false);

            originate.SetVariable("ZOHO_PAGE_PEER", peerName);
            originate.SetVariable("__ZOHO_PAGE_PEER", peerName);
            originate.SetVariable("EVOLVE_REQUESTED_ANSWER", "yes");
            originate.SetVariable("__EVOLVE_REQUESTED_ANSWER", "yes");
            // Same DYNAMIC_FEATURES gap as OriginateAutoAnswerBridgeAsync: this consult
            // page leg never runs through the dialplan, so *0 needs "threeway" set here.
            originate.SetVariable("DYNAMIC_FEATURES", "threeway");
            originate.SetVariable("__DYNAMIC_FEATURES", "threeway");
            originate.SetVariable("SIPADDHEADER", "Call-Info: <sip:127.0.0.1>;answer-after=0");
            originate.SetVariable("__SIPADDHEADER", "Call-Info: <sip:127.0.0.1>;answer-after=0");
            if (!string.IsNullOrWhiteSpace(extraHeader)
                && !extraHeader.Contains("Call-Info", StringComparison.OrdinalIgnoreCase))
            {
                originate.SetVariable("SIPADDHEADER52", extraHeader);
                originate.SetVariable("__SIPADDHEADER52", extraHeader);
            }

            var resp = await SendActionAsync(originate, 8000, ct).ConfigureAwait(false);
            if (IsError(resp, out var msg))
                return (false, msg, null, null);

            return (true, null, TryGetResponseField(resp, "channel"), TryGetResponseField(resp, "uniqueid", "uniqueId", "uniqueID"));
        }

        private async Task WaitPeerIdleAsync(string endpoint, int timeoutMs, CancellationToken ct)
        {
            var prefix = endpoint.Trim();
            if (!prefix.EndsWith('-'))
                prefix += "-";
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                var busy = Program.Tracking.ChannelToLinkedId.Keys.Any(ch =>
                    ch.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
                if (!busy)
                    return;
                try { await Task.Delay(200, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }

            Log.Warning("[AMI] Answer: peer {Endpoint} still has channels after {Ms}ms, paging anyway",
                endpoint, timeoutMs);
        }

        private async Task<(bool Success, string? ErrorMessage, string? NewChannel, string? UniqueId)> OriginateAutoAnswerBridgeAsync(
            string endpoint,
            string customerChannel,
            string? callerId,
            string? header,
            CancellationToken ct)
        {
            var originate = new OriginateAction
            {
                Channel = endpoint,
                // Land in a real dialplan context instead of Application=Bridge directly.
                // A channel Originated straight into an Application has no dialplan
                // location, so AMI Redirect (used by Hold) cannot relocate it to
                // moh-dispatch later — Asterisk just hangs it up instead. See
                // conference.ael's zoho-agent-bridge context. Confirmed live 2026-08-16:
                // clicking Hold on such a leg sent a real SIP BYE and dropped the call.
                Context = "zoho-agent-bridge",
                Exten = "s",
                Priority = "1",
                Timeout = 15000,
                Async = false,
                CallerId = string.IsNullOrWhiteSpace(callerId) ? null : callerId
            };

            originate.SetVariable("ZOHO_BRIDGE_MODE", "bridge");
            originate.SetVariable("ZOHO_BRIDGE_TARGET", customerChannel);

            await StampBridgePeerDtmfFeaturesAsync(customerChannel, ct).ConfigureAwait(false);

            // The *0 three-way feature (features.conf [applicationmap] "threeway",
            // ActivateOn=self) only fires when DYNAMIC_FEATURES contains it on the
            // channel pressing the digits — set it here so *0 works the same way after
            // a callcontrol Answer as it does after a physical pickup.
            originate.SetVariable("DYNAMIC_FEATURES", "threeway");
            originate.SetVariable("__DYNAMIC_FEATURES", "threeway");

            if (!string.IsNullOrWhiteSpace(header))
            {
                // chan_sip injects SIPADDHEADER51+ onto the INVITE. Escape ';' so AMI
                // (and any dialplan strsep) does not split Call-Info's answer-after=0
                // into a second variable and drop the auto-answer parameter.
                var escaped = header.Replace(";", "\\;", StringComparison.Ordinal);
                originate.SetVariable("SIPADDHEADER51", escaped);
                originate.SetVariable("__SIPADDHEADER51", escaped);

                // Zoiper 5 also honors Alert-Info on some builds; send both.
                if (header.StartsWith("Call-Info", StringComparison.OrdinalIgnoreCase))
                {
                    originate.SetVariable("SIPADDHEADER52", "Alert-Info: info=alert-autoanswer");
                    originate.SetVariable("__SIPADDHEADER52", "Alert-Info: info=alert-autoanswer");
                }

                Log.Debug("[AMI] Answer originate SIP headers for {Endpoint}: {Header}", endpoint, header);
            }

            if (Program.Tracking.ChannelToLinkedId.TryGetValue(customerChannel, out var linkedId)
                && !string.IsNullOrWhiteSpace(linkedId))
            {
                originate.SetVariable("LINKEDID", linkedId);
                originate.SetVariable("__LINKEDID", linkedId);
            }

            // Bound above originate.Timeout (15000ms, Asterisk's own dial timeout) so Asterisk's
            // own timeout response has a chance to arrive first under normal conditions; this is
            // strictly a backstop for a dropped AMI socket read, which the dial timeout above
            // does not cover.
            var resp = await SendActionAsync(originate, 20000, ct).ConfigureAwait(false);
            if (IsError(resp, out var msg))
                return (false, msg, null, null);

            return (true, null, TryGetResponseField(resp, "channel"), TryGetResponseField(resp, "uniqueid", "uniqueId", "uniqueID"));
        }

        private static string? TryGetResponseField(ManagerResponseEvent? resp, params string[] names)
        {
            if (resp == null || names == null || names.Length == 0) return null;

            if (resp.Attributes != null)
            {
                foreach (var kv in resp.Attributes)
                {
                    foreach (var name in names)
                    {
                        if (kv.Key.Equals(name, StringComparison.OrdinalIgnoreCase)
                            && !string.IsNullOrWhiteSpace(kv.Value))
                            return kv.Value.Trim();
                    }
                }
            }

            foreach (var name in names)
            {
                var prop = resp.GetType().GetProperty(name,
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.IgnoreCase);
                var raw = prop?.GetValue(resp) as string;
                if (!string.IsNullOrWhiteSpace(raw))
                    return raw.Trim();
            }

            return null;
        }

        /// <summary>
        /// Point ActiveAgent at the new originate channel so mute/hold/hangup do not use the
        /// hung-up ringing name. If AMI did not give us the new name, drop the stale mapping
        /// rather than leave a dead channel in the maps.
        /// </summary>
        private static void StampPendingAnswerPeer(
            string apiCallId,
            string peer,
            string? customerChannel,
            string? cancelledAgentChannel,
            string? originateUniqueId = null,
            bool inheritLinkedId = true)
        {
            string? lid = null;
            // Consult page creates a new LinkedId. Binding the customer's (old) LinkedId
            // makes TryBindPendingAnswer skip the new SIP/102 channel.
            if (inheritLinkedId)
            {
                if (!string.IsNullOrWhiteSpace(customerChannel)
                    && Program.Tracking.ChannelToLinkedId.TryGetValue(customerChannel, out var fromCust)
                    && !string.IsNullOrWhiteSpace(fromCust))
                    lid = fromCust;
                else if (!string.IsNullOrWhiteSpace(cancelledAgentChannel)
                    && Program.Tracking.ChannelToLinkedId.TryGetValue(cancelledAgentChannel, out var fromAgt)
                    && !string.IsNullOrWhiteSpace(fromAgt))
                    lid = fromAgt;
            }

            Program.Tracking.PendingAnswerPeer[apiCallId] = new PendingAnswerBind
            {
                Peer = peer,
                CustomerChannel = customerChannel,
                CancelledAgentChannel = cancelledAgentChannel,
                LinkedId = lid,
                OriginateUniqueId = originateUniqueId,
                StartedUtc = DateTime.UtcNow
            };
        }

        private static void RememberNewAgentChannel(
            string? apiCallId,
            string customerChannel,
            string oldAgentChannel,
            string? newAgentChannel,
            string? originateUniqueId = null,
            bool inheritLinkedId = true)
        {
            if (string.IsNullOrWhiteSpace(apiCallId))
                return;

            // Trust only the originate response (or a later AMI map of that exact
            // channel). Do not pick another SIP/ peer still mapped for this call —
            // those are dying ring-group siblings.
            var found = UserEventMapper.Scalar(newAgentChannel);

            if (string.IsNullOrWhiteSpace(found))
            {
                Program.ActiveAgentChannelByRecordedId.TryRemove(apiCallId, out _);
                if (TryGetEndpointFromChannel(oldAgentChannel, out var ep))
                {
                    var slash = ep.IndexOf('/');
                    var peer = slash >= 0 ? ep[(slash + 1)..] : ep;
                    if (!string.IsNullOrWhiteSpace(peer))
                        StampPendingAnswerPeer(apiCallId, peer, customerChannel, oldAgentChannel, originateUniqueId,
                            inheritLinkedId: inheritLinkedId);
                }
                Log.Debug("[AMI] Answer: cleared stale agent map for {Id} (new channel not yet known)", apiCallId);
                return;
            }

            Program.Tracking.PendingAnswerPeer.TryRemove(apiCallId, out _);

            // Recorded so the Hangup handler's AnswerInProgress suppression (which otherwise
            // treats any non-customer hangup during Answer as an ignorable cancelled ringing
            // leg) can recognize a genuine hangup of THIS new agent channel instead of
            // swallowing it. Must be set here, as soon as the channel's identity is known —
            // not deferred to Program.ActiveAgentChannelByRecordedId, which the Hangup handler
            // cannot safely reuse for this (it also transiently holds the OLD ringing channel).
            Program.Tracking.AnswerNewAgentChannel[apiCallId] = found;

            Program.ActiveAgentChannelByRecordedId[apiCallId] = found;
            Program.PbxKeyToApiCallId[$"chan:{found}"] = apiCallId;
            Program.PbxKeyToApiCallId[found] = apiCallId;
            Program.Tracking.ChannelToApiCallId[found] = apiCallId;
            if (Program.Tracking.ChannelToLinkedId.TryGetValue(customerChannel, out var lid)
                || Program.Tracking.ChannelToLinkedId.TryGetValue(oldAgentChannel, out lid))
            {
                Program.Tracking.ChannelToLinkedId[found] = lid;
            }
            var bag = Program.ApiCallIdToPbxKeys.GetOrAdd(apiCallId, _ => new System.Collections.Concurrent.ConcurrentBag<string>());
            bag.Add($"chan:{found}");
            bag.Add(found);
            Log.Information("[AMI] Answer: ActiveAgent for {Id} is now {Channel}", apiCallId, found);
        }

        private static string? ExtractUserAgent(string? cli)
        {
            if (string.IsNullOrWhiteSpace(cli))
                return null;

            foreach (var raw in cli.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var line = raw.Trim();
                if (line.StartsWith("Useragent", StringComparison.OrdinalIgnoreCase)
                    || line.StartsWith("User-Agent", StringComparison.OrdinalIgnoreCase)
                    || line.StartsWith("User Agent", StringComparison.OrdinalIgnoreCase))
                {
                    var idx = line.IndexOf(':');
                    var value = idx >= 0 ? line[(idx + 1)..].Trim() : "";
                    return string.IsNullOrWhiteSpace(value) ? null : value;
                }
            }

            return null;
        }

        /// <summary>
        /// Vendor-specific INVITE header that makes the phone auto-answer (page/intercom).
        /// Unknown / missing User-Agent → no header (normal ring).
        /// </summary>
        internal static string? AutoAnswerHeaderForUserAgent(string? userAgent)
        {
            if (string.IsNullOrWhiteSpace(userAgent))
                return null;

            var ua = userAgent.Trim();

            if (ua.Contains("yealink", StringComparison.OrdinalIgnoreCase))
                return "Alert-Info: info=alert-autoanswer";

            if (ua.Contains("polycom", StringComparison.OrdinalIgnoreCase)
                || Regex.IsMatch(ua, @"\bpoly\b", RegexOptions.IgnoreCase))
                return "Alert-Info: info=Auto Answer";

            // No CUCM here — any Cisco/Linksys/SPA User-Agent is SPA or 8800 MPP. These
            // honor the same Call-Info convention as Polycom/Zoiper (Cisco SPA500 series
            // Administration Guide, "Auto Answer Page"), not an "Alert-Info: Ring Answer"
            // header — that value isn't a recognized SIP auto-answer convention on any
            // vendor's firmware and left an SPA504G just ringing normally until Originate
            // timed out. Also requires "Auto Answer Page: yes" set on the phone's own
            // extension config page for it to honor this header at all.
            if (ua.Contains("cisco", StringComparison.OrdinalIgnoreCase)
                || ua.Contains("linksys", StringComparison.OrdinalIgnoreCase)
                || ua.Contains("SPA", StringComparison.OrdinalIgnoreCase))
                return "Call-Info: ;answer-after=0";

            // MicroSIP (docs: microsip.org/help#autoAnswer) natively recognizes
            // "Call-Info: answer-after=0" — same convention as above. Also requires its
            // own Account → Auto Answer setting enabled (with optional Delay / Caller
            // Number filter) to honor the header.
            if (ua.Contains("microsip", StringComparison.OrdinalIgnoreCase))
                return "Call-Info: ;answer-after=0";

            // Zoiper 5 REGISTER UA looks like "Z 5.6.10 v2.10.20.10". Requires
            // Settings → Calls → Accept server-side auto-answer. Official form is
            // Call-Info:<sip:>;answer-after=0 — use a real URI so parsers keep the
            // answer-after parameter (empty <sip:> is dropped by some stacks).
            if (ua.Contains("zoiper", StringComparison.OrdinalIgnoreCase)
                || Regex.IsMatch(ua, @"^Z\s+\d", RegexOptions.IgnoreCase))
                return "Call-Info:;answer-after=0";

            // Linphone (desktop/mobile) honors the same Call-Info convention as
            // MicroSIP/Cisco. Requires the client's own auto-answer setting enabled
            // (Settings → Call → Auto answer on Desktop; not exposed on all builds).
            if (ua.Contains("linphone", StringComparison.OrdinalIgnoreCase))
                return "Call-Info: ;answer-after=0";

            // Grandstream (GXP/GRP series) auto-answer/paging uses the same
            // Call-Info convention (Grandstream admin guide, "Auto Answer"). Also
            // requires "Auto Answer" enabled on the phone's account settings.
            if (ua.Contains("grandstream", StringComparison.OrdinalIgnoreCase))
                return "Call-Info: ;answer-after=0";

            return null;
        }

        /// <summary>
        /// SIP/EVOLVE101-000000a1 → SIP/EVOLVE101. Local/101@ctx-...;1 → SIP/EVOLVE101.
        /// </summary>
        internal static bool TryGetEndpointFromChannel(string channel, out string endpoint)
        {
            endpoint = "";
            if (string.IsNullOrWhiteSpace(channel))
                return false;

            var slash = channel.IndexOf('/');
            if (slash <= 0)
                return false;

            var tech = channel[..slash];
            var rest = channel[(slash + 1)..];

            if (tech.Equals("Local", StringComparison.OrdinalIgnoreCase))
            {
                var ext = Helpers.GetPeerFromChannel(channel);
                if (string.IsNullOrWhiteSpace(ext))
                    return false;
                endpoint = $"SIP/{LocalChannelPeerPrefix}{ext}";
                return true;
            }

            var dash = rest.IndexOf('-');
            var peer = dash > 0 ? rest[..dash] : rest;
            var semi = peer.IndexOf(';');
            if (semi > 0)
                peer = peer[..semi];
            if (string.IsNullOrWhiteSpace(peer))
                return false;

            endpoint = $"{tech}/{peer}";
            return true;
        }

        internal static bool ChannelLooksLikeIpTrunk(string? channel)
        {
            if (string.IsNullOrWhiteSpace(channel))
                return false;
            if (channel.Contains("bulkvs", StringComparison.OrdinalIgnoreCase)
                || channel.Contains("anveo", StringComparison.OrdinalIgnoreCase))
                return true;
            return System.Text.RegularExpressions.Regex.IsMatch(
                channel, @"\b\d{1,3}(\.\d{1,3}){3}\b");
        }

        internal static bool ChannelLooksLikeEvolveAgent(string? channel)
        {
            if (string.IsNullOrWhiteSpace(channel)
                || channel.StartsWith("Local/", StringComparison.OrdinalIgnoreCase))
                return false;
            if (!TryGetEndpointFromChannel(channel, out var ep))
                return false;
            var slash = ep.IndexOf('/');
            var peerPart = slash >= 0 ? ep[(slash + 1)..] : ep;
            return peerPart.StartsWith(LocalChannelPeerPrefix, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Shared agent/customer channel resolution for hold/unhold (CallHoldService) and answer
        /// (mappost): check Active*ChannelByRecordedId first, then fall back to classifying the
        /// call's live channels by SIP/PJSIP prefix. <paramref name="knownChannels"/> lets answer
        /// pass its already-resolved channel list; hold/unhold pass null to look it up from
        /// Program.ApiCallIdToPbxKeys. <paramref name="toHint"/> (answer only) can override an
        /// already-resolved agent channel with one matching a hinted extension/endpoint.
        /// </summary>
        internal static bool TryResolveAgentAndCustomerChannels(
            string apiCallId,
            IReadOnlyList<string>? knownChannels,
            string? toHint,
            out string agentChannel,
            out string customerChannel,
            out string? error)
        {
            agentChannel = "";
            customerChannel = "";
            error = null;

            List<string> channels;
            if (knownChannels != null)
            {
                channels = knownChannels
                    .Select(UserEventMapper.Scalar)
                    .Where(c => !string.IsNullOrWhiteSpace(c))
                    .Select(c => c!.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            else
            {
                channels = new List<string>();
                if (Program.ApiCallIdToPbxKeys.TryGetValue(apiCallId, out var keys) && keys != null)
                {
                    channels = keys
                        .Where(k => k.StartsWith("chan:", StringComparison.OrdinalIgnoreCase))
                        .Select(k => k.Substring(5))
                        .Where(c => !string.IsNullOrWhiteSpace(c))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                }
            }

            void addChan(string? ch)
            {
                if (string.IsNullOrWhiteSpace(ch)
                    || channels.Contains(ch, StringComparer.OrdinalIgnoreCase))
                    return;
                channels.Add(ch);
            }

            foreach (var kv in Program.Tracking.ChannelToApiCallId)
            {
                if (string.Equals(kv.Value, apiCallId, StringComparison.OrdinalIgnoreCase))
                    addChan(kv.Key);
            }

            foreach (var c in Program.Tracking.ConsultationCalls.Values
                         .Concat(Program.Tracking.PrimaryCalls.Values))
            {
                if (c == null
                    || !string.Equals(c.ApiCallId, apiCallId, StringComparison.OrdinalIgnoreCase))
                    continue;
                foreach (var kv in Program.Tracking.ChannelToLinkedId)
                {
                    if (string.Equals(kv.Value, c.LinkedId, StringComparison.OrdinalIgnoreCase))
                        addChan(kv.Key);
                }
                foreach (var leg in c.Legs.Values)
                    addChan(leg.Channel);
            }

            Program.ActiveAgentChannelByRecordedId.TryGetValue(apiCallId, out var agent);
            Program.ActiveExternalChannelByRecordedId.TryGetValue(apiCallId, out var external);
            agent = UserEventMapper.Scalar(agent) ?? "";
            external = UserEventMapper.Scalar(external) ?? "";

            if (knownChannels != null)
            {
                if (!string.IsNullOrWhiteSpace(agent)
                    && !channels.Contains(agent, StringComparer.OrdinalIgnoreCase)
                    && !ChannelLooksLikeEvolveAgent(agent))
                {
                    Log.Debug("[CallControl] Ignoring stale mapped agent channel {Channel} for {Id}",
                        agent, apiCallId);
                    agent = "";
                }

                if (!string.IsNullOrWhiteSpace(external)
                    && !channels.Contains(external, StringComparer.OrdinalIgnoreCase)
                    && !ChannelLooksLikeIpTrunk(external))
                {
                    Log.Debug("[CallControl] Ignoring stale mapped external channel {Channel} for {Id}",
                        external, apiCallId);
                    external = "";
                }
                addChan(external);
                addChan(agent);
            }

            // A bare EndsWith would let a short numeric hint match the tail of an unrelated,
            // longer peer number (e.g. hint "34" matching peer "...1234") — require the digit
            // run to actually start there, i.e. the character just before the match is not
            // itself a digit.
            static bool EndsWithExtensionBoundary(string peerPart, string suffix)
            {
                if (!peerPart.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    return false;
                var boundary = peerPart.Length - suffix.Length;
                return boundary == 0 || !char.IsDigit(peerPart[boundary - 1]);
            }

            var hint = (toHint ?? "").Trim();
            if (!string.IsNullOrWhiteSpace(hint))
            {
                bool MatchesHint(string c)
                {
                    if (!TryGetEndpointFromChannel(c, out var ep) || ChannelLooksLikeIpTrunk(c))
                        return false;
                    var slash = ep.IndexOf('/');
                    var peerPart = slash >= 0 ? ep[(slash + 1)..] : ep;
                    return string.Equals(peerPart, hint, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(peerPart, LocalChannelPeerPrefix + hint, StringComparison.OrdinalIgnoreCase)
                        || EndsWithExtensionBoundary(peerPart, hint);
                }

                var hinted = channels.FirstOrDefault(MatchesHint);
                if (string.IsNullOrWhiteSpace(hinted))
                {
                    foreach (var kv in Program.Tracking.ChannelToLinkedId)
                    {
                        if (MatchesHint(kv.Key))
                        {
                            hinted = kv.Key;
                            addChan(kv.Key);
                            break;
                        }
                    }
                }
                if (!string.IsNullOrWhiteSpace(hinted))
                    agent = hinted;
            }

            if (!string.IsNullOrWhiteSpace(agent) && ChannelLooksLikeIpTrunk(agent))
                agent = "";

            if (string.IsNullOrWhiteSpace(agent))
            {
                agent = channels.FirstOrDefault(c =>
                    !c.StartsWith("Local/", StringComparison.OrdinalIgnoreCase)
                    && ChannelLooksLikeEvolveAgent(c)) ?? "";
            }

            // True during a consultation/transfer where a second live agent leg can be present
            // alongside the resolved agent channel — that leg must never be picked up as the
            // "customer" by the looser fallbacks below, or hold/answer would park/bridge a
            // colleague's phone while the real customer is left stranded.
            bool LooksLikeAgentChannel(string c)
            {
                if (!TryGetEndpointFromChannel(c, out var ep)) return false;
                var slash = ep.IndexOf('/');
                var peerPart = slash >= 0 ? ep[(slash + 1)..] : ep;
                return peerPart.StartsWith(LocalChannelPeerPrefix, StringComparison.OrdinalIgnoreCase);
            }

            if (string.IsNullOrWhiteSpace(external))
            {
                // Prefer an explicit trunk marker first — unambiguous regardless of naming.
                external = channels.FirstOrDefault(c =>
                    !string.Equals(c, agent, StringComparison.OrdinalIgnoreCase)
                    && (c.Contains("bulkvs", StringComparison.OrdinalIgnoreCase)
                        || c.Contains("anveo", StringComparison.OrdinalIgnoreCase))) ?? "";

                if (string.IsNullOrWhiteSpace(external))
                {
                    // No trunk marker: fall back to a generic SIP/PJSIP channel, but never one
                    // that looks like another agent's own peer.
                    external = channels.FirstOrDefault(c =>
                        !string.Equals(c, agent, StringComparison.OrdinalIgnoreCase)
                        && !LooksLikeAgentChannel(c)
                        && (c.StartsWith("SIP/", StringComparison.OrdinalIgnoreCase)
                            || c.StartsWith("PJSIP/", StringComparison.OrdinalIgnoreCase))) ?? "";
                }
            }

            // Last-resort fallback: any channel that isn't the agent — but never a Local/ dialplan
            // half (internal bridge legs, not the customer trunk leg) or another agent-looking
            // channel. Picking either here would make hold silently redirect the wrong leg while
            // reporting success, and unhold would then bridge the agent to dead air (or a
            // colleague) instead of the customer.
            if (string.IsNullOrWhiteSpace(external) && !string.IsNullOrWhiteSpace(agent))
            {
                external = channels.FirstOrDefault(c =>
                    !string.Equals(c, agent, StringComparison.OrdinalIgnoreCase)
                    && !c.StartsWith("Local/", StringComparison.OrdinalIgnoreCase)
                    && !LooksLikeAgentChannel(c)) ?? "";
            }

            // Reflect whatever was resolved even on a failure return below, so a caller with
            // its own fallback (e.g. mappost.cs's hangup handler) can use a channel this method
            // found via live-channel scanning instead of re-deriving it from the same
            // Active*ChannelByRecordedId maps checked at the very top of this method.
            agentChannel = agent;
            customerChannel = external;

            if (string.Equals(agent, external, StringComparison.OrdinalIgnoreCase)
                && ChannelLooksLikeIpTrunk(agent))
            {
                var other = channels.FirstOrDefault(c =>
                    !string.Equals(c, agent, StringComparison.OrdinalIgnoreCase)
                    && ChannelLooksLikeEvolveAgent(c));
                if (!string.IsNullOrWhiteSpace(other))
                {
                    external = agent;
                    agent = other;
                    agentChannel = agent;
                    customerChannel = external;
                }
            }

            if (string.Equals(agent, external, StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(agent)
                || string.IsNullOrWhiteSpace(external))
            {
                if (string.IsNullOrWhiteSpace(agent))
                    error = "No active agent channel";
                else if (string.IsNullOrWhiteSpace(external))
                    error = "No active external channel";
                else
                    error = "Agent and external channel resolved to the same channel";
                Log.Warning(
                    "[CallControl] Resolve failed for {Id}: {Error} agent={Agent} external={External} hint={Hint} channels=[{Channels}]",
                    apiCallId, error, agent, external, hint, string.Join(", ", channels));
                return false;
            }

            return true;
        }

        /// <summary>
        /// One CLI lookup for peer status + User-Agent, using whichever technology
        /// <see cref="DetectTechnologyAsync"/> identified for this box — no more blind
        /// try-chan_sip-then-try-pjsip trial and error. Callers (<see cref="CheckPeerAsync"/>)
        /// already refuse to run while <see cref="Technology"/> is unknown.
        /// </summary>
        private async Task<(string? Text, string? UserAgent)> QueryPeerCliAsync(string peer, CancellationToken ct)
        {
            if (_technology == "pjsip")
            {
                var detail = await RunCliAsync($"pjsip show endpoint {peer}", ct).ConfigureAwait(false);
                var notFound = string.IsNullOrWhiteSpace(detail)
                    || detail.Contains("not found", StringComparison.OrdinalIgnoreCase);
                var userAgent = notFound ? null : ExtractUserAgent(detail);

                if (notFound)
                {
                    // List form is often clearer for Status but has no User-Agent.
                    var list = await RunCliAsync("pjsip show endpoints", ct).ConfigureAwait(false);
                    return (list, userAgent);
                }

                return (detail, userAgent);
            }

            // chan_sip
            {
                var detail = await RunCliAsync($"sip show peer {peer}", ct).ConfigureAwait(false);
                var notFound = string.IsNullOrWhiteSpace(detail)
                    || (detail.Contains("Peer ", StringComparison.OrdinalIgnoreCase)
                        && detail.Contains("not found", StringComparison.OrdinalIgnoreCase));
                var userAgent = notFound ? null : ExtractUserAgent(detail);

                if (notFound)
                {
                    var list = await RunCliAsync("sip show peers", ct).ConfigureAwait(false);
                    return (list, userAgent);
                }

                return (detail, userAgent);
            }
        }

        public async Task<PeerCheckResult> CheckPeerAsync(
            string peer,
            string? requiredAccountcode = null,
            CancellationToken ct = default)
        {
            if (!IsConnected)
            {
                return new PeerCheckResult
                {
                    Found = false,
                    Online = false,
                    Success = false,
                    ErrorMessage = "Manager not connected",
                    StatusText = "manager not connected"
                };
            }

            if (string.IsNullOrWhiteSpace(peer))
            {
                return new PeerCheckResult
                {
                    Found = false,
                    Online = false,
                    Success = false,
                    ErrorMessage = "invalid input",
                    StatusText = "peer empty"
                };
            }

            if (string.IsNullOrEmpty(_technology))
            {
                Log.Warning("[AMI] CheckPeerAsync({Peer}) refused: Asterisk channel technology not yet detected", peer);
                return new PeerCheckResult
                {
                    Found = false,
                    Online = false,
                    Success = false,
                    ErrorMessage = "Asterisk channel technology not yet detected",
                    StatusText = "technology unknown"
                };
            }

            try
            {
                var (text, userAgent) = await QueryPeerCliAsync(peer, ct).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(text))
                {
                    return new PeerCheckResult
                    {
                        Found = false,
                        Online = false,
                        Success = requiredAccountcode == null,
                        ErrorMessage = "not found",
                        StatusText = "peer not found or no output",
                        UserAgent = userAgent
                    };
                }

                if (requiredAccountcode != null)
                {
                    var hasAc = text.Contains(requiredAccountcode, StringComparison.OrdinalIgnoreCase);
                    if (!hasAc)
                    {
                        return new PeerCheckResult
                        {
                            Found = false,
                            Online = false,
                            Success = false,
                            ErrorMessage = "accountcode mismatch",
                            StatusText = "accountcode not found",
                            UserAgent = userAgent
                        };
                    }
                }

                // IMPORTANT: do not treat bare "Unknown" as offline — sip show peer always has
                // "AMA flags: Unknown" and "T.38 EC mode: Unknown" even when Status: OK.
                var (online, lagged, statusText) = ParsePeerOnline(text, peer);

                if (!online)
                {
                    // Preview helps diagnose false offline (e.g. AMA flags Unknown vs Status: UNKNOWN)
                    var preview = text.Length > 400 ? text[..400] + "..." : text;
                    preview = preview.Replace("\r", " ").Replace("\n", " | ");
                    Log.Warning(
                        "[AMI] Peer {Peer} Found but not Online: StatusText={Status} Lagged={Lagged} CLI={Preview}",
                        peer, statusText, lagged, preview);
                }
                else
                {
                    Log.Debug(
                        "[AMI] Peer {Peer} online: StatusText={Status} Lagged={Lagged}",
                        peer, statusText, lagged);
                }

                return new PeerCheckResult
                {
                    Found = true,
                    Online = online,
                    Lagged = lagged,
                    Success = true,
                    StatusText = statusText,
                    UserAgent = userAgent
                };
            }
            catch (Exception ex)
            {
                // Soft-fail at CheckPeer layer: Success=false so callers can proceed rather than hard-block.
                Log.Warning(ex, "[AMI] CheckPeerAsync failed for peer={Peer} (soft-fail)", peer);
                return new PeerCheckResult
                {
                    Found = false,
                    Online = false,
                    Success = false,
                    ErrorMessage = ex.Message,
                    StatusText = "exception"
                };
            }
        }

        /// <summary>
        /// Parse chan_sip / pjsip CLI output for online status.
        /// Prefer explicit Status line over whole-text keyword scans.
        /// </summary>
        private static (bool Online, bool Lagged, string StatusText) ParsePeerOnline(string text, string peer)
        {
            // Detail form: "  Status       : OK (70 ms)"
            var statusLine = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(l => l.TrimStart().StartsWith("Status", StringComparison.OrdinalIgnoreCase)
                                     && l.Contains(':'));
            if (statusLine != null)
            {
                var idx = statusLine.IndexOf(':');
                var statusVal = idx >= 0 ? statusLine[(idx + 1)..].Trim() : statusLine.Trim();
                var lagged = statusVal.Contains("lag", StringComparison.OrdinalIgnoreCase);
                var offline = statusVal.Contains("UNKNOWN", StringComparison.OrdinalIgnoreCase)
                    || statusVal.Contains("UNREACHABLE", StringComparison.OrdinalIgnoreCase)
                    || statusVal.Contains("Unspecified", StringComparison.OrdinalIgnoreCase)
                    || statusVal.Equals("UNKNOWN", StringComparison.OrdinalIgnoreCase);
                var online = !offline && (
                    statusVal.StartsWith("OK", StringComparison.OrdinalIgnoreCase)
                    || statusVal.Contains("OK (", StringComparison.OrdinalIgnoreCase)
                    || statusVal.Contains("Reachable", StringComparison.OrdinalIgnoreCase)
                    || statusVal.Contains("Avail", StringComparison.OrdinalIgnoreCase)
                    || statusVal.Contains("Registered", StringComparison.OrdinalIgnoreCase));
                return (online, lagged, online ? statusVal : (offline ? statusVal : "offline"));
            }

            // List form: "EVOLVE101/EVOLVE101  host ... OK (70 ms)"
            var peerLine = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(l => l.StartsWith(peer + "/", StringComparison.OrdinalIgnoreCase)
                                  || l.StartsWith(peer + " ", StringComparison.OrdinalIgnoreCase));
            if (peerLine != null)
            {
                var lagged = peerLine.Contains("LAGGED", StringComparison.OrdinalIgnoreCase);
                var online = peerLine.Contains(" OK", StringComparison.OrdinalIgnoreCase)
                    || peerLine.Contains("\tOK", StringComparison.OrdinalIgnoreCase)
                    || System.Text.RegularExpressions.Regex.IsMatch(peerLine, @"\bOK\s*\(", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                var offline = peerLine.Contains("UNKNOWN", StringComparison.OrdinalIgnoreCase)
                    || peerLine.Contains("UNREACHABLE", StringComparison.OrdinalIgnoreCase)
                    || peerLine.Contains("(Unspecified)", StringComparison.OrdinalIgnoreCase);
                if (offline) online = false;
                return (online, lagged, online ? "online" : "offline");
            }

            // Last resort: only trust Status-like positives, never bare "Unknown" in other fields
            var hasOkStatus = System.Text.RegularExpressions.Regex.IsMatch(
                text, @"Status\s*:?\s*OK\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                || System.Text.RegularExpressions.Regex.IsMatch(
                    text, @"\bOK\s*\(\d+\s*ms\)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            return (hasOkStatus, false, hasOkStatus ? "online" : "offline");
        }

        public async Task<IReadOnlyList<LiveChannel>?> GetLiveChannelsAsync(CancellationToken ct = default)
        {
            if (!IsConnected) return null;
            var text = await RunCliAsync("core show channels concise", ct).ConfigureAwait(false);
            if (text == null) return null;

            // Concise: Channel!Context!Exten!Priority!State!Application!Data!CallerID!Accountcode!PeerAccount!AMAFlags!Duration!BridgeID!Uniqueid
            var rows = new List<LiveChannel>();
            var delimited = 0;
            foreach (var raw in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                // RunCliAsync can prefix the first line with "Output:".
                var line = raw.StartsWith("output:", StringComparison.OrdinalIgnoreCase) ? raw.Substring(7).TrimStart() : raw;
                var f = line.Split('!');
                if (f.Length < 2) continue;
                delimited++;
                if (f.Length < 14) continue;
                rows.Add(new LiveChannel(f[0], f[4], f[5], f[12], f[13]));
            }

            if (delimited > 0 && rows.Count == 0)
            {
                Log.Warning("[AMI] core show channels concise: unexpected format, cannot parse. Sample: {Sample}",
                    text.Length > 300 ? text.Substring(0, 300) : text);
                return null;
            }
            return rows;
        }

        private async Task<string?> RunCliAsync(string command, CancellationToken ct)
        {
            try
            {
                var action = new CommandAction(command);
                var resp = await SendActionAsync(action, 8000, ct).ConfigureAwait(false);

                if (resp is CommandResponse cr)
                {
                    var sb = new StringBuilder();
                    if (!string.IsNullOrEmpty(cr.Output))
                        sb.AppendLine(cr.Output);
                    if (cr.Result != null)
                    {
                        foreach (var line in cr.Result)
                            sb.AppendLine(line);
                    }
                    var s = sb.ToString();
                    Log.Debug("[AMI] CLI '{Cmd}' output length={Len} preview={Preview}",
                        command, s.Length, s.Length > 200 ? s.Substring(0, 200).Replace('\n', '|') : s.Replace('\n', '|'));
                    return s;
                }

                if (resp is ManagerResponseEvent mre)
                {
                    if (mre.Attributes != null && mre.Attributes.Count > 0)
                        return string.Join("\n", mre.Attributes.Select(kv => $"{kv.Key}: {kv.Value}"));
                    return mre.Message ?? mre.Response;
                }

                return resp?.ToString();
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "[AMI] CLI command failed: {Cmd}", command);
                return null;
            }
        }

        private static bool IsError(ManagerResponseEvent? resp, out string? message)
        {
            message = null;
            if (resp == null)
            {
                message = "null response";
                return true;
            }

            if (resp.Exception != null)
            {
                message = resp.Exception.Message;
                return true;
            }

            if (resp is ManagerError err)
            {
                message = err.Message ?? "ManagerError";
                return true;
            }

            if (!string.IsNullOrEmpty(resp.Response)
                && resp.Response.Equals("Error", StringComparison.OrdinalIgnoreCase))
            {
                message = resp.Message ?? "Error";
                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Maps Sufficit GenericUserEvent → local UserEventInfo.
    /// </summary>
    public static class UserEventMapper
    {
        public static UserEventInfo FromGeneric(GenericUserEvent ue)
        {
            var info = new UserEventInfo
            {
                EventName = Scalar(ue.UserEventName),
                Channel = Scalar(ue.Channel),
                UniqueID = Scalar(ue.UniqueId),
                LinkedID = Scalar(ue.LinkedId),
                AccountCode = Scalar(ue.AccountCode),
                Caller = Scalar(ue.Caller),
                Callee = Scalar(ue.Callee),
                CallDuration = Scalar(ue.CallDuration),
                CallStartTimeGMT = Scalar(ue.CallStartTimeGMT),
                CallDirection = Scalar(ue.CallDirection),
                peersToRing = Scalar(ue.PeersToRing),
                MixMonitorID = Scalar(ue.MixMonitorId),
                Values = ue.Values ?? new System.Collections.Generic.Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            };

            // Fill gaps from Values bag (case-insensitive); always scalarize
            var v = info.Values;
            if (string.IsNullOrEmpty(info.EventName))
                info.EventName = Get(v, "userevent") ?? Get(v, "UserEvent");
            if (string.IsNullOrEmpty(info.Channel))
                info.Channel = Get(v, "channel");
            if (string.IsNullOrEmpty(info.UniqueID))
                info.UniqueID = Get(v, "uniqueid") ?? Get(v, "UniqueID");
            if (string.IsNullOrEmpty(info.LinkedID))
                info.LinkedID = Get(v, "linkedid") ?? Get(v, "LinkedID");
            if (string.IsNullOrEmpty(info.AccountCode))
                info.AccountCode = Get(v, "accountcode") ?? Get(v, "AccountCode");
            if (string.IsNullOrEmpty(info.Caller))
                info.Caller = Get(v, "caller") ?? Get(v, "Caller");
            if (string.IsNullOrEmpty(info.Callee))
                info.Callee = Get(v, "callee") ?? Get(v, "Callee") ?? Get(v, "exten");
            if (string.IsNullOrEmpty(info.peersToRing))
                info.peersToRing = Get(v, "peerstoring") ?? Get(v, "peersToRing");
            if (string.IsNullOrEmpty(info.MixMonitorID))
                info.MixMonitorID = Get(v, "mixmonitorid") ?? Get(v, "MixMonitorID");
            if (string.IsNullOrEmpty(info.CallDuration))
                info.CallDuration = Get(v, "callduration") ?? Get(v, "CallDuration");
            if (string.IsNullOrEmpty(info.CallStartTimeGMT))
                info.CallStartTimeGMT = Get(v, "callstarttimegmt") ?? Get(v, "CallStartTimeGMT");
            if (string.IsNullOrEmpty(info.CallDirection))
                info.CallDirection = Get(v, "calldirection") ?? Get(v, "CallDirection");

            return info;
        }

        /// <summary>
        /// AMI scalar fields must not contain newline-joined duplicates (Sufficit bag merge).
        /// </summary>
        public static string? Scalar(string? value)
        {
            if (string.IsNullOrEmpty(value)) return value;
            if (value.IndexOf('\n') < 0 && value.IndexOf('\r') < 0)
                return value.Trim();
            var parts = value.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length > 0 ? parts[0].Trim() : value.Trim();
        }

        private static string? Get(System.Collections.Generic.IDictionary<string, string> v, string key)
            => v != null && v.TryGetValue(key, out var x) ? Scalar(x) : null;
    }
}
