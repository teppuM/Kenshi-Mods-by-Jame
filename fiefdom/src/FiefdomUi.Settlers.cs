using System.Globalization;
using System.Numerics;
using Meitou.Data.Ui;
using Meitou.Game.Ui;
using Meitou.Simulation;

namespace Fiefdom;

sealed partial class FiefdomUi
{
    #region Tab 3: Settlers (includes Allowed Races)

    static void BuildSettlersTab(UiNode parent, float w, float h, Keys keys, TownView town)
    {
        const float gap = 10f;
        float leftW = MathF.Floor((w - gap) * 0.52f);
        float rightW = w - gap - leftW;
        float leftInnerW = Math.Max(160f, leftW - 32f);
        float rightInnerW = Math.Max(160f, rightW - 30f);

        // Left card: single-line settler rules and steward
        string leftTitle = town.IsCityProperty ? "CITY RECRUITMENT AND STEWARD" : "SETTLER RULES AND STEWARD";
        var left = MakeCard(keys, "set-left", leftTitle, town.IsCityProperty ? "Solo applicants" : "", 0f, 0f, leftW, h);
        var lscroll = new UiNode(keys.Node("set-left-scroll"), UiNodeKind.ScrollView)
        {
            Placement = P(leftW - 10f, h - 34f, 5f, 28f), Flow = UiFlow.Column, Gap = Px(4f), Padding = Px(3f), ScrollBar = true, ScrollStep = Px(26f),
        };

        // Settlers Open/Closed
        var rOpen = MakeSettingRow(keys, "set-r-open", 0, town.IsCityProperty ? "Recruit workers" : "Settlers", leftInnerW - 100f);
        rOpen.Children.Add(new UiNode(keys.Node("set-open"), UiNodeKind.Button)
        {
            Placement = P(78f, 22f, Right: 4f, Top: 3f), Style = town.Open ? keys.SmallChosen : keys.Small,
            Text = town.Open ? "Open" : "Closed", Action = keys.Do, Argument = "open",
        });
        lscroll.Children.Add(rOpen);

        AddWrappedLines(lscroll, keys, "set-next", town.NextGroup, leftInnerW - 8f, keys.Note, 0.85f, 17f, "  ");

        // Resident cap (direct numeric input + step buttons)
        bool canManage = FiefdomSystem.LocalViewer.CanManage(town);
        int capStep = town.IsCityProperty ? 2 : 5;
        var rCap = MakeSettingRow(keys, "set-r-cap", 1, FiefdomText.T($"Resident cap ({town.Residents} now)"), leftInnerW - 154f);
        rCap.Children.Add(new UiNode(keys.Node("set-cap-down"), UiNodeKind.Button)
        {
            Placement = P(32f, 22f, Right: 104f, Top: 3f), Style = keys.Small, Text = $"-{capStep}", Enabled = canManage, Action = keys.Do, Argument = $"cap:-{capStep}",
        });
        rCap.Children.Add(new UiNode(keys.Node("set-cap"), UiNodeKind.TextBox)
        {
            Placement = P(60f, 22f, Right: 40f, Top: 3f), Style = keys.Input,
            Text = NumDraft("cap", town.Cap.ToString(CultureInfo.InvariantCulture)),
            Tooltip = "Type a resident cap (1 to 200) or use the step buttons.",
            Enabled = canManage, Action = keys.TextAction, Argument = "num:cap", MaxLength = 4,
        });
        rCap.Children.Add(new UiNode(keys.Node("set-cap-up"), UiNodeKind.Button)
        {
            Placement = P(32f, 22f, Right: 4f, Top: 3f), Style = keys.Small, Text = $"+{capStep}", Enabled = canManage, Action = keys.Do, Argument = $"cap:{capStep}",
        });
        lscroll.Children.Add(rCap);

        // Animal cap (player outposts only, direct numeric input + step buttons)
        if (!town.IsCityProperty)
        {
            var rACap = MakeSettingRow(keys, "set-r-acap", 2, FiefdomText.T($"Animal cap ({town.Animals.Count} now)"), leftInnerW - 154f);
            rACap.Children.Add(new UiNode(keys.Node("set-acap-down"), UiNodeKind.Button)
            {
                Placement = P(32f, 22f, Right: 104f, Top: 3f), Style = keys.Small, Text = "-2", Enabled = canManage, Action = keys.Do, Argument = "animal-cap:-2",
            });
            rACap.Children.Add(new UiNode(keys.Node("set-acap"), UiNodeKind.TextBox)
            {
                Placement = P(60f, 22f, Right: 40f, Top: 3f), Style = keys.Input,
                Text = NumDraft("animal-cap", town.AnimalCap.ToString(CultureInfo.InvariantCulture)),
                Tooltip = "Type an animal cap (0 to 100) or use the step buttons.",
                Enabled = canManage, Action = keys.TextAction, Argument = "num:animal-cap", MaxLength = 4,
            });
            rACap.Children.Add(new UiNode(keys.Node("set-acap-up"), UiNodeKind.Button)
            {
                Placement = P(32f, 22f, Right: 4f, Top: 3f), Style = keys.Small, Text = "+2", Enabled = canManage, Action = keys.Do, Argument = "animal-cap:2",
            });
            lscroll.Children.Add(rACap);
        }

        // Arrival pace
        var rPace = MakeSettingRow(keys, "set-r-pace", 3, "Arrival pace", leftInnerW - 112f);
        rPace.Children.Add(new UiNode(keys.Node("set-pace"), UiNodeKind.Button)
        {
            Placement = P(96f, 22f, Right: 4f, Top: 3f), Style = keys.Small, Text = town.Pace.ToString(), Action = keys.Do, Argument = "pace",
        });
        lscroll.Children.Add(rPace);

        // Weather & harmed settlers
        string weatherLabel = town.Harms.Length > 0 ? FiefdomText.T($"Weather ({town.Harms})") : FiefdomText.T($"Weather ({town.Region}: none)");
        var rWeather = MakeSettingRow(keys, "set-r-weather", 4, weatherLabel, leftInnerW - 148f);
        rWeather.Children.Add(new UiNode(keys.Node("set-harmed"), UiNodeKind.Button)
        {
            Placement = P(132f, 22f, Right: 4f, Top: 3f), Style = town.AllowHarmed ? keys.SmallChosen : keys.Small,
            Text = town.AllowHarmed ? "Allow harmed: Yes" : "Allow harmed: No", Action = keys.Do, Argument = "harmed",
        });
        lscroll.Children.Add(rWeather);

        // Town pull
        var rPull = MakeSettingRow(keys, "set-r-pull", 5, "Town pull", leftInnerW - 110f);
        rPull.Children.Add(new UiNode(keys.Node("set-pull"), UiNodeKind.Label)
        {
            Placement = P(90f, 22f, Right: 8f, Top: 3f), Style = keys.RightText, Text = $"{HexGold}{town.Pull} / 100",
        });
        lscroll.Children.Add(rPull);
        if (town.PullReasons.Count > 0)
            AddWrappedLines(lscroll, keys, "set-pull-why", string.Join(", ", town.PullReasons.Select(FiefdomText.T)), leftInnerW - 8f, keys.Note, 0.85f, 17f, "  ");

        // Steward status summary (managed on Work tab / Custom Jobs)
        var rStew = MakeSettingRow(keys, "set-r-steward", 6, FiefdomText.T($"Steward: {town.Steward}"), leftInnerW - 124f);
        rStew.Children.Add(new UiNode(keys.Node("set-steward-work"), UiNodeKind.Button)
        {
            Placement = P(116f, 22f, Right: 4f, Top: 3f), Style = keys.Small,
            Text = "Manage in Work", Tooltip = "Assign Stewards, shifts, uniforms, and titles on the Work tab (Town Roles) or via Custom Jobs.",
            Action = keys.Do, Argument = $"jump-tab:{FiefdomWindow.WorkTab}",
        });
        lscroll.Children.Add(rStew);
        AddWrappedLines(lscroll, keys, "set-steward-note", town.StewardNote, leftInnerW - 8f, keys.Note, 0.85f, 17f, "  ");

        left.Children.Add(lscroll);
        parent.Children.Add(left);

        // Right card: Allowed Races (scrollable, grouped by race group)
        int keptCount = town.Races.Count(r => r.BlockedMask == SexMask.Both);
        int partialCount = town.Races.Count(r => r.BlockedMask is SexMask.Male or SexMask.Female);
        int fullWelcome = town.Races.Count - keptCount - partialCount;
        string raceSummary = town.Races.Count == 0 ? "None in region"
            : partialCount > 0 ? FiefdomText.T($"{fullWelcome} all, {partialCount} partial, {keptCount} out")
            : FiefdomText.T($"{fullWelcome} welcome, {keptCount} out");
        var right = MakeCard(keys, "set-right", "ALLOWED RACES (SETTLERS)", raceSummary, leftW + gap, 0f, rightW, h);
        // Search bar + status filter dropdown for Allowed Races
        float rfW = 104f;
        float rClrW = s_raceSearch.Length > 0 ? 24f : 0f;
        right.Children.Add(new UiNode(keys.Node("race-filter-dd"), UiNodeKind.Button)
        {
            Placement = P(rfW, 22f, 6f, 28f), Style = s_raceFilter > 0 ? keys.SmallChosen : keys.Small,
            Text = FitText(FiefdomText.T($"{RaceFilterLabels[Math.Clamp(s_raceFilter, 0, RaceFilterLabels.Length - 1)]} v"), rfW - 8f, SmallButtonScale),
            Action = keys.Do, Argument = "dd:race-filter",
        });
        right.Children.Add(new UiNode(keys.Node("race-search"), UiNodeKind.TextBox)
        {
            Placement = P(Math.Max(80f, rightW - rfW - 18f - rClrW), 22f, rfW + 10f, 28f),
            Style = keys.Input, Text = s_raceSearch, Action = keys.TextAction, Argument = "search:race", MaxLength = 40,
        });
        if (s_raceSearch.Length > 0)
        {
            right.Children.Add(new UiNode(keys.Node("race-search-clr"), UiNodeKind.Button)
            {
                Placement = P(20f, 22f, Right: 6f, Top: 28f), Style = keys.Small, Text = "X",
                Action = keys.Do, Argument = "clear-search:race",
            });
        }
        var rscroll = new UiNode(keys.Node("race-scroll"), UiNodeKind.ScrollView)
        {
            Placement = P(rightW - 10f, Math.Max(60f, h - 60f), 5f, 54f), Flow = UiFlow.Column, Gap = Px(4f), Padding = Px(2f), ScrollBar = true, ScrollStep = Px(28f),
        };

        string rq = s_raceSearch.Trim();
        var filteredRaces = town.Races.Where(r =>
        {
            if (s_raceFilter == 1 && r.BlockedMask != SexMask.None) return false;
            if (s_raceFilter == 2 && r.BlockedMask is not (SexMask.Male or SexMask.Female)) return false;
            if (s_raceFilter == 3 && r.BlockedMask != SexMask.Both) return false;
            if (rq.Length > 0 && !r.Name.Contains(rq, StringComparison.OrdinalIgnoreCase) && !r.Group.Contains(rq, StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }).ToList();

        if (filteredRaces.Count == 0)
        {
            rscroll.Children.Add(new UiNode(keys.Node("race-none"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 24f), Style = keys.Note,
                Text = town.Races.Count == 0 ? "  No settler groups come from this region." : "  No races match your filter.",
            });
        }
        else
        {
            int n = 0;
            foreach (var group in filteredRaces.GroupBy(r => r.Group))
            {
                var races = group.ToList();
                bool hasTwo = races.Any(r => r.TwoSexes);
                bool allNone = races.All(r => r.BlockedMask == SexMask.None);
                bool allOut = races.All(r => r.BlockedMask == SexMask.Both);
                bool menOnly = hasTwo && races.All(r => r.TwoSexes ? r.BlockedMask == SexMask.Female : r.BlockedMask == SexMask.Both);
                bool womenOnly = hasTwo && races.All(r => r.TwoSexes ? r.BlockedMask == SexMask.Male : r.BlockedMask == SexMask.Both);
                int kept = races.Count(r => r.BlockedMask == SexMask.Both);
                string state = allNone ? "All welcome"
                    : allOut ? "All kept out"
                    : menOnly ? "Men only"
                    : womenOnly ? "Women only"
                    : hasTwo ? "Mixed"
                    : FiefdomText.T($"{kept}/{races.Count} out");
                var gh = new UiNode(keys.Node($"race-gh-{n}")) { Placement = P(UiLength.Fill, 24f), Style = keys.GroupHead };
                gh.Children.Add(new UiNode(keys.Node($"race-gh-lbl-{n}"), UiNodeKind.Label)
                {
                    Placement = P(new UiLength(-112f, 1f), 22f, 6f, 1f), Style = keys.CardTitle, Text = FiefdomText.T(group.Key).ToUpperInvariant(),
                });
                gh.Children.Add(new UiNode(keys.Node($"race-group-{n++}"), UiNodeKind.Button)
                {
                    Placement = P(102f, 20f, Right: 4f, Top: 2f), Style = !allOut ? keys.SmallChosen : keys.Small,
                    Text = state, Action = keys.Do, Argument = $"group:{group.Key}",
                });
                rscroll.Children.Add(gh);

                for (int i = 0; i < races.Count; i += 2)
                {
                    var pair = races.Skip(i).Take(2)
                        .Select(r =>
                        {
                            string lbl = !r.TwoSexes
                                ? (r.BlockedMask == SexMask.None ? r.Name : FiefdomText.T($"{r.Name}: out"))
                                : r.BlockedMask switch
                                {
                                    SexMask.None => r.Name,
                                    SexMask.Female => FiefdomText.T($"{r.Name}: men"),
                                    SexMask.Male => FiefdomText.T($"{r.Name}: women"),
                                    _ => FiefdomText.T($"{r.Name}: out"),
                                };
                            return ($"race-{n++}", lbl, $"race:{r.Id}", r.BlockedMask != SexMask.Both);
                        })
                        .ToArray();
                    rscroll.Children.Add(MakeButtonRow(keys, $"race-row-{n}", 24f, rightInnerW, pair));
                }
            }
        }

        right.Children.Add(rscroll);
        parent.Children.Add(right);
    }

    #endregion
}
