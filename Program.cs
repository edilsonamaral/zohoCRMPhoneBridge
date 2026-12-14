using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Serilog;
using Sufficit.Asterisk.Manager;
using Sufficit.Asterisk.Manager.Connection;
using ILogger = Serilog.ILogger;


namespace AsteriskZoho
{
    /// <summary>
    /// Main entry point for the AsteriskZoho application.
    /// Handles configuration, dependency injection, service setup, and application lifetime.
    /// </summary>
    internal class Program
    {
        /// <summary>Single owner of call correlation, live AMI graphs, and background channels.</summary>
        internal static readonly CallTrackingStore Tracking = new();

        // ------------------------------------------------------------
        // Compatibility accessors — all state lives in CallTrackingStore
        // ------------------------------------------------------------
        public static ConcurrentDictionary<string, CallStartTime> CallStartTimes => Tracking.CallStartTimes;
        public static ConcurrentDictionary<string, string> PbxKeyToApiCallId => Tracking.PbxKeyToApiCallId;
        public static ConcurrentDictionary<string, ConcurrentBag<string>> ApiCallIdToPbxKeys => Tracking.ApiCallIdToPbxKeys;
        internal static ConcurrentDictionary<string, string> LinkedIdToVoiceUri => Tracking.LinkedIdToVoiceUri;
        internal static ConcurrentDictionary<string, string> LinkedIdToAccountCode => Tracking.LinkedIdToAccountCode;
        internal static ConcurrentDictionary<string, string> ApiCallIdToAccountCode => Tracking.ApiCallIdToAccountCode;
        public static ConcurrentDictionary<string, string> ApiCallIdState => Tracking.ApiCallIdState;
        internal static ConcurrentDictionary<string, (string Extension, string Destination, DateTime RequestedAtUtc)> PendingOriginates => Tracking.PendingOriginates;
        /// <summary>Active holds (agent + external). Sole hold state.</summary>
        public static ConcurrentDictionary<string, HeldCallInfo> HeldCalls => Tracking.HeldCalls;
        public static ConcurrentDictionary<string, bool> ReceivedCallNotify => Tracking.ReceivedCallNotify;
        public static ConcurrentDictionary<string, UserEventInfo> CallMetadata => Tracking.CallMetadata;
        public static ConcurrentDictionary<string, bool> AnswerSent => Tracking.AnswerSent;
        public static ConcurrentDictionary<string, string> AnswerInProgress => Tracking.AnswerInProgress;
        public static ConcurrentDictionary<string, string> AnswerNewAgentChannel => Tracking.AnswerNewAgentChannel;
        public static ConcurrentDictionary<string, DateTime> TransferInProgress => Tracking.TransferInProgress;
        public static ConcurrentDictionary<string, HashSet<string>> RingingPeers => Tracking.RingingPeers;
        internal static ConcurrentDictionary<string, CallDirectionType> CallDirectionLookup => Tracking.CallDirectionLookup;
        internal static ConcurrentDictionary<string, DateTime> _pendingAmiRinging => Tracking.PendingAmiRinging;
        public static ConcurrentDictionary<string, string> ActiveAgentChannelByRecordedId => Tracking.ActiveAgentChannelByRecordedId;
        public static ConcurrentDictionary<string, string> ActiveExternalChannelByRecordedId => Tracking.ActiveExternalChannelByRecordedId;
        public static ConcurrentDictionary<string, DateTime> RecentClickToDialRequests => Tracking.RecentClickToDialRequests;
        public static ConcurrentDictionary<string, DateTime> ClickToDialInFlight => Tracking.ClickToDialInFlight;
        public static ConcurrentDictionary<string, DateTime> ClickToDialRecentlyAccepted => Tracking.ClickToDialRecentlyAccepted;
        public static ConcurrentDictionary<string, string> LegNotifyIdToApiCallId => Tracking.LegNotifyIdToApiCallId;
        public static ConcurrentDictionary<string, string> LegNotifyIdToExtension => Tracking.LegNotifyIdToExtension;

        internal static Channel<CallRecord> CallRecordChannel => Tracking.CallRecordChannel;
        internal static Channel<VoicemailRecord> VoicemailRecordChannel => Tracking.VoicemailRecordChannel;
        internal static Channel<ZohoNotification> ZohoNotificationChannel => Tracking.ZohoNotificationChannel;

        // AsyncLocal is per-execution-context; stays on Program (not shared dict state).
        internal static AsyncLocal<string?> PBXPerCallLinkedID = new AsyncLocal<string?>();

static Program()
{
    // Quiet in Production. Enable with ASTERISKZOHO_DEBUG_ASSEMBLIES=1 or Development.
    var flag = Environment.GetEnvironmentVariable("ASTERISKZOHO_DEBUG_ASSEMBLIES");
    var env = Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT")
        ?? Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");
    var debug = string.Equals(flag, "1", StringComparison.OrdinalIgnoreCase)
        || string.Equals(flag, "true", StringComparison.OrdinalIgnoreCase)
        || string.Equals(env, "Development", StringComparison.OrdinalIgnoreCase);
    if (!debug)
        return;

    try
    {
        var asm = typeof(Sufficit.Asterisk.Manager.Connection.ManagerConnection).Assembly;
        Console.WriteLine("Loaded ManagerConnection Assembly (static ctor): " + asm.FullName);
        Console.WriteLine("Application Base Directory: " + AppContext.BaseDirectory);
    }
    catch (Exception ex)
    {
        Console.WriteLine("Failed inspecting assembly: " + ex);
    }
}



        /// <summary>
        /// Application entry point. Configures services and runs the web application.
        /// </summary>
        /// <param name="args">Command-line arguments.</param>
        public static async Task Main(string[] args)
        {
            // --CLI: attach to the running daemon and stream its logs to this console.
            // Must be checked before the mutex so we don't block the daemon's startup.
            if (Array.Exists(args, a => a.Equals("--CLI", StringComparison.OrdinalIgnoreCase)))
            {
                await RunCliMode();
                return;
            }

            bool isNewInstance;
            // Use a unique mutex name for your application
            using var mutex = new Mutex(true, "Global\\AsteriskZohoAppMutex", out isNewInstance);

            if (!isNewInstance)
            {
                Log.Logger.Error("Another instance of AsteriskZoho is already running. Exiting.");
                return; // Exit immediately
            }

            try
            {
                var configuration = BuildConfiguration(args);

                var builder = WebApplication.CreateBuilder(args);
                builder.Configuration.AddConfiguration(configuration);
                CallAlert.Configure(configuration["Ntfy:Url"]);

                builder.WebHost.UseUrls("http://0.0.0.0:5001");

                builder.Host.UseSerilog((_, config) =>
                {
                    config.ReadFrom.Configuration(configuration)
                          .Enrich.FromLogContext()
                          .WriteTo.Sink(new CliSink());
                });

                // ------------------------------------------------------------
                // Dependency Injection setup
                // ------------------------------------------------------------
                ConfigureServices(builder.Services, configuration);
                // ------------------------------------------------------------
                // ThreadPool settings for optimized performance
                // ------------------------------------------------------------
                ThreadPool.GetMinThreads(out var workerThreads, out var completionThreads);
                if (workerThreads < 16 || completionThreads < Environment.ProcessorCount * 4)
                {
                    ThreadPool.SetMinThreads(
                        Math.Max(16, Environment.ProcessorCount * 2),
                        Environment.ProcessorCount * 4
                    );
                }

// Single Sufficit AMI session (forked Manager with GenericUserEvent). No AsterNET/PeerStatus login.
                builder.Services.AddSingleton<IAmiChannelService, AmiChannelService>();
                builder.Services.AddSingleton<ICallHoldService, CallHoldService>();

                var app = builder.Build();

                var configuredPeerPrefix = app.Configuration["Pbx:LocalChannelPeerPrefix"];
                if (string.IsNullOrWhiteSpace(configuredPeerPrefix))
                {
                    // Deliberately NOT a real-looking tenant prefix (e.g. "EVOLVE"): a wrong but
                    // plausible default silently produces a wrong-but-plausible SIP peer name
                    // (SIP/EVOLVE101) for a misconfigured tenant, so failures show up downstream
                    // as "peer not found" with nothing pointing back at the missing config. This
                    // sentinel fails loudly and obviously instead.
                    const string peerPrefixWarning =
                        "[Startup] Pbx:LocalChannelPeerPrefix not configured — Local/ channel to SIP peer " +
                        "derivation will use the sentinel 'DEFAULTED' prefix and fail to resolve real peers. " +
                        "Set Pbx:LocalChannelPeerPrefix in appsettings.json for this tenant.";
                    Log.Logger.Warning(peerPrefixWarning);

                    // Fire-and-forget: msmtp talks to a remote SMTP server, and a missing/wrong
                    // Pbx config must not delay (or, if the relay is down, block) app startup.
                    // AdminNotify itself never throws, so this is safe to leave unawaited/unobserved.
                    _ = AdminNotify.SendAsync(
                        "AsteriskZoho: Pbx:LocalChannelPeerPrefix not configured",
                        $"{peerPrefixWarning}\r\n\r\nHost: {Environment.MachineName}");
                }
                AmiChannelService.LocalChannelPeerPrefix = configuredPeerPrefix ?? "DEFAULTED";

                var underSystemd = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("INVOCATION_ID"));
                if (underSystemd)
                {
                    Log.Logger.Information(
                        "[Startup] Hosted by systemd ({Unit}) — Kestrel http://0.0.0.0:5001",
                        Environment.GetEnvironmentVariable("SYSTEMD_EXEC_PID") != null
                            ? "AsteriskZoho.service"
                            : "unit");
                }
                else
                {
                    Log.Logger.Warning(
                        "[Startup] Not running under systemd. Production HTTP is AsteriskZoho.service → /opt/zoho/AsteriskZoho. " +
                        "Do not use `dotnet run` on this host: when that process exits, the proxy VM returns 502 for every callcontrol/clicktodial request. " +
                        "Deploy with ./deploy.sh and attach logs with /opt/zoho/AsteriskZoho --CLI.");
                }

		var helpers = app.Services.GetRequiredService<IHelpers>();
		_ = helpers.EnableZohoClickToDialAsync(syncFirst: true); // fire-and-forget on startup
		_ = helpers.EnableZohoCallControlAsync(syncFirst: false); // Fire-and-forget; sync users if needed

                // ------------------------------------------------------------
                // Core service resolution
                // ------------------------------------------------------------
                var httpClientFactory = app.Services.GetRequiredService<IHttpClientFactory>();
                var manager = app.Services.GetRequiredService<ManagerConnection>();
                var amiOpts = app.Services.GetRequiredService<IOptions<AmiSettings>>().Value;
                var amiChannels = app.Services.GetRequiredService<IAmiChannelService>();

                // ------------------------------------------------------------
                // Initial AMI connection setup (Sufficit ManagerConnection only)
                // ------------------------------------------------------------
                await TryConnectAmi(manager, amiOpts);
                await amiChannels.DetectTechnologyAsync();

                // ------------------------------------------------------------
                // Route mapping
                // ------------------------------------------------------------
                var databaseAccess = app.Services.GetRequiredService<IDatabaseAccess>();
                app.Use(async (ctx, next) =>
                {
                    Log.Logger.Information(
                        "[HTTP] {Method} {Path}{Query} cl={Len} ip={IP}",
                        ctx.Request.Method,
                        ctx.Request.Path.Value,
                        ctx.Request.QueryString.HasValue ? ctx.Request.QueryString.Value : "",
                        ctx.Request.ContentLength,
                        ctx.Connection.RemoteIpAddress);
                    await next();
                });
                app.UseSerilogRequestLogging();
		app.MapGetRoutes(configuration, Log.Logger, httpClientFactory, databaseAccess, amiChannels);
                app.MapPostRoutes(configuration, manager, databaseAccess);

                // ------------------------------------------------------------
                // Static file serving
                // ------------------------------------------------------------
                var staticContentTypes = new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider();
                staticContentTypes.Mappings[".avif"] = "image/avif";
                app.UseDefaultFiles();
                app.UseStaticFiles(new StaticFileOptions { ContentTypeProvider = staticContentTypes });

                // ------------------------------------------------------------
                // AMI event wiring (standard events + GenericUserEvent on same connection)
                // ------------------------------------------------------------
                // Multi-account token resolution (CallState.AccountCode from AMI AccountCode /
                // zoho_users.accountcode) is applied in NotifyZohoAsync → fields["accountcode"]
                // → NotifyZohoCallCoreAsync → GetValidAccessTokenCoreAsync(accountCode).
                var amiProcessor = app.Services.GetRequiredService<IAmiEventProcessor>();
                amiProcessor.WireAmiEvents(manager);

                // Start the CLI pipe server so `AsteriskZoho --CLI` can attach and stream logs.
                var appLifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
                CliPipeServer.Start(appLifetime.ApplicationStopping);

                await app.RunAsync();
            }
            catch (Exception ex)
            {
                Log.Logger.Fatal(ex, "Application failed to start");
                throw;
            }
            finally
            {
                Log.CloseAndFlush();
            }
        }

        private static async Task RunCliMode()
        {
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

            // Keep trying: when the daemon restarts, reconnect and pull history (incl. init).
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    Console.WriteLine("Connecting to AsteriskZoho daemon...");
                    using var socket = new System.Net.Sockets.Socket(
                        System.Net.Sockets.AddressFamily.Unix,
                        System.Net.Sockets.SocketType.Stream,
                        System.Net.Sockets.ProtocolType.Unspecified);

                    await socket.ConnectAsync(
                        new System.Net.Sockets.UnixDomainSocketEndPoint(CliPipeServer.SocketPath));

                    Console.WriteLine("Connected. History first (if any), then live logs — press Ctrl+C to exit.");
                    Console.WriteLine(new string('-', 60));

                    using var reader = new System.IO.StreamReader(
                        new System.Net.Sockets.NetworkStream(socket), System.Text.Encoding.UTF8);

                    while (!cts.IsCancellationRequested)
                    {
                        var line = await reader.ReadLineAsync(cts.Token);
                        if (line is null) break; // daemon closed socket (restart/shutdown)
                        Console.WriteLine(line);
                    }

                    if (cts.IsCancellationRequested) break;

                    Console.WriteLine();
                    Console.WriteLine(new string('-', 60));
                    Console.Error.WriteLine("Daemon disconnected — reconnecting in 1s...");
                    await Task.Delay(1000, cts.Token);
                }
                catch (System.Net.Sockets.SocketException)
                {
                    Console.Error.WriteLine("Could not connect: is AsteriskZoho running? Retrying in 2s...");
                    try { await Task.Delay(2000, cts.Token); }
                    catch (OperationCanceledException) { break; }
                }
                catch (OperationCanceledException) { break; }
                catch (IOException)
                {
                    Console.Error.WriteLine("Connection lost — reconnecting in 1s...");
                    try { await Task.Delay(1000, cts.Token); }
                    catch (OperationCanceledException) { break; }
                }
            }
        }

        /// <summary>
        /// Builds and loads configuration settings from files, environment variables, and command-line arguments.
        /// </summary>
        /// <param name="args">Command-line arguments.</param>
        /// <returns>Built configuration root.</returns>
        private static IConfigurationRoot BuildConfiguration(string[] args)
        {
            var configurationBuilder = new ConfigurationBuilder()
                .SetBasePath(AppContext.BaseDirectory);

            try
            {
                configurationBuilder.AddJsonFile("appsettings.json", optional: false, reloadOnChange: true);
                Log.Logger.Information("Loaded configuration from appsettings.json");
            }
            catch (Exception ex) when (ex is FormatException or InvalidDataException or FileNotFoundException)
            {
                Log.Logger.Warning(ex, "Failed to load appsettings.json, continuing with fallback configuration.");
            }

            configurationBuilder
                .AddJsonFile($"appsettings.{Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "Production"}.json",
                    optional: true, reloadOnChange: true)
                .AddEnvironmentVariables()
                .AddCommandLine(args);

            return configurationBuilder.Build();
        }

        /// <summary>
        /// Configures dependency injection for the application's services.
        /// </summary>
        /// <param name="services">The service collection to configure.</param>
        /// <param name="configuration">Configuration root.</param>
        private static void ConfigureServices(IServiceCollection services, IConfiguration configuration)
        {
            // ------------------------------------------------------------
            // Strongly-typed settings
            // ------------------------------------------------------------
            services.Configure<AmiSettings>(configuration.GetSection("Ami"));
            services.Configure<ZohoSettings>(configuration.GetSection("Zoho"));

            // ------------------------------------------------------------
            // Http clients
            // ------------------------------------------------------------
            // Per-attempt timeout is also applied in Helpers.SendZohoFormAsync (Polly);
            // keep client timeout as an outer safety net slightly above that.
            services.AddHttpClient("Zoho", client =>
            {
                client.Timeout = TimeSpan.FromSeconds(
                    configuration.GetValue("Zoho:HttpClientTimeoutSeconds", 30));
            });
            services.AddHttpClient();

            // ------------------------------------------------------------
            // Database (singleton + Init inside DI)
            // ------------------------------------------------------------
            services.AddSingleton<IDatabaseAccess>(_ =>
            {
                var cs = configuration["ConnectionStrings:MySql"]
                    ?? throw new InvalidOperationException("Missing ConnectionStrings:MySql");
                var db = new DatabaseAccess();
                db.Init(cs);
                return db;
            });

            // ------------------------------------------------------------
            // File/token system services
            // ------------------------------------------------------------
            services.AddSingleton<IFileSystem, FileSystem>();
            if (configuration.GetValue<bool>("Zoho:UseDbTokenStore", false))
            {
                services.AddSingleton<ITokenStore, DatabaseTokenStore>();
                services.AddSingleton<IZohoCredentialProvider, DatabaseCredentialProvider>();
            }
            else
            {
                services.AddSingleton<ITokenStore, FileSystemTokenStore>();
                services.AddSingleton<IZohoCredentialProvider, ConfigurationCredentialProvider>();
            }
            services.AddSingleton<ISecurityKeyProvider, FileSystemSecurityKeyProvider>();

            // ------------------------------------------------------------
            // In-memory caches + unified call tracking
            // ------------------------------------------------------------
            services.AddSingleton(Tracking);
            services.AddSingleton<IUserCache, InMemoryUserCache>();

            // ------------------------------------------------------------
            // Helpers and AMI (single AmiEventProcessor registration)
            // ------------------------------------------------------------
            services.AddSingleton<IHelpers, Helpers>();
            services.AddSingleton<AmiEventProcessor>();
            services.AddSingleton<IAmiEventProcessor>(sp => sp.GetRequiredService<AmiEventProcessor>());

            // ------------------------------------------------------------
            // Hosted Service: Zoho Token Refresher
            // ------------------------------------------------------------
            services.AddHostedService<ZohoTokenRefresher>();

            // ------------------------------------------------------------
            // ManagerConnection via DI factory (Sufficit — events/actions/reconnect)
            // ------------------------------------------------------------
            services.AddSingleton(sp =>
            {
                var ami = sp.GetRequiredService<IOptions<AmiSettings>>().Value;
                if (string.IsNullOrWhiteSpace(ami.Username) || string.IsNullOrWhiteSpace(ami.Password))
                    throw new InvalidOperationException(
                        "Ami:Username and Ami:Password must be set in configuration.");
                return new ManagerConnection(new ManagerConnectionParameters
                {
                    Address = ami.Host ?? "127.0.0.1",
                    Port = (uint)(ami.Port > 0 ? ami.Port : 51389),
                    Username = ami.Username,
                    Password = ami.Password,
                    UseMD5Authentication = ami.UseMD5Authentication,
                    KeepAlive = true
                });
            });

            // ------------------------------------------------------------
            // Background services
            // ------------------------------------------------------------
            services.AddHostedService<CallCleanupWorker>();
            services.AddHostedService<CallRecordWorker>();
            services.AddHostedService<VoicemailWorker>();
            services.AddHostedService<ZohoNotificationWorker>();
            services.AddHostedService<ZohoUserSyncWorker>();
            services.AddHostedService<AmiReconnectWorker>();
        }

        /// <summary>
        /// Attempts to connect to the Asterisk Manager Interface (AMI) with retry.
        /// </summary>
        /// <param name="manager">AMI manager connection instance.</param>
        /// <param name="amiOpts">AMI settings options.</param>
        private static async Task TryConnectAmi(ManagerConnection manager, AmiSettings amiOpts)
        {
            const int maxRetries = 3;
            for (var attempt = 1; attempt <= maxRetries; attempt++)
            {
                try
                {
                    // Login = TCP connect + challenge/MD5 auth. Connect() alone is not enough.
                    await AmiSession.EnsureAuthenticatedAsync(manager, CancellationToken.None);
                    Log.Logger.Information(
                        "[AMI] Connected and authenticated to {Host}:{Port} (user={User}, md5={Md5})",
                        amiOpts.Host, amiOpts.Port, amiOpts.Username, amiOpts.UseMD5Authentication);
                    return;
                }
                catch (Exception ex)
                {
                    Log.Logger.Error(ex, "[AMI] Attempt {Attempt}/{Max} failed to login to {Host}:{Port}", attempt, maxRetries, amiOpts.Host, amiOpts.Port);
                    if (attempt < maxRetries)
                        await Task.Delay(TimeSpan.FromSeconds(5 * attempt));
                }
            }
        }
    }
}
