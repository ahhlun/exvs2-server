using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Serilog;
using ServerInfinite.Common;
using ServerInfinite.Common.Validation;
using ServerInfinite.Middlewares;
using ServerInfinite.Models.Config;
using ServerInfinite.Persistence;

if (args.Length > 0 && args[0] == "friends-eligibility")
{
    Environment.Exit(ServerInfinite.Operator.FriendsEligibilityCli.Run(args[1..], Console.Out));
}

if (args.Length > 0 && args[0] == "friends-import")
{
    Environment.Exit(ServerInfinite.Operator.SharedFriendsImport.Run(args[1..], Console.Out));
}

// [2026-11-22 tag keys] `Server-Infinite tag-keys …` manages card server keys / invite codes and exits (docs/TAG-KEYS.md).
if (args.Length > 0 && args[0] == "tag-keys")
{
    Environment.Exit(ServerInfinite.Operator.TagKeysCli.Run(args[1..]));
}
// [2026-11-27 plan §6] `Server-Infinite identity show|rotate [--key PATH]`: the reply-signing / federation identity key.
// rotate keeps the old key as identity.prev so Clients that pinned it accept the new one (rotation proof); restart after.
if (args.Length > 0 && args[0] == "identity")
{
    Environment.Exit(ServerInfinite.Middlewares.IdentityCli.Run(args[1..], Directory.GetCurrentDirectory(), Console.Out));
}

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateBootstrapLogger();

Log.Information("+=====================================+");
Log.Information("+      SERVER-INFINITE FOR IBv13      +");
Log.Information("+            BY LAZYSHEEP             +");
Log.Information("+           VERSION: 1.2.0            +");
Log.Information("+        FORKED FROM EXVS2-POC        +");
Log.Information("+                                     +");
Log.Information("+ Disclaimer:                         +");
Log.Information("+ FREE SOFTWARE, BEWARE OF SCAMMERS!  +");
Log.Information("+ IF YOU PAID, YOU ARE BEING SCAMMED! +");
Log.Information("+=====================================+");

Log.Information("Server starting...");
var failed = false;

try
{
#if !LINUX_HOST
    DisclaimerMessageBox.Start();
#endif
    SQLitePCL.Batteries_V2.Init();
    
    // exvs2-lobbies 2026-11-18: --no-browser (don't open /setup in the browser) isn't a configuration key.
    var (cliArgs, noBrowserFlag) = ServerInfinite.Operator.SetupBrowser.StripFlag(args);
    var builder = WebApplication.CreateBuilder(cliArgs);

    // [2026-11-23 result-fixes] presence posts can stall on a slow cab / Wi-Fi link; the default min body rate
    // (240 B/s, 5s grace) was 500-ing /tag/presence mid-match. Relax it; do not disable the other limits.
    builder.WebHost.ConfigureKestrel(k =>
    {
        k.Limits.MinRequestBodyDataRate = new Microsoft.AspNetCore.Server.Kestrel.Core.MinDataRate(
            bytesPerSecond: 80, gracePeriod: TimeSpan.FromSeconds(30));
        k.Limits.MinResponseDataRate = new Microsoft.AspNetCore.Server.Kestrel.Core.MinDataRate(
            bytesPerSecond: 80, gracePeriod: TimeSpan.FromSeconds(30));
        // [2026-12-13 room data flood] close idle keep-alive connections sooner (default 130 s) so a burst of peer
        // connections can't sit around in CLOSE-WAIT / fill the backlog
        k.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(45);
        k.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(15);
    });
    
    const string configurationsDirectory = "Configurations";
    builder.Configuration.AddJsonFile($"{configurationsDirectory}/kestrel.json", optional: false)
        .AddJsonFile($"{configurationsDirectory}/log.json", optional: false)
        .AddJsonFile($"{configurationsDirectory}/server.json", optional: false)
        // exvs2-lobbies: re-add env vars after the json files so CardServerConfig__... overrides actually win
        .AddEnvironmentVariables();

    builder.Services.AddOptions<CardServerConfig>()
        .Bind(builder.Configuration.GetSection(CardServerConfig.CARD_SERVER_SECTION))
        .ValidateMiniValidation()
        .Validate(ServerInfinite.Common.Friends.SharedFriends.Valid, "Invalid Friends.Shared configuration. See docs/SHARED-FRIENDS.md.")
        .ValidateOnStart();

    // Add services to the container.
    builder.Host.UseSerilog((context, configuration) =>
    {
        configuration.WriteTo.Console().ReadFrom.Configuration(context.Configuration);
        // [2026-12-13 room data flood] per-request HttpClient lines ("Start processing / Sending HTTP request") for every
        // federation call were most of the journal: warnings only
        configuration.MinimumLevel.Override("System.Net.Http.HttpClient", Serilog.Events.LogEventLevel.Warning);
        // exvs2-lobbies: MaskCardSecretsInLog (default true) masks ChipId / AccessCode / SessionId log properties
        if (context.Configuration.GetValue<bool?>("CardServerConfig:MaskCardSecretsInLog") ?? true)
            configuration.Enrich.With(new ServerInfinite.Lobbies.Serilog.CardSecretMaskEnricher());
        // exvs2-lobbies security hardening: Security.MaskNetworkInLog (default true) masks public IPs and partner codes
        if (context.Configuration.GetValue<bool?>("CardServerConfig:Security:MaskNetworkInLog") ?? true)
            configuration.Enrich.With(new ServerInfinite.Lobbies.Serilog.NetworkMaskEnricher());
    });

    builder.Services.AddMediatR(cfg => {
        cfg.RegisterServicesFromAssembly(typeof(Program).Assembly);
    });
    builder.Services.AddControllers(o =>
        {
            o.Filters.Add<ServerInfinite.Middlewares.ProtobufExceptionFilter>();
            // [2026-11-22 tag keys] per-card-server keys only act for their own players
            o.Filters.Add<ServerInfinite.Middlewares.TagKeyScopeFilter>();
            o.Filters.Add<ServerInfinite.Middlewares.SharedFriendsFilter>(order: 1);
        })
        .AddProtoBufNet();

    builder.Services.AddDbContext<ServerDbContext>(options => 
        options.UseSqlite(
            new SqliteConnectionStringBuilder() { DataSource = "ServerInfinite.db" }.ConnectionString,
            o => o.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery)
        )
    );
    // Learn more about configuring Swagger/OpenAPI at https://aka.ms/aspnetcore/swashbuckle
    builder.Services.AddEndpointsApiExplorer();
    builder.Services.AddSwaggerGen();
    
    builder.Services.AddSingleton<ServerInfinite.Processor.Tracker.ITrackerCatalog>(sp =>
        new ServerInfinite.Processor.Tracker.TrackerCatalog(sp.GetRequiredService<IWebHostEnvironment>().WebRootFileProvider));
    builder.Services.AddMemoryCache();

    // exvs2-lobbies: in-process online matchmaking (EXPERIMENTAL, see OnlineMatchingConfigurations)
    builder.Services.AddSingleton<ServerInfinite.Matchmaking.INodeIdAllocator>(sp =>
    {
        var all = sp.GetRequiredService<IOptions<CardServerConfig>>().Value;
        var mm = all.OnlineMatching;
        var start = mm.FirstNodeId;
        // [2026-11-20 federation] per-server node id range so cross-server rooms never hold the same id twice
        if (all.Federation.Enabled && all.Federation.SharedQueues && all.Federation.NodeIdRanges)
        {
            var block = ServerInfinite.Matchmaking.PilotId.ServerId;
            if (block <= 0)
                block = ServerInfinite.Matchmaking.PilotId.Initialize(all.OnlineTag.ServerId,
                    string.IsNullOrWhiteSpace(all.OnlineTag.ServerIdFile) ? "tag_server_id.txt" : all.OnlineTag.ServerIdFile);
            start = Math.Max(start, ServerInfinite.Federation.FederationNode.NodeIdStart(block));
        }
        return new ServerInfinite.Matchmaking.FileNodeIdAllocator(mm.NodeIdStateFile, start);
    });
    builder.Services.AddSingleton(sp =>
    {
        var cfg = sp.GetRequiredService<IOptions<CardServerConfig>>().Value;
        var path = string.IsNullOrWhiteSpace(cfg.OnlineTag.InviteStateFile)
            ? "tag_invites.json"
            : cfg.OnlineTag.InviteStateFile;
        static TimeSpan? Days(double d) => d > 0 ? TimeSpan.FromDays(d) : null;
        return new ServerInfinite.Matchmaking.TagInviteStore(path)
        {
            OpenCodeTtl = Days(cfg.OnlineTag.OpenCodeExpiryDays),
            JoinedCodeTtl = Days(cfg.OnlineTag.JoinedCodeExpiryDays),
        };
    });
    // [2026-11-22 tag keys] per-card-server keys, invite codes and pilot claims (docs/TAG-KEYS.md)
    builder.Services.AddSingleton(sp =>
    {
        var t = sp.GetRequiredService<IOptions<CardServerConfig>>().Value.OnlineTag;
        return new ServerInfinite.Matchmaking.TagKeyStore(string.IsNullOrWhiteSpace(t.TagKeyStateFile) ? "tag_keys.json" : t.TagKeyStateFile)
        {
            MaxKeys = t.MaxKeys,
            PilotClaimIdle = t.PilotClaimIdleDays > 0 ? TimeSpan.FromDays(t.PilotClaimIdleDays) : null,
            // [2026-11-24 security audit H1/M3]
            MaxClaimsPerKey = Math.Max(0, t.MaxPilotClaimsPerKey),
            MaxPilotClaims = Math.Max(0, t.MaxPilotClaims),
            MaxKeysPerSource = Math.Max(0, t.MaxKeysPerSource),
            PruneUnusedKeysAfter = t.PruneUnusedKeysDays > 0 ? TimeSpan.FromDays(t.PruneUnusedKeysDays) : null,
            MaxPilotsPerCard = Math.Max(0, t.MaxPilotsPerCard),
        };
    });
    builder.Services.AddSingleton<ServerInfinite.Matchmaking.NonceCache>();   // [2026-11-24 security audit H1] card proofs
    builder.Services.AddHttpClient("tag-invites");
    builder.Services.AddSingleton<ServerInfinite.Common.TagInvites.ITagInviteClient>(sp =>
    {
        var cfg = sp.GetRequiredService<IOptions<CardServerConfig>>().Value;
        var url = ServerInfinite.Matchmaking.TagInviteUrl.Resolve(cfg.OnlineTag.InviteUrl, cfg.OnlineMatching.MatchUrl);
        if (string.IsNullOrEmpty(url))
            return new ServerInfinite.Common.TagInvites.InProcessTagInviteClient(
                sp.GetRequiredService<ServerInfinite.Matchmaking.TagInviteStore>(),
                sp.GetRequiredService<ServerInfinite.Matchmaking.Matchmaker>());
        var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient("tag-invites");
        sp.GetRequiredService<ServerInfinite.Operator.OutboundTagSecret>().Track(http);
        return new ServerInfinite.Common.TagInvites.HttpTagInviteClient(http, url, cfg.OnlineTag.TagSecret);
    });
    // exvs2-lobbies 2026-11-17: Custom Match rooms (store lives with /tag; card servers use /tag/rooms or LocalStore)
    builder.Services.AddSingleton(sp =>
    {
        var cr = sp.GetRequiredService<IOptions<CardServerConfig>>().Value.CustomRooms;
        var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("CustomRooms");
        var zone = TimeZoneInfo.Local;
        if (!string.IsNullOrWhiteSpace(cr.TimeZone))
        {
            try { zone = TimeZoneInfo.FindSystemTimeZoneById(cr.TimeZone.Trim()); }
            catch (Exception) { logger.LogWarning("CustomRooms.TimeZone {Zone} not found; using the local zone", cr.TimeZone); }
        }
        return new ServerInfinite.Matchmaking.CustomRoomStore(string.IsNullOrWhiteSpace(cr.StateFile) ? "custom_rooms.json" : cr.StateFile)
        {
            Zone = zone,
            DayResetHour = Math.Clamp(cr.DayResetHour, 0, 23),
            DefaultMemberLimit = Math.Clamp(cr.MaxMembers, 2u, ServerInfinite.Matchmaking.CustomRoomStore.MaxMemberLimit),
            MaxRoomsPerOwner = Math.Max(1, cr.MaxRoomsPerOwner),
            MaxRoomsPerPilot = Math.Max(1, cr.MaxRoomsPerPilot),
            DefaultClassIdMin = Math.Clamp(cr.ClassIdMin, ServerInfinite.Matchmaking.CustomRoomLimits.ClassMin, ServerInfinite.Matchmaking.CustomRoomLimits.ClassMax),
            DefaultClassIdMax = Math.Clamp(cr.ClassIdMax, ServerInfinite.Matchmaking.CustomRoomLimits.ClassMin, ServerInfinite.Matchmaking.CustomRoomLimits.ClassMax),
            Log = m => logger.LogInformation("{Message}", m),
        };
    });
    builder.Services.AddHttpClient("custom-rooms");
    builder.Services.AddScoped<ServerInfinite.Handlers.UI.CustomRooms.CustomRoomsUiService>();
    // [2026-11-23 room federation] the store plus forwarding to the home peer of another server's room (docs/ROOM-FEDERATION.md)
    builder.Services.AddSingleton(sp =>
    {
        var cfg = sp.GetRequiredService<IOptions<CardServerConfig>>().Value;
        var store = sp.GetRequiredService<ServerInfinite.Matchmaking.CustomRoomStore>();
        var f = cfg.Federation;
        var on = f.Enabled && f.SharedQueues && f.SharedRooms;
        var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("CustomRooms");
        if (on)
        {
            // new room ids carry this server's wire block, so every peer knows the room's home
            store.HomeBlock = () => (uint)Math.Max(0, ServerInfinite.Matchmaking.PilotId.ServerId);
        }
        return new ServerInfinite.Federation.FedRooms(store, on ? sp.GetRequiredService<ServerInfinite.Federation.FederationNode>() : null, on,
            m => log.LogInformation("{Message}", m));
    });
    builder.Services.AddSingleton<ServerInfinite.Matchmaking.ICustomRoomClient>(sp =>
    {
        var cfg = sp.GetRequiredService<IOptions<CardServerConfig>>().Value;
        var url = cfg.CustomRooms.LocalStore ? null : ServerInfinite.Matchmaking.TagInviteUrl.Resolve(cfg.OnlineTag.InviteUrl, cfg.OnlineMatching.MatchUrl);
        if (string.IsNullOrEmpty(url))
            return sp.GetRequiredService<ServerInfinite.Federation.FedRooms>();
        var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient("custom-rooms");
        sp.GetRequiredService<ServerInfinite.Operator.OutboundTagSecret>().Track(http);
        return new ServerInfinite.Common.CustomRooms.HttpCustomRoomClient(http, url, cfg.OnlineTag.TagSecret);
    });
    // exvs2-lobbies 2026-11-18: WebUI server browser, LM list with seats and LM picker for the LM relay hub
    // [2026-11-19] With a managed hub (LmHub.Managed), empty LmBrowser hub fields use the managed hub's (LmBrowserDefaults).
    ServerInfinite.Models.Config.LmBrowserConfigurations EffectiveLmBrowser(IServiceProvider sp)
    {
        var c = sp.GetRequiredService<IOptions<CardServerConfig>>().Value;
        return ServerInfinite.LmHubAdmin.LmBrowserDefaults.Effective(c.LmBrowser, c.LmHub, builder.Environment.ContentRootPath);
    }
    builder.Services.AddHttpClient("lm-hub");
    builder.Services.AddHttpClient("server-browser");
    builder.Services.AddSingleton(sp =>
    {
        var lb = EffectiveLmBrowser(sp);
        var source = ServerInfinite.LmRelay.LmHubSourceFactory.Create(lb,
            () => sp.GetRequiredService<IHttpClientFactory>().CreateClient("lm-hub"));
        return new ServerInfinite.LmRelay.LmDirectory(source, TimeSpan.FromSeconds(Math.Clamp(lb.RefreshSeconds, 3, 300)));
    });
    builder.Services.AddSingleton(sp =>
    {
        var lb = sp.GetRequiredService<IOptions<CardServerConfig>>().Value.LmBrowser;
        var keyFile = string.IsNullOrWhiteSpace(lb.PairSecretFile) ? "lm_pair_secret.txt" : lb.PairSecretFile;
        return new ServerInfinite.LmRelay.LmPreferenceStore(string.IsNullOrWhiteSpace(lb.PreferenceFile) ? "lm_prefs.json" : lb.PreferenceFile,
            ServerInfinite.LmRelay.LmPreferenceStore.LoadOrCreateKey(keyFile));
    });
    builder.Services.AddSingleton<ServerInfinite.LmRelay.PrivateCodeLimiter>();
    builder.Services.AddSingleton<ServerInfinite.LmRelay.ISeatControl>(sp =>
        ServerInfinite.LmRelay.CliSeatControl.Create(EffectiveLmBrowser(sp)));
    builder.Services.AddSingleton(sp =>
    {
        var cfg = sp.GetRequiredService<IOptions<CardServerConfig>>().Value;
        var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient("server-browser");
        return new ServerInfinite.LmRelay.ServerBrowserService(http, cfg.LmBrowser.ServerBrowser,
            cfg.OnlineMatching.Enabled ? cfg.OnlineMatching.MatchUrl : null);
    });
    builder.Services.AddScoped<ServerInfinite.Handlers.UI.LmBrowser.LmBrowserUiService>();
    // exvs2-lobbies 2026-11-19: the relay hub's LM catalog (lms.json) editor and the optional managed hub (docs/LM-HUB.md)
    builder.Services.AddSingleton(sp => new ServerInfinite.LmHubAdmin.LmHubProcess(
        () => sp.GetRequiredService<ServerInfinite.LmHubAdmin.LmHubService>().HubConfig,
        () => sp.GetRequiredService<ServerInfinite.LmHubAdmin.LmHubService>().BrowserConfig,
        builder.Environment.ContentRootPath, sp.GetRequiredService<ILogger<ServerInfinite.LmHubAdmin.LmHubProcess>>()));
    builder.Services.AddHostedService(sp => sp.GetRequiredService<ServerInfinite.LmHubAdmin.LmHubProcess>());
    builder.Services.AddSingleton(sp => new ServerInfinite.LmHubAdmin.LmHubService(
        sp.GetRequiredService<ServerInfinite.Operator.ServerJsonStore>(), sp.GetRequiredService<IOptions<CardServerConfig>>(),
        sp.GetRequiredService<ServerInfinite.LmHubAdmin.LmHubProcess>(), builder.Environment.ContentRootPath,
        sp.GetRequiredService<ILogger<ServerInfinite.LmHubAdmin.LmHubService>>()));
    // exvs2-lobbies 2026-11-18: first-run web setup and operator Settings (docs/WEBUI-LAUNCHER-PARITY.md)
    var serverJsonPath = Path.Combine(builder.Environment.ContentRootPath, configurationsDirectory, "server.json");
    builder.Services.AddSingleton(new ServerInfinite.Operator.ServerJsonStore(serverJsonPath));
    builder.Services.AddSingleton(sp => new ServerInfinite.Operator.OperatorAccess(sp.GetRequiredService<IOptions<CardServerConfig>>()));
    builder.Services.AddSingleton<ServerInfinite.Operator.IImageLabeler, ServerInfinite.Operator.NotBuiltImageLabeler>(); // STUB until the labeler exists
    builder.Services.AddSingleton<ServerInfinite.Operator.OutboundTagSecret>();
    builder.Services.AddSingleton(sp => new ServerInfinite.Operator.OperatorSettingsService(
        sp.GetRequiredService<ServerInfinite.Operator.ServerJsonStore>(), sp.GetRequiredService<IOptions<CardServerConfig>>(),
        sp.GetRequiredService<ServerInfinite.Operator.OperatorAccess>(), sp.GetRequiredService<ServerInfinite.Operator.IImageLabeler>(),
        sp.GetRequiredService<ILogger<ServerInfinite.Operator.OperatorSettingsService>>(),
        sp.GetRequiredService<ServerInfinite.LmRelay.ServerBrowserService>(),
        sp.GetRequiredService<ServerInfinite.Operator.OutboundTagSecret>()));
    // exvs2-lobbies 2026-11-19: operator game folders editor, and the server browser's "Add server" check
    builder.Services.AddSingleton<ServerInfinite.GameFolders.ICabProcessCheck, ServerInfinite.GameFolders.CabProcessCheck>();
    builder.Services.AddSingleton(sp => new ServerInfinite.GameFolders.GameFoldersService(
        sp.GetRequiredService<ServerInfinite.Operator.ServerJsonStore>(), sp.GetRequiredService<IOptions<CardServerConfig>>(),
        sp.GetRequiredService<ServerInfinite.GameFolders.ICabProcessCheck>(),
        sp.GetRequiredService<ILogger<ServerInfinite.GameFolders.GameFoldersService>>(),
        () => sp.GetService<Microsoft.AspNetCore.Hosting.Server.IServer>()?.Features
            .Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()?.Addresses));
    builder.Services.AddSingleton(new ServerInfinite.LmRelay.StatusProbe());
    builder.Services.AddSingleton(new ServerInfinite.LmRelay.PerMinuteLimiter());
    // exvs2-lobbies 2026-11-15: friend requests / block lists (store lives with /tag; card servers use /tag/friends)
    builder.Services.AddSingleton(sp =>
    {
        var cfg = sp.GetRequiredService<IOptions<CardServerConfig>>().Value;
        var f = cfg.Friends;
        var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Friends");
        return new ServerInfinite.Matchmaking.FriendStore(string.IsNullOrWhiteSpace(f.StateFile) ? "friends.json" : f.StateFile)
        {
            Tags = sp.GetRequiredService<ServerInfinite.Matchmaking.TagInviteStore>(),
            AutoTagTeam = f.AutoCreateTagTeam,
            MaxFriends = Math.Max(1, f.MaxFriends),
            MaxBlocked = Math.Max(1, f.MaxBlocked),
            MaxOutgoing = Math.Max(1, f.MaxOutgoingRequests),
            MaxIncoming = Math.Max(1, f.MaxIncomingRequests),
            PendingTtl = f.PendingExpiryDays > 0 ? TimeSpan.FromDays(f.PendingExpiryDays) : null,
            Log = m => logger.LogInformation("{Message}", m),
            // [2026-11-23] friends list profileKey: only when that player is sharing (PlayerProfileStore.KeyOf)
            ProfileKeyOf = sp.GetRequiredService<ServerInfinite.Matchmaking.PlayerProfileStore>().KeyOf,
        };
    });
    builder.Services.AddHttpClient("friends");
    builder.Services.AddHttpClient("shared-friends").ConfigurePrimaryHttpMessageHandler(() =>
        new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
    builder.Services.AddSingleton<ServerInfinite.Common.Friends.SharedFriendAuthority>();
    builder.Services.AddSingleton<ServerInfinite.Common.Friends.SharedFriendReadCache>();
    builder.Services.AddScoped<ServerInfinite.Handlers.UI.Friends.FriendsUiService>();
    builder.Services.AddSingleton<ServerInfinite.Matchmaking.IFriendClient>(sp =>
    {
        var cfg = sp.GetRequiredService<IOptions<CardServerConfig>>().Value;
        if (ServerInfinite.Common.Friends.SharedFriends.Active(cfg))
            return new ServerInfinite.Common.Friends.ProofRequiredFriendClient();
        var url = ServerInfinite.Matchmaking.TagInviteUrl.Resolve(cfg.OnlineTag.InviteUrl, cfg.OnlineMatching.MatchUrl);
        if (string.IsNullOrEmpty(url))
            return new ServerInfinite.Matchmaking.InProcessFriendClient(sp.GetRequiredService<ServerInfinite.Matchmaking.FriendStore>());
        var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient("friends");
        sp.GetRequiredService<ServerInfinite.Operator.OutboundTagSecret>().Track(http);
        return new ServerInfinite.Common.Friends.HttpFriendClient(http, url, cfg.OnlineTag.TagSecret);
    });
    builder.Services.AddSingleton(sp =>
    {
        var f = sp.GetRequiredService<IOptions<CardServerConfig>>().Value.Friends;
        return new ServerInfinite.Lobbies.FriendOutbox(string.IsNullOrWhiteSpace(f.OutboxFile) ? "friends_outbox.json" : f.OutboxFile);
    });
    // last played from saved versus results (SaveVsmOnResult / SaveVsmResult partner + foes) -> /tag/friends/played
    builder.Services.AddSingleton(sp =>
    {
        var cfg = sp.GetRequiredService<IOptions<CardServerConfig>>().Value.Friends;
        var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Friends");
        return new ServerInfinite.Lobbies.FriendPlayedReporter(
            cfg.Enabled && cfg.TrackLastPlayed ? sp.GetRequiredService<ServerInfinite.Matchmaking.IFriendClient>() : null,
            m => logger.LogInformation("{Message}", m));
    });
    // exvs2-lobbies 2026-11-16: global Class / Mix leaderboards (store lives with /tag; card servers use /tag/leaderboard)
    builder.Services.AddSingleton(sp =>
    {
        var lb = sp.GetRequiredService<IOptions<CardServerConfig>>().Value.Leaderboard;
        var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Leaderboard");
        return new ServerInfinite.Matchmaking.LeaderboardStore(string.IsNullOrWhiteSpace(lb.StateFile) ? "leaderboard.json" : lb.StateFile)
        {
            AcceptSubmissions = lb.Enabled && lb.AcceptSubmissions,
            Region = lb.RegionName ?? "",
            MinMatches = Math.Max(1, lb.MinMatches),
            ShowProvisional = lb.ShowProvisional,
            MaxRows = Math.Clamp(lb.MaxRows, 1, 1000),
            MinSubmitInterval = TimeSpan.FromSeconds(Math.Max(0, lb.MinSubmitIntervalSeconds)),
            MaxEntriesPerSubmit = Math.Max(1, lb.MaxEntriesPerSubmit),
            MaxEntriesPerServer = Math.Max(1, lb.MaxEntriesPerServer),
            MaxTotalEntries = Math.Max(1, lb.MaxTotalEntries),
            MaxServers = Math.Max(1, lb.MaxServers),
            EntryTtl = lb.EntryExpiryDays > 0 ? TimeSpan.FromDays(lb.EntryExpiryDays) : null,
            MaxClockSkew = TimeSpan.FromMinutes(Math.Max(0, lb.MaxClockSkewMinutes)),
            MaxSnapshotAge = TimeSpan.FromHours(Math.Max(0.1, lb.MaxSnapshotAgeHours)),
            Log = m => logger.LogInformation("{Message}", m),
        };
    });
    builder.Services.AddHttpClient("leaderboard");
    builder.Services.AddSingleton<ServerInfinite.Matchmaking.ILeaderboardClient>(sp =>
    {
        var cfg = sp.GetRequiredService<IOptions<CardServerConfig>>().Value;
        var url = ServerInfinite.Matchmaking.TagInviteUrl.Resolve(cfg.OnlineTag.InviteUrl, cfg.OnlineMatching.MatchUrl);
        if (string.IsNullOrEmpty(url))
            return new ServerInfinite.Matchmaking.InProcessLeaderboardClient(sp.GetRequiredService<ServerInfinite.Matchmaking.LeaderboardStore>());
        var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient("leaderboard");
        sp.GetRequiredService<ServerInfinite.Operator.OutboundTagSecret>().Track(http);
        return new ServerInfinite.Common.Leaderboard.HttpLeaderboardClient(http, url, cfg.OnlineTag.TagSecret);
    });
    builder.Services.AddSingleton(sp =>
    {
        var lb = sp.GetRequiredService<IOptions<CardServerConfig>>().Value.Leaderboard;
        return new ServerInfinite.Leaderboards.LeaderboardIdentity(
            string.IsNullOrWhiteSpace(lb.SaltFile) ? "leaderboard_salt.txt" : lb.SaltFile,
            string.IsNullOrWhiteSpace(lb.HiddenFile) ? "leaderboard_hidden.json" : lb.HiddenFile,
            lb.HideNamesByDefault);
    });
    builder.Services.AddSingleton<ServerInfinite.Leaderboards.LeaderboardSubmitter>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<ServerInfinite.Leaderboards.LeaderboardSubmitter>());
    builder.Services.AddSingleton(sp =>
    {
        var cfg = sp.GetRequiredService<IOptions<CardServerConfig>>().Value;
        var mm = cfg.OnlineMatching;
        var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Matchmaker");
        var alloc = sp.GetRequiredService<ServerInfinite.Matchmaking.INodeIdAllocator>();
        var invites = sp.GetRequiredService<ServerInfinite.Matchmaking.TagInviteStore>();
        var fill = ServerInfinite.Federation.FederationFillPolicy.PreferCrossServerHumans(
            mm.FillAfterSeconds, cfg.Federation.Enabled && cfg.Federation.SharedQueues, cfg.Federation.CrossServerAfterSeconds, out var raised);
        if (raised)
        {
            logger.LogWarning("Federation: raising FillAfterSeconds from {Was}s to {Fill}s so CrossServerAfterSeconds ({Cross}s) can offer humans before a CPU fill",
                mm.FillAfterSeconds, fill, cfg.Federation.CrossServerAfterSeconds);
            mm.FillAfterSeconds = fill;
        }
        if (!ServerInfinite.Matchmaking.ClientVersionGate.IsValidMinimum(cfg.NetcodeCheck.MinClientVersion))
            logger.LogWarning("NetcodeCheck.MinClientVersion '{Value}' is not a version like 0.1.0-pre.12; no minimum Client version is enforced", cfg.NetcodeCheck.MinClientVersion);
        else if (!string.IsNullOrWhiteSpace(cfg.NetcodeCheck.MinClientVersion))
            logger.LogInformation("NetcodeCheck.MinClientVersion: Clients below {Min} are refused", cfg.NetcodeCheck.MinClientVersion.Trim());
        logger.LogInformation("PAIR-REUNION-CONFIG enabled={Enabled} window_s={WindowSeconds} legacy_hold_s={LegacyHoldSeconds} cpu_partner_cancel_s={CpuCancelSeconds}",
            mm.PairReunionEnabled, mm.PairReunionWindowSeconds, mm.PairReentryHoldSeconds, mm.CpuPartnerCancelSeconds);
        return new ServerInfinite.Matchmaking.Matchmaker(fill, mm.AllowPartialRooms,
            mm.SoftAttributeWaitSeconds, mm.ShuffleSeed)
        {
            Invites = invites,
            // [2026-12-09 relay fallback] per-room UDP relay (Relay.*, on by default)
            Relay = ServerInfinite.RelayFallback.RelayService.Create(cfg, builder.Environment.ContentRootPath,
                message => logger.LogInformation("{Message}", message), message => logger.LogWarning("{Message}", message)),
            FirstRoomId = ServerInfinite.Matchmaking.Matchmaker.LocalRoomSeed(DateTimeOffset.UtcNow.ToUnixTimeSeconds()),   // [fed-release]
            Log = message => logger.LogInformation("{Message}", message),
            Warn = message => logger.LogWarning("{Message}", message),
            Verbose = mm.VerboseLog,
            CpuStandIns = mm.CpuStandInSeats,
            HumansVsCpu = mm.HumansTeamVsCpu,
            LoneTeamVsCpu = mm.LoneTeamVsCpu,
            NoCpuPartner = mm.NoCpuPartner,
            ContinuePairMode = ServerInfinite.Matchmaking.Matchmaker.ParseContinuePairMode(mm.ContinuePairMode),
            ContinuePairSeconds = mm.ContinuePairSeconds,
            ContinuePairAfterCpuSeconds = mm.ContinuePairAfterCpuSeconds,
            ContinuePairScope = ServerInfinite.Matchmaking.Matchmaker.ParseContinuePairScope(mm.ContinuePairScope),
            CpuPartnerCancelSeconds = mm.CpuPartnerCancelSeconds,
            PlaceCpuPartnerTeams = mm.PlaceCpuPartnerTeams,
            SoloPairVsCpuSeconds = mm.SoloPairVsCpuSeconds,
            SoloPairReturnWaitSeconds = mm.SoloPairReturnWaitSeconds,
            SoloPairRegroupSeconds = mm.SoloPairRegroupSeconds,
            CrossWorldTeamRooms = mm.CrossWorldTeamRooms,
            PairNeverCpu = mm.PairNeverCpu,
            PairCpuFallbackSeconds = mm.PairCpuFallbackSeconds,
            PairPracticeSearch = mm.PairPracticeSearch,
            PairPracticeDwellSeconds = mm.PairPracticeDwellSeconds,
            SamePublicIpUseLan = mm.SamePublicIpUseLan,
            ShuffleHoldForMerge = mm.ShuffleHoldForMerge,
            ClassMergeWhenThin = mm.ClassMergeWhenThin,
            ClassMergeAfterSeconds = mm.ClassMergeAfterSeconds,
            ClassMergeWidenSeconds = mm.ClassMergeWidenSeconds,
            ClassMergeMaxDistance = mm.ClassMergeMaxDistance,
            PairHoldMaxSeconds = mm.PairHoldMaxSeconds,
            PairSearchLog = mm.PairSearchLog || mm.PairNeverCpu || mm.PairCpuFallbackSeconds == 0 || mm.PairPracticeSearch,
            PairCancelQuarantineSeconds = mm.PairCancelQuarantineSeconds,
            TeamUpCancelGraceSeconds = mm.TeamUpCancelGraceSeconds,
            TeamUpWaitPracticeRoster = mm.TeamUpWaitPracticeRoster,
            TeamUpWaitPracticeCpuBattle = mm.TeamUpWaitPracticeCpuBattle,
            RematchCooldownSeconds = mm.RematchCooldownSeconds,
            RoomEndLog = mm.LogRoomEnd,
            RoomEndTimeoutSeconds = mm.RoomEndTimeoutSeconds,
            Realms = ServerInfinite.Matchmaking.NetDiag.ParseRealms(mm.NetworkRealms),
            InStoreScope = mm.InStoreScope,
            ShopKeys = ServerInfinite.Matchmaking.NetDiag.ParseShopKeys(mm.ShopKeys),
            FillTimerMode = ServerInfinite.Matchmaking.Matchmaker.ParseFillTimerMode(mm.FillTimerMode),
            MaxFillWait = mm.MaxFillWaitSeconds,
            InStoreFillAfter = mm.InStoreFillAfterSeconds,
            InStoreMaxFillWait = mm.InStoreMaxFillWaitSeconds,
            OneOnOneWorlds = ServerInfinite.Matchmaking.Matchmaker.ParseWorlds(mm.OneOnOneWorlds),
            // [2026-12-08 presence] the player list keeps a cab waiting in practice listed as searching between two searches
            SearchHoldSeconds = Math.Max(0, sp.GetRequiredService<IOptions<CardServerConfig>>().Value.PlayerList.SearchHoldSeconds),
            CustomRoomFesRule = id => sp.GetService<ServerInfinite.Matchmaking.CustomRoomStore>()?.GetById(id)?.FesRuleType,
            // [2026-11-23 room federation] home side: a peer's search for one of our rooms only while the room is open
            FedRoomOpenHere = id => sp.GetService<ServerInfinite.Matchmaking.CustomRoomStore>()?.GetById(id) is { } r && r.ExpiresUtc > DateTime.UtcNow,
            StaleAfter = Math.Max(3 * Math.Max(1u, mm.PollingIntervalSeconds), mm.StaleAfterSeconds),
            // [2026-11-22 bug hunt] hold back (not drop) a unit with a cabinet silent for 2 polls + 2 s, at least half of StaleAfter
            MatchFresh = Math.Min(Math.Max(3 * Math.Max(1u, mm.PollingIntervalSeconds), mm.StaleAfterSeconds),
                Math.Max(2.0 * Math.Max(1u, mm.PollingIntervalSeconds) + 2, mm.StaleAfterSeconds / 2)),
            PostMatchWindow = mm.LogPostMatchTraffic ? 1800 : 0,
            FirstNodeThisRun = (alloc as ServerInfinite.Matchmaking.FileNodeIdAllocator)?.FirstThisRun ?? 0,
            BindNodesToSource = sp.GetRequiredService<IOptions<CardServerConfig>>().Value.Security.BindMatchNodesToSourceIp,
            Events = sp.GetRequiredService<ServerInfinite.Lobbies.IEventSink>() is { Enabled: true } sink ? sink.Emit : null,
            RoomFetchWarnSeconds = sp.GetRequiredService<IOptions<CardServerConfig>>().Value.StructuredLog.Gaps.RoomFetchSeconds,
            ConnFilterEnabled = sp.GetRequiredService<IOptions<CardServerConfig>>().Value.ConnectionFilter.Enabled,
            ConnFilterWidenAfter = sp.GetRequiredService<IOptions<CardServerConfig>>().Value.ConnectionFilter.WidenAfterSeconds,
            ConnFilterWidenSteps = sp.GetRequiredService<IOptions<CardServerConfig>>().Value.ConnectionFilter.Steps(),
            ConnFilterMaxPairRttMs = sp.GetRequiredService<IOptions<CardServerConfig>>().Value.ConnectionFilter.MaxPairRttMs,
            // [2026-11-23 ping tiebreak]
            PingTiebreak = sp.GetRequiredService<IOptions<CardServerConfig>>().Value.ConnectionFilter.PingTiebreak,
            PingTiebreakBucketMs = sp.GetRequiredService<IOptions<CardServerConfig>>().Value.ConnectionFilter.PingTiebreakBucketMs,
            PingTiebreakMaxWaitSeconds = sp.GetRequiredService<IOptions<CardServerConfig>>().Value.ConnectionFilter.PingTiebreakMaxWaitSeconds,
            // [2026-11-29 ping-aware pairing]
            PingAwarePairing = sp.GetRequiredService<IOptions<CardServerConfig>>().Value.ConnectionFilter.PingAwarePairing,
            PingAwareStartMs = sp.GetRequiredService<IOptions<CardServerConfig>>().Value.ConnectionFilter.PingAwareStartMs,
            PingAwareRelaxMsPerSecond = sp.GetRequiredService<IOptions<CardServerConfig>>().Value.ConnectionFilter.PingAwareRelaxMsPerSecond,
            PingAwareMaxMs = sp.GetRequiredService<IOptions<CardServerConfig>>().Value.ConnectionFilter.PingAwareMaxMs,
            PingAwareMaxWaitSeconds = sp.GetRequiredService<IOptions<CardServerConfig>>().Value.ConnectionFilter.PingAwareMaxWaitSeconds,
            PingAwarePeerTtlSeconds = sp.GetRequiredService<IOptions<CardServerConfig>>().Value.ConnectionFilter.PingAwarePeerTtlSeconds,
            // [2026-12-13 ping limit] hard cap on a measured cab-to-cab ping (0 = off)
            PingHardCapMs = sp.GetRequiredService<IOptions<CardServerConfig>>().Value.ConnectionFilter.PingHardCapMs,
            ConnectionOf = pilot => sp.GetRequiredService<ServerInfinite.Matchmaking.ConnectionFilterService>().Lookup(pilot),
            // [2026-12-06] netcode settings fingerprint from fresh presence: different values never share a match
            // [2026-12-06 netcode active] exe / netcode check reported with each card's presence: a reported false never queues
            NetcodeStatusOf = pilot => sp.GetRequiredService<ServerInfinite.Matchmaking.PlayerPresenceStore>().NetStatusOf(pilot,
                System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency,
                sp.GetRequiredService<IOptions<CardServerConfig>>().Value.PlayerList.PresenceTtlSeconds),
            RequireNetcodeActive = sp.GetRequiredService<IOptions<CardServerConfig>>().Value.NetcodeCheck.RequireNetcodeActive,
            RequireFileChecks = sp.GetRequiredService<IOptions<CardServerConfig>>().Value.NetcodeCheck.RequireFileChecks,
            // [2026-12-13] lowest Client version that may search ("" = off); an unreadable setting counts as off (warned at startup below)
            MinClientVersion = ServerInfinite.Matchmaking.ClientVersionGate.IsValidMinimum(sp.GetRequiredService<IOptions<CardServerConfig>>().Value.NetcodeCheck.MinClientVersion)
                ? (sp.GetRequiredService<IOptions<CardServerConfig>>().Value.NetcodeCheck.MinClientVersion ?? "").Trim() : "",
            RequireRemoteNetcode = sp.GetRequiredService<IOptions<CardServerConfig>>().Value.NetcodeCheck.RequireRemoteNetcode,
            NetcodeProfileOf = pilot => sp.GetRequiredService<ServerInfinite.Matchmaking.PlayerPresenceStore>().NetcodeOf(pilot,
                System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency,
                sp.GetRequiredService<IOptions<CardServerConfig>>().Value.PlayerList.PresenceTtlSeconds),
            // [2026-12-05 hook lock] off by default; hook keys come from card-server presence
            HookLockEnabled = sp.GetRequiredService<IOptions<CardServerConfig>>().Value.HookLock.Enabled,
            HookLockIncludeGameDlls = sp.GetRequiredService<IOptions<CardServerConfig>>().Value.HookLock.IncludeGameDlls,
            HookKeyOf = pilot => sp.GetRequiredService<ServerInfinite.Matchmaking.PlayerPresenceStore>().HookKeyOf(pilot, System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency,
                sp.GetRequiredService<IOptions<CardServerConfig>>().Value.PlayerList.PresenceTtlSeconds),   // [2026-12-07] the same freshness window as the other presence rules
            HookDllsOf = pilot => sp.GetRequiredService<ServerInfinite.Matchmaking.PlayerPresenceStore>().DllsOf(pilot, System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency,
                sp.GetRequiredService<IOptions<CardServerConfig>>().Value.PlayerList.PresenceTtlSeconds),
            // [2026-12-07] router port mapping from fresh presence: only for the room-failure log line
            PortMapOf = pilot => sp.GetRequiredService<ServerInfinite.Matchmaking.PlayerPresenceStore>().PortMapOf(pilot,
                System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency,
                sp.GetRequiredService<IOptions<CardServerConfig>>().Value.PlayerList.PresenceTtlSeconds),
            // [2026-12-07] repeat-failure bench
            BenchSeconds = mm.BenchSeconds,
            BenchMaxSeconds = mm.BenchMaxSeconds,                     // [2026-12-11 bench steps]
            BenchStrikes = mm.BenchStrikes,
            BenchWindowSeconds = mm.BenchWindowSeconds,
            RoomFailSeconds = mm.RoomFailSeconds,
            LogRoomFailNet = mm.LogRoomFailNet,
            BenchRemoteCabs = mm.BenchRemoteCabs,                     // [2026-12-08 remote bench]
            CrossRoomReleaseReentries = mm.CrossRoomReleaseReentries, // [2026-12-08 dead-room release]
            BenchCountsRelayedRooms = mm.BenchCountsRelayedRooms,     // [2026-12-10 cross-server rooms]
            ReleaseRoomOnReentry = mm.ReleaseRoomOnReentry,           // [2026-12-09 fast room fail]
            DeadSeatReports = mm.DeadSeatReports,
            DeadSeatBenchReporters = mm.DeadSeatBenchReporters,
            NoShowSeatSeconds = mm.NoShowSeatSeconds,                 // [2026-12-10 no-show seat]
            NoShowRelaySeconds = mm.NoShowRelaySeconds,
            RelayUnsupportedRememberSeconds = mm.RelayUnsupportedRememberSeconds,   // [2026-12-10 relay support]
            TeamCrossHoldSeconds = mm.TeamCrossHoldSeconds,                         // [2026-12-10 team hold]
            PairReentryHoldSeconds = mm.PairReentryHoldSeconds,                     // [2026-12-12 pair re-entry hold]
            PairReunionEnabled = mm.PairReunionEnabled,
            PairReunionWindowSeconds = mm.PairReunionWindowSeconds,
        };
    });
    // exvs2-lobbies 2026-11-17: structured match events (JSON lines through a background writer), StructuredLog.*
    builder.Services.AddSingleton<ServerInfinite.Lobbies.IEventSink>(sp =>
    {
        var sl = sp.GetRequiredService<IOptions<CardServerConfig>>().Value.StructuredLog;
        if (!sl.Enabled) return ServerInfinite.Lobbies.NullEventSink.Instance;
        return new ServerInfinite.Lobbies.EventLogWriter(new ServerInfinite.Lobbies.EventLogOptions
        {
            Directory = string.IsNullOrWhiteSpace(sl.Directory) ? "./Logs/events" : sl.Directory,
            // [2026-12-13 log retention] Logs.RetentionDays is the one place for the age limit (0 = no age limit; the size cap still applies)
            RetentionDays = sp.GetRequiredService<IOptions<CardServerConfig>>().Value.Logs is { Enabled: true, RetentionDays: > 0 } lg ? lg.RetentionDays
                : sp.GetRequiredService<IOptions<CardServerConfig>>().Value.Logs.Enabled ? 36500 : Math.Max(1, sl.RetentionDays),
            MaxTotalBytes = Math.Max(1, sl.MaxTotalMegabytes) * 1024L * 1024L,
            QueueCapacity = sl.QueueCapacity,
        });
    });
    builder.Services.AddSingleton(sp => new ServerInfinite.Lobbies.CardEventTracker(
        sp.GetRequiredService<ServerInfinite.Lobbies.IEventSink>(),
        sp.GetRequiredService<IOptions<CardServerConfig>>().Value.StructuredLog.Gaps));
    builder.Services.AddHttpClient("mm-status");
    builder.Services.AddHostedService<ServerInfinite.Lobbies.Hosting.StructuredEventsService>();
    builder.Services.AddHostedService<ServerInfinite.Common.LogCleanupService>();   // [2026-12-13 log retention] Logs.*
    // exvs2-lobbies 2026-11-16: public read-only GET /status (totals only, cached), Status.*
    builder.Services.AddSingleton(sp =>
    {
        var st = sp.GetRequiredService<IOptions<CardServerConfig>>().Value.Status;
        return new ServerInfinite.Matchmaking.MatchmakerStatus(
            sp.GetRequiredService<ServerInfinite.Matchmaking.Matchmaker>(),
            () => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency,
            st.OnlineWindowSeconds, st.InMatchWindowSeconds, st.Version, st.CacheSeconds)
        {
            Boot = sp.GetRequiredService<ServerInfinite.Matchmaking.Matchmaker>().BootId,
            RegionCode = () => sp.GetRequiredService<IOptions<CardServerConfig>>().Value.RegionCode,
        };
    });
    // exvs2-lobbies 2026-11-18: public GET /players + card-server presence
    // [2026-11-20 region] the live config object: a region saved in Settings shows on /players at once
    builder.Services.AddSingleton<ServerInfinite.PlayerList.IGeoRegionLookup>(sp =>
    {
        var configured = sp.GetRequiredService<IOptions<CardServerConfig>>().Value.PlayerList.GeoIpFile;
        var path = ServerInfinite.PlayerList.CidrFileGeoRegionLookup.ResolvePath(configured);
        var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("GeoRegion");
        ServerInfinite.PlayerList.IGeoRegionLookup inner;
        if (File.Exists(path))
        {
            var loaded = ServerInfinite.PlayerList.CidrFileGeoRegionLookup.Load(path);
            log.LogInformation(
                "Auto region: loaded {Count} ranges from {File} (IP Geolocation by DB-IP, https://db-ip.com)",
                loaded.Count, Path.GetFileName(path));
            inner = loaded;
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(configured))
                log.LogWarning("Auto region: GeoIpFile was not found; Auto badges will be blank");
            else
                log.LogInformation("Auto region: no Data/geoip-regions.txt; Auto badges will be blank until tools/update-dbip-geoip.py is run");
            inner = ServerInfinite.PlayerList.NullGeoRegionLookup.Instance;
        }
        return new ServerInfinite.PlayerList.CachedGeoRegionLookup(inner);
    });
    builder.Services.AddSingleton<ServerInfinite.Matchmaking.PlayerProfileStore>();   // [2026-11-22 profiles]
    builder.Services.AddSingleton(sp => new ServerInfinite.Matchmaking.PlayerPresenceStore
    {
        ProfileKeyOf = sp.GetRequiredService<ServerInfinite.Matchmaking.PlayerProfileStore>().KeyOf,
        RegionCode = () => sp.GetRequiredService<IOptions<CardServerConfig>>().Value.RegionCode,
        // [2026-12-10 bars] /players says whether this server measures bars (probes run and bars are shown)
        BarsMeasured = () => sp.GetRequiredService<ServerInfinite.Matchmaking.ConnectionFilterService>().BarsMeasured,
        Geo = sp.GetRequiredService<ServerInfinite.PlayerList.IGeoRegionLookup>(),
        // [2026-12-08 presence] custom rooms on the player list (public rooms with their name and id, private ones by kind only)
        RoomLookup = id => sp.GetService<ServerInfinite.Matchmaking.CustomRoomStore>()?.FindAnyById(id),
        PublicRooms = () => sp.GetRequiredService<IOptions<CardServerConfig>>().Value.PlayerList.ListPublicRooms
            && sp.GetService<ServerInfinite.Matchmaking.CustomRoomStore>() is { } rs
            ? rs.PublicToday().Select(r => ServerInfinite.Matchmaking.PlayerRoomRow.Of(r, DateTime.UtcNow)).ToList() : null,
        // [2026-12-08 private rooms] only sent when asked (?privateRooms=1); same on/off switch as the public rooms
        RoomsListingOff = () => !sp.GetRequiredService<IOptions<CardServerConfig>>().Value.PlayerList.ListPublicRooms,
        PrivateRooms = () => sp.GetRequiredService<IOptions<CardServerConfig>>().Value.PlayerList.ListPublicRooms
            && sp.GetService<ServerInfinite.Matchmaking.CustomRoomStore>() is { } rs2
            ? rs2.PrivateToday().Select(r => ServerInfinite.Matchmaking.PlayerRoomRow.Locked(r, DateTime.UtcNow)).ToList() : null,
    });
    builder.Services.AddSingleton(sp =>
    {
        var cfg = sp.GetRequiredService<IOptions<CardServerConfig>>().Value;
        var st = cfg.Status;
        var pl = cfg.PlayerList;
        return new ServerInfinite.Matchmaking.PlayerListStatus(
            sp.GetRequiredService<ServerInfinite.Matchmaking.Matchmaker>(),
            sp.GetRequiredService<ServerInfinite.Matchmaking.PlayerPresenceStore>(),
            () => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency,
            st.OnlineWindowSeconds, st.InMatchWindowSeconds, string.IsNullOrWhiteSpace(pl.Version) ? st.Version : pl.Version,
            pl.CacheSeconds, pl.PresenceTtlSeconds, pl.MaxPlayers);
    });
    builder.Services.AddSingleton(sp =>
    {
        var path = sp.GetRequiredService<IOptions<CardServerConfig>>().Value.PlayerList.HiddenFile;
        return new ServerInfinite.PlayerList.PlayerListIdentity(string.IsNullOrWhiteSpace(path) ? "playerlist_hidden.json" : path);
    });
    builder.Services.AddHttpClient("presence");
    builder.Services.AddSingleton<ServerInfinite.PlayerList.IPresenceClient>(sp =>
    {
        var cfg = sp.GetRequiredService<IOptions<CardServerConfig>>().Value;
        var url = ServerInfinite.Matchmaking.TagInviteUrl.Resolve(cfg.OnlineTag.InviteUrl, cfg.OnlineMatching.MatchUrl);
        if (string.IsNullOrEmpty(url))
            return new ServerInfinite.PlayerList.InProcessPresenceClient(sp.GetRequiredService<ServerInfinite.Matchmaking.PlayerPresenceStore>());
        var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient("presence");
        sp.GetRequiredService<ServerInfinite.Operator.OutboundTagSecret>().Track(http);
        return new ServerInfinite.PlayerList.HttpPresenceClient(http, url + "/presence", cfg.OnlineTag.TagSecret);
    });
    // exvs2-lobbies 2026-11-20: connection filter (wired / Wi-Fi) with server-side UDP link probes, ConnectionFilter.*
    builder.Services.AddSingleton(sp =>
    {
        var cfg = sp.GetRequiredService<IOptions<CardServerConfig>>().Value;
        return new ServerInfinite.Matchmaking.ConnectionFilterService(
            sp.GetRequiredService<ServerInfinite.Matchmaking.PlayerPresenceStore>(), cfg.ConnectionFilter)
        {
            PresenceTtl = cfg.PlayerList.PresenceTtlSeconds,
        };
    });
    builder.Services.AddHostedService<ServerInfinite.Matchmaking.LinkProbeServer>();
    // exvs2-lobbies 2026-11-19: opt-in master server publishing (MasterServer.*, off by default; docs/MASTER-SERVER.md)
    builder.Services.AddHttpClient("region-lookup").ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
    builder.Services.AddHttpClient("master").ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
    builder.Services.AddSingleton<ServerInfinite.MasterList.IMasterHeartbeatSource>(sp => new ServerInfinite.MasterList.MasterHeartbeatSource(
        sp.GetRequiredService<ServerInfinite.Operator.ServerJsonStore>(), sp.GetRequiredService<IOptions<CardServerConfig>>().Value,
        sp.GetRequiredService<ServerInfinite.Matchmaking.MatchmakerStatus>(),
        () => sp.GetRequiredService<ServerInfinite.LmHubAdmin.LmHubService>()));
    builder.Services.AddSingleton(sp => new ServerInfinite.MasterList.MasterPublisher(
        sp.GetRequiredService<ServerInfinite.MasterList.IMasterHeartbeatSource>(),
        sp.GetRequiredService<IHttpClientFactory>().CreateClient("master"), builder.Environment.ContentRootPath,
        sp.GetRequiredService<ILogger<ServerInfinite.MasterList.MasterPublisher>>()));
    builder.Services.AddHostedService(sp => sp.GetRequiredService<ServerInfinite.MasterList.MasterPublisher>());
    // exvs2-lobbies 2026-12-06 combined board: signed GET /fed/v1/board for a master this server publishes to
    // (Leaderboard.ShareWithMasters). The master signs with the key it issued for heartbeats; every master key file is accepted.
    builder.Services.AddSingleton(sp =>
    {
        var cfg = sp.GetRequiredService<IOptions<CardServerConfig>>().Value;
        var baseDir = builder.Environment.ContentRootPath;
        return new ServerInfinite.Matchmaking.MasterBoardFeed(
            sp.GetRequiredService<ServerInfinite.Matchmaking.LeaderboardStore>(),
            () =>
            {
                var list = new List<(string Id, byte[] Key)>();
                foreach (var t in ServerInfinite.MasterList.MasterPublisher.Targets(cfg.MasterServer))
                    if (ServerInfinite.MasterList.MasterPublisher.ReadCredential(baseDir, t.KeyFile, out var cred) is null && cred is { } c) list.Add(c);
                return list;
            },
            () => cfg.Leaderboard.Enabled && cfg.Leaderboard.ShareWithMasters && cfg.MasterServer.Enabled);
    });
    builder.Services.AddSingleton(sp => new ServerInfinite.MasterList.MasterServerService(
        sp.GetRequiredService<ServerInfinite.Operator.ServerJsonStore>(), sp.GetRequiredService<ServerInfinite.MasterList.IMasterHeartbeatSource>(),
        sp.GetRequiredService<ServerInfinite.MasterList.MasterPublisher>(), builder.Environment.ContentRootPath,
        sp.GetRequiredService<ILogger<ServerInfinite.MasterList.MasterServerService>>()));
    // exvs2-lobbies 2026-11-20: hub passes for card sign-in on relay hubs (HubPass.*, off by default; docs/LM-HUB.md "Card sign-in")
    builder.Services.AddSingleton(sp => new ServerInfinite.HubPass.HubPassService(
        sp.GetRequiredService<IOptions<CardServerConfig>>().Value.HubPass, builder.Environment.ContentRootPath,
        sp.GetRequiredService<ILogger<ServerInfinite.HubPass.HubPassService>>()));
    builder.Services.AddSingleton<ServerInfinite.PlayerList.PresenceSender>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<ServerInfinite.PlayerList.PresenceSender>());
    // exvs2-lobbies post-match trace (logging only, default on): OnlineMatching.LogPostMatchTraffic
    builder.Services.AddSingleton(sp => new ServerInfinite.Matchmaking.MmsTrace
    {
        Enabled = sp.GetRequiredService<IOptions<CardServerConfig>>().Value.OnlineMatching.LogPostMatchTraffic
    });
    builder.Services.AddHostedService<ServerInfinite.Matchmaking.BuiltinStunServer>();
    builder.Services.AddHostedService(sp => new ServerInfinite.RelayFallback.RelayService(
        sp.GetRequiredService<ServerInfinite.Matchmaking.Matchmaker>().Relay, sp.GetRequiredService<IOptions<CardServerConfig>>().Value.Relay,
        sp.GetRequiredService<ILogger<ServerInfinite.RelayFallback.RelayService>>()));
    // [2026-11-27 plan §6] identity for signed replies (same file as the federation identity)
    builder.Services.AddSingleton(sp =>
    {
        var c = sp.GetRequiredService<IOptions<CardServerConfig>>().Value;
        var f = c.Federation;
        var keyPath = Path.IsPathRooted(f.IdentityKeyFile) ? f.IdentityKeyFile : Path.Combine(builder.Environment.ContentRootPath, f.IdentityKeyFile);
        var ilog = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Identity");
        return c.Security.SignResponses ? ServerInfinite.Middlewares.ResponseSigner.Load(keyPath, m => ilog.LogInformation("{Message}", m))
            : new ServerInfinite.Middlewares.ResponseSigner(Exvs2.Master.Protocol.FedKey.Create());
    });
    // exvs2-lobbies 2026-11-20 federation F2/F3 (docs/FEDERATION.md 13): signed peering + cross-server shared queues, off by default
    // [2026-12-13 room data flood] bounded connections per peer, a connect timeout and recycled idle sockets
    builder.Services.AddHttpClient("federation").ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseProxy = false, MaxConnectionsPerServer = 8, ConnectTimeout = TimeSpan.FromSeconds(5),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30), PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    });
    builder.Services.AddSingleton(sp =>
    {
        var c = sp.GetRequiredService<IOptions<CardServerConfig>>().Value;
        var f = c.Federation;
        var flog = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Federation");
        var keyPath = Path.IsPathRooted(f.IdentityKeyFile) ? f.IdentityKeyFile : Path.Combine(builder.Environment.ContentRootPath, f.IdentityKeyFile);
        // federation off: a throw-away key (nothing is signed or published, the API answers 404)
        // [2026-11-27 plan §6] signed replies use the same identity, so the file is kept even with federation off
        var key = f.Enabled || c.Security.SignResponses ? ServerInfinite.Federation.FedIdentityFile.LoadOrCreate(keyPath, m => flog.LogInformation("{Message}", m)) : Exvs2.Master.Protocol.FedKey.Create();
        var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient("federation");
        var mm = sp.GetRequiredService<ServerInfinite.Matchmaking.Matchmaker>();
        var bars = c.ConnectionFilter.Bars;
        mm.PairBarsRttMs = new[] { bars.Rtt5Ms * 2, bars.Rtt4Ms * 2, bars.Rtt3Ms * 2, bars.Rtt2Ms * 2 };
        var node = new ServerInfinite.Federation.FederationNode(f, mm, key, new ServerInfinite.Federation.HttpFedTransport(http),
            ServerInfinite.Matchmaking.PilotId.ServerId, ServerInfinite.Matchmaking.BuildInfo.Version,
            ServerInfinite.Matchmaking.BuildInfo.CleanVersion(c.PlayerList.GameVersion) ?? ServerInfinite.Matchmaking.BuildInfo.DefaultGameVersion,
            log: m => flog.LogInformation("{Message}", m));
        var profiles = sp.GetRequiredService<ServerInfinite.Matchmaking.PlayerProfileStore>();   // [2026-11-22 profiles]
        node.LocalProfile = k => profiles.Get(k, System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency);
        var masters = ServerInfinite.MasterList.MasterPublisher.Targets(c.MasterServer).Select(t => t.Url).ToList();
        if (f.DiscoverViaMasters && masters.Count > 0)
            node.MasterDescriptors = ServerInfinite.Federation.MasterDescriptorFetcher.For(http, masters);
        // [2026-11-23 federation trust T0] signed match log + watch-only result check (docs/FEDERATION-MATCHLOG.md), off by default.
        // A log that can't be opened only turns this feature off; the server starts as before.
        if (f.Enabled && f.MatchLog.Enabled)
        {
            var dir = Path.IsPathRooted(f.MatchLog.Directory) ? f.MatchLog.Directory : Path.Combine(builder.Environment.ContentRootPath, f.MatchLog.Directory);
            try
            {
                var mlog = new ServerInfinite.Federation.FedMatchLog(dir, key, f.MatchLog, log: m => flog.LogWarning("{Message}", m));
                var watch = new ServerInfinite.Federation.FedResultWatch(mlog, key, f.MatchLog, say: m => flog.LogInformation("{Message}", m));
                // [2026-12-05 hook lock] 8-character hook / bngrw / lmgrw prefixes on a disputed match (no player ids)
                watch.DllsOf = pilot => sp.GetRequiredService<ServerInfinite.Matchmaking.PlayerPresenceStore>().DllsOf(pilot, System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency, c.PlayerList.PresenceTtlSeconds);
                // [2026-11-23 confirmed leaderboard] the boards show a match only once every human cab confirmed it
                // (Leaderboard.RequireAllCabsConfirm / RequireAllCabsConfirmLocal). Only on the process that keeps the boards.
                var lbc = c.Leaderboard;
                if (lbc.Enabled && lbc.AcceptSubmissions && (lbc.RequireAllCabsConfirm || lbc.RequireAllCabsConfirmLocal))
                {
                    var lblog = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Leaderboard");
                    var hours = lbc.ConfirmPendingHours > 0 ? lbc.ConfirmPendingHours : f.MatchLog.ClaimWindowHours + 1;
                    var ledger = new ServerInfinite.Matchmaking.ConfirmedLeaderboard(
                        string.IsNullOrWhiteSpace(lbc.ConfirmLedgerFile) ? "leaderboard_confirmed.json" : lbc.ConfirmLedgerFile,
                        new ServerInfinite.Matchmaking.ConfirmedLeaderboard.Options
                        {
                            RequireCross = lbc.RequireAllCabsConfirm, RequireLocal = lbc.RequireAllCabsConfirmLocal,
                            PendingSeconds = (long)Math.Clamp(hours * 3600, 600, 31 * 86400),
                            // [2026-11-24 security audit M2] class / grade / rate move only with confirmed matches
                            RankFromConfirmed = lbc.RankFromConfirmed,
                            MaxLevelStepPerMatch = Math.Max(0, lbc.RankMaxClassStepsPerMatch),
                            MaxRateStepPerMatch = Math.Max(0, lbc.RankMaxRatePerMatch),
                            StartRate = lbc.RankStartRate,
                        },
                        say: m => lblog.LogInformation("{Message}", m));
                    var store = sp.GetRequiredService<ServerInfinite.Matchmaking.LeaderboardStore>();
                    ledger.Activate(store.RawRows());   // first switch-on only: today's numbers become the baseline (nothing moves)
                    store.Gate = ledger;
                    ledger.RowOfPilot = store.RowOfPilot;   // [fed-release] older card servers' claims name only the pilot
                    watch.Ledger = ledger;
                    watch.WatchLocalRooms = lbc.RequireAllCabsConfirmLocal;
                    lblog.LogInformation("LEADERBOARD confirm gate: cross={Cross} local={Local} pending {Hours} h, since {Since}",
                        lbc.RequireAllCabsConfirm, lbc.RequireAllCabsConfirmLocal, hours, DateTimeOffset.FromUnixTimeSeconds(ledger.ActivatedAt).ToString("u"));
                }
                node.Watch = watch;
                flog.LogInformation("matchlog: on ({Mode}), head n={Head}, {Segments} segment(s), window {Hours} h", watch.Ledger is null ? "watch only" : "decides the leaderboards",
                    mlog.HeadN, mlog.SegmentCount, f.MatchLog.ClaimWindowHours);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                flog.LogWarning("matchlog: could not open {Dir} ({Error}); match log off", dir, ex.GetType().Name);
            }
        }
        return node;
    });
    builder.Services.AddHostedService(sp => new ServerInfinite.Federation.FederationService(
        sp.GetRequiredService<ServerInfinite.Federation.FederationNode>(), sp.GetRequiredService<IOptions<CardServerConfig>>(),
        builder.Environment.ContentRootPath, sp.GetRequiredService<ILogger<ServerInfinite.Federation.FederationService>>()));
    builder.Services.AddHttpContextAccessor();
    
    var app = builder.Build();
    
    var config = app.Services.GetRequiredService<IOptions<CardServerConfig>>().Value;
    // [2026-11-20 status] /status and /players count from the card servers' presence too: a card that went out stops
    // counting, and a reported online result ends the cab's "in match" (old Clients: the time windows as before)
    {
        var mmStatus = app.Services.GetRequiredService<ServerInfinite.Matchmaking.Matchmaker>();
        var presence = app.Services.GetRequiredService<ServerInfinite.Matchmaking.PlayerPresenceStore>();
        var ttl = config.PlayerList.PresenceTtlSeconds;
        if (config.Status.UsePresence)
        {
            mmStatus.CardIn = (pilot, now) => presence.CardIn(pilot, now, ttl);
            mmStatus.MatchEndedAt = presence.MatchEndedAt;
        }
        // [2026-11-20 current room] GET /tag/room: names / flair of this server's players come from their presence
        mmStatus.ProfileOf = (pilot, now) => presence.ProfileOf(pilot, now, ttl);
    }
    Log.Information("Card server config: {@Config}", config.ToString());
    Log.Information("Matchmaker policy: NoCpuPartner={NoCpuPartner} AllowPartialRooms={AllowPartial} OneOnOneWorlds={OneOnOne} " +
                    "LoneTeamVsCpu={LoneTeam} HumansTeamVsCpu={HumansVsCpu} CpuStandInSeats={StandIns} ContinuePair={ContinuePair}/{ContinuePairSeconds}s/{ContinuePairScope}/after-cpu {ContinuePairAfterCpu}s CpuPartnerCancel={CpuPartnerCancel}s PlaceCpuPartnerTeams={PlaceCpuTeams} SoloPairVsCpu={SoloPair}s/wait-return {SoloPairReturn}s/regroup {SoloPairRegroup}s CrossWorldTeamRooms={CrossWorld} PairNeverCpu={PairNeverCpu} PairCpuFallback={PairCpuFallback}s PairPracticeSearch={PairPracticeSearch} PairPracticeDwell={PairPracticeDwell}s ShuffleHoldForMerge={ShuffleHoldForMerge} ClassMerge={ClassMerge}/{ClassMergeAfter}s/+{ClassMergeWiden}s/max{ClassMergeMax} PairHoldMax={PairHoldMax}s PairSearchLog={PairSearchLog} PairCancelQuarantine={PairCancelQuarantine}s TeamUpCancelGrace={TeamUpCancelGrace}s RematchCooldown={RematchCooldown}s RoomEndLog={RoomEndLog}/{RoomEndTimeout}s",
        config.OnlineMatching.NoCpuPartner, config.OnlineMatching.AllowPartialRooms, config.OnlineMatching.OneOnOneWorlds,
        config.OnlineMatching.LoneTeamVsCpu, config.OnlineMatching.HumansTeamVsCpu, config.OnlineMatching.CpuStandInSeats,
        config.OnlineMatching.ContinuePairMode, config.OnlineMatching.ContinuePairSeconds, config.OnlineMatching.ContinuePairScope, config.OnlineMatching.ContinuePairAfterCpuSeconds, config.OnlineMatching.CpuPartnerCancelSeconds, config.OnlineMatching.PlaceCpuPartnerTeams, config.OnlineMatching.SoloPairVsCpuSeconds, config.OnlineMatching.SoloPairReturnWaitSeconds, config.OnlineMatching.SoloPairRegroupSeconds, config.OnlineMatching.CrossWorldTeamRooms,
        config.OnlineMatching.PairNeverCpu, config.OnlineMatching.PairCpuFallbackSeconds, config.OnlineMatching.PairPracticeSearch, config.OnlineMatching.PairPracticeDwellSeconds, config.OnlineMatching.ShuffleHoldForMerge,
        config.OnlineMatching.ClassMergeWhenThin, config.OnlineMatching.ClassMergeAfterSeconds, config.OnlineMatching.ClassMergeWidenSeconds, config.OnlineMatching.ClassMergeMaxDistance,
        config.OnlineMatching.PairHoldMaxSeconds,
        config.OnlineMatching.PairSearchLog || config.OnlineMatching.PairNeverCpu || config.OnlineMatching.PairCpuFallbackSeconds == 0 || config.OnlineMatching.PairPracticeSearch,
        config.OnlineMatching.PairCancelQuarantineSeconds, config.OnlineMatching.TeamUpCancelGraceSeconds, config.OnlineMatching.RematchCooldownSeconds,
        config.OnlineMatching.LogRoomEnd, config.OnlineMatching.RoomEndTimeoutSeconds);
    Log.Information("Matchmaker SamePublicIpUseLan={SamePublicIpUseLan} TeamUpWaitPracticeRoster={TeamUpWaitPracticeRoster} TeamUpWaitPracticeCpuBattle={TeamUpWaitPracticeCpuBattle}",
        config.OnlineMatching.SamePublicIpUseLan, config.OnlineMatching.TeamUpWaitPracticeRoster, config.OnlineMatching.TeamUpWaitPracticeCpuBattle);
    var serverIdFile = string.IsNullOrWhiteSpace(config.OnlineTag.ServerIdFile) ? "tag_server_id.txt" : config.OnlineTag.ServerIdFile;
    ServerInfinite.Matchmaking.PilotId.Initialize(config.OnlineTag.ServerId, serverIdFile, s => Log.Information("{Message}", s));
    if (config.Federation.Enabled)
    {
        // after PilotId: the descriptor carries this server's wire block
        var fedNode = app.Services.GetRequiredService<ServerInfinite.Federation.FederationNode>();
        var pub = app.Services.GetRequiredService<ServerInfinite.MasterList.MasterPublisher>();
        pub.FedDescriptorSource = () => fedNode.Descriptor;
        pub.FedLinksSource = () => fedNode.LinkedPeerIds();   // [2026-12-08 cross-match links]
        pub.FedExtraCaps = () => !fedNode.SharedQueues ? new[] { Exvs2.Master.Protocol.FedCaps2.Sign }
            : config.Federation.SharedInStore ? new[] { Exvs2.Master.Protocol.FedCaps2.Sign, Exvs2.Master.Protocol.FedCaps2.Queues, Exvs2.Master.Protocol.FedCaps2.InStore }
            : new[] { Exvs2.Master.Protocol.FedCaps2.Sign, Exvs2.Master.Protocol.FedCaps2.Queues };
        if (fedNode.SharedQueues && app.Services.GetRequiredService<ServerInfinite.Matchmaking.Matchmaker>().Relay != null)
        {
            var baseCaps = pub.FedExtraCaps;
            pub.FedExtraCaps = () => baseCaps!().Append(Exvs2.Master.Protocol.FedCaps2.Relay);   // [2026-12-09 relay fallback]
        }
        Log.Information("Federation: ServerId={Id} SharedQueues={Queues} CrossAfter={After}s Peers={Peers} PublicUrl={Url}",
            fedNode.SelfId, fedNode.SharedQueues, config.Federation.CrossServerAfterSeconds, config.Federation.Peers.Count,
            string.IsNullOrEmpty(config.Federation.PublicUrl) ? "-" : "set");
        Log.Information("Federation: SharedInStore={InStore} (in-store match across peers for one shop; InStoreScope={Scope})",
            fedNode.SharedQueues && config.Federation.SharedInStore, config.OnlineMatching.InStoreScope);
        if (fedNode.SharedQueues && config.Federation.SharedInStore &&
            string.Equals(config.OnlineMatching.InStoreScope, "ShopCode", StringComparison.OrdinalIgnoreCase))
            Log.Warning("Federation: SharedInStore needs OnlineMatching.InStoreScope = \"Site\"; in-store searches stay on this server");
        // [2026-11-23 room federation] built now so peers' POST /fed/v1/rooms is answered from the first request
        var fedRooms = app.Services.GetRequiredService<ServerInfinite.Federation.FedRooms>();
        Log.Information("Federation: SharedRooms={Rooms} (custom rooms across peers; room ids carry wire block {Block})",
            fedRooms.Federated, ServerInfinite.Matchmaking.PilotId.ServerId);
        if (fedNode.SharedQueues && config.Federation.CrossServerAfterSeconds >= config.OnlineMatching.FillAfterSeconds)
            Log.Warning("Federation: CrossServerAfterSeconds ({Cross}s) >= OnlineMatching.FillAfterSeconds ({Fill}s): team-world solos " +
                        "get their CPU-filled room before they are offered to peers (1on1 and tag pairs still go cross-server). " +
                        "Raise FillAfterSeconds above CrossServerAfterSeconds (code default is 15 vs 10), or remove a lower override.",
                config.Federation.CrossServerAfterSeconds, config.OnlineMatching.FillAfterSeconds);
    }
    var inviteUrl = ServerInfinite.Matchmaking.TagInviteUrl.Resolve(config.OnlineTag.InviteUrl, config.OnlineMatching.MatchUrl);
    Log.Information("OnlineTag ServerId={ServerId} InviteMode={Mode} TagSecret={SecretState}",
        ServerInfinite.Matchmaking.PilotId.ServerId,
        string.IsNullOrEmpty(inviteUrl) ? "in-process" : "http",
        string.IsNullOrEmpty(config.OnlineTag.TagSecret) ? "not set (/tag answers LAN only)" : "set");
    {
        var tagKeys = app.Services.GetRequiredService<ServerInfinite.Matchmaking.TagKeyStore>();
        var access = ServerInfinite.Matchmaking.TagAccess.Parse(config.OnlineTag.TagAccess);
        Log.Information("OnlineTag TagAccess={Access} card server keys={Keys} registration {Rate}/h per IP (burst {Burst}) state file {File}",
            ServerInfinite.Matchmaking.TagAccess.Name(access), tagKeys.KeyCount, config.OnlineTag.RegisterPerHour,
            config.OnlineTag.RegisterBurst, config.OnlineTag.TagKeyStateFile);
        app.Lifetime.ApplicationStopping.Register(tagKeys.Flush);
    }
    Log.Information("Friends: Enabled={Enabled} Mode={Mode} AutoCreateTagTeam={Auto} SendNgList={Ng} (max {NgMax})",
        config.Friends.Enabled, string.IsNullOrEmpty(inviteUrl) ? "in-process" : "http /tag/friends",
        config.Friends.AutoCreateTagTeam, config.Friends.SendNgList, config.Friends.MaxNgListEntries);
    Log.Information("Leaderboard: Enabled={Enabled} Submit={Submit} every {Interval} min (+{After}s after a result) via {Mode}, " +
                    "Accept={Accept} MinMatches={Min} PublicPage={Public} Region={Region}",
        config.Leaderboard.Enabled, config.Leaderboard.SubmitEnabled, config.Leaderboard.SubmitIntervalMinutes,
        config.Leaderboard.SubmitAfterResultSeconds, string.IsNullOrEmpty(inviteUrl) ? "in-process" : "http /tag/leaderboard",
        config.Leaderboard.AcceptSubmissions, config.Leaderboard.MinMatches, config.Leaderboard.PublicPage,
        string.IsNullOrWhiteSpace(config.Leaderboard.RegionName) ? "-" : config.Leaderboard.RegionName);
    Log.Information("StructuredLog: Enabled={Enabled} Directory={Dir} keep {Days} days / {Mb} MB, FetchMatchmakerBootId={Fetch}, " +
                    "gaps fetch {Fetch2}s connect {Connect}s loading {Loading}s battle {Battle}s results {Results}s",
        config.StructuredLog.Enabled, config.StructuredLog.Directory, config.StructuredLog.RetentionDays,
        config.StructuredLog.MaxTotalMegabytes, config.StructuredLog.FetchMatchmakerBootId,
        config.StructuredLog.Gaps.RoomFetchSeconds, config.StructuredLog.Gaps.ConnectSeconds,
        config.StructuredLog.Gaps.LoadingSeconds, config.StructuredLog.Gaps.BattleSeconds, config.StructuredLog.Gaps.ResultsSeconds);
    Log.Information("Status: PublicStatus={Public} cache {Cache}s rate {Rate}/min burst {Burst} windows online {Online}s / in match {InMatch}s",
        config.Status.PublicStatus, config.Status.CacheSeconds, config.Status.RequestsPerMinute, config.Status.Burst,
        config.Status.OnlineWindowSeconds, config.Status.InMatchWindowSeconds);
    Log.Information("PlayerList: PublicPlayerList={Public} cache {Cache}s rate {Rate}/min burst {Burst} ttl {Ttl}s heartbeat {Beat}s idle {Idle}s max {Max}",
        config.PlayerList.PublicPlayerList, config.PlayerList.CacheSeconds, config.PlayerList.RequestsPerMinute,
        config.PlayerList.Burst, config.PlayerList.PresenceTtlSeconds, config.PlayerList.HeartbeatSeconds,
        config.PlayerList.IdleAfterSeconds, config.PlayerList.MaxPlayers);
    Log.Information("Security: AccessMode={Mode} ExtraAllowedCidrs={Extra} rate /match={MatchRate}/min burst {MatchBurst}, " +
                    "/tag={TagRate}/min burst {TagBurst}, BindMatchNodesToSourceIp={Bind}, MaskNetworkInLog={Mask}, " +
                    "partner codes expire open {OpenDays}d / joined idle {JoinedDays}d",
        ServerInfinite.Lobbies.NetworkAccess.ParseMode(config.Security.AccessMode),
        string.IsNullOrWhiteSpace(config.Security.ExtraAllowedCidrs) ? "-" : config.Security.ExtraAllowedCidrs,
        config.Security.MatchRequestsPerMinute, config.Security.MatchBurst,
        config.Security.TagRequestsPerMinute, config.Security.TagBurst,
        config.Security.BindMatchNodesToSourceIp, config.Security.MaskNetworkInLog,
        config.OnlineTag.OpenCodeExpiryDays, config.OnlineTag.JoinedCodeExpiryDays);
    
    // [2026-11-27 security] real source address behind the local HTTPS proxy (before logging and the guard)
    app.UseTrustedProxy();
    // [2026-11-27 plan §6] signed replies (outermost after the proxy step, so refusals are signed too)
    app.UseResponseSigning();
    if (ServerInfinite.Middlewares.TrustedProxyMiddleware.Parse(config.Security.TrustedProxies).Count > 0)
        Log.Information("Security: trusting X-Forwarded-For from {Count} local proxy address(es)", ServerInfinite.Middlewares.TrustedProxyMiddleware.Parse(config.Security.TrustedProxies).Count);

    app.UseSerilogRequestLogging(options =>
    {
        options.MessageTemplate = "HTTP {RequestMethod} {RequestPath} responded {StatusCode} in {Elapsed:0.0000} ms, " +
                                  "request host: {RequestHost}";
        // [2026-12-13 room data flood] hot paths (peer federation calls, status / health polls) log at Debug unless they
        // fail or are slow; everything else as before
        options.GetLevel = (httpContext, elapsedMs, ex) =>
        {
            if (ex is not null || httpContext.Response.StatusCode >= 500) return Serilog.Events.LogEventLevel.Error;
            var path = httpContext.Request.Path.Value ?? "";
            var hot = path.StartsWith("/fed/v1/", StringComparison.Ordinal) || path == "/status" || path == "/health";
            if (hot && elapsedMs < 2000 && httpContext.Response.StatusCode < 400) return Serilog.Events.LogEventLevel.Debug;
            return Serilog.Events.LogEventLevel.Information;
        };
        options.EnrichDiagnosticContext = (diagnosticContext, httpContext) =>
        {
            diagnosticContext.Set("RequestHost", httpContext.Request.Host.Value);
        };
    });

    // exvs2-lobbies security hardening: source filter, /tag shared secret and rate limits run before the WebUI,
    // static files and every controller (Middlewares/SecurityGuardMiddleware.cs).
    app.UseSecurityGuard();
    app.UseProtobufExceptionGuard();

    // Configure the HTTP request pipeline.
    if (app.Environment.IsDevelopment())
    {
        app.UseSwagger();
        app.UseSwaggerUI();
    }

    // Attempt migration, but keep serving requests if it fails.
    try
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ServerDbContext>();
        db.Database.Migrate();
    }
    catch (Exception ex)
    {
        Log.Error(ex,
            "Database migration failed; continuing to serve requests. Database operations may fail until migration succeeds");
    }

    // exvs2-lobbies 2026-11-18: operator's first page load while setup is incomplete → /setup (pages only).
    app.UseMiddleware<ServerInfinite.Operator.SetupRedirectMiddleware>();
    app.UseBlazorFrameworkFiles();
	app.MapControllers();
    // [2026-11-27 plan §6] the key Clients pin: a self-signed descriptor (plus the rotation proof after a rotation)
    app.MapGet("/match/identity", (ServerInfinite.Middlewares.ResponseSigner signer, HttpContext h) =>
    {
        h.Response.Headers.CacheControl = "no-store";
        return Results.Text(signer.Descriptor(DateTimeOffset.UtcNow).ToJsonString(), "application/json; charset=utf-8");
    });
    app.UseStaticFiles();
    app.MapFallbackToFile("index.html");
    app.UseWhen(
        context => context.Request.Path.StartsWithSegments("/sys/servlet/PowerOn", StringComparison.InvariantCulture),
        applicationBuilder => applicationBuilder.UseAllNetRequestMiddleware());
    app.UseStatusCodePages(context =>
    {
        var code = context.HttpContext.Response.StatusCode;
        if (code == 404)
        {
            app.Logger.LogWarning("Request to {Path} returned 404, type is {Type}", 
                context.HttpContext.Request.Path,
                context.HttpContext.Request.Method);
        }

        return Task.CompletedTask;
    });
    app.UseForwardedHeaders();
    // exvs2-lobbies 2026-11-18: until web setup is finished, the console only points the operator to /setup.
    {
        var hubPass = app.Services.GetRequiredService<ServerInfinite.HubPass.HubPassService>();
        if (hubPass.Enabled)
        {
            Log.Information("HubPass on: issuer {Issuer}, pass key fingerprint {Fp} (hubs trust it via GET /hub/pass-key)", hubPass.Issuer, ServerInfinite.HubPass.HubPassCrypto.Fingerprint(hubPass.PublicKey));
            app.Lifetime.ApplicationStopping.Register(hubPass.Flush);
        }
    }
    app.Lifetime.ApplicationStarted.Register(() =>
    {
        if (config.WebSetup.Completed) return;
        var addresses = app.Services.GetService<Microsoft.AspNetCore.Hosting.Server.IServer>()?
            .Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()?.Addresses;
        Log.Information("{SetupLine}", ServerInfinite.Operator.SetupUrl.Line(addresses));
        try
        {
            var action = ServerInfinite.Operator.SetupBrowser.DecideForThisMachine(config.WebSetup.Completed, config.WebSetup.OpenSetupInBrowser, noBrowserFlag);
            if (action == ServerInfinite.Operator.SetupBrowserAction.None) return;
            var xdg = OperatingSystem.IsLinux() ? ServerInfinite.Operator.SetupBrowser.FindXdgOpen(Environment.GetEnvironmentVariable("PATH")) : null;
            var why = ServerInfinite.Operator.SetupBrowser.TryOpen(ServerInfinite.Operator.SetupUrl.Url(addresses), action, xdg);
            if (why is null) Log.Information("Opened the setup page in your browser");
            else Log.Information("Couldn't open a browser ({Reason}); open the address above yourself", why);
        }
        catch (Exception ex)
        {
            Log.Information("Couldn't open a browser ({Reason}); open the address above yourself", ex.Message);
        }
    });
    app.Run();
}
catch (Exception ex) when (
    // https://github.com/dotnet/runtime/issues/60600
    ex.GetType().Name is not "StopTheHostException"
    // HostAbortedException was added in .NET 7
    // need to do it this way until we target .NET 8
    && ex.GetType().Name is not "HostAbortedException")
{
    failed = true;
    Environment.ExitCode = 1;
    Log.Fatal(ex, "Server failed; terminating. See the exception below for the cause");
}
finally
{
    Log.Information("Shut down complete");
    Log.CloseAndFlush();
}

// Keep a double-clicked console open after a fatal error. Redirected stdin and
// service hosts must exit immediately so scripts can observe the failure code.
if (failed && Environment.UserInteractive && !Console.IsInputRedirected)
{
    Console.WriteLine("启动失败，请查看上方错误。按任意键退出 / Server failed. Press any key to exit...");
    try
    {
        Console.ReadKey(intercept: true);
    }
    catch (InvalidOperationException) { } // The console can detach during shutdown.
    catch (IOException) { }
}
