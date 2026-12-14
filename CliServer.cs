using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Serilog.Core;
using Serilog.Events;

namespace AsteriskZoho
{
    /// <summary>
    /// In-memory ring buffer of recent log lines for CLI history replay.
    /// Always captures (even with zero clients) so init logs survive until someone attaches.
    /// </summary>
    internal static class LogHistory
    {
        // Keep enough to cover a full daemon startup plus some runtime context.
        private const int Capacity = 2000;

        private static readonly object _lock = new();
        private static readonly string[] _buffer = new string[Capacity];
        private static int _next;      // next write index
        private static int _count;     // how many slots filled (0..Capacity)

        public static void Append(string line)
        {
            lock (_lock)
            {
                _buffer[_next] = line;
                _next = (_next + 1) % Capacity;
                if (_count < Capacity) _count++;
            }
        }

        /// <summary>Oldest → newest snapshot of buffered lines.</summary>
        public static string[] Snapshot()
        {
            lock (_lock)
            {
                if (_count == 0) return Array.Empty<string>();

                var result = new string[_count];
                var start = (_count < Capacity) ? 0 : _next;
                for (int i = 0; i < _count; i++)
                    result[i] = _buffer[(start + i) % Capacity];
                return result;
            }
        }
    }

    internal static class LogBroadcaster
    {
        private static readonly ConcurrentDictionary<Guid, StreamWriter> _writers = new();

        public static Guid AddClient(StreamWriter writer)
        {
            var id = Guid.NewGuid();
            _writers[id] = writer;
            return id;
        }

        public static void RemoveClient(Guid id) => _writers.TryRemove(id, out _);

        public static int ClientCount => _writers.Count;

        public static void Broadcast(string message)
        {
            foreach (var (id, writer) in _writers)
            {
                try
                {
                    writer.WriteLine(message);
                    writer.Flush();
                }
                catch
                {
                    _writers.TryRemove(id, out _);
                }
            }
        }
    }

    // Serilog sink: always records history; also forwards to any connected CLI clients.
    // History capture is cheap (ring buffer); live broadcast is zero-cost when no client is attached.
    internal class CliSink : ILogEventSink
    {
        private const string Reset  = "\x1b[0m";
        private const string Dim    = "\x1b[90m";   // timestamp
        private const string Cyan   = "\x1b[36m";   // Debug
        private const string Green  = "\x1b[32m";   // Information
        private const string Yellow = "\x1b[33m";   // Warning
        private const string Red    = "\x1b[31m";   // Error
        private const string BoldRed = "\x1b[1;31m"; // Fatal

        private static string LevelColor(LogEventLevel level) => level switch
        {
            LogEventLevel.Debug       => Cyan,
            LogEventLevel.Information => Green,
            LogEventLevel.Warning     => Yellow,
            LogEventLevel.Error       => Red,
            LogEventLevel.Fatal       => BoldRed,
            _                         => Dim,
        };

        public void Emit(LogEvent logEvent)
        {
            var color   = LevelColor(logEvent.Level);
            var ts      = logEvent.Timestamp.ToString("HH:mm:ss");
            var lvl     = logEvent.Level.ToString()[..3].ToUpper();

            using var msgWriter = new StringWriter();
            logEvent.RenderMessage(msgWriter);
            var message = msgWriter.ToString();

            var line = $"{Dim}[{ts}]{Reset} {color}[{lvl}]{Reset} {message}";

            if (logEvent.Exception != null)
                line += $"\n{color}{logEvent.Exception}{Reset}";

            // Always keep history so attach-after-start still sees init.
            LogHistory.Append(line);

            if (LogBroadcaster.ClientCount == 0) return;
            LogBroadcaster.Broadcast(line);
        }
    }

    internal static class CliPipeServer
    {
        // Fixed path outside /tmp — systemd PrivateTmp=true isolates /tmp from other processes.
        internal const string SocketPath = "/opt/zoho/cli.sock";

        public static void Start(CancellationToken cancellationToken)
        {
            _ = Task.Run(() => AcceptLoop(cancellationToken), cancellationToken);
        }

        private static async Task AcceptLoop(CancellationToken ct)
        {
            // Remove stale socket file from a previous run.
            if (File.Exists(SocketPath))
                File.Delete(SocketPath);

            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(SocketPath));
            listener.Listen(10);

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var client = await listener.AcceptAsync(ct);
                    _ = Task.Run(() => ServeClient(client, ct), ct);
                }
                catch (OperationCanceledException) { break; }
                catch { await Task.Delay(1000).ContinueWith(_ => { }); }
            }
        }

        private static async Task ServeClient(Socket socket, CancellationToken ct)
        {
            var writer = new StreamWriter(
                new NetworkStream(socket, ownsSocket: true), Encoding.UTF8) { AutoFlush = true };

            // Replay buffered history first (init + recent runtime), then go live.
            try
            {
                var history = LogHistory.Snapshot();
                if (history.Length > 0)
                {
                    await writer.WriteLineAsync(
                        $"\x1b[90m--- log history ({history.Length} lines, oldest first) ---\x1b[0m");
                    foreach (var line in history)
                        await writer.WriteLineAsync(line);
                    await writer.WriteLineAsync(
                        "\x1b[90m--- end history / live stream below ---\x1b[0m");
                }
                else
                {
                    await writer.WriteLineAsync(
                        "\x1b[90m--- no buffered history yet; live stream below ---\x1b[0m");
                }
            }
            catch
            {
                try { writer.Dispose(); } catch { }
                return;
            }

            var id = LogBroadcaster.AddClient(writer);
            try
            {
                // Hold until daemon shuts down; Broadcast() will remove us if client disconnects early.
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException) { }
            finally
            {
                LogBroadcaster.RemoveClient(id);
                try { writer.Dispose(); } catch { }
            }
        }
    }
}
