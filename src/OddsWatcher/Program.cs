using Microsoft.EntityFrameworkCore;
using OddsWatcher.Data;
using OddsWatcher.Services;

var builder = WebApplication.CreateBuilder(args);

// Omogućava pokretanje kao Windows servis (sc create ...), a radi i kao obična konzolna aplikacija.
builder.Host.UseWindowsService(o => o.ServiceName = "OddsWatcher");

builder.Services.Configure<TelegramOptions>(builder.Configuration.GetSection("Telegram"));

builder.Services.Configure<PulseScoreOptions>(builder.Configuration.GetSection("PulseScore"));

builder.Services.AddDbContextFactory<AppDbContext>(o =>
    o.UseSqlServer(builder.Configuration.GetConnectionString("Db"), sql => sql.EnableRetryOnFailure()));

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<WatcherState>();
builder.Services.AddHttpClient<TelegramNotifier>(c => c.Timeout = TimeSpan.FromSeconds(20));
builder.Services.AddHttpClient(nameof(PulseScoreService), c => c.Timeout = TimeSpan.FromSeconds(40))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AutomaticDecompression = System.Net.DecompressionMethods.All });
builder.Services.AddSingleton<PulseScoreService>();
builder.Services.AddHttpClient(nameof(ResultsService), c =>
    {
        c.BaseAddress = new Uri("https://prod-public-api.livescore.com/");
        c.Timeout = TimeSpan.FromSeconds(30);
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0");
    })
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AutomaticDecompression = System.Net.DecompressionMethods.All });
builder.Services.AddSingleton<ResultsService>();
builder.Services.AddSingleton<LiveScoresWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<LiveScoresWorker>());
builder.Services.AddSingleton<BookResultsWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<BookResultsWorker>());
builder.Services.AddSingleton<Bet365ResultsWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Bet365ResultsWorker>());
// Dodatne kladionice (MaxBet, Starbet): zaglavlja kao kad sajt zove svoj API iz Chrome-a, a kolačići (__cf_bm, sesija) se čuvaju
// između zahteva kao u pregledaču. Odeljak podešavanja nosi ime kladionice: Proxy (npr. socks5://host.docker.internal:1080) šalje
// samo njene zahteve kroz SSH tunel do kućnog računara, jer Cloudflare odbija adrese iz data centra (deploy/README.md);
// UserAgent se menja kad Chrome dobije novu verziju.
void AddFeedClient(string name, string section, string baseUrl, string accept, string referer) =>
    builder.Services.AddHttpClient(name, c =>
        {
            c.BaseAddress = new Uri(baseUrl);
            c.Timeout = TimeSpan.FromSeconds(40);
            c.DefaultRequestHeaders.UserAgent.ParseAdd(builder.Configuration[$"{section}:UserAgent"]
                ?? "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Safari/537.36");
            c.DefaultRequestHeaders.Accept.ParseAdd(accept);
            c.DefaultRequestHeaders.AcceptLanguage.ParseAdd("sr-RS,sr;q=0.9,en-US;q=0.8,en;q=0.7");
            c.DefaultRequestHeaders.Referrer = new Uri(referer);
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            UseCookies = true,
            CookieContainer = new System.Net.CookieContainer(),
            Proxy = builder.Configuration[$"{section}:Proxy"] is { Length: > 0 } proxy ? new System.Net.WebProxy(proxy) : null,
            UseProxy = !string.IsNullOrEmpty(builder.Configuration[$"{section}:Proxy"]),
        })
        .SetHandlerLifetime(Timeout.InfiniteTimeSpan); // isti handler, pa i isti kolačići i otvorena veza
AddFeedClient(nameof(MaxBetService), "MaxBet", "https://www.maxbet.rs/restapi/", "application/json, text/plain, */*", MaxBetService.Referer);
// Starbet stranu zove jQuery-jem, pa i ovo zaglavlje Accept.
AddFeedClient(nameof(StarbetService), "Starbet", "https://starbet.rs/", "application/json, text/javascript, */*; q=0.01", StarbetService.Page);
AddFeedClient(nameof(SoccerbetService), "Soccerbet", "https://www.soccerbet.rs/restapi/", "application/json, text/plain, */*", SoccerbetService.Referer);
builder.Services.AddSingleton<SettingsCache>();
builder.Services.AddSingleton<MaxBetService>();
builder.Services.AddSingleton<StarbetService>();
builder.Services.AddSingleton<SoccerbetService>();
builder.Services.AddSingleton<OddsFeed>(sp => sp.GetRequiredService<MaxBetService>());
builder.Services.AddSingleton<OddsFeed>(sp => sp.GetRequiredService<StarbetService>());
builder.Services.AddSingleton<OddsFeed>(sp => sp.GetRequiredService<SoccerbetService>());
// AddHostedService bi drugi worker istog tipa preskočio, pa su oba IHostedService.
builder.Services.AddSingleton<IHostedService>(sp => new OddsFeedWorker(sp.GetRequiredService<MaxBetService>(), sp.GetRequiredService<WatcherState>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<OddsFeedWorker>>(), sp.GetRequiredService<WatcherEngine>()));
builder.Services.AddSingleton<IHostedService>(sp => new OddsFeedWorker(sp.GetRequiredService<StarbetService>(), sp.GetRequiredService<WatcherState>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<OddsFeedWorker>>(), sp.GetRequiredService<WatcherEngine>()));
builder.Services.AddSingleton<IHostedService>(sp => new OddsFeedWorker(sp.GetRequiredService<SoccerbetService>(), sp.GetRequiredService<WatcherState>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<OddsFeedWorker>>(), sp.GetRequiredService<WatcherEngine>()));
builder.Services.AddSingleton<ValueSignals>();
builder.Services.AddSingleton<AlertService>();
builder.Services.AddSingleton<ValueBetService>();
builder.Services.AddSingleton<WatcherEngine>();
builder.Services.AddHostedService<WatcherWorker>();
builder.Services.AddHostedService<TipResultsWorker>();

builder.Services.AddRazorPages();

var app = builder.Build();

// Kreiraj bazu/tabele ako ne postoje
using (var scope = app.Services.CreateScope())
{
    var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
    await db.Database.EnsureCreatedAsync();
    // EnsureCreated ne menja postojeću bazu, pa kolonu dodatu naknadno pravimo ručno.
    await db.Database.ExecuteSqlRawAsync("IF COL_LENGTH('Matches', 'StartedUtc') IS NULL ALTER TABLE [Matches] ADD [StartedUtc] datetime2 NULL;");
    await db.Database.ExecuteSqlRawAsync("""
        IF OBJECT_ID('ApiKeyUsage') IS NULL
        CREATE TABLE [ApiKeyUsage] (
            [DateUtc] date NOT NULL,
            [KeyId] nvarchar(16) NOT NULL,
            [Calls] int NOT NULL,
            [HeaderRemaining] int NULL,
            [HeaderLimit] int NULL,
            [UpdatedUtc] datetime2 NOT NULL,
            CONSTRAINT [PK_ApiKeyUsage] PRIMARY KEY ([DateUtc], [KeyId]));

        IF OBJECT_ID('ValueBets') IS NULL
        BEGIN
            CREATE TABLE [ValueBets] (
                [Id] bigint NOT NULL IDENTITY CONSTRAINT [PK_ValueBets] PRIMARY KEY,
                [MatchId] nvarchar(100) NOT NULL,
                [SportKey] nvarchar(100) NOT NULL,
                [League] nvarchar(200) NOT NULL,
                [HomeTeam] nvarchar(200) NOT NULL,
                [AwayTeam] nvarchar(200) NOT NULL,
                [CommenceTimeUtc] datetime2 NOT NULL,
                [Market] nvarchar(10) NOT NULL,
                [Selection] nvarchar(5) NOT NULL,
                [Point] decimal(6,2) NULL,
                [FoundUtc] datetime2 NOT NULL,
                [OpeningPrice] decimal(8,3) NOT NULL,
                [SharpPrice] decimal(8,3) NOT NULL,
                [DomesticPrice] decimal(8,3) NOT NULL,
                [DomesticBookmaker] nvarchar(50) NOT NULL,
                [FairPrice] decimal(8,3) NULL,
                [DropPct] decimal(6,2) NOT NULL,
                [EdgePct] decimal(6,2) NOT NULL,
                [ClosingSharp] decimal(8,3) NULL,
                [ClosingFair] decimal(8,3) NULL,
                [HomeScore] int NULL,
                [AwayScore] int NULL,
                [Result] int NOT NULL,
                [SettledUtc] datetime2 NULL,
                [Excluded] bit NOT NULL);
            CREATE UNIQUE INDEX [IX_ValueBets_MatchId_Market_Selection] ON [ValueBets] ([MatchId], [Market], [Selection]);
        END

        IF COL_LENGTH('ValueBets', 'DomesticBookmaker') IS NULL
        ALTER TABLE [ValueBets] ADD [DomesticBookmaker] nvarchar(50) NOT NULL DEFAULT 'mozzart';

        IF COL_LENGTH('AlertsSent', 'DomesticBookmaker') IS NULL
        ALTER TABLE [AlertsSent] ADD [DomesticBookmaker] nvarchar(50) NULL;

        IF COL_LENGTH('Settings', 'HoldMinutes') IS NULL
        ALTER TABLE [Settings] ADD [HoldMinutes] int NOT NULL DEFAULT 0;

        IF COL_LENGTH('Settings', 'AlertWindowHours') IS NULL
        ALTER TABLE [Settings] ADD [AlertWindowHours] int NOT NULL DEFAULT 1;

        IF COL_LENGTH('Settings', 'PulseMonthlyCalls') IS NULL
        ALTER TABLE [Settings] ADD [PulseMonthlyCalls] int NOT NULL DEFAULT 500;

        IF COL_LENGTH('Settings', 'TrackBasketball') IS NULL
        ALTER TABLE [Settings] ADD [TrackBasketball] bit NOT NULL DEFAULT 1, [TrackTennis] bit NOT NULL DEFAULT 1;

        IF COL_LENGTH('Settings', 'TrackHockey') IS NULL
        ALTER TABLE [Settings] ADD [TrackHockey] bit NOT NULL DEFAULT 1;

        IF COL_LENGTH('Settings', 'TrackTableTennis') IS NULL
        ALTER TABLE [Settings] ADD [TrackTableTennis] bit NOT NULL DEFAULT 1;

        IF COL_LENGTH('Settings', 'EarlyStats') IS NULL
        ALTER TABLE [Settings] ADD [EarlyStats] bit NOT NULL DEFAULT 1, [EarlyMinEvPct] decimal(6,2) NOT NULL DEFAULT 10, [EarlyWindowHours] int NOT NULL DEFAULT 3;

        IF COL_LENGTH('OddsCurrent', 'FetchedUtc') IS NULL
        ALTER TABLE [OddsCurrent] ADD [FetchedUtc] datetime2 NULL;

        IF COL_LENGTH('ValueBets', 'AboveSinceUtc') IS NULL
        ALTER TABLE [ValueBets] ADD [AboveSinceUtc] datetime2 NULL, [AboveUntilUtc] datetime2 NULL, [AboveEnded] bit NOT NULL DEFAULT 0;

        IF COL_LENGTH('ValueBets', 'AboveMinPct') IS NULL
        ALTER TABLE [ValueBets] ADD [AboveMinPct] decimal(6,2) NULL, [AboveEstimated] bit NOT NULL DEFAULT 0;

        IF COL_LENGTH('ValueBets', 'DelayDone') IS NULL
        ALTER TABLE [ValueBets] ADD [Price5] decimal(8,3) NULL, [Price10] decimal(8,3) NULL, [Price15] decimal(8,3) NULL, [Price30] decimal(8,3) NULL, [DelayDone] bit NOT NULL DEFAULT 0;

        IF COL_LENGTH('ValueBets', 'ClosingFairPower') IS NULL
        ALTER TABLE [ValueBets] ADD [ClosingFairPower] decimal(8,3) NULL;

        IF OBJECT_ID('BookEvents') IS NULL
        CREATE TABLE [BookEvents] ([MatchId] nvarchar(100) NOT NULL, [Bookmaker] nvarchar(50) NOT NULL, [EventId] nvarchar(100) NOT NULL, [HomeTeam] nvarchar(200) NOT NULL, [AwayTeam] nvarchar(200) NOT NULL, [UpdatedUtc] datetime2 NOT NULL, CONSTRAINT [PK_BookEvents] PRIMARY KEY ([MatchId], [Bookmaker]));

        IF COL_LENGTH('Settings', 'TelegramChatIdShinMaxBet') IS NULL
        ALTER TABLE [Settings] ADD [TelegramChatIdShinMaxBet] nvarchar(100) NOT NULL DEFAULT '';

        IF COL_LENGTH('Settings', 'TelegramChatIdShinSoccerbet') IS NULL
        ALTER TABLE [Settings] ADD [TelegramChatIdShinSoccerbet] nvarchar(100) NOT NULL DEFAULT '';

        IF COL_LENGTH('AlertsSent', 'Channel') IS NULL
        ALTER TABLE [AlertsSent] ADD [Channel] nvarchar(20) NULL;

        -- Jedinstvenost i po kanalu: isti ishod sme da ode i kao Mozzart alarm i u MaxBet i Soccerbet kanal.
        IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AlertsSent_MatchId_Market_Selection_ThresholdPct_Direction' AND object_id = OBJECT_ID('AlertsSent'))
        DROP INDEX [IX_AlertsSent_MatchId_Market_Selection_ThresholdPct_Direction] ON [AlertsSent];

        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_AlertsSent_MatchId_Market_Selection_ThresholdPct_Direction_Channel' AND object_id = OBJECT_ID('AlertsSent'))
        CREATE UNIQUE INDEX [IX_AlertsSent_MatchId_Market_Selection_ThresholdPct_Direction_Channel] ON [AlertsSent] ([MatchId], [Market], [Selection], [ThresholdPct], [Direction], [Channel]);

        IF COL_LENGTH('AlertsSent', 'MessageId') IS NULL
        ALTER TABLE [AlertsSent] ADD [ChatId] nvarchar(100) NULL, [MessageId] bigint NULL, [ResultSentUtc] datetime2 NULL;

        IF COL_LENGTH('Settings', 'WeeklySummaryWeek') IS NULL
        ALTER TABLE [Settings] ADD [WeeklySummaryWeek] nvarchar(10) NOT NULL DEFAULT '';

        IF COL_LENGTH('ValueBets', 'ClosingFairShin') IS NULL
        ALTER TABLE [ValueBets] ADD [ClosingFairShin] decimal(8,3) NULL;

        -- Shin i Power su kratko bile „najbolja od tri kladionice“ (Kind 4 i 5); sada je svaka kladionica posebna lista.
        UPDATE [ValueBets] SET [Kind] = CASE WHEN [Kind] = 4 THEN 6 ELSE 7 END WHERE [Kind] IN (4, 5) AND [DomesticBookmaker] = 'maxbet';
        UPDATE [ValueBets] SET [Kind] = CASE WHEN [Kind] = 4 THEN 8 ELSE 9 END WHERE [Kind] IN (4, 5) AND [DomesticBookmaker] = 'starbet';

        IF COL_LENGTH('ValueBets', 'Kind') IS NULL
        ALTER TABLE [ValueBets] ADD [Kind] int NOT NULL DEFAULT 0;
        """);
    // Isti ishod može da bude zabeležen i rano i kao alarm, pa stari jedinstveni indeks bez vrste mora da se zameni.
    await db.Database.ExecuteSqlRawAsync("""
        IF INDEXPROPERTY(OBJECT_ID('ValueBets'), 'IX_ValueBets_MatchId_Market_Selection_Kind', 'IndexID') IS NULL
        CREATE UNIQUE INDEX [IX_ValueBets_MatchId_Market_Selection_Kind] ON [ValueBets] ([MatchId], [Market], [Selection], [Kind]);
        IF INDEXPROPERTY(OBJECT_ID('ValueBets'), 'IX_ValueBets_MatchId_Market_Selection', 'IndexID') IS NOT NULL
        DROP INDEX [IX_ValueBets_MatchId_Market_Selection] ON [ValueBets];
        """);
}

app.UseStaticFiles();
app.UseRouting();
app.MapRazorPages();

app.Run();
