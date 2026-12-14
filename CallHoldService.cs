using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace AsteriskZoho
{
    /// <summary>
    /// Single hold/unhold implementation for all entry points
    /// (POST /callcontrol/hold, GET /holduri, GET /unholduri).
    /// Uses redirect → moh-dispatch + Bridge unhold — never mute-as-hold.
    /// Hold state lives only in <see cref="Program.HeldCalls"/>.
    /// </summary>
    public interface ICallHoldService
    {
        Task<(bool Success, string? ErrorMessage)> HoldByApiCallIdAsync(
            string apiCallId,
            CancellationToken ct = default);

        Task<(bool Success, string? ErrorMessage)> UnholdByApiCallIdAsync(
            string apiCallId,
            CancellationToken ct = default);

        bool TryGetHeldCall(string apiCallId, out HeldCallInfo? held);

        bool TryGetHeldChannels(string apiCallId, out string externalChannel, out string agentChannel);
    }

    public sealed class CallHoldService : ICallHoldService
    {
        private readonly IAmiChannelService _ami;

        public CallHoldService(IAmiChannelService ami)
        {
            _ami = ami ?? throw new ArgumentNullException(nameof(ami));
        }

        public bool TryGetHeldCall(string apiCallId, out HeldCallInfo? held)
        {
            held = null;
            if (string.IsNullOrWhiteSpace(apiCallId))
                return false;
            if (Program.HeldCalls.TryGetValue(apiCallId, out var h) && h != null)
            {
                held = h;
                return true;
            }
            return false;
        }

        public bool TryGetHeldChannels(string apiCallId, out string externalChannel, out string agentChannel)
        {
            externalChannel = "";
            agentChannel = "";
            if (TryGetHeldCall(apiCallId, out var held) && held != null)
            {
                externalChannel = held.ExternalChannel;
                agentChannel = held.AgentChannel;
                return !string.IsNullOrWhiteSpace(externalChannel)
                    && !string.IsNullOrWhiteSpace(agentChannel);
            }

            return false;
        }

        public async Task<(bool Success, string? ErrorMessage)> HoldByApiCallIdAsync(
            string apiCallId,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(apiCallId))
                return (false, "apiCallId required");

            if (!_ami.IsConnected)
                return (false, "AMI connection not available");

            if (!AmiChannelService.TryResolveAgentAndCustomerChannels(apiCallId, knownChannels: null, toHint: null, out var agentChannel, out var externalChannel, out var resolveErr))
                return (false, resolveErr);

            Log.Information(
                "[Hold] Holding callrefid={Id} Agent={Agent} External={External} (redirect→moh-dispatch)",
                apiCallId, agentChannel, externalChannel);

            var held = new HeldCallInfo
            {
                ApiCallId = apiCallId,
                AgentChannel = agentChannel,
                ExternalChannel = externalChannel,
                HeldAtUtc = DateTime.UtcNow
            };

            Program.HeldCalls[apiCallId] = held;
            Program.ActiveAgentChannelByRecordedId[apiCallId] = agentChannel;
            Program.ActiveExternalChannelByRecordedId[apiCallId] = externalChannel;

            // Hold only knows about the Agent/External pair. A live *0 n-way invitee is
            // still in the same bridge — it must be redirected out *before* Agent+External
            // leave, not after. Redirecting it afterward left it alone in the bridge for a
            // moment (a bridge with 1 member left is torn down by Asterisk's own bridge
            // core), and our own separate Redirect call for it consistently lost that race:
            // Asterisk had already hung it up by the time our AMI action landed. Confirmed
            // live 2026-08-16: "[Hold] Parked n-way invitee ... ok=False err=the manager
            // response indicates a failure" right after Asterisk's own BridgeLeave+Hangup
            // for that same channel. Moving this ahead of the atomic redirect means the
            // invitee leaves while 2 members (Agent+External) are still in the bridge, so
            // it's never left alone.
            // An n-way bridge can have a THIRD party beyond this request's own Agent/
            // External pair — but which one depends on which tile Hold was clicked from:
            // clicked from the host's tile, the third party is the invitee; clicked from
            // the invitee's own tile (agentChannel == the invitee), the third party is
            // instead the host (nwayCall.NwayHostChannel). Only checking "invitee" left
            // the host with nothing parking it when Hold came from the invitee's tile —
            // it sat alone in the bridge once Agent+External left and Asterisk hung it
            // up outright. Confirmed live 2026-08-16 in both directions. Whichever of the
            // two differs from agentChannel (and isn't the customer) is the one to park;
            // skip it if it matches agentChannel — the core HoldAsync below already
            // covers that one, and redirecting the same channel twice raced with itself
            // and dropped the whole call (also confirmed live 2026-08-16).
            var nwayCall = MapPostExtensions.FindLiveNwayConsult(MapPostExtensions.FindCallByApiCallId(apiCallId));
            var thirdPartyChannel = nwayCall == null
                ? null
                : new[] { MapPostExtensions.FindNwayInviteeChannel(nwayCall), nwayCall.NwayHostChannel }
                    .FirstOrDefault(c => !string.IsNullOrWhiteSpace(c)
                        && !string.Equals(c, agentChannel, StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(c, externalChannel, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(thirdPartyChannel))
            {
                held.InviteeChannel = thirdPartyChannel;
                var (thirdOk, thirdErr) = await _ami.RedirectAsync(thirdPartyChannel, "moh-dispatch", "s", "1", ct)
                    .ConfigureAwait(false);
                Log.Information(
                    "[Hold] Parked n-way third party {Chan} for callrefid={Id} ok={Ok} err={Err}",
                    thirdPartyChannel, apiCallId, thirdOk, thirdErr ?? "");
            }

            var (ok, err) = await _ami.HoldAsync(externalChannel, agentChannel, ct)
                .ConfigureAwait(false);

            if (!ok)
            {
                Program.HeldCalls.TryRemove(apiCallId, out _);
                Log.Warning("[Hold] Failed callrefid={Id}: {Error}", apiCallId, err);
                return (false, err ?? "Hold operation failed");
            }

            Log.Information(
                "[Hold] OK callrefid={Id}: External={Ext}, Agent={Agt} heldAt={HeldAt:o}",
                apiCallId, externalChannel, agentChannel, held.HeldAtUtc);
            return (true, null);
        }

        public async Task<(bool Success, string? ErrorMessage)> UnholdByApiCallIdAsync(
            string apiCallId,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(apiCallId))
                return (false, "apiCallId required");

            if (!_ami.IsConnected)
                return (false, "AMI connection not available");

            string? inviteeChannel = null;
            if (!TryGetHeldChannels(apiCallId, out var externalChannel, out var agentChannel))
            {
                if (!AmiChannelService.TryResolveAgentAndCustomerChannels(apiCallId, knownChannels: null, toHint: null, out agentChannel, out externalChannel, out var resolveErr))
                    return (false, resolveErr ?? "No hold data found for this call");
                Log.Warning(
                    "[Unhold] No HeldCalls entry for {Id}; using live channels Agent={Agent} External={External}",
                    apiCallId, agentChannel, externalChannel);
            }
            else if (TryGetHeldCall(apiCallId, out var held) && held != null)
            {
                inviteeChannel = held.InviteeChannel;
            }

            Log.Information(
                "[Unhold] Unholding callrefid={Id} External={Ext} Agent={Agt} (Bridge)",
                apiCallId, externalChannel, agentChannel);

            var (ok, err) = await _ami.UnholdAsync(externalChannel, agentChannel, ct)
                .ConfigureAwait(false);

            if (!ok)
            {
                Log.Error("[Unhold] Failed callrefid={Id}: {Error}", apiCallId, err);
                return (false, err ?? "Unhold operation failed");
            }

            Program.HeldCalls.TryRemove(apiCallId, out _);
            Program.ActiveAgentChannelByRecordedId[apiCallId] = agentChannel;
            Program.ActiveExternalChannelByRecordedId[apiCallId] = externalChannel;

            // Bring the parked *0 invitee back into the reformed bridge — see the
            // matching park in HoldByApiCallIdAsync.
            if (!string.IsNullOrWhiteSpace(inviteeChannel))
            {
                await _ami.SetVarAsync(inviteeChannel, "ZOHO_BRIDGE_MODE", "add", ct).ConfigureAwait(false);
                await _ami.SetVarAsync(inviteeChannel, "ZOHO_BRIDGE_TARGET", agentChannel, ct).ConfigureAwait(false);
                var (inviteeOk, inviteeErr) = await _ami.RedirectAsync(inviteeChannel, "zoho-agent-bridge", "s", "1", ct)
                    .ConfigureAwait(false);
                Log.Information(
                    "[Unhold] Rejoined n-way invitee {Chan} for callrefid={Id} ok={Ok} err={Err}",
                    inviteeChannel, apiCallId, inviteeOk, inviteeErr ?? "");
            }

            Log.Information("[Unhold] OK callrefid={Id}", apiCallId);
            return (true, null);
        }

    }
}
