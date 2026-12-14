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
    // Blind-transfer entry points only. Do not add attended/warm logic here.
    internal partial class AmiEventProcessor
    {
        // Diagnostic only: when the previous BlindTransfer event for a LinkedId was seen. A second event on
        // the same call a few seconds later (empty dest, customer trunk as transferer) preceded a failed
        // blind transfer on 2026-10-14 11:06; this lets the next occurrence be explained from the log.
        private readonly ConcurrentDictionary<string, DateTime> _lastBlindEventAt = new(StringComparer.OrdinalIgnoreCase);

        private void LogBlindTransferProbe(BlindTransferEvent evt, string linkedId, string dest, CallState? parent)
        {
            try
            {
                double? sincePrev = null;
                if (!string.IsNullOrWhiteSpace(linkedId))
                {
                    var now = DateTime.UtcNow;
                    if (_lastBlindEventAt.TryGetValue(linkedId, out var prev))
                        sincePrev = Math.Round((now - prev).TotalSeconds, 1);
                    _lastBlindEventAt[linkedId] = now;
                }

                var consults = string.IsNullOrWhiteSpace(linkedId)
                    ? ""
                    : string.Join(",", _consultationCalls.Values
                        .Where(c => c != null && string.Equals(c.LinkedId, linkedId, StringComparison.OrdinalIgnoreCase))
                        .GroupBy(c => c.ApiCallId)
                        .Select(g => g.First())
                        .Select(c => $"{c.ApiCallId[^6..]}:{c.Kind}:ok={c.TransferSucceeded}:legs[{string.Join("|", c.Legs.Select(kv => $"{kv.Key}={kv.Value.State}"))}]"));

                Log.Information(
                    "[Transfer] Blind-transfer probe: linkedId={Lid} sincePrevEvent={Since}s result={Result} rawExtension={Ext} transfererExten={TExten} " +
                    "transfereeExten={EeExten} destUsed={Dest} transferer={Transferer} transfererCtx={TCtx} transfererCid={TCid} " +
                    "transferee={Transferee} transfereeCid={EeCid} bridge={Bridge}/{BType} external={External} ctx={Ctx} " +
                    "parent={Parent} parentKind={PKind} parentConsult={PC} consults=[{Consults}]",
                    linkedId, sincePrev?.ToString() ?? "first", evt.Result, evt.Extension ?? "(null)", evt.TransfererExten ?? "(null)",
                    evt.TransfereeExten ?? "(null)", dest, evt.TransfererChannel, evt.TransfererContext, evt.TransfererCallerIdNum,
                    evt.TransfereeChannel, evt.TransfereeCallerIdNum, evt.BridgeUniqueId, evt.BridgeType, evt.IsExternal, evt.Context,
                    parent?.ApiCallId ?? "(null)", parent?.Kind.ToString() ?? "-", parent?.IsConsultation, consults);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[Transfer] Blind-transfer probe failed");
            }
        }

        private async Task HandleBlindTransferAsync(BlindTransferEvent evt)
        {
            var dest = evt.Extension ?? evt.TransfererExten ?? "";
            var result = evt.Result ?? "";
            Log.Information(
                "[Transfer] BlindTransfer result={Result} dest={Dest} transferer={Transferer} transferee={Transferee}",
                result, dest, evt.TransfererChannel, evt.TransfereeChannel);

            var linkedId = evt.TransfereeLinkedId ?? evt.TransfererLinkedId ?? "";
            if (string.IsNullOrWhiteSpace(linkedId) && !string.IsNullOrWhiteSpace(evt.TransfereeChannel))
                _channelToLinkedId.TryGetValue(evt.TransfereeChannel, out linkedId);

            var parent = ResolveTransferParent(linkedId, evt.TransfereeChannel ?? evt.TransfererChannel);
            LogBlindTransferProbe(evt, linkedId ?? "", dest, parent);
            if (parent != null)
            {
                MarkTransferInProgress(parent.ApiCallId);
                MarkTransferInProgress(parent.ParentApiCallId);
            }

            var targetExt = await TryNormalizeExtensionAsync(dest);
            if (parent != null && !string.IsNullOrWhiteSpace(targetExt))
            {
                await BeginTransferToAgentAsync(
                    parent.LinkedId, targetExt, evt.TransfereeChannel, parent.AccountCode,
                    kind: TransferKind.Blind);
            }
        }

private async Task DealWithIncomingStartTransferIncomingAsync(UserEventInfo info)
{
    var linkedId = info.LinkedID;
    var targets = ParseExtensions(info.peersToRing);

    if (string.IsNullOrWhiteSpace(linkedId) || !targets.Any())
        return;

    var targetExt = targets.First();
    var consult = await BeginTransferToAgentAsync(linkedId, targetExt, info.Channel, info.AccountCode, kind: TransferKind.Blind)
        .ConfigureAwait(false);

    if (consult == null)
    {
        Log.Warning("[PeerStatus] StartTransferIncoming: no live call for linkedId={LinkedId} channel={Chan} target={Target} (CTD={Ctd})",
            linkedId, info.Channel, targetExt, IsOutgoingClickToDial(linkedId, info.Channel));
        return;
    }

    foreach (var ext in targets.Skip(1))
    {
        if (consult.Legs.TryAdd(ext, new LegState { State = State.Ringing }))
            await NotifyZohoAsync(consult, ext, "ringing");
    }
}

    }
}
