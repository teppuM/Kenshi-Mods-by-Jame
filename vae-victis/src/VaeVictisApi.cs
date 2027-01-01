using System.Text.Json;
using System.Text.Json.Serialization;

namespace VaeVictis;

/// <summary>
/// Explicit fate a mod rule or the default planner assigns to a resident during a town takeover.
/// </summary>
public enum ResidentFate
{
    Default = 0,
    Stay = 1,
    Refuge = 2,
    Capture = 3,
    Enslave = 4,
    Kill = 5,
    Wander = 6,
}

/// <summary>
/// Record of one resident's decided fate during a takeover, included in changeover reports and the mod log.
/// </summary>
public sealed record FateEntry(
    string CharacterName,
    string RecordId,
    string RaceId,
    bool IsNamed,
    int OldFaction,
    int NewFaction,
    ResidentFate Fate,
    string DestinationTownId,
    string DestinationTownName,
    string Reason);

/// <summary>
/// Summary of a completed town changeover, published to registered listeners and kept in the changeover log.
/// </summary>
public sealed record ChangeoverReport(
    long Tick,
    double GameHours,
    int SiteIndex,
    string TownName,
    string TownInstanceId,
    string? FromVersionId,
    string? ToVersionId,
    string OldFactionName,
    string NewFactionName,
    IReadOnlyList<FateEntry> Entries);

/// <summary>
/// Context passed to a C# version-chooser callback registered via <see cref="VaeVictisApi"/>.
/// </summary>
public sealed record VersionChoiceContext(
    int SiteIndex,
    string TownName,
    string TownInstanceId,
    string BaseTownId,
    string? CurrentVersionId,
    IReadOnlyList<string> QualifyingVersions);

/// <summary>
/// Context passed to a C# fate-resolver callback registered via <see cref="VaeVictisApi"/>.
/// </summary>
public sealed record FateQueryContext(
    int SiteIndex,
    string TownId,
    string? TargetVersionId,
    string OldFactionId,
    string NewFactionId,
    string CharacterName,
    string CharacterRecordId,
    string RaceId,
    bool IsNamed,
    bool HasRoboticLimbs,
    bool IsEnemyFighter);

/// <summary>
/// Concrete fate override returned by a JSON rule or C# callback.
/// </summary>
public sealed record FateOverride(ResidentFate Fate, string? RefugeTownId = null);

/// <summary>
/// JSON schema for a <c>vae-victis.json</c> rule file placed in any mod folder.
/// </summary>
public sealed class ModRuleFile
{
    [JsonPropertyName("factions")]
    public Dictionary<string, FactionRule>? Factions { get; set; }

    [JsonPropertyName("towns")]
    public Dictionary<string, TownRule>? Towns { get; set; }

    [JsonPropertyName("versions")]
    public Dictionary<string, TownRule>? Versions { get; set; }

    [JsonPropertyName("people")]
    public Dictionary<string, PersonRule>? People { get; set; }
}

/// <summary>
/// Per-faction racial attitude overrides (race record IDs or race display names, plus <c>"(robot limbs)"</c>).
/// </summary>
public sealed class FactionRule
{
    [JsonPropertyName("keep")]
    public List<string>? Keep { get; set; }

    [JsonPropertyName("refuge")]
    public List<string>? Refuge { get; set; }

    [JsonPropertyName("capture")]
    public List<string>? Capture { get; set; }

    [JsonPropertyName("enslave")]
    public List<string>? Enslave { get; set; }

    [JsonPropertyName("kill")]
    public List<string>? Kill { get; set; }

    [JsonPropertyName("refugeTown")]
    public string? RefugeTown { get; set; }

    [JsonPropertyName("fighterCasualtyPercent")]
    public int? FighterCasualtyPercent { get; set; }

    [JsonPropertyName("corpseWindowDays")]
    public int? CorpseWindowDays { get; set; }

    [JsonPropertyName("maxRefugeSquads")]
    public int? MaxRefugeSquads { get; set; }
}

/// <summary>
/// Per-town or per-town-version takeover overrides.
/// </summary>
public sealed class TownRule
{
    [JsonPropertyName("leaveAlone")]
    public bool? LeaveAlone { get; set; }

    [JsonPropertyName("chooseVersion")]
    public string? ChooseVersion { get; set; }

    [JsonPropertyName("maxCorpses")]
    public int? MaxCorpses { get; set; }

    [JsonPropertyName("fighterCasualtyPercent")]
    public int? FighterCasualtyPercent { get; set; }

    [JsonPropertyName("corpseWindowDays")]
    public int? CorpseWindowDays { get; set; }

    [JsonPropertyName("maxRefugeSquads")]
    public int? MaxRefugeSquads { get; set; }

    [JsonPropertyName("refugeTown")]
    public string? RefugeTown { get; set; }

    [JsonPropertyName("keep")]
    public List<string>? Keep { get; set; }

    [JsonPropertyName("refuge")]
    public List<string>? Refuge { get; set; }

    [JsonPropertyName("capture")]
    public List<string>? Capture { get; set; }

    [JsonPropertyName("enslave")]
    public List<string>? Enslave { get; set; }

    [JsonPropertyName("kill")]
    public List<string>? Kill { get; set; }
}

/// <summary>
/// Per-character fate override, keyed by CHARACTER record string ID or exact character name.
/// </summary>
public sealed class PersonRule
{
    [JsonPropertyName("fate")]
    public string? Fate { get; set; }

    [JsonPropertyName("town")]
    public string? Town { get; set; }
}

/// <summary>
/// Public C# API and JSON rule registry for Vae Victis.
/// Rules resolve strictly from most specific to least specific: person, then town version, then town, then faction.
/// Among equally specific rules, the later mod in load order (or later code registration) wins.
/// </summary>
public static class VaeVictisApi
{
    sealed record RegisteredLayer(string SourceId, int LoadOrder, long Seq, ModRuleFile Rules);
    sealed record CodeVersionRule(string SourceId, int Priority, long Seq, Func<VersionChoiceContext, string?> Choose);
    sealed record CodeFateRule(string SourceId, int Priority, long Seq, Func<FateQueryContext, FateOverride?> Decide);
    sealed record StartingListener(string SourceId, Action<int, string?> Callback);
    sealed record FinishedListener(string SourceId, Action<ChangeoverReport> Callback);

    static readonly object Gate = new();
    static long s_seq;
    static readonly List<RegisteredLayer> FileLayers = [];
    static readonly List<RegisteredLayer> CodeLayers = [];
    static readonly List<CodeVersionRule> VersionRules = [];
    static readonly List<CodeFateRule> FateRules = [];
    static readonly List<StartingListener> OnStarting = [];
    static readonly List<FinishedListener> OnFinished = [];
    static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>
    /// Clears file-loaded JSON layers (called when rescanning active mod folders). Code registrations remain intact.
    /// </summary>
    internal static void ClearFileLayers()
    {
        lock (Gate) FileLayers.Clear();
    }

    /// <summary>
    /// Clears all code-registered rules and callbacks (used in tests or teardown).
    /// </summary>
    internal static void ClearCodeRegistrations()
    {
        lock (Gate)
        {
            CodeLayers.Clear();
            VersionRules.Clear();
            FateRules.Clear();
            OnStarting.Clear();
            OnFinished.Clear();
        }
    }

    /// <summary>
    /// Removes every registration owned by <paramref name="sourceId"/> (called by <see cref="VaeVictisMod.DependentFailed"/>).
    /// </summary>
    public static void UnregisterAll(string sourceId)
    {
        if (string.IsNullOrEmpty(sourceId)) return;
        lock (Gate)
        {
            FileLayers.RemoveAll(l => string.Equals(l.SourceId, sourceId, StringComparison.Ordinal));
            CodeLayers.RemoveAll(l => string.Equals(l.SourceId, sourceId, StringComparison.Ordinal));
            VersionRules.RemoveAll(r => string.Equals(r.SourceId, sourceId, StringComparison.Ordinal));
            FateRules.RemoveAll(r => string.Equals(r.SourceId, sourceId, StringComparison.Ordinal));
            OnStarting.RemoveAll(l => string.Equals(l.SourceId, sourceId, StringComparison.Ordinal));
            OnFinished.RemoveAll(l => string.Equals(l.SourceId, sourceId, StringComparison.Ordinal));
        }
    }

    /// <summary>
    /// Loads a <c>vae-victis.json</c> rule file at the given load-order index.
    /// </summary>
    public static bool LoadRuleFile(string sourceId, string path, int loadOrder)
    {
        if (!File.Exists(path)) return false;

        string json = File.ReadAllText(path);
        var rules = JsonSerializer.Deserialize<ModRuleFile>(json, JsonOptions);
        if (rules is null) return false;

        var normalized = Normalize(rules);
        lock (Gate)
        {
            FileLayers.RemoveAll(l => string.Equals(l.SourceId, sourceId, StringComparison.Ordinal));
            FileLayers.Add(new RegisteredLayer(sourceId, loadOrder, ++s_seq, normalized));
            FileLayers.Sort(CompareLayers);
        }

        return true;
    }

    /// <summary>
    /// Registers an in-memory rule layer from a code mod (higher <paramref name="loadOrder"/> wins ties).
    /// </summary>
    public static void RegisterRules(string sourceId, ModRuleFile rules, int loadOrder = 10000)
    {
        var normalized = Normalize(rules);
        lock (Gate)
        {
            CodeLayers.RemoveAll(l => string.Equals(l.SourceId, sourceId, StringComparison.Ordinal));
            CodeLayers.Add(new RegisteredLayer(sourceId, loadOrder, ++s_seq, normalized));
            CodeLayers.Sort(CompareLayers);
        }
    }

    /// <summary>
    /// Registers a code callback that may choose a town's replacement version ID (return null to defer).
    /// </summary>
    public static void RegisterVersionChooser(string sourceId, Func<VersionChoiceContext, string?> choose, int priority = 0)
    {
        lock (Gate)
        {
            VersionRules.RemoveAll(r => string.Equals(r.SourceId, sourceId, StringComparison.Ordinal));
            VersionRules.Add(new CodeVersionRule(sourceId, priority, ++s_seq, choose));
            VersionRules.Sort(static (a, b) => a.Priority != b.Priority ? a.Priority.CompareTo(b.Priority) : a.Seq.CompareTo(b.Seq));
        }
    }

    /// <summary>
    /// Registers a code callback that may override a resident's fate case by case (return null to defer).
    /// </summary>
    public static void RegisterFateResolver(string sourceId, Func<FateQueryContext, FateOverride?> decide, int priority = 0)
    {
        lock (Gate)
        {
            FateRules.RemoveAll(r => string.Equals(r.SourceId, sourceId, StringComparison.Ordinal));
            FateRules.Add(new CodeFateRule(sourceId, priority, ++s_seq, decide));
            FateRules.Sort(static (a, b) => a.Priority != b.Priority ? a.Priority.CompareTo(b.Priority) : a.Seq.CompareTo(b.Seq));
        }
    }

    /// <summary>
    /// Registers a listener notified when a town changeover begins (site index and target version ID), keyed by <paramref name="sourceId"/>.
    /// </summary>
    public static void OnChangeoverStarting(string sourceId, Action<int, string?> listener)
    {
        lock (Gate)
        {
            OnStarting.RemoveAll(l => string.Equals(l.SourceId, sourceId, StringComparison.Ordinal));
            OnStarting.Add(new StartingListener(sourceId, listener));
        }
    }

    /// <summary>
    /// Registers an anonymous listener notified when a town changeover begins.
    /// </summary>
    public static void OnChangeoverStarting(Action<int, string?> listener)
    {
        lock (Gate)
        {
            if (!OnStarting.Any(l => ReferenceEquals(l.Callback, listener)))
                OnStarting.Add(new StartingListener("", listener));
        }
    }

    /// <summary>
    /// Registers a listener notified when a town changeover finishes, keyed by <paramref name="sourceId"/>.
    /// </summary>
    public static void OnChangeoverFinished(string sourceId, Action<ChangeoverReport> listener)
    {
        lock (Gate)
        {
            OnFinished.RemoveAll(l => string.Equals(l.SourceId, sourceId, StringComparison.Ordinal));
            OnFinished.Add(new FinishedListener(sourceId, listener));
        }
    }

    /// <summary>
    /// Registers an anonymous listener notified when a town changeover finishes.
    /// </summary>
    public static void OnChangeoverFinished(Action<ChangeoverReport> listener)
    {
        lock (Gate)
        {
            if (!OnFinished.Any(l => ReferenceEquals(l.Callback, listener)))
                OnFinished.Add(new FinishedListener("", listener));
        }
    }

    internal static void NotifyStarting(int siteIndex, string? targetVersionId)
    {
        StartingListener[] copy;
        lock (Gate) copy = [.. OnStarting];
        foreach (var l in copy)
        {
            try { l.Callback(siteIndex, targetVersionId); } catch { }
        }
    }

    internal static void NotifyFinished(ChangeoverReport report)
    {
        FinishedListener[] copy;
        lock (Gate) copy = [.. OnFinished];
        foreach (var l in copy)
        {
            try { l.Callback(report); } catch { }
        }
    }

    static int CompareLayers(RegisteredLayer a, RegisteredLayer b) =>
        a.LoadOrder != b.LoadOrder ? a.LoadOrder.CompareTo(b.LoadOrder) : a.Seq.CompareTo(b.Seq);

    static List<RegisteredLayer> AllLayersLocked()
    {
        var all = new List<RegisteredLayer>(FileLayers.Count + CodeLayers.Count);
        all.AddRange(FileLayers);
        all.AddRange(CodeLayers);
        all.Sort(CompareLayers);
        return all;
    }

    internal static bool ShouldLeaveTownAlone(string townId, string instanceId, string? versionId)
    {
        lock (Gate)
        {
            var layers = AllLayersLocked();
            // Specificity order: version rules across all layers first, then town rules across all layers (later load order wins ties).
            if (versionId is { Length: > 0 })
            {
                for (int i = layers.Count - 1; i >= 0; i--)
                {
                    if (TryGetTownRule(layers[i].Rules.Versions, versionId, out var vr) && vr.LeaveAlone is { } vLeave)
                        return vLeave;
                }
            }

            for (int i = layers.Count - 1; i >= 0; i--)
            {
                var r = layers[i].Rules;
                if (TryGetTownRule(r.Towns, instanceId, out var ir) && ir.LeaveAlone is { } iLeave)
                    return iLeave;
                if (TryGetTownRule(r.Towns, townId, out var tr) && tr.LeaveAlone is { } tLeave)
                    return tLeave;
            }
        }

        return false;
    }

    internal static int? ResolveMaxCorpses(string townId, string instanceId, string? versionId) =>
        ResolveScopedInt(townId, instanceId, versionId, "", static tr => tr.MaxCorpses, static _ => null);

    internal static int? ResolveFighterCasualtyPercent(string townId, string instanceId, string? versionId, string newFactionId)
    {
        int? raw = ResolveScopedInt(townId, instanceId, versionId, newFactionId,
            static tr => tr.FighterCasualtyPercent, static fr => fr.FighterCasualtyPercent);
        return raw is { } v ? Math.Clamp(v, 0, 100) : null;
    }

    internal static int? ResolveCorpseWindowDays(string townId, string instanceId, string? versionId, string newFactionId)
    {
        int? raw = ResolveScopedInt(townId, instanceId, versionId, newFactionId,
            static tr => tr.CorpseWindowDays, static fr => fr.CorpseWindowDays);
        return raw is { } v ? Math.Clamp(v, 0, 365) : null;
    }

    internal static int? ResolveMaxRefugeSquads(string townId, string instanceId, string? versionId, string newFactionId)
    {
        int? raw = ResolveScopedInt(townId, instanceId, versionId, newFactionId,
            static tr => tr.MaxRefugeSquads, static fr => fr.MaxRefugeSquads);
        return raw is { } v ? Math.Clamp(v, 1, 100) : null;
    }

    static int? ResolveScopedInt(
        string townId, string instanceId, string? versionId, string factionId,
        Func<TownRule, int?> fromTown, Func<FactionRule, int?> fromFaction)
    {
        lock (Gate)
        {
            var layers = AllLayersLocked();
            if (versionId is { Length: > 0 })
            {
                for (int i = layers.Count - 1; i >= 0; i--)
                {
                    if (TryGetTownRule(layers[i].Rules.Versions, versionId, out var vr) && fromTown(vr) is { } vVal)
                        return vVal;
                }
            }

            for (int i = layers.Count - 1; i >= 0; i--)
            {
                var r = layers[i].Rules;
                if (TryGetTownRule(r.Towns, instanceId, out var ir) && fromTown(ir) is { } iVal)
                    return iVal;
                if (TryGetTownRule(r.Towns, townId, out var tr) && fromTown(tr) is { } tVal)
                    return tVal;
            }

            if (factionId.Length > 0)
            {
                for (int i = layers.Count - 1; i >= 0; i--)
                {
                    var facs = layers[i].Rules.Factions;
                    if (facs is not null && facs.TryGetValue(factionId, out var fr) && fromFaction(fr) is { } fVal)
                        return fVal;
                }
            }
        }

        return null;
    }

    internal static string? ResolvePreferredRefugeTown(string townId, string instanceId, string? versionId, string newFactionId)
    {
        lock (Gate)
        {
            var layers = AllLayersLocked();
            if (versionId is { Length: > 0 })
            {
                for (int i = layers.Count - 1; i >= 0; i--)
                {
                    if (TryGetTownRule(layers[i].Rules.Versions, versionId, out var vr) && vr.RefugeTown is { Length: > 0 } vRef)
                        return vRef;
                }
            }

            for (int i = layers.Count - 1; i >= 0; i--)
            {
                var r = layers[i].Rules;
                if (TryGetTownRule(r.Towns, instanceId, out var ir) && ir.RefugeTown is { Length: > 0 } iRef)
                    return iRef;
                if (TryGetTownRule(r.Towns, townId, out var tr) && tr.RefugeTown is { Length: > 0 } tRef)
                    return tRef;
            }

            if (newFactionId.Length > 0)
            {
                for (int i = layers.Count - 1; i >= 0; i--)
                {
                    var facs = layers[i].Rules.Factions;
                    if (facs is not null && facs.TryGetValue(newFactionId, out var fr) && fr.RefugeTown is { Length: > 0 } fRef)
                        return fRef;
                }
            }
        }

        return null;
    }

    internal static string? ResolveVersionChoice(VersionChoiceContext ctx)
    {
        lock (Gate)
        {
            for (int i = VersionRules.Count - 1; i >= 0; i--)
            {
                try
                {
                    if (VersionRules[i].Choose(ctx) is { Length: > 0 } picked) return picked;
                }
                catch { }
            }

            var layers = AllLayersLocked();
            if (ctx.CurrentVersionId is { Length: > 0 } curVer)
            {
                for (int i = layers.Count - 1; i >= 0; i--)
                {
                    if (TryGetTownRule(layers[i].Rules.Versions, curVer, out var vr) && vr.ChooseVersion is { Length: > 0 } vVer)
                        return vVer;
                }
            }

            for (int i = layers.Count - 1; i >= 0; i--)
            {
                var r = layers[i].Rules;
                if (TryGetTownRule(r.Towns, ctx.TownInstanceId, out var ir) && ir.ChooseVersion is { Length: > 0 } iVer)
                    return iVer;
                if (TryGetTownRule(r.Towns, ctx.BaseTownId, out var tr) && tr.ChooseVersion is { Length: > 0 } tVer)
                    return tVer;
            }
        }

        return null;
    }

    internal static FateOverride? ResolveFateOverride(FateQueryContext ctx, string raceName, string townInstanceId)
    {
        lock (Gate)
        {
            for (int i = FateRules.Count - 1; i >= 0; i--)
            {
                try
                {
                    if (FateRules[i].Decide(ctx) is { Fate: not ResidentFate.Default } decided) return decided;
                }
                catch { }
            }

            var layers = AllLayersLocked();

            // 1. Person rules (most specific), later load order wins.
            for (int i = layers.Count - 1; i >= 0; i--)
            {
                var people = layers[i].Rules.People;
                if (people is null) continue;
                if (TryGetPersonRule(people, ctx.CharacterRecordId, out var pr) || TryGetPersonRule(people, ctx.CharacterName, out pr))
                {
                    var fate = ParseFate(pr.Fate);
                    if (fate != ResidentFate.Default) return new FateOverride(fate, pr.Town);
                }
            }

            // 2. Town version rules.
            if (ctx.TargetVersionId is { Length: > 0 } verId)
            {
                for (int i = layers.Count - 1; i >= 0; i--)
                {
                    if (TryGetTownRule(layers[i].Rules.Versions, verId, out var vr)
                        && MatchGroupRule(vr.Keep, vr.Refuge, vr.Capture, vr.Enslave, vr.Kill, vr.RefugeTown, ctx, raceName) is { } hit)
                    {
                        return hit;
                    }
                }
            }

            // 3. Town rules (instance ID or base TOWN ID).
            for (int i = layers.Count - 1; i >= 0; i--)
            {
                var towns = layers[i].Rules.Towns;
                if ((TryGetTownRule(towns, townInstanceId, out var tr) || TryGetTownRule(towns, ctx.TownId, out tr))
                    && MatchGroupRule(tr.Keep, tr.Refuge, tr.Capture, tr.Enslave, tr.Kill, tr.RefugeTown, ctx, raceName) is { } hit)
                {
                    return hit;
                }
            }

            // 4. Faction rules (keyed by conquering faction ID).
            for (int i = layers.Count - 1; i >= 0; i--)
            {
                var factions = layers[i].Rules.Factions;
                if (factions is not null && factions.TryGetValue(ctx.NewFactionId, out var fr)
                    && MatchGroupRule(fr.Keep, fr.Refuge, fr.Capture, fr.Enslave, fr.Kill, fr.RefugeTown, ctx, raceName) is { } hit)
                {
                    return hit;
                }
            }
        }

        return null;
    }

    static ModRuleFile Normalize(ModRuleFile raw) => new()
    {
        Factions = raw.Factions is null ? null : new Dictionary<string, FactionRule>(raw.Factions, StringComparer.OrdinalIgnoreCase),
        Towns = raw.Towns is null ? null : new Dictionary<string, TownRule>(raw.Towns, StringComparer.OrdinalIgnoreCase),
        Versions = raw.Versions is null ? null : new Dictionary<string, TownRule>(raw.Versions, StringComparer.OrdinalIgnoreCase),
        People = raw.People is null ? null : new Dictionary<string, PersonRule>(raw.People, StringComparer.OrdinalIgnoreCase),
    };

    static FateOverride? MatchGroupRule(
        List<string>? keep, List<string>? refuge, List<string>? capture, List<string>? enslave, List<string>? kill,
        string? refugeTown, FateQueryContext ctx, string raceName)
    {
        if (MatchesTarget(kill, ctx, raceName)) return new FateOverride(ResidentFate.Kill);
        if (MatchesTarget(enslave, ctx, raceName)) return new FateOverride(ResidentFate.Enslave);
        if (MatchesTarget(capture, ctx, raceName)) return new FateOverride(ResidentFate.Capture);
        if (MatchesTarget(refuge, ctx, raceName)) return new FateOverride(ResidentFate.Refuge, refugeTown);
        if (MatchesTarget(keep, ctx, raceName)) return new FateOverride(ResidentFate.Stay);
        return null;
    }

    static bool MatchesTarget(List<string>? list, FateQueryContext ctx, string raceName)
    {
        if (list is null || list.Count == 0) return false;
        foreach (string item in list)
        {
            if (string.Equals(item, "*", StringComparison.Ordinal) || string.Equals(item, "all", StringComparison.OrdinalIgnoreCase))
                return true;
            if (string.Equals(item, "fighters", StringComparison.OrdinalIgnoreCase) && ctx.IsEnemyFighter)
                return true;
            if (string.Equals(item, "civilians", StringComparison.OrdinalIgnoreCase) && !ctx.IsEnemyFighter)
                return true;
            if (ctx.HasRoboticLimbs && (string.Equals(item, "(robot limbs)", StringComparison.OrdinalIgnoreCase)
                || string.Equals(item, "robot limbs", StringComparison.OrdinalIgnoreCase)
                || string.Equals(item, "prosthetics", StringComparison.OrdinalIgnoreCase)))
                return true;
            if (string.Equals(item, ctx.RaceId, StringComparison.OrdinalIgnoreCase)
                || (raceName.Length > 0 && string.Equals(item, raceName, StringComparison.OrdinalIgnoreCase)))
                return true;
        }

        return false;
    }

    static bool TryGetTownRule(Dictionary<string, TownRule>? map, string key, out TownRule rule)
    {
        if (map is not null && key.Length > 0 && map.TryGetValue(key, out rule!)) return true;
        rule = null!;
        return false;
    }

    static bool TryGetPersonRule(Dictionary<string, PersonRule> map, string key, out PersonRule rule)
    {
        if (key.Length > 0 && map.TryGetValue(key, out rule!)) return true;
        rule = null!;
        return false;
    }

    static ResidentFate ParseFate(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "stay" or "keep" => ResidentFate.Stay,
        "refuge" or "flee" or "driveout" or "drive out" => ResidentFate.Refuge,
        "capture" or "cage" or "imprison" => ResidentFate.Capture,
        "enslave" or "slave" => ResidentFate.Enslave,
        "kill" or "die" or "dead" => ResidentFate.Kill,
        "wander" or "wanderer" => ResidentFate.Wander,
        _ => ResidentFate.Default,
    };
}
