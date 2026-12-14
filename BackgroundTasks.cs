using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Sufficit.Asterisk.Manager;
using Sufficit.Asterisk.Manager.Action;
using Sufficit.Asterisk.Manager.Connection;
using Serilog;

namespace AsteriskZoho
{
    /// <summary>
    /// Drains a channel into MySQL, ensuring the target table's schema exists exactly once.
    /// </summary>
    internal abstract class ChannelDrainWorker<T> : BackgroundService
    {
        private readonly ChannelReader<T> _reader;
        private int _schemaReady;

        protected ChannelDrainWorker(ChannelReader<T> reader)
        {
            _reader = reader;
        }

        protected abstract Task EnsureSchemaAsync(CancellationToken ct);
        protected abstract Task SaveAsync(T item, CancellationToken ct);
        protected abstract void LogSaved(T item);
        protected abstract void LogFailed(Exception ex, T item);

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (await _reader.WaitToReadAsync(stoppingToken))
            {
                while (_reader.TryRead(out var item))
                {
                    try
                    {
                        await EnsureSchemaOnceAsync(stoppingToken);
                        await SaveAsync(item, stoppingToken);
                        LogSaved(item);
                    }
                    catch (Exception ex)
                    {
                        LogFailed(ex, item);
                    }
                }
            }
        }

        private async Task EnsureSchemaOnceAsync(CancellationToken ct)
        {
            if (Interlocked.CompareExchange(ref _schemaReady, 1, 0) != 0)
                return;

            try
            {
                await EnsureSchemaAsync(ct);
            }
            catch
            {
                Interlocked.Exchange(ref _schemaReady, 0);
                throw;
            }
        }
    }

    /// <summary>
    /// Single cleanup loop for all in-memory call correlation and click-to-dial state.
    /// Replaces the previous dual loops (60s CallCleanupWorker + 10min Program Task.Run).
    /// </summary>
    internal class CallCleanupWorker : BackgroundService
    {
        private readonly CallTrackingStore _tracking;
        private static readonly TimeSpan CallTtl = TimeSpan.FromMinutes(30);
        private static readonly TimeSpan ClickToDialTtl = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);

        public CallCleanupWorker(CallTrackingStore tracking)
        {
            _tracking = tracking;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    _tracking.CleanupStale(CallTtl, ClickToDialTtl);
                }
                catch (Exception ex)
                {
                    Log.Logger.Warning(ex, "[Cleanup] Unified cleanup exception");
                }

                try
                {
                    await Task.Delay(Interval, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Persists call records from the channel to MySQL (zoho.call_records).
    /// </summary>
    internal class CallRecordWorker : ChannelDrainWorker<CallRecord>
    {
        private readonly IDatabaseAccess _db;

        public CallRecordWorker(CallTrackingStore tracking, IDatabaseAccess db)
            : base(tracking.CallRecordChannel.Reader)
        {
            _db = db;
        }

        protected override Task EnsureSchemaAsync(CancellationToken ct) => _db.EnsureCallRecordsTableAsync(ct);

        protected override Task SaveAsync(CallRecord item, CancellationToken ct) => _db.SaveCallRecordAsync(item, ct);

        protected override void LogSaved(CallRecord item) =>
            Log.Logger.Information(
                "[CallRecord] Saved {Id} status={Status} dir={Dir}",
                item.PbxCallId, item.Status, item.Direction);

        protected override void LogFailed(Exception ex, CallRecord item) =>
            Log.Logger.Error(ex, "[CallRecord] Failed to save {Id}", item.PbxCallId);
    }

    /// <summary>
    /// Persists voicemail records from the channel to MySQL (zoho.app_voicemail_records).
    /// Note: producers must write to VoicemailRecordChannel; Asterisk's own voicemail
    /// table (asterisk_vm.voicemessages) is served separately via GET /voicemail/{msgid}.
    /// </summary>
    internal class VoicemailWorker : ChannelDrainWorker<VoicemailRecord>
    {
        private readonly IDatabaseAccess _db;

        public VoicemailWorker(CallTrackingStore tracking, IDatabaseAccess db)
            : base(tracking.VoicemailRecordChannel.Reader)
        {
            _db = db;
        }

        protected override Task EnsureSchemaAsync(CancellationToken ct) => _db.EnsureVoicemailRecordsTableAsync(ct);

        protected override Task SaveAsync(VoicemailRecord item, CancellationToken ct) => _db.SaveVoicemailRecordAsync(item, ct);

        protected override void LogSaved(VoicemailRecord item) =>
            Log.Logger.Information(
                "[Voicemail] Saved {Id} pbx={Pbx} bytes={Bytes}",
                item.Id, item.PbxCallId, item.AudioData?.Length ?? 0);

        protected override void LogFailed(Exception ex, VoicemailRecord item) =>
            Log.Logger.Error(ex, "[Voicemail] Failed to save {Id}", item.Id);
    }

    /// <summary>
    /// Drains <see cref="CallTrackingStore.ZohoNotificationChannel"/> with N parallel consumers
    /// so AMI can enqueue under spikes without waiting on PhoneBridge HTTP.
    /// Worker count: Zoho:NotificationWorkers (default clamp ProcessorCount to 4..8).
    /// </summary>
    internal class ZohoNotificationWorker : BackgroundService
    {
        private readonly IHelpers _helpers;
        private readonly CallTrackingStore _tracking;
        private readonly int _workerCount;

        // Per-call-id continuation chains: notifications for the SAME call id (ringing ->
        // answered -> ended) must reach Zoho in enqueue order, since Zoho's PhoneBridge state
        // machine is order-sensitive (e.g. "ended" arriving before "answered" leaves the call
        // stuck). Different call ids still process concurrently up to _workerCount via the
        // semaphore below — only same-id notifications are serialized.
        //
        // _chains is mutated ONLY from the ExecuteAsync read loop (both inserts and the
        // periodic prune below) — never from a completion continuation running on another
        // thread. An earlier version pruned a chain from its own completion continuation via
        // ConcurrentDictionary.AddOrUpdate; that continuation could race a concurrent
        // AddOrUpdate call for the same key enough to force AddOrUpdate's internal CAS to
        // retry its factory, creating a second parallel chain and posting the same
        // notification to Zoho twice. Single-writer + periodic sweep avoids that class of bug
        // entirely instead of trying to out-race it.
        private readonly ConcurrentDictionary<string, Task> _chains =
            new(StringComparer.OrdinalIgnoreCase);
        private int _sinceLastPrune;
        private SemaphoreSlim? _concurrencyLimiter;

        public ZohoNotificationWorker(
            IHelpers helpers,
            CallTrackingStore tracking,
            Microsoft.Extensions.Configuration.IConfiguration configuration)
        {
            _helpers = helpers;
            _tracking = tracking;
            var configured = configuration.GetValue("Zoho:NotificationWorkers", 0);
            _workerCount = configured > 0
                ? Math.Clamp(configured, 1, 32)
                : Math.Clamp(Environment.ProcessorCount, 4, 8);
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            Log.Logger.Information(
                "[Zoho] Notification queue consumers starting count={Count}",
                _workerCount);

            _concurrencyLimiter = new SemaphoreSlim(_workerCount, _workerCount);
            var depthTask = LogQueueDepthAsync(stoppingToken);

            try
            {
                await foreach (var notif in _tracking.ZohoNotificationChannel.Reader.ReadAllAsync(stoppingToken))
                {
                    var key = notif.Fields.GetValueOrDefault("id");
                    if (string.IsNullOrWhiteSpace(key))
                    {
                        // No call id to serialize on — process immediately/independently.
                        _ = RunLimitedAsync(notif, stoppingToken);
                        continue;
                    }

                    // Chain onto whatever is currently running/queued for this call id so this
                    // notification cannot start before the previous one for the same id finishes.
                    // Deliberately not awaited here — that would block the read loop behind
                    // this id's chain; completion is awaited collectively in the finally block.
                    // Read-then-write against _chains, but this loop is the only writer, so
                    // there is no concurrent mutation to race against.
                    _chains.TryGetValue(key, out var prev);
                    _chains[key] = ChainNext(prev, notif, stoppingToken);

                    if (++_sinceLastPrune >= 200)
                    {
                        _sinceLastPrune = 0;
                        PruneCompletedChains();
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // normal shutdown
            }
            finally
            {
                try { await Task.WhenAll(_chains.Values).ConfigureAwait(false); } catch { /* individual failures already logged */ }
                try { await depthTask; } catch { /* ignore */ }
                Log.Logger.Information("[Zoho] Notification queue consumers stopped");
            }
        }

        private Task ChainNext(Task? prev, ZohoNotification notif, CancellationToken ct)
        {
            return prev == null
                ? RunLimitedAsync(notif, ct)
                : prev.ContinueWith(
                    _ => RunLimitedAsync(notif, ct),
                    ct,
                    TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.DenyChildAttach,
                    TaskScheduler.Default).Unwrap();
        }

        /// <summary>
        /// Drops finished chains so _chains doesn't grow unbounded over the process lifetime.
        /// Only ever called from the ExecuteAsync read loop — see the single-writer note on
        /// _chains above.
        /// </summary>
        private void PruneCompletedChains()
        {
            foreach (var kv in _chains)
            {
                if (kv.Value.IsCompleted)
                    _chains.TryRemove(new KeyValuePair<string, Task>(kv.Key, kv.Value));
            }
        }

        private async Task RunLimitedAsync(ZohoNotification notif, CancellationToken ct)
        {
            var limiter = _concurrencyLimiter;
            if (limiter != null)
                await limiter.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await ProcessNotificationAsync(notif, ct).ConfigureAwait(false);
            }
            finally
            {
                limiter?.Release();
            }
        }

        private async Task ProcessNotificationAsync(ZohoNotification notif, CancellationToken ct)
        {
            try
            {
                var ok = await _helpers.NotifyZohoCallAsync(notif.Fields, ct, notif.RelativePath);
                if (ok)
                {
                    Log.Logger.Information(
                        "[Zoho] Notification sent for {Path} id={Id} state={State}",
                        notif.RelativePath,
                        notif.Fields.GetValueOrDefault("id") ?? "",
                        notif.Fields.GetValueOrDefault("state") ?? "");
                }
                else
                {
                    Log.Logger.Warning(
                        "[Zoho] Notification returned false for {Path} id={Id} state={State}",
                        notif.RelativePath,
                        notif.Fields.GetValueOrDefault("id") ?? "",
                        notif.Fields.GetValueOrDefault("state") ?? "");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // shutting down
            }
            catch (Exception ex)
            {
                Log.Logger.Error(
                    ex,
                    "[Zoho] Notification failed for {Path} id={Id}",
                    notif.RelativePath,
                    notif.Fields.GetValueOrDefault("id") ?? "");
            }
        }

        private async Task LogQueueDepthAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                try
                {
                    var depth = _tracking.ZohoNotificationChannel.Reader.Count;
                    if (depth > 0)
                    {
                        Log.Logger.Information(
                            "[Zoho] Notification queue depth={Depth} workers={Workers}",
                            depth, _workerCount);
                    }
                }
                catch (Exception ex)
                {
                    Log.Logger.Debug(ex, "[Zoho] Queue depth sample failed");
                }
            }
        }
    }

    /// <summary>
    /// Background service that periodically syncs Zoho users.
    /// </summary>
    public class ZohoUserSyncWorker : BackgroundService
    {
        private readonly IHelpers _helpers;

        public ZohoUserSyncWorker(IHelpers helpers)
        {
            _helpers = helpers;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await _helpers.SyncZohoUsersAsync(stoppingToken);
                    Log.Logger.Debug("[Zoho] Periodic user sync complete");

                    await _helpers.EnableZohoClickToDialAsync(syncFirst: false);
                    await _helpers.EnableZohoCallControlAsync(syncFirst: false, stoppingToken);
                    Log.Logger.Debug("[Zoho] Periodic click-to-dial / call-control re-enable complete");
                }
                catch (Exception ex)
                {
                    Log.Logger.Error(ex, "[Zoho] Periodic user sync failed");
                }

                await Task.Delay(TimeSpan.FromHours(6), stoppingToken);
            }
        }
    }

    /// <summary>
    /// Maintains and reconnects the Sufficit AMI ManagerConnection.
    /// Owns disconnect/dispose on shutdown (do not also dispose from RegisterShutdown).
    /// </summary>
    public class AmiReconnectWorker : BackgroundService, IAsyncDisposable
    {
        private readonly ManagerConnection _manager;
        private readonly IAmiChannelService _amiChannels;
        private int _disposed;
        private DateTime _lastTechDetectAttemptUtc = DateTime.MinValue;

        public AmiReconnectWorker(ManagerConnection manager, IAmiChannelService amiChannels)
        {
            _manager = manager;
            _amiChannels = amiChannels;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            var probeInterval = TimeSpan.FromSeconds(10);

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (!_manager.IsAuthenticated)
                    {
                        Log.Logger.Warning("[AMI] Probe: not authenticated — ensuring login");
                        await AmiSession.EnsureAuthenticatedAsync(_manager, stoppingToken);
                    }

                    var ping = new PingAction();
                    await _manager.SendActionAsync(ping, stoppingToken);

                    // Startup detection can fail (CLI probe races the login) and nothing else
                    // re-runs it unless the link drops, which leaves every answer/auto-answer
                    // and click-to-dial refusing with "technology not yet detected" until the
                    // service is restarted. Retry here while it is still unknown (throttled,
                    // so a genuinely undetectable PBX logs at most once a minute).
                    if (string.IsNullOrEmpty(_amiChannels.Technology)
                        && DateTime.UtcNow - _lastTechDetectAttemptUtc >= TimeSpan.FromSeconds(60))
                    {
                        _lastTechDetectAttemptUtc = DateTime.UtcNow;
                        await _amiChannels.DetectTechnologyAsync(stoppingToken).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Log.Logger.Warning(ex, "[AMI] Probe failed — waiting briefly for auto-reconnect before forcing Login");

                    // A genuine socket failure already fires the vendored ManagerConnection's
                    // own OnDisconnected-triggered ConnectionReconnector (KeepAlive=true). Give
                    // it a grace window before we start our own manual re-login loop — running
                    // both simultaneously races Login on the same socket and can corrupt the
                    // challenge/login handshake.
                    //
                    // Shared with AmiSession.EnsureAuthenticatedAsync's own reconnector wait via
                    // WaitForAutoReconnectAsync — the two used to hand-roll this same polling
                    // loop independently and their grace windows silently drifted apart (5s vs
                    // 8s). Only this call site's duration (8s: probe failures can be a full
                    // socket drop, wider than the 5s used after a deliberate re-auth disconnect)
                    // is still chosen per call site; the wait mechanics themselves are single-sourced.
                    var reconnected = await AmiSession.WaitForAutoReconnectAsync(
                        _manager, TimeSpan.FromSeconds(8), TimeSpan.FromMilliseconds(500), stoppingToken).ConfigureAwait(false);

                    if (reconnected)
                    {
                        Log.Logger.Information("[AMI] Reconnected automatically after probe failure (vendored reconnector)");
                        await _amiChannels.DetectTechnologyAsync(stoppingToken).ConfigureAwait(false);
                    }
                    else
                    {
                        var delay = TimeSpan.FromSeconds(2);
                        var maxDelay = TimeSpan.FromSeconds(30);

                        for (int attempt = 1; attempt <= 10 && !stoppingToken.IsCancellationRequested; attempt++)
                        {
                            try
                            {
                                // Must Login (not Connect) or we stay unauthenticated.
                                await AmiSession.EnsureAuthenticatedAsync(_manager, stoppingToken);
                                Log.Logger.Information("[AMI] Re-authenticated after probe failure (attempt {Attempt})", attempt);
                                await _amiChannels.DetectTechnologyAsync(stoppingToken).ConfigureAwait(false);
                                break;
                            }
                            catch (Exception reconnectEx)
                            {
                                Log.Logger.Warning(reconnectEx, "[AMI] Re-login attempt {Attempt}/10 failed", attempt);
                                try
                                {
                                    await Task.Delay(
                                        delay + TimeSpan.FromMilliseconds(Random.Shared.Next(0, 250)),
                                        stoppingToken
                                    );
                                }
                                catch (OperationCanceledException)
                                {
                                    break;
                                }

                                var next = TimeSpan.FromSeconds(delay.TotalSeconds * 2);
                                delay = next <= maxDelay ? next : maxDelay;
                            }
                        }
                    }
                }

                try
                {
                    await Task.Delay(probeInterval, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            Log.Logger.Information("[AMI] DisposeAsync — single owner cleanup of ManagerConnection");

            try
            {
                try
                {
                    await _manager.LogOff(CancellationToken.None);
                }
                catch (Exception ex)
                {
                    Log.Logger.Debug(ex, "[AMI] LogOff during DisposeAsync (may already be disconnected)");
                    try { _manager.Disconnect("DisposeAsync shutdown", true); } catch { /* ignore */ }
                }

                await Task.Yield();
                _manager.Dispose();
                Log.Logger.Information("[AMI] ManagerConnection disposed successfully");
            }
            catch (Exception ex)
            {
                Log.Logger.Warning(ex, "[AMI] DisposeAsync cleanup failed");
            }
        }
    }
}
