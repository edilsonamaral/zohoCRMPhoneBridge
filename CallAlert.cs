using System;
using System.Collections.Concurrent;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace AsteriskZoho
{
    /// <summary>
    /// Best-effort push notification (ntfy) when a call comes in or is dialed out. The topic URL
    /// is read from config key <c>Ntfy:Url</c> (kept in the untracked appsettings.Production.json —
    /// the topic name is the only secret protecting the feed). Never throws or blocks callers.
    /// </summary>
    internal static class CallAlert
    {
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
        private static readonly ConcurrentDictionary<string, DateTime> Seen = new();
        private static string? _url;

        public static void Configure(string? url) => _url = string.IsNullOrWhiteSpace(url) ? null : url.Trim();

        /// <summary>Fire-and-forget. Deduplicated per linkedId so every call-creation path can call it.</summary>
        public static void Notify(string? linkedId, bool incoming, string? from, string? to, string? extra = null)
        {
            var url = _url;
            if (url == null || string.IsNullOrWhiteSpace(linkedId))
                return;
            if (!Seen.TryAdd(linkedId, DateTime.UtcNow))
                return;
            if (Seen.Count > 2000)
            {
                var cutoff = DateTime.UtcNow.AddHours(-6);
                foreach (var kv in Seen)
                    if (kv.Value < cutoff) Seen.TryRemove(kv.Key, out _);
            }

            var title = incoming ? "Incoming call" : "Outgoing call";
            var body = incoming
                ? $"From: {from}\nTo: {to}"
                : $"Agent: {from}\nDialing: {to}";
            if (!string.IsNullOrWhiteSpace(extra))
                body += $"\n{extra}";
            body += $"\nTime: {DateTime.Now:yyyy-MM-dd HH:mm:ss}";

            _ = Task.Run(async () =>
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Post, url)
                    {
                        Content = new StringContent(body, Encoding.UTF8, "text/plain")
                    };
                    req.Headers.TryAddWithoutValidation("Title", title);
                    req.Headers.TryAddWithoutValidation("Tags", incoming ? "telephone_receiver,inbox_tray" : "telephone_receiver,outbox_tray");
                    using var resp = await Http.SendAsync(req).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                        Log.Warning("[CallAlert] ntfy returned {Status}", (int)resp.StatusCode);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "[CallAlert] ntfy send failed");
                }
            });
        }
    }
}
