namespace OddsWatcher.Services;

/// <summary>
/// Prati da li je osvežavanje pokrenuto dugmetom završeno, da Statistika zna kad da se ponovo učita.
/// Zahtev koji stigne usred prolaza se ne računa kao završen tim prolazom, nego tek sledećim.
/// </summary>
public class RefreshTracker(TimeProvider clock)
{
    int _requested, _done;
    long _doneTicks;

    public bool Busy => Volatile.Read(ref _requested) != Volatile.Read(ref _done);
    /// <summary>Kad je završeno poslednje osvežavanje na dugme; null ako ga od pokretanja nije bilo.</summary>
    public DateTime? DoneUtc => Interlocked.Read(ref _doneTicks) is > 0 and var t ? new DateTime(t, DateTimeKind.Utc) : null;

    /// <summary>Poziva se pre buđenja servisa.</summary>
    public void Request() => Interlocked.Increment(ref _requested);

    /// <summary>Na početku prolaza; vraća zahteve koje taj prolaz pokriva.</summary>
    public int Begin() => Volatile.Read(ref _requested);

    /// <summary>Da li prolaz pokriva zahtev koji još nije ispunjen.</summary>
    public bool Requested(int covered) => covered != Volatile.Read(ref _done);

    /// <summary>Na kraju prolaza, i kad nije uspeo.</summary>
    public void End(int covered)
    {
        if (!Requested(covered)) return;
        Interlocked.Exchange(ref _doneTicks, clock.GetUtcNow().UtcTicks);
        Volatile.Write(ref _done, covered);
    }
}
