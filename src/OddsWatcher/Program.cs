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
// Zaglavlja kao kad sajt zove API iz Chrome-a; kolačići (__cf_bm) se čuvaju između zahteva kao u pregledaču.
// Kad Chrome dobije novu verziju, User-Agent može da se zameni u MaxBet:UserAgent.
builder.Services.AddHttpClient(nameof(MaxBetService), c =>
    {
        c.BaseAddress = new Uri("https://www.maxbet.rs/restapi/");
        c.Timeout = TimeSpan.FromSeconds(40);
        c.DefaultRequestHeaders.UserAgent.ParseAdd(builder.Configuration["MaxBet:UserAgent"]
            ?? "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Safari/537.36");
        c.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/plain, */*");
        c.DefaultRequestHeaders.AcceptLanguage.ParseAdd("sr-RS,sr;q=0.9,en-US;q=0.8,en;q=0.7");
        c.DefaultRequestHeaders.Referrer = new Uri(MaxBetService.Referer);
    })
    // MaxBet:Proxy (npr. socks5://host.docker.internal:1080) šalje MaxBet zahteve kroz SSH tunel do uređaja kod kuće,
    // jer Cloudflare odbija adrese iz data centra; uputstvo je u deploy/README.md.
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AutomaticDecompression = System.Net.DecompressionMethods.All,
        UseCookies = true,
        CookieContainer = new System.Net.CookieContainer(),
        Proxy = builder.Configuration["MaxBet:Proxy"] is { Length: > 0 } proxy ? new System.Net.WebProxy(proxy) : null,
        UseProxy = !string.IsNullOrEmpty(builder.Configuration["MaxBet:Proxy"]),
    })
    .SetHandlerLifetime(Timeout.InfiniteTimeSpan); // isti handler, pa i isti kolačići i otvorena veza
builder.Services.AddSingleton<MaxBetService>();
builder.Services.AddHostedService<MaxBetWorker>();
builder.Services.AddSingleton<ValueSignals>();
builder.Services.AddSingleton<AlertService>();
builder.Services.AddSingleton<ValueBetService>();
builder.Services.AddSingleton<WatcherEngine>();
builder.Services.AddHostedService<WatcherWorker>();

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

        IF COL_LENGTH('Settings', 'EarlyStats') IS NULL
        ALTER TABLE [Settings] ADD [EarlyStats] bit NOT NULL DEFAULT 1, [EarlyMinEvPct] decimal(6,2) NOT NULL DEFAULT 10, [EarlyWindowHours] int NOT NULL DEFAULT 3;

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
