using Meitou.Data;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Simulation.Population;

namespace VaeVictis;

/// <summary>
/// Attitude read from a faction's dialogue packages for a target race or robotic limbs.
/// </summary>
public enum SightAttitude
{
    None = 0,
    Capture = 1,
    Kill = 2,
}

/// <summary>
/// Per-faction racial attitudes, membership, and slavery traits read once from the loaded game database.
/// </summary>
public sealed class FactionProfile
{
    public required string FactionId { get; init; }
    public required string FactionName { get; init; }
    public bool AntiSlavery { get; init; }
    public HashSet<string> ListedRaces { get; } = new(StringComparer.Ordinal);
    public HashSet<string> TownRaces { get; } = new(StringComparer.Ordinal);
    public HashSet<string> KillRaces { get; } = new(StringComparer.Ordinal);
    public HashSet<string> CaptureRaces { get; } = new(StringComparer.Ordinal);
    public SightAttitude RobotLimbsAttitude { get; set; }

    /// <summary>
    /// Whether this faction kills the given race (or someone with robotic limbs) on sight.
    /// </summary>
    public bool KillsOnSight(string? raceId, bool hasRoboticLimbs) =>
        (hasRoboticLimbs && RobotLimbsAttitude == SightAttitude.Kill)
        || (raceId is { Length: > 0 } && KillRaces.Contains(raceId));

    /// <summary>
    /// Whether this faction arrests or enslaves the given race (or someone with robotic limbs) on sight.
    /// </summary>
    public bool CapturesOnSight(string? raceId, bool hasRoboticLimbs) =>
        !KillsOnSight(raceId, hasRoboticLimbs)
        && ((hasRoboticLimbs && RobotLimbsAttitude == SightAttitude.Capture)
            || (raceId is { Length: > 0 } && CaptureRaces.Contains(raceId)));

    /// <summary>
    /// Whether this faction accepts residents of <paramref name="raceId"/> in its towns: not killed or captured on sight, and either the faction
    /// lists no races, lists this race, or already houses people of this race in its other towns.
    /// </summary>
    public bool AcceptsResident(string? raceId, bool hasRoboticLimbs)
    {
        if (KillsOnSight(raceId, hasRoboticLimbs) || CapturesOnSight(raceId, hasRoboticLimbs)) return false;
        if (ListedRaces.Count == 0) return true;
        if (raceId is not { Length: > 0 }) return true;

        return ListedRaces.Contains(raceId) || TownRaces.Contains(raceId);
    }
}

/// <summary>
/// Scans the loaded <see cref="GameDatabase"/> once at world start to derive each faction's racial attitudes (kill vs capture on sight),
/// accepted races, town resident races, and slavery policy without hardcoding any faction or race.
/// </summary>
public sealed class DialogueHatredScanner
{
    const int EventSeeNeutralSquad = 3;
    const int ConditionRobotLimbs = 79;

    static readonly HashSet<int> AttackActions = [6, 55, 57];
    static readonly HashSet<int> SeizeActions = [29, 40, 47];

    // Dialogue condition IDs verified against Meitou.Simulation/Dialogue/DialogueSystem.Conditions.cs:
    // skip lines gated on bad relations, ally/enemy status, personality, player-only checks, outnumbering, or mission targets.
    static readonly HashSet<int> DisqualifyingConditions =
    [
        1,   // DC_RELATIONS
        24,  // DC_IS_ALLY
        25,  // DC_IS_ENEMY
        26,  // DC_PERSONALITY_TAG
        36,  // DC_IS_PLAYER
        39,  // DC_IS_OUTNUMBERED
        50,  // DC_TARGET_IS_MY_MISSION_TARGET
    ];

    public Dictionary<string, FactionProfile> Profiles { get; } = new(StringComparer.Ordinal);
    public HashSet<string> AnimalRaces { get; } = new(StringComparer.Ordinal);
    public HashSet<string> RoboticRaces { get; } = new(StringComparer.Ordinal);

    public static DialogueHatredScanner Build(PopulationData data)
    {
        var scanner = new DialogueHatredScanner();
        scanner.Scan(data);
        return scanner;
    }

    void Scan(PopulationData data)
    {
        var db = data.Db;
        IndexRaces(db);
        IndexFactions(data);
        IndexTownResidentRaces(data);
        ScanDialogues(db);
    }

    void IndexRaces(GameDatabase db)
    {
        foreach (var rec in db.Records.Values)
        {
            if (rec.Type == FcsRecordType.AnimalCharacter)
            {
                foreach (var r in rec.GetReferences("race")) AnimalRaces.Add(r.TargetStringId);
            }
            else if (rec.Type == FcsRecordType.Race)
            {
                if (rec.GetBool("is robot") || rec.GetBool("robot") || (rec.GetFloat("blood") <= 0 && rec.GetBool("no bleed")))
                    RoboticRaces.Add(rec.StringId);
            }
        }
    }

    void IndexFactions(PopulationData data)
    {
        for (int i = 0; i < data.Factions.Count; i++)
        {
            var f = data.FactionRecord(i);
            var rec = data.Db.Find(f.Id);
            var profile = new FactionProfile
            {
                FactionId = f.Id,
                FactionName = f.Name,
                AntiSlavery = rec?.GetBool("anti slavery") == true,
            };

            if (rec is not null)
            {
                foreach (var r in rec.GetReferences("races"))
                {
                    if (!AnimalRaces.Contains(r.TargetStringId)) profile.ListedRaces.Add(r.TargetStringId);
                }
            }

            Profiles[f.Id] = profile;
        }
    }

    void IndexTownResidentRaces(PopulationData data)
    {
        var db = data.Db;
        foreach (var site in data.Sites)
        {
            int fi = data.FactionOfSite(site.Index);
            if (fi < 0 || fi >= data.Factions.Count) continue;
            string facId = data.FactionRecord(fi).Id;
            if (!Profiles.TryGetValue(facId, out var profile)) continue;

            var factionData = data.FactionRecord(fi);
            var entries = Meitou.Data.World.ResidentHomes.Entries(site.Town, factionData);
            var def = Meitou.Data.World.ResidentHomes.DefaultResident(site.Town, factionData);
            var templates = new HashSet<string>(StringComparer.Ordinal);
            foreach (var e in entries) templates.Add(e.Id);
            if (def is not null) templates.Add(def.Value.Id);

            foreach (string tid in templates)
            {
                if (db.Find(tid) is not { } tRec) continue;
                foreach (string listKey in new[] { "leader", "squad", "squad2" })
                {
                    foreach (var charRef in tRec.GetReferences(listKey))
                    {
                        if (db.Find(charRef.TargetStringId) is not { Type: FcsRecordType.Character } cRec) continue;
                        foreach (var raceRef in cRec.GetReferences("race"))
                        {
                            if (!AnimalRaces.Contains(raceRef.TargetStringId))
                                profile.TownRaces.Add(raceRef.TargetStringId);
                        }
                    }
                }
            }
        }
    }

    void ScanDialogues(GameDatabase db)
    {
        var dialogPackages = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var dialogEvents = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        var inherits = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var ownerFactions = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var pkgUsers = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var uniqueCharIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var rec in db.Records.Values)
        {
            if (rec.Type == FcsRecordType.Character && rec.GetBool("unique")) uniqueCharIds.Add(rec.StringId);

            // Skip Unfinished dialogue packages (matches DialogueDatabase filtering).
            if (rec.Type == FcsRecordType.DialoguePackage && IsUnfinishedPackage(rec)) continue;

            foreach (var d in rec.GetReferences("dialogs"))
            {
                AddList(dialogPackages, d.TargetStringId, rec.StringId);
                if (d.Values.Value0 >= 0) AddSet(dialogEvents, d.TargetStringId, d.Values.Value0);
                if (d.Values.Value1 > 0) AddSet(dialogEvents, d.TargetStringId, d.Values.Value1);
                if (d.Values.Value2 > 0) AddSet(dialogEvents, d.TargetStringId, d.Values.Value2);
            }

            foreach (var inh in rec.GetReferences("inheritsFrom"))
                AddList(inherits, inh.TargetStringId, rec.StringId);

            var fs = rec.GetReferences("faction");
            if (fs.Count > 0)
            {
                if (rec.Type == FcsRecordType.Character)
                {
                    foreach (var f in fs) AddSet(ownerFactions, rec.StringId, f.TargetStringId);
                }
                else if (rec.Type is FcsRecordType.SquadTemplate or FcsRecordType.UniqueSquadTemplate)
                {
                    foreach (var f in fs) AddSet(ownerFactions, rec.StringId, f.TargetStringId);
                    foreach (string key in new[] { "leader", "squad", "squad2" })
                    {
                        foreach (var c in rec.GetReferences(key))
                        {
                            foreach (var f in fs) AddSet(ownerFactions, c.TargetStringId, f.TargetStringId);
                        }
                    }
                }
            }

            foreach (string key in new[] { "dialogue package", "dialog default", "dialogue", "dialog", "dialog leader", "dialog squad" })
            {
                foreach (var p in rec.GetReferences(key))
                    AddList(pkgUsers, p.TargetStringId, rec.StringId);
            }
        }

        // Resolve non-unique speaker factions for a dialogue record.
        HashSet<string> SpeakersOf(string dialogId)
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            if (!dialogPackages.TryGetValue(dialogId, out var roots)) return result;

            var todo = new Stack<string>(roots);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (todo.Count > 0)
            {
                string pkg = todo.Pop();
                if (!seen.Add(pkg)) continue;

                var pkgRec = db.Find(pkg);
                if (pkgRec is not null && IsUnfinishedPackage(pkgRec)) continue;

                if (inherits.TryGetValue(pkg, out var children))
                {
                    foreach (string child in children) todo.Push(child);
                }

                if (!pkgUsers.TryGetValue(pkg, out var users)) continue;
                foreach (string u in users)
                {
                    // Skip packages owned exclusively by a single named/unique character.
                    if (uniqueCharIds.Contains(u)) continue;

                    var uRec = db.Find(u);
                    if (uRec is null) continue;
                    if (uRec.Type == FcsRecordType.Faction) result.Add(u);
                    else if (ownerFactions.TryGetValue(u, out var cfs)) result.UnionWith(cfs);
                }
            }

            return result;
        }

        foreach (var dialog in db.Records.Values)
        {
            if (dialog.Type != FcsRecordType.Dialogue) continue;
            if (!dialogEvents.TryGetValue(dialog.StringId, out var evs) || !evs.Contains(EventSeeNeutralSquad)) continue;

            var dialogFactionFilter = dialog.GetReferences("my faction").Select(r => r.TargetStringId).ToHashSet(StringComparer.Ordinal);
            foreach (var lineRef in dialog.GetReferences("lines"))
            {
                var line = db.Find(lineRef.TargetStringId);
                if (line is null || line.GetInt("speaker") != 0) continue;
                if (HasDisqualifyingCondition(db, line)) continue;

                bool checksRobotLimbs = HasRobotLimbsCondition(db, line);
                var targetRaces = line.GetReferences("target race")
                    .Select(r => r.TargetStringId)
                    .Where(id => !AnimalRaces.Contains(id))
                    .ToHashSet(StringComparer.Ordinal);
                if (!checksRobotLimbs && targetRaces.Count == 0) continue;

                var actions = CollectUnconditionalActions(db, line);
                bool attacks = actions.Any(AttackActions.Contains);
                if (!attacks) continue;

                bool seizes = actions.Any(SeizeActions.Contains);
                var lineFactionFilter = line.GetReferences("my faction").Select(r => r.TargetStringId).ToHashSet(StringComparer.Ordinal);
                var factions = lineFactionFilter.Count > 0 ? lineFactionFilter
                    : dialogFactionFilter.Count > 0 ? dialogFactionFilter
                    : SpeakersOf(dialog.StringId);

                foreach (string facId in factions)
                {
                    if (!Profiles.TryGetValue(facId, out var profile)) continue;

                    // Filter out generic mugging lines (e.g. Starving Bandits) that target the faction's own listed or town races,
                    // or raceless bandits with blanket lines targeting every playable race.
                    if (!checksRobotLimbs)
                    {
                        if (profile.ListedRaces.Count > 0 && targetRaces.Any(profile.ListedRaces.Contains))
                            continue;
                        if (profile.ListedRaces.Count == 0 && profile.TownRaces.Count > 0 && targetRaces.Any(profile.TownRaces.Contains))
                            continue;
                        if (profile.ListedRaces.Count == 0 && targetRaces.Count >= 5)
                            continue;
                    }

                    if (checksRobotLimbs)
                    {
                        var att = seizes ? SightAttitude.Capture : SightAttitude.Kill;
                        if (att > profile.RobotLimbsAttitude) profile.RobotLimbsAttitude = att;
                    }

                    foreach (string raceId in targetRaces)
                    {
                        if (seizes)
                        {
                            if (!profile.KillRaces.Contains(raceId)) profile.CaptureRaces.Add(raceId);
                        }
                        else
                        {
                            profile.CaptureRaces.Remove(raceId);
                            profile.KillRaces.Add(raceId);
                        }
                    }
                }
            }
        }
    }

    static bool IsUnfinishedPackage(GameRecord rec) =>
        rec.Name.Contains("unfinished", StringComparison.OrdinalIgnoreCase);

    static bool HasRobotLimbsCondition(GameDatabase db, GameRecord line)
    {
        foreach (var c in line.GetReferences("conditions"))
        {
            var rec = db.Find(c.TargetStringId);
            if (rec is not null && rec.GetInt("condition name") == ConditionRobotLimbs && rec.GetInt("who") != 0 && c.Values.Value0 == 1)
                return true;
        }

        return false;
    }

    static bool HasDisqualifyingCondition(GameDatabase db, GameRecord line)
    {
        foreach (var c in line.GetReferences("conditions"))
        {
            var rec = db.Find(c.TargetStringId);
            if (rec is not null && DisqualifyingConditions.Contains(rec.GetInt("condition name"))) return true;
        }

        return false;
    }

    static HashSet<int> CollectUnconditionalActions(GameDatabase db, GameRecord rootLine)
    {
        var actions = new HashSet<int>();
        var todo = new Stack<GameRecord>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        todo.Push(rootLine);
        while (todo.Count > 0)
        {
            var node = todo.Pop();
            if (!seen.Add(node.StringId)) continue;

            foreach (var eff in node.GetReferences("effects"))
            {
                if (db.Find(eff.TargetStringId) is { } eRec) actions.Add(eRec.GetInt("action name"));
            }

            foreach (var childRef in node.GetReferences("lines"))
            {
                var child = db.Find(childRef.TargetStringId);
                if (child is null || child.GetInt("speaker") != 0) continue;
                if (child.GetReferences("conditions").Count > 0 || child.GetReferences("target race").Count > 0) continue;
                todo.Push(child);
            }
        }

        return actions;
    }

    static void AddList(Dictionary<string, List<string>> map, string key, string value)
    {
        if (!map.TryGetValue(key, out var list)) map[key] = list = [];
        list.Add(value);
    }

    static void AddSet<T>(Dictionary<string, HashSet<T>> map, string key, T value)
    {
        if (!map.TryGetValue(key, out var set)) map[key] = set = [];
        set.Add(value);
    }
}
