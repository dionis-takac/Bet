using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace OddsWatcher.Services;

/// <summary>Prepoznaje isti meč kod dve kladionice: vreme početka + slična imena timova.</summary>
public static partial class TeamMatcher
{
    const double MinTeam = 0.5, MinSum = 1.5;

    static readonly HashSet<string> Noise =
        ["fc", "fk", "cf", "sc", "ac", "afc", "sk", "if", "bk", "club", "cd", "ud", "as", "ss", "nk", "sv", "the", "al", "de", "women", "w",
         "hc", "hk", "bc", "kk"];

    public record Team2(string League, string Home, string Away, DateTime StartUtc);

    /// <summary>Uparuje pohlepno, od najsličnijih; svaki meč se koristi najviše jednom.</summary>
    public static List<(A A, B B)> Pair<A, B>(IEnumerable<A> left, Func<A, Team2> l, IEnumerable<B> right, Func<B, Team2> r, TimeSpan maxTimeDiff, bool people = false)
        where A : class where B : class
    {
        var rights = right.Select(b => (Item: b, Key: Prepare(r(b), people))).ToList();
        var found = new List<(double Score, A A, B B)>();
        foreach (var a in left)
        {
            var x = Prepare(l(a), people);
            foreach (var (b, y) in rights)
            {
                if ((x.Start - y.Start).Duration() > maxTimeDiff || x.Tag != y.Tag) continue;
                var h = Similarity(x.Home, y.Home);
                if (h < MinTeam) continue;
                var w = Similarity(x.Away, y.Away);
                if (w >= MinTeam && h + w >= MinSum) found.Add((h + w, a, b));
            }
        }
        var usedA = new HashSet<A>(ReferenceEqualityComparer.Instance);
        var usedB = new HashSet<B>(ReferenceEqualityComparer.Instance);
        var result = new List<(A, B)>();
        foreach (var f in found.OrderByDescending(f => f.Score))
        {
            if (usedA.Contains(f.A) || usedB.Contains(f.B)) continue;
            usedA.Add(f.A);
            usedB.Add(f.B);
            result.Add((f.A, f.B));
        }
        return result;
    }

    /// <summary>
    /// Isto vreme i jedan tim praktično istog imena: "KCB – Kenya Police" i "Kenya Commercial Bank – Kenya Police",
    /// "Connahs Quay Nomads – The New Saints" i "Connah's Quay – TNS". Dovoljno za rezultat, jer isti tim ne igra dva meča odjednom
    /// (i koristi se samo kad je takav meč jedan); za kvote se koristi samo <see cref="Pair"/>.
    /// </summary>
    public static bool SharesTeam(Team2 a, Team2 b, TimeSpan maxTimeDiff)
    {
        var (x, y) = (Prepare(a, false), Prepare(b, false));
        return (x.Start - y.Start).Duration() <= maxTimeDiff && x.Tag == y.Tag && (Similarity(x.Home, y.Home) >= SameTeam || Similarity(x.Away, y.Away) >= SameTeam);
    }
    const double SameTeam = 0.8;

    record Key(string Home, string Away, string Tag, DateTime Start);

    static Key Prepare(Team2 t, bool people) => new(Name(t.Home, people), Name(t.Away, people), people ? "" : Tag($"{t.League} {t.Home} {t.Away}"), t.StartUtc);

    /// <summary>"Novak Djokovic" i "Djokovic Novak" postaju isto.</summary>
    static string Name(string s, bool people) => people ? string.Join(' ', Normalize(s).Split(' ').Order(StringComparer.Ordinal)) : Normalize(s);

    /// <summary>Žene i mlađe kategorije imaju ista imena timova, pa oznaka mora da se poklopi.</summary>
    static string Tag(string s) =>
        (Women().IsMatch(s) ? "w" : "") + (Youth().Match(s) is { Success: true } m ? m.Groups[1].Value : "");

    [GeneratedRegex(@"\b(women|woman|w|žene|zene|ladies|feminin\w*|femenin\w*|frauen)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Women();
    [GeneratedRegex(@"\bu-?\s?(\d\d)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Youth();

    static string Normalize(string s)
    {
        // Apostrof se briše ("Connah's" = "Connahs"), a "oe", "ae", "ue" su ö, ä, ü ("Oerebro", "Vaexjoe" = "Orebro", "Vaxjo").
        s = s.ToLowerInvariant().Replace("đ", "dj").Replace('ø', 'o').Replace('ı', 'i').Replace('ł', 'l').Replace("'", "").Replace("’", "")
            .Replace("oe", "o").Replace("ae", "a").Replace("ue", "u");
        var sb = new StringBuilder();
        foreach (var c in s.Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                sb.Append(c is >= 'a' and <= 'z' or >= '0' and <= '9' ? c : ' ');
        var words = sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var kept = words.Where(w => !Noise.Contains(w)).ToArray();
        return string.Join(' ', kept.Length > 0 ? kept : words);
    }

    static double Similarity(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return 0;
        var ratio = 2.0 * CommonLength(a, b) / (a.Length + b.Length);
        // Zajednička duža reč: "Aris" i "Aris Thessaloniki"
        return a.Split(' ').Intersect(b.Split(' ')).Any(w => w.Length > 3) ? Math.Max(ratio, 0.8) : ratio;
    }

    /// <summary>Zbir dužina zajedničkih delova (Ratcliff/Obershelp).</summary>
    static int CommonLength(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        if (a.IsEmpty || b.IsEmpty) return 0;
        int best = 0, ea = 0, eb = 0;
        var prev = new int[b.Length + 1];
        for (var i = 1; i <= a.Length; i++)
        {
            var cur = new int[b.Length + 1];
            for (var j = 1; j <= b.Length; j++)
                if (a[i - 1] == b[j - 1] && (cur[j] = prev[j - 1] + 1) > best) (best, ea, eb) = (cur[j], i, j);
            prev = cur;
        }
        return best == 0 ? 0 : best + CommonLength(a[..(ea - best)], b[..(eb - best)]) + CommonLength(a[ea..], b[eb..]);
    }
}
