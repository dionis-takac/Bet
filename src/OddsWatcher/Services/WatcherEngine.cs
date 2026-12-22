using Microsoft.EntityFrameworkCore;
using OddsWatcher.Data;

namespace OddsWatcher.Services;

/// <summary>
/// Jedan ciklus: (1) dnevna sinhronizacija liga, (2) raspored na svakih N sati,
/// (3) preuzimanje kvota samo za lige koje imaju meč u narednih 24h, uz raspodelu
/// dnevnog budžeta poziva, (4) poređenje i Telegram notifikacije.
/// </summary>
public class WatcherEngine(
    IDbContextFactory<AppDbContext> dbf,
    PropLineClient propLine,
    QuotaManager quota,
    AlertService alerts,
    WatcherState state,
    TimeProvider clock,
    ILogger<WatcherEngine> log)
{
    public const string Market1X2 = "1X2";
    public const string MarketGoals = "OU";

    // Akumulator "razlomljenih" poziva po ciklusu (npr. 3.5 poziva/ciklus => 3,4,3,4...)
    double _carry;
    DateOnly _carryDay;
    DateTime _lastSportsSyncUtc = DateTime.MinValue;
    DateTime _lastCleanupUtc = DateTime.MinValue;

    DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<string> RunCycleAsync(bool manual, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var s = await db.Settings.AsNoTracking().SingleAsync(ct);

        if (s.Paused && !manual) return "Pauzirano.";
        if (!propLine.IsConfigured) return "PropLine:ApiKey nije podešen – preskačem.";

        var notes = new List<string>();
        var now = Now;

        // 1) Lista liga – jednom dnevno (1 poziv)
        if (now - _lastSportsSyncUtc > TimeSpan.FromHours(24) || !await db.Leagues.AnyAsync(ct))
        {
            try
            {
                var n = await SyncLeaguesAsync(ct);
                _lastSportsSyncUtc = now;
                notes.Add($"lige sinhronizovane ({n} fudbalskih)");
            }
            catch (Exception ex) { notes.Add("sync liga nije uspeo: " + ex.Message); }
        }

        // 3) Noćna pauza: ako nijedan meč ne počinje pre QuietUnlessKickoffBeforeHour, ne troši pozive
        var tz = TimeHelper.Zone(s.TimeZoneId);
        var local = TimeHelper.ToLocal(now, tz);
        if (!manual && TimeHelper.InHourRange(local.Hour, s.QuietFromHour, s.QuietToHour))
        {
            var limitLocal = local.Date.AddHours(s.QuietUnlessKickoffBeforeHour);
            if (limitLocal <= local) limitLocal = limitLocal.AddDays(1);
            var limitUtc = TimeHelper.ToUtc(limitLocal, tz);
            var enabledKeys = await EnabledKeysAsync(db, ct);
            var early = await db.Matches.AnyAsync(m => enabledKeys.Contains(m.SportKey) && m.StartedUtc == null && m.CommenceTimeUtc > now && m.CommenceTimeUtc <= limitUtc, ct);
            if (!early) return Join(notes, "noćna pauza – nema mečeva pre " + s.QuietUnlessKickoffBeforeHour + "h, 0 poziva");
        }

        // 2) Raspored
        try { notes.Add(await RefreshSchedulesAsync(db, s, ct)); }
        catch (PropLineQuotaException ex) { return Join(notes, ex.Message); }

        // 3) Kvote
        try { notes.Add(await PollOddsAsync(db, s, manual, ct)); }
        catch (PropLineQuotaException ex) { notes.Add(ex.Message); }

        // 4) Notifikacije
        try { notes.Add(await alerts.EvaluateAsync(db, s, ct)); }
        catch (Exception ex) { log.LogError(ex, "Greška u proveri alarma"); notes.Add("alarmi: " + ex.Message); }

        if (now - _lastCleanupUtc > TimeSpan.FromHours(12))
        {
            await CleanupAsync(db, ct);
            _lastCleanupUtc = now;
        }

        return Join(notes, null);
    }

    static string Join(List<string> notes, string? last)
    {
        if (last is not null) notes.Add(last);
        return string.Join(" | ", notes.Where(n => !string.IsNullOrWhiteSpace(n)));
    }

    static async Task<List<string>> EnabledKeysAsync(AppDbContext db, CancellationToken ct) =>
        await db.Leagues.Where(l => l.Enabled && l.AvailableInApi).Select(l => l.SportKey).ToListAsync(ct);

    // ---------------------------------------------------------------- lige
    public async Task<int> SyncLeaguesAsync(CancellationToken ct)
    {
        var sports = await propLine.GetSportsAsync(ct);
        var soccer = sports.Where(x => x.Key.StartsWith("soccer", StringComparison.OrdinalIgnoreCase)).ToList();

        await using var db = await dbf.CreateDbContextAsync(ct);
        var existing = await db.Leagues.ToDictionaryAsync(l => l.SportKey, StringComparer.OrdinalIgnoreCase, ct);
        var firstSync = existing.Count == 0;

        foreach (var sp in soccer)
        {
            if (!existing.TryGetValue(sp.Key, out var l))
            {
                l = new League
                {
                    SportKey = sp.Key,
                    Title = DefaultLeagues.TitleFor(sp.Key) ?? sp.Title,
                    // Pri prvoj sinhronizaciji uključi podrazumevanih ~50 liga
                    Enabled = firstSync && DefaultLeagues.AllKeys.Contains(sp.Key),
                };
                db.Leagues.Add(l);
            }
            l.AvailableInApi = sp.Active;
        }
        var apiKeys = soccer.Select(x => x.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var l in existing.Values.Where(l => !apiKeys.Contains(l.SportKey)))
            l.AvailableInApi = false;

        await db.SaveChangesAsync(ct);
        state.Add($"Sinhronizovano {soccer.Count} fudbalskih takmičenja sa PropLine.");
        return soccer.Count;
    }

    // ---------------------------------------------------------------- raspored
    async Task<string> RefreshSchedulesAsync(AppDbContext db, AppSettings s, CancellationToken ct)
    {
        var now = Now;
        var cutoff = now.AddHours(-s.ScheduleRefreshHours);
        var due = await db.Leagues
            .Where(l => l.Enabled && l.AvailableInApi && (l.LastScheduleSyncUtc == null || l.LastScheduleSyncUtc <= cutoff))
            .OrderByDescending(l => l.Priority).ThenBy(l => l.LastScheduleSyncUtc)
            .ToListAsync(ct);
        if (due.Count == 0) return "";

        // Čuvamo mečeve do lookahead + interval rasporeda, da bi bili poznati do sledećeg osvežavanja.
        var horizon = now.AddHours(s.LookaheadHours + s.ScheduleRefreshHours);
        int calls = 0, found = 0;
        foreach (var l in due)
        {
            ct.ThrowIfCancellationRequested();
            List<PlEvent> events;
            try { events = await propLine.GetEventsAsync(l.SportKey, ct); calls++; }
            catch (HttpRequestException ex)
            {
                log.LogWarning("Raspored za {Key}: {Msg}", l.SportKey, ex.Message);
                calls++;
                l.LastScheduleSyncUtc = now;
                continue;
            }

            foreach (var e in events.Where(e => HasStarted(e, now)))
                await MarkStartedAsync(db, e.Id, now, "po rasporedu", ct);

            foreach (var e in events.Where(e => e.IsOutright != true && !HasStarted(e, now) && e.CommenceTime.ToUniversalTime() <= horizon))
            {
                await UpsertMatchAsync(db, e, now, ct);
                found++;
            }
            l.LastScheduleSyncUtc = now;
            await db.SaveChangesAsync(ct);
        }
        return $"raspored: {calls} liga, {found} mečeva";
    }

    static async Task<Match> UpsertMatchAsync(AppDbContext db, PlEvent e, DateTime now, CancellationToken ct)
    {
        var m = db.Matches.Local.FirstOrDefault(x => x.Id == e.Id) ?? await db.Matches.FindAsync([e.Id], ct);
        if (m is null)
        {
            m = new Match { Id = e.Id };
            db.Matches.Add(m);
        }
        m.SportKey = e.SportKey;
        m.HomeTeam = e.HomeTeam;
        m.AwayTeam = e.AwayTeam;
        var start = e.CommenceTime.ToUniversalTime();
        if (start > m.CommenceTimeUtc) m.StartedUtc = null; // meč je pomeren za kasnije
        m.CommenceTimeUtc = start;
        m.LastSeenUtc = now;
        return m;
    }

    // ---------------------------------------------------------------- detekcija početka meča
    static bool HasStarted(PlEvent e, DateTime now) => e.Live == true || e.CommenceTime.ToUniversalTime() <= now;

    /// <summary>Označava poznat meč kao započet: više se ne upisuju kvote i ne šalju alarmi.</summary>
    async Task MarkStartedAsync(AppDbContext db, string matchId, DateTime now, string reason, CancellationToken ct)
    {
        var m = await db.Matches.FindAsync([matchId], ct);
        if (m is null || m.StartedUtc is not null) return;
        m.StartedUtc = now;
        if (m.CommenceTimeUtc > now)
            state.Add($"Meč je počeo ranije ({reason}), prekidam praćenje: {m.HomeTeam} – {m.AwayTeam}");
    }

    // ---------------------------------------------------------------- budžet i kvote
    public record PlanItem(League League, DateTime NextKickoffUtc, int MatchCount, double Score);
    public record Plan(List<PlanItem> Candidates, int CallsThisCycle, double CallsPerCycle, int OddsBudget, int CyclesLeft, int ScheduleReserve);

    public async Task<Plan> BuildPlanAsync(AppDbContext db, AppSettings s, CancellationToken ct, bool manual = false)
    {
        var now = Now;
        var q = await quota.GetStatusAsync(ct);
        var leagues = await db.Leagues.Where(l => l.Enabled && l.AvailableInApi).ToListAsync(ct);
        var keys = leagues.Select(l => l.SportKey).ToList();
        var until = now.AddHours(s.LookaheadHours);

        var upcoming = await db.Matches
            .Where(m => keys.Contains(m.SportKey) && m.StartedUtc == null && m.CommenceTimeUtc > now && m.CommenceTimeUtc <= until)
            .GroupBy(m => m.SportKey)
            .Select(g => new { Key = g.Key, Next = g.Min(x => x.CommenceTimeUtc), Count = g.Count() })
            .ToListAsync(ct);

        // Rezerva za preostala osvežavanja rasporeda do UTC ponoći
        var reset = q.ResetUtc;
        var period = TimeSpan.FromHours(Math.Max(1, s.ScheduleRefreshHours));
        var scheduleReserve = 0;
        foreach (var l in leagues)
        {
            var next = l.LastScheduleSyncUtc is null ? now : l.LastScheduleSyncUtc.Value + period;
            if (next < now) next = now;
            if (next < reset) scheduleReserve += 1 + (int)((reset - next).Ticks / period.Ticks);
        }
        scheduleReserve += 1; // dnevni /v1/sports

        // Broj preostalih ciklusa (bez noćnih, kad se uglavnom ništa ne troši)
        var tz = TimeHelper.Zone(s.TimeZoneId);
        var interval = TimeSpan.FromMinutes(Math.Max(1, s.PollIntervalMinutes));
        var cyclesLeft = 0;
        for (var t = now; t < reset; t += interval)
            if (!TimeHelper.InHourRange(TimeHelper.ToLocal(t, tz).Hour, s.QuietFromHour, s.QuietToHour)) cyclesLeft++;
        cyclesLeft = Math.Max(1, cyclesLeft);

        // Tempo se računa po prvom ključu, da rezervni ne bi ubrzao potrošnju; tek kad prvi nema više budžeta, računaju se i rezervni.
        int BudgetFrom(int remaining) => Math.Max(0, remaining - scheduleReserve - s.SafetyReserveCalls);
        var oddsBudget = BudgetFrom(q.Keys.FirstOrDefault()?.Remaining ?? 0);
        if (oddsBudget == 0) oddsBudget = BudgetFrom(q.Remaining);
        var perCycle = (double)oddsBudget / cyclesLeft;

        var minGap = interval - TimeSpan.FromSeconds(30);
        var candidates = new List<PlanItem>();
        foreach (var u in upcoming)
        {
            var l = leagues.First(x => x.SportKey == u.Key);
            if (!manual && l.LastOddsPollUtc is DateTime lp && now - lp < minGap) continue;
            var sinceMin = l.LastOddsPollUtc is DateTime p ? (now - p).TotalMinutes : 360;
            var toKick = (u.Next - now).TotalHours;
            var urgency = toKick < 1 ? 4 : toKick < 3 ? 3 : toKick < 8 ? 2 : 1;
            candidates.Add(new PlanItem(l, u.Next, u.Count, Math.Min(sinceMin, 720) * urgency * Math.Max(1, l.Priority)));
        }
        candidates = candidates.OrderByDescending(c => c.Score).ToList();

        var day = DateOnly.FromDateTime(now);
        var carry = _carryDay == day ? _carry : 0;
        var allowed = (int)Math.Floor(carry + perCycle);
        return new Plan(candidates, Math.Min(allowed, candidates.Count), perCycle, oddsBudget, cyclesLeft, scheduleReserve);
    }

    async Task<string> PollOddsAsync(AppDbContext db, AppSettings s, bool manual, CancellationToken ct)
    {
        var plan = await BuildPlanAsync(db, s, ct, manual);
        var day = DateOnly.FromDateTime(Now);
        if (_carryDay != day) { _carry = 0; _carryDay = day; }
        _carry = Math.Min(_carry + plan.CallsPerCycle, Math.Max(3, plan.CallsPerCycle * 3));

        if (plan.Candidates.Count == 0)
            return "kvote: nijedna liga nije na redu (nema mečeva u narednih " + s.LookaheadHours + "h ili su osvežene u poslednjem ciklusu)";
        if (manual && plan.CallsThisCycle == 0 && plan.OddsBudget > 0)
            plan = plan with { CallsThisCycle = 1 };
        if (plan.CallsThisCycle == 0)
            return $"kvote: budžet ({plan.CallsPerCycle:0.00}/ciklus) – čekam, {plan.Candidates.Count} liga na čekanju";

        var markets = new List<string>();
        if (s.Track1X2) markets.Add("h2h");
        if (s.TrackGoals) markets.Add("totals");
        if (markets.Count == 0) return "kvote: nijedno tržište nije uključeno";
        var books = new[] { s.SharpBookmaker, s.DomesticBookmaker }.Where(b => !string.IsNullOrWhiteSpace(b)).Distinct().ToArray();

        int calls = 0, changes = 0, events = 0;
        foreach (var c in plan.Candidates.Take(plan.CallsThisCycle))
        {
            ct.ThrowIfCancellationRequested();
            var now = Now;
            List<PlEvent> data;
            try
            {
                data = await propLine.GetOddsAsync(c.League.SportKey, markets, books, ct);
            }
            catch (HttpRequestException ex)
            {
                calls++; _carry -= 1;
                c.League.LastOddsPollUtc = now;
                state.Add($"Greška kvote {c.League.SportKey}: {ex.Message}");
                continue;
            }
            calls++; _carry -= 1;
            c.League.LastOddsPollUtc = now;

            var until = now.AddHours(s.LookaheadHours);
            foreach (var e in data)
            {
                var start = e.CommenceTime.ToUniversalTime();
                if (e.IsOutright == true) continue;
                if (HasStarted(e, now))
                {
                    await MarkStartedAsync(db, e.Id, now, "PropLine", ct);
                    continue;
                }
                if (start > until) continue;
                var match = await UpsertMatchAsync(db, e, now, ct);
                if (match.StartedUtc is not null) continue;

                var existing = await db.OddsCurrent.Where(o => o.MatchId == match.Id).ToListAsync(ct);
                events++;
                changes += StoreOdds(db, existing, match, e, s, now);
            }
            await db.SaveChangesAsync(ct);
        }
        return $"kvote: {calls} poziva ({plan.CallsPerCycle:0.00}/ciklus), {events} mečeva, {changes} promena";
    }

    static int StoreOdds(AppDbContext db, List<OddsCurrent> existing, Match match, PlEvent e, AppSettings s, DateTime now)
    {
        var changes = 0;
        foreach (var bm in e.Bookmakers ?? [])
        {
            foreach (var mk in bm.Markets)
            {
                // Ne tražimo "period" parametar, pa API vraća samo ceo meč.
                if (mk.SuspendedAt is not null) continue;

                foreach (var (market, sel, point, price) in MapOutcomes(mk, e, s))
                {
                    var cur = existing.FirstOrDefault(o => o.Bookmaker == bm.Key && o.Market == market && o.Selection == sel);
                    if (cur is null)
                    {
                        cur = new OddsCurrent
                        {
                            MatchId = match.Id, Bookmaker = bm.Key, Market = market, Selection = sel, Point = point,
                            OpeningPrice = price, OpeningUtc = now, Price = price, UpdatedUtc = now, LastSeenUtc = now,
                        };
                        db.OddsCurrent.Add(cur);
                        existing.Add(cur);
                        db.OddsSnapshots.Add(new OddsSnapshot { MatchId = match.Id, Bookmaker = bm.Key, Market = market, Selection = sel, Point = point, Price = price, CapturedUtc = now });
                        changes++;
                    }
                    else
                    {
                        cur.LastSeenUtc = now;
                        if (cur.Price != price)
                        {
                            cur.Price = price;
                            cur.UpdatedUtc = now;
                            db.OddsSnapshots.Add(new OddsSnapshot { MatchId = match.Id, Bookmaker = bm.Key, Market = market, Selection = sel, Point = point, Price = price, CapturedUtc = now });
                            changes++;
                        }
                    }
                }
            }
        }
        return changes;
    }

    /// <summary>h2h → 1/X/2, totals (linija 2.5) → U (0-2) / O (3+).</summary>
    static IEnumerable<(string Market, string Sel, decimal? Point, decimal Price)> MapOutcomes(PlMarket mk, PlEvent e, AppSettings s)
    {
        foreach (var o in mk.Outcomes)
        {
            if (o.Decimal is not decimal price || price <= 1m) continue;
            if (mk.Key is "h2h" or "h2h_3_way" && s.Track1X2)
            {
                string? sel = o.Side?.ToLowerInvariant() switch
                {
                    "home" => "1", "draw" => "X", "away" => "2",
                    _ => Same(o.Name, e.HomeTeam) ? "1" : Same(o.Name, e.AwayTeam) ? "2"
                       : o.Name.Equals("Draw", StringComparison.OrdinalIgnoreCase) || o.Name.Equals("Tie", StringComparison.OrdinalIgnoreCase) ? "X" : null,
                };
                if (sel is not null) yield return (Market1X2, sel, null, price);
            }
            // Samo ukupni golovi na meču – "team" je popunjen kod golova pojedinačnog tima
            else if (mk.Key == "totals" && mk.Team is null && s.TrackGoals && o.Point == s.GoalsLine)
            {
                if (o.Name.StartsWith("Over", StringComparison.OrdinalIgnoreCase)) yield return (MarketGoals, "O", o.Point, price);
                else if (o.Name.StartsWith("Under", StringComparison.OrdinalIgnoreCase)) yield return (MarketGoals, "U", o.Point, price);
            }
        }
    }

    static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    async Task CleanupAsync(AppDbContext db, CancellationToken ct)
    {
        var old = Now.AddDays(-3);
        var oldIds = db.Matches.Where(m => m.CommenceTimeUtc < old).Select(m => m.Id);
        await db.OddsCurrent.Where(o => oldIds.Contains(o.MatchId)).ExecuteDeleteAsync(ct);
        await db.OddsSnapshots.Where(o => o.CapturedUtc < Now.AddDays(-30)).ExecuteDeleteAsync(ct);
        await db.Matches.Where(m => m.CommenceTimeUtc < old).ExecuteDeleteAsync(ct);
        await db.ApiKeyUsage.Where(u => u.DateUtc < DateOnly.FromDateTime(Now.AddDays(-60))).ExecuteDeleteAsync(ct);
    }
}
