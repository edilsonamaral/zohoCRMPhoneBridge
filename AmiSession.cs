using System;
using System.Threading;
using System.Threading.Tasks;
using Serilog;
using Sufficit.Asterisk.Manager.Connection;

namespace AsteriskZoho
{
    /// <summary>
    /// Ensures the Sufficit <see cref="ManagerConnection"/> is fully logged in.
    /// <para>
    /// <see cref="ManagerConnection.Connect"/> only opens the TCP socket; AMI actions require
    /// <see cref="ManagerConnection.Login"/> (challenge/login). Calling Connect alone can leave
    /// the app "connected" while Asterisk times out with "failed to authenticate in 30 seconds".
    /// </para>
    /// </summary>
    internal static class AmiSession
    {
        /// <summary>
        /// Login (or re-login) so <see cref="ManagerConnection.IsAuthenticated"/> is true.
        /// If the socket is open but auth never completed, force-disconnect first so Login
        /// can re-run challenge/login (OnConnectionIdentified only fires once per socket).
        /// </summary>
        public static async Task EnsureAuthenticatedAsync(
            ManagerConnection manager,
            CancellationToken ct = default,
            int timeoutSeconds = 30)
        {
            if (manager == null)
                throw new ArgumentNullException(nameof(manager));

            if (manager.IsAuthenticated)
                return;

            // Connected-but-not-authenticated: Login() would hang waiting for a banner
            // event that already fired. Tear down and start clean.
            if (manager.IsConnected)
            {
                Log.Logger.Warning(
                    "[AMI] Socket connected but not authenticated — forcing disconnect before Login");
                try
                {
                    manager.Disconnect("re-auth: connected without login", isPermanent: false);
                }
                catch (Exception ex)
                {
                    Log.Logger.Debug(ex, "[AMI] Disconnect before re-auth failed (ignored)");
                }

                try
                {
                    await Task.Delay(250, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }

                // The Disconnect above (isPermanent: false, KeepAlive=true) also triggers the
                // vendored ManagerConnection's own ConnectionReconnector, which reconnects and
                // logs in on its own. Give it a short grace window before we also call Login
                // below — two concurrent Logins on the same socket race the challenge/login
                // handshake and can corrupt it.
                var authenticated = await WaitForAutoReconnectAsync(
                    manager, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);

                if (authenticated)
                {
                    Log.Logger.Information("[AMI] Vendored reconnector completed authentication during grace window");
                    return;
                }

                // WaitForAutoReconnectAsync swallows OperationCanceledException internally (so
                // BackgroundTasks.cs's AmiReconnectWorker, which needs to fall through to its own
                // cleanup on cancellation, doesn't have to special-case it) — this call site's
                // original contract was to propagate cancellation immediately instead, so restore
                // that here rather than falling through to attempt a Login below with an already
                // cancelled token.
                ct.ThrowIfCancellationRequested();
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 5, 120)));

            Log.Logger.Information("[AMI] Logging in…");

            await manager.Login(cts.Token).ConfigureAwait(false);

            if (!manager.IsAuthenticated)
            {
                throw new InvalidOperationException(
                    "AMI Login completed but IsAuthenticated is still false");
            }

            Log.Logger.Information("[AMI] Authenticated successfully");
        }

        /// <summary>
        /// Poll <paramref name="manager"/>.IsAuthenticated until it turns true or
        /// <paramref name="graceWindow"/> elapses. This is the ONE place that should implement
        /// this "wait out the vendored auto-reconnector before we take over manually" polling —
        /// it used to be hand-rolled independently here AND in BackgroundTasks.cs's
        /// AmiReconnectWorker probe-failure handler, and the two copies drifted to different
        /// grace-window durations (5s vs 8s) with no shared code keeping the polling logic itself
        /// in sync. Callers still choose their own duration/poll-interval for their own context;
        /// only the wait mechanics are shared. Cancellation ends the wait (returns whatever
        /// IsAuthenticated is at that point) rather than throwing — callers that need to
        /// propagate cancellation must call ct.ThrowIfCancellationRequested() themselves after.
        /// </summary>
        public static async Task<bool> WaitForAutoReconnectAsync(
            ManagerConnection manager,
            TimeSpan graceWindow,
            TimeSpan pollInterval,
            CancellationToken ct)
        {
            var graceUntil = DateTime.UtcNow + graceWindow;
            while (DateTime.UtcNow < graceUntil && !ct.IsCancellationRequested && !manager.IsAuthenticated)
            {
                try
                {
                    await Task.Delay(pollInterval, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            return manager.IsAuthenticated;
        }
    }
}
