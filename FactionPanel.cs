namespace Atlas
{
    using GameHelper;
    using GameOffsets.Objects.UiElement;
    using ImGuiNET;
    using Newtonsoft.Json.Linq;
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Globalization;
    using System.Net.Http;
    using System.Numerics;
    using System.Threading.Tasks;

    // Faction standings of the castle league (three joinable factions; faction strength drives the
    // bonuses). Source: GGG's public endpoint web.poecdn.com/api/endgame-castles/<league>, which lists
    // every castle with its faction, owner, relative strength and commanders. Fetched in the background
    // (only while the atlas is open, at most every RefreshInterval) for the castle minimap.
    public sealed partial class Atlas
    {
        private static readonly HttpClient FactionHttp = CreateFactionHttp();

        private static HttpClient CreateFactionHttp()
        {
            var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/159.0.0.0 Safari/537.36");
            return http;
        }
        // The castle minimap shows attacks / weapons, which change fast: poll every 5 minutes while it is on
        // (the API itself refreshes about every 20 minutes; one request is ~20 KB).
        private TimeSpan FactionRefreshInterval =>
            TimeSpan.FromMinutes(Settings.ShowCastleMinimap ? 5
                : Math.Clamp((Settings.FactionRefreshMinutes + 2) / 5 * 5, 5, 60));
        private static readonly string[] FactionOrder = { "Ezomyte", "Maraketh", "Karui" };

        private sealed class FactionStat
        {
            public int Castles;
            public long Commanders;
            public double StrengthSum;
        }

        private readonly object factionLock = new();
        private Dictionary<string, FactionStat> factionStats;   // null until the first successful fetch
        private int factionTotalCastles;
        private DateTime? factionLastUpdate;
        private int factionBloodMoon, factionUnderAttack;
        private string factionError;
        private string factionLeagueFetched;
        private DateTime factionNextFetch = DateTime.MinValue;
        private bool factionFetching;
        private bool factionForceFetch;

        // Settings tab "Factions".
        private void DrawFactionSettings()
        {
            DrawConquerorsSettings();
            ImGui.Checkbox(this.L("atlas.faction_diag", "Diagnostics window (debug)"), ref Settings.FactionDiagnostics);
            Hint("atlas.faction_diag_hint", "Shows every stage of factions / outposts / army / battle detection with OK / WARN / FAIL. Open the atlas or the army window, then screenshot it or press \"Copy\".");
            // League + refresh of GGG's endgame-castles API, which feeds the castle minimap.
            ImGui.BeginDisabled(!Settings.ShowCastleMinimap);
            ImGui.SetNextItemWidth(260);
            if (ImGui.InputText(this.L("atlas.faction_league", "League"), ref Settings.FactionLeague, 64))
                factionForceFetch = true;
            ImGui.SetNextItemWidth(260);
            int mins = Math.Clamp(Settings.FactionRefreshMinutes / 5, 1, 12);
            if (ImGui.SliderInt(this.L("atlas.faction_refresh", "Refresh every"), ref mins, 1, 12,
                    (mins * 5).ToString(CultureInfo.InvariantCulture) + " " + this.L("atlas.faction_min", "min")))
                Settings.FactionRefreshMinutes = mins * 5;
            ImGui.EndDisabled();
            ImGui.Checkbox(this.L("atlas.mm_show", "Show the castle minimap"), ref Settings.ShowCastleMinimap);
            Hint("atlas.mm_hint", "Every castle of the league from the same API, laid out like the Live Map, in the top-right corner. Castles you have seen are ringed white; click one to pan the atlas there. The white frame is the part of the atlas on screen.");
            ImGui.Checkbox(this.L("atlas.team_show", "Recommend the best army on the army window"), ref Settings.ConquerorsTeam);
            Hint("atlas.team_hint", "Picks the best 8 stacks out of army + reserve by power, front/back roles and ally effects (auras). Green = take from reserve, red = drop from army. Open outposts that would improve it lead the table below in blue.");
#pragma warning disable CS0162 // feature switched off by a const
            if (CounterPickFeature)
            {
                ImGui.Checkbox(this.L("atlas.cp_enable", "Counter-pick for atlas battles"), ref Settings.ConquerorsCounterPick);
                Hint("atlas.cp_enable_hint", "Opening a Conquerors attack window on the atlas shows whether your army fits that battle, and which stacks to remove / add in the castle army window. It picks the lightest army that still wins with a safety margin. Stacks that never shrink (Execratus Poleaxe) are always kept in the front row. The castle army window has to be opened once first.");
                ImGui.BeginDisabled(!Settings.ConquerorsCounterPick);
                ImGui.SetNextItemWidth(260);
                int cpPct = Math.Clamp(Settings.ConquerorsCounterMarginPct, 0, 50);
                if (ImGui.SliderInt(this.L("atlas.cp_margin", "Safety margin"), ref cpPct, 0, 50, "%d%%"))
                    Settings.ConquerorsCounterMarginPct = cpPct;
                ImGui.EndDisabled();
            }
#pragma warning restore CS0162
            DrawRecruitTable();
        }

        private void RequestFactionData()
        {
            var league = (Settings.FactionLeague ?? string.Empty).Trim();
            if (league.Length == 0 || factionFetching)
                return;
            if (DateTime.UtcNow < factionNextFetch && league == factionLeagueFetched && !factionForceFetch)
                return;
            factionForceFetch = false;

            factionFetching = true;
            factionNextFetch = DateTime.UtcNow + FactionRefreshInterval;
            var url = "https://web.poecdn.com/api/endgame-castles/" + Uri.EscapeDataString(league);
            lock (factionLock)
            {
                factionDiagUrl = url;
                factionDiagAt = DateTime.UtcNow;
                factionDiagAttempts++;
                factionDiagHttp = "request in flight…";
            }
            Task.Run(async () =>
            {
                string json = null;
                try
                {
                    var sw = Stopwatch.StartNew();
                    using var resp = await FactionHttp.GetAsync(url).ConfigureAwait(false);
                    json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    lock (factionLock)
                        factionDiagHttp = string.Format(CultureInfo.InvariantCulture, "HTTP {0} {1}, {2} chars, {3} ms",
                            (int)resp.StatusCode, resp.StatusCode, json.Length, sw.ElapsedMilliseconds);
                    resp.EnsureSuccessStatusCode();
                    var root = JObject.Parse(json);
                    var stats = new Dictionary<string, FactionStat>(StringComparer.OrdinalIgnoreCase);
                    int total = 0, bloodMoon = 0, underAttack = 0, entries = 0, noFaction = 0;
                    var castles = new List<CastleInfo>(128);
                    if (root["data"] is JArray data)
                    {
                        foreach (var c in data)
                        {
                            entries++;
                            castles.Add(ParseCastle(c));
                            var faction = (string)c["faction"];
                            if (string.IsNullOrEmpty(faction))
                            {
                                noFaction++;
                                continue;
                            }
                            if (!stats.TryGetValue(faction, out var st))
                                stats[faction] = st = new FactionStat();
                            st.Castles++;
                            st.Commanders += (long?)c["commanders"] ?? 0;
                            st.StrengthSum += (double?)c["relative_strength"] ?? 0;
                            total++;
                            // Castle flags (empty so far): count the ones that look like the site's
                            // "Blood Moon" / "Under Attack" chips.
                            if (c["flags"] is JObject fl)
                                foreach (var kv in fl)
                                {
                                    if (kv.Value == null || kv.Value.Type == JTokenType.Null
                                        || (kv.Value.Type == JTokenType.Boolean && !(bool)kv.Value))
                                        continue;
                                    var k = kv.Key.ToLowerInvariant();
                                    if (k.Contains("blood") || k.Contains("moon")) bloodMoon++;
                                    else if (k.Contains("attack") || k.Contains("siege")) underAttack++;
                                }
                        }
                    }

                    lock (factionLock)
                    {
                        var keys = new List<string>();
                        foreach (var p in root.Properties())
                            keys.Add(p.Name + ":" + p.Value.Type);
                        factionDiagShape = string.Format(CultureInfo.InvariantCulture,
                            "root {{{0}}}; data entries {1}, without faction {2}", string.Join(", ", keys), entries, noFaction);
                        factionDiagSnippet = root["data"] is JArray ? null : Snip(json);
                        factionStats = stats;
                        factionCastles = castles;
                        factionTotalCastles = total;
                        var lu = root["meta"]?["last_update"];
                        factionLastUpdate = lu == null ? null
                            : lu.Type == JTokenType.Date ? lu.ToObject<DateTime>().ToUniversalTime()
                            : DateTime.TryParse((string)lu, CultureInfo.InvariantCulture,
                                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? d : null;
                        factionBloodMoon = bloodMoon;
                        factionUnderAttack = underAttack;
                        factionError = null;
                        factionLeagueFetched = league;
                    }
                }
                catch (Exception ex)
                {
                    lock (factionLock)
                    {
                        factionError = ex.GetType().Name + ": " + ex.Message;
                        factionLeagueFetched = league;
                        factionDiagSnippet = json == null ? null : Snip(json);
                        if (json == null)
                            factionDiagHttp = "no response (" + ex.GetType().Name + ")";
                    }
                    factionNextFetch = DateTime.UtcNow + TimeSpan.FromMinutes(1);
                }
                finally
                {
                    factionFetching = false;
                }
            });
        }
    }
}
