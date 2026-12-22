using Microsoft.EntityFrameworkCore;
using OddsWatcher.Data;
using OddsWatcher.Services;

var builder = WebApplication.CreateBuilder(args);

// Omogućava pokretanje kao Windows servis (sc create ...), a radi i kao obična konzolna aplikacija.
builder.Host.UseWindowsService(o => o.ServiceName = "OddsWatcher");

builder.Services.Configure<PropLineOptions>(builder.Configuration.GetSection("PropLine"));
builder.Services.Configure<TelegramOptions>(builder.Configuration.GetSection("Telegram"));

builder.Services.AddDbContextFactory<AppDbContext>(o =>
    o.UseSqlServer(builder.Configuration.GetConnectionString("Db"), sql => sql.EnableRetryOnFailure()));

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<WatcherState>();
builder.Services.AddSingleton<QuotaManager>();
builder.Services.AddHttpClient<PropLineClient>(c => c.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddHttpClient<TelegramNotifier>(c => c.Timeout = TimeSpan.FromSeconds(20));
builder.Services.AddSingleton<AlertService>();
builder.Services.AddSingleton<WatcherEngine>();
builder.Services.AddHostedService<WatcherWorker>();

builder.Services.AddRazorPages();

var app = builder.Build();

// Kreiraj bazu/tabele ako ne postoje
using (var scope = app.Services.CreateScope())
{
    var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
    await db.Database.EnsureCreatedAsync();
}

app.UseStaticFiles();
app.UseRouting();
app.MapRazorPages();

app.Run();
