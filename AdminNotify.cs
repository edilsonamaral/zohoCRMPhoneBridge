using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace AsteriskZoho
{
    /// <summary>
    /// Best-effort operational email alerts, shelled out to the system's msmtp (account
    /// "mailcow", configured in /etc/msmtprc — host mail.example.com, from
    /// noreply@example.com). Every failure mode here (missing binary, unreachable relay,
    /// bad auth) is caught and logged, never thrown — an alerting mechanism must not be able to
    /// take down or hang the app it's alerting about.
    /// </summary>
    internal static class AdminNotify
    {
        private const string Recipient = "admin@example.com";
        private const string MsmtpAccount = "mailcow";
        private const string MsmtpPath = "/usr/bin/msmtp";

        /// <summary>
        /// Fire-and-forget from a caller (e.g. <c>_ = AdminNotify.SendAsync(...)</c>) — do not
        /// await this on a request or startup path where a slow/unreachable mail relay must not
        /// delay the caller. The 10s internal timeout only bounds this method's own process wait;
        /// it does not make the call itself fast.
        /// </summary>
        public static async Task SendAsync(string subject, string body, CancellationToken ct = default)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = MsmtpPath,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                };
                psi.ArgumentList.Add("-a");
                psi.ArgumentList.Add(MsmtpAccount);
                psi.ArgumentList.Add(Recipient);

                using var proc = new Process { StartInfo = psi };
                if (!proc.Start())
                {
                    Log.Logger.Warning("[AdminNotify] Failed to start msmtp for subject={Subject}", subject);
                    return;
                }

                // Must read stdout/stderr concurrently with the process running (not after
                // WaitForExit) — msmtp can write enough to either stream to fill the OS pipe
                // buffer and deadlock a parent that isn't draining it.
                var stderrTask = proc.StandardError.ReadToEndAsync();
                var stdoutTask = proc.StandardOutput.ReadToEndAsync();

                var message = $"To: {Recipient}\r\nSubject: {subject}\r\n\r\n{body}\r\n";
                await proc.StandardInput.WriteAsync(message).ConfigureAwait(false);
                proc.StandardInput.Close();

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
                try
                {
                    await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    Log.Logger.Warning("[AdminNotify] msmtp timed out sending subject={Subject}; killing process", subject);
                    try { proc.Kill(entireProcessTree: true); } catch { /* best-effort */ }
                    return;
                }

                if (proc.ExitCode != 0)
                {
                    var stderr = await stderrTask.ConfigureAwait(false);
                    Log.Logger.Warning("[AdminNotify] msmtp exited {Code} sending subject={Subject}: {Error}",
                        proc.ExitCode, subject, stderr.Trim());
                }
                else
                {
                    Log.Logger.Information("[AdminNotify] Sent admin alert to {Recipient}: {Subject}", Recipient, subject);
                }
            }
            catch (Exception ex)
            {
                // Covers e.g. msmtp binary missing/moved (Win32Exception) — still must not throw.
                Log.Logger.Warning(ex, "[AdminNotify] Failed to send admin alert: {Subject}", subject);
            }
        }
    }
}
