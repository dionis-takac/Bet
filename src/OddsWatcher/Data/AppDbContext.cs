using Microsoft.EntityFrameworkCore;

namespace OddsWatcher.Data;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<League> Leagues => Set<League>();
    public DbSet<Match> Matches => Set<Match>();
    public DbSet<OddsCurrent> OddsCurrent => Set<OddsCurrent>();
    public DbSet<BookEvent> BookEvents => Set<BookEvent>();
    public DbSet<OddsSnapshot> OddsSnapshots => Set<OddsSnapshot>();
    public DbSet<AlertSent> AlertsSent => Set<AlertSent>();
    public DbSet<ValueBet> ValueBets => Set<ValueBet>();
    public DbSet<ApiKeyUsage> ApiKeyUsage => Set<ApiKeyUsage>();
    public DbSet<AppSettings> Settings => Set<AppSettings>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<League>().HasIndex(x => x.SportKey).IsUnique();

        b.Entity<Match>().HasKey(x => x.Id);
        b.Entity<Match>().HasIndex(x => new { x.SportKey, x.CommenceTimeUtc });
        b.Entity<Match>().HasIndex(x => x.CommenceTimeUtc);

        b.Entity<OddsCurrent>().HasKey(x => new { x.MatchId, x.Bookmaker, x.Market, x.Selection });
        b.Entity<BookEvent>().HasKey(x => new { x.MatchId, x.Bookmaker });
        b.Entity<OddsCurrent>().Property(x => x.OpeningPrice).HasPrecision(8, 3);
        b.Entity<OddsCurrent>().Property(x => x.Price).HasPrecision(8, 3);
        b.Entity<OddsCurrent>().Property(x => x.Point).HasPrecision(6, 2);

        b.Entity<OddsSnapshot>().HasIndex(x => new { x.MatchId, x.Bookmaker, x.Market, x.Selection, x.CapturedUtc });
        b.Entity<OddsSnapshot>().Property(x => x.Price).HasPrecision(8, 3);
        b.Entity<OddsSnapshot>().Property(x => x.Point).HasPrecision(6, 2);

        // Jednom po meču i ishodu u svakom kanalu (Channel null = Mozzart alarm).
        b.Entity<AlertSent>().HasIndex(x => new { x.MatchId, x.Market, x.Selection, x.ThresholdPct, x.Direction, x.Channel }).IsUnique();
        b.Entity<AlertSent>().HasIndex(x => x.SentUtc);
        foreach (var p in new[] { nameof(AlertSent.ReferencePrice), nameof(AlertSent.SharpPrice), nameof(AlertSent.DomesticPrice) })
            b.Entity<AlertSent>().Property(p).HasPrecision(8, 3);
        b.Entity<AlertSent>().Property(x => x.ChangePct).HasPrecision(6, 2);

        b.Entity<ValueBet>().HasIndex(x => new { x.MatchId, x.Market, x.Selection, x.Kind }).IsUnique();
        foreach (var p in new[] { nameof(ValueBet.OpeningPrice), nameof(ValueBet.SharpPrice), nameof(ValueBet.DomesticPrice), nameof(ValueBet.FairPrice), nameof(ValueBet.ClosingSharp), nameof(ValueBet.ClosingFair), nameof(ValueBet.ClosingFairPower), nameof(ValueBet.ClosingFairShin),
                     nameof(ValueBet.Price5), nameof(ValueBet.Price10), nameof(ValueBet.Price15), nameof(ValueBet.Price30) })
            b.Entity<ValueBet>().Property(p).HasPrecision(8, 3);
        foreach (var p in new[] { nameof(ValueBet.Point), nameof(ValueBet.DropPct), nameof(ValueBet.EdgePct), nameof(ValueBet.AboveMinPct) })
            b.Entity<ValueBet>().Property(p).HasPrecision(6, 2);

        b.Entity<ApiKeyUsage>().HasKey(x => new { x.DateUtc, x.KeyId });

        b.Entity<AppSettings>().Property(x => x.GoalsLine).HasPrecision(4, 2);
        b.Entity<AppSettings>().Property(x => x.MinDomesticEvPct).HasPrecision(6, 2);
        b.Entity<AppSettings>().Property(x => x.EarlyMinEvPct).HasPrecision(6, 2);
        b.Entity<AppSettings>().Property(x => x.MaxOddsToTrack).HasPrecision(6, 2);
        b.Entity<AppSettings>().HasData(new AppSettings { Id = 1 });
    }
}
