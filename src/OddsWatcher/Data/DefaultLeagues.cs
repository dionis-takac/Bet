namespace OddsWatcher.Data;

/// <summary>
/// Fudbalska takmičenja koja PropLine nudi (ključevi provereni preko /v1/sports, decembar 2026).
/// Pri prvoj sinhronizaciji uključuju se sve lige sa ove liste; nova takmičenja koja PropLine
/// kasnije doda pojaviće se na stranici "Lige" kao isključena.
/// </summary>
public static class DefaultLeagues
{
    public static readonly (string Title, string[] Keys)[] All =
    [
        ("Engleska – Premier liga", ["soccer_epl"]),
        ("Engleska – Championship", ["soccer_championship"]),
        ("Engleska – League Two", ["soccer_england_league2"]),
        ("Engleska – FA kup", ["soccer_fa_cup"]),
        ("Engleska – Liga kup", ["soccer_england_efl_cup"]),
        ("Španija – La Liga", ["soccer_la_liga"]),
        ("Španija – Segunda", ["soccer_spain_segunda_division"]),
        ("Španija – Kup kralja", ["soccer_spain_copa_del_rey"]),
        ("Italija – Serie A", ["soccer_serie_a"]),
        ("Italija – Serie B", ["soccer_italy_serie_b"]),
        ("Italija – Kup", ["soccer_italy_coppa_italia"]),
        ("Nemačka – Bundesliga", ["soccer_bundesliga"]),
        ("Nemačka – 2. Bundesliga", ["soccer_germany_bundesliga2"]),
        ("Nemačka – DFB Pokal", ["soccer_germany_dfb_pokal"]),
        ("Francuska – Ligue 1", ["soccer_ligue_1"]),
        ("Francuska – Kup", ["soccer_france_coupe_de_france"]),
        ("Holandija – Eredivisie", ["soccer_eredivisie"]),
        ("Holandija – Eerste Divisie", ["soccer_netherlands_eerste_divisie"]),
        ("Portugal – Primeira Liga", ["soccer_primeira_liga"]),
        ("Belgija – Pro League", ["soccer_belgium_pro_league"]),
        ("Turska – Super Lig", ["soccer_turkey_super_lig"]),
        ("Turska – Kup", ["soccer_turkey_cup"]),
        ("Grčka – Super liga", ["soccer_greek_super_league"]),
        ("Grčka – Super liga 2", ["soccer_greek_super_league_2"]),
        ("Švajcarska – Super liga", ["soccer_swiss_super_league"]),
        ("Švedska – Allsvenskan", ["soccer_sweden_allsvenskan"]),
        ("Norveška – Eliteserien", ["soccer_eliteserien"]),
        ("Škotska – Premiership", ["soccer_scottish_premiership"]),
        ("UEFA Liga šampiona", ["soccer_uefa_champions_league"]),
        ("UEFA Liga Evrope", ["soccer_uefa_europa_league"]),
        ("UEFA Liga konferencije", ["soccer_uefa_conference_league"]),
        ("UEFA Liga nacija", ["soccer_uefa_nations_league"]),
        ("FIFA Svetsko prvenstvo", ["soccer_fifa_world_cup"]),
        ("SAD – MLS", ["soccer_mls"]),
        ("Meksiko – Liga MX", ["soccer_liga_mx"]),
        ("Brazil – Serie A", ["soccer_brasileirao"]),
        ("Argentina – Liga Profesional", ["soccer_argentina_primera"]),
        ("Copa Libertadores", ["soccer_copa_libertadores"]),
        ("Copa Sudamericana", ["soccer_copa_sudamericana"]),
        ("Japan – J1 liga", ["soccer_japan_j_league"]),
        ("Japan – J2 liga", ["soccer_japan_j2_league"]),
        ("Australija – A-League", ["soccer_a_league"]),
        ("Saudijska Arabija – Pro liga", ["soccer_saudi_pro"]),
    ];

    public static readonly HashSet<string> AllKeys =
        All.SelectMany(x => x.Keys).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static string? TitleFor(string key) =>
        All.FirstOrDefault(x => x.Keys.Contains(key, StringComparer.OrdinalIgnoreCase)).Title;
}
