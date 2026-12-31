using System.Collections.Frozen;
using System.Text;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Factions;

namespace UnintrusiveCharacterTitles;

/// <summary>
/// Sets or clears the display title rule for one or more player characters (identified by lasting id). Applied at once while paused.
/// </summary>
public sealed record SetTitlesCommand(IReadOnlyList<ulong> LastingIds, TitleRule? Rule) : SimCommand, IPausedCommand;

public sealed record MemberView(ulong LastingId, CharacterId CharacterId, string RegularName, int SquadId);

public sealed record SquadRosterView(int SquadId, string Name, IReadOnlyList<MemberView> Members, int FactionIndex = -1);

public sealed record TitlesSnapshot(
    long Revision,
    IReadOnlyDictionary<ulong, TitleRule> Rules,
    IReadOnlyList<SquadRosterView> Squads,
    int ActiveSquadId,
    IReadOnlyDictionary<ulong, TitleRule> SavedRules,
    bool WastelandAvailable,
    bool DefaultAutoWastelandTitles,
    IReadOnlyDictionary<ulong, IReadOnlyList<WastelandTitleEntry>> WastelandTitles,
    int WorldId = 0)
{
    public static readonly TitlesSnapshot Empty = new(
        0,
        FrozenDictionary<ulong, TitleRule>.Empty,
        [],
        0,
        FrozenDictionary<ulong, TitleRule>.Empty,
        false,
        false,
        FrozenDictionary<ulong, IReadOnlyList<WastelandTitleEntry>>.Empty,
        0);
}

/// <summary>
/// Deterministic simulation system storing per-character title rules in save data and publishing
/// an immutable snapshot for the user interface and display-text hook.
/// </summary>
public sealed class TitlesSystem : ITickSystem, IPausedCommandHandler, IModSaveData, IStateHashed, IWorldReady, ISnapshotSource
{
    public const string ModId = "unintrusive-character-titles";
    public const int SaveFormatVersion = 1;
    const uint ModSaveMagic = 0x444D544Du; // "MTMD"
    const int ModSaveFormatVersion = 1;
    const int MaxSavedRules = 100_000;

    const long WastelandPollIntervalTicks = 30;
    static long s_nextRevision;
    static int s_nextWorldId;
    static readonly object s_viewLock = new();
    readonly int _worldId = Interlocked.Increment(ref s_nextWorldId);
    readonly SortedDictionary<ulong, TitleRule> _rules = new();
    long _revision;
    long _rosterFingerprint;
    long _wastelandFingerprint;
    long _lastWastelandPollTick = long.MinValue;
    bool _wastelandReadyPolled;
    IReadOnlyDictionary<ulong, IReadOnlyList<WastelandTitleEntry>> _lastWastelandMap =
        FrozenDictionary<ulong, IReadOnlyList<WastelandTitleEntry>>.Empty;
    bool _lastWastelandAvailable;
    bool _lastDefaultAuto;
    bool _dirty = true;
    bool _loadedFromRead;

    public static TitlesSystem? Current { get; private set; }
    public static volatile TitlesSnapshot View = TitlesSnapshot.Empty;

    public TitlesSystem() => Current = this;

    object? ISnapshotSource.Publish(World world) => View;

    internal static void PublishReplicaView(TitlesSnapshot view)
    {
        lock (s_viewLock)
        {
            long rev = Interlocked.Increment(ref s_nextRevision);
            View = view with { Revision = rev, WorldId = 0 };
        }
    }

    /// <summary>
    /// Recomputes effective display rules on the current immutable snapshot when the global default-auto setting changes,
    /// so toggling it in Settings -> Mods or in the editor takes effect immediately even while paused.
    /// </summary>
    internal static void NotifySettingChanged()
    {
        lock (s_viewLock)
        {
            var cur = View;
            if (cur.Revision == 0) return;
            bool defaultAuto = TitlesMod.Settings.DefaultAutoWastelandTitles;
            if (cur.DefaultAutoWastelandTitles == defaultAuto) return;
            var effective = BuildEffectiveRules(cur.SavedRules, cur.WastelandTitles, defaultAuto);
            long rev = Interlocked.Increment(ref s_nextRevision);
            View = cur with
            {
                Revision = rev,
                Rules = effective,
                DefaultAutoWastelandTitles = defaultAuto,
            };
        }
    }

    /// <summary>
    /// Resolves effective per-character display rules from saved rules, earned titles from The Wasteland Remembers,
    /// and the global default-auto setting. Keeping resolved rules in <see cref="TitlesSnapshot.Rules"/> automatically
    /// keeps both Fiefdom's resident lists and The Wasteland Remembers' own panel-title guard aligned.
    /// </summary>
    internal static IReadOnlyDictionary<ulong, TitleRule> BuildEffectiveRules(
        IReadOnlyDictionary<ulong, TitleRule> savedRules,
        IReadOnlyDictionary<ulong, IReadOnlyList<WastelandTitleEntry>> wastelandTitles,
        bool defaultAuto)
    {
        if (savedRules.Count == 0 && (!defaultAuto || wastelandTitles.Count == 0))
            return FrozenDictionary<ulong, TitleRule>.Empty;

        Dictionary<ulong, TitleRule>? resolved = null;

        foreach (var (lid, saved) in savedRules)
        {
            bool wantAuto = saved.UsesWastelandAuto
                || (defaultAuto && !saved.SuppressesWastelandAuto && saved.IsEmpty);
            TitleRule effective = saved;
            if (wantAuto && saved.Replace.Length == 0
                && wastelandTitles.TryGetValue(lid, out var list) && list.Count > 0
                && list[0].Suffix.Length > 0)
            {
                effective = saved with { Suffix = list[0].Suffix };
            }
            (resolved ??= new Dictionary<ulong, TitleRule>(savedRules.Count + (defaultAuto ? wastelandTitles.Count : 0)))[lid] = effective;
        }

        if (defaultAuto && wastelandTitles.Count > 0)
        {
            foreach (var (lid, list) in wastelandTitles)
            {
                if (lid == 0 || list.Count == 0 || list[0].Suffix.Length == 0) continue;
                if (savedRules.ContainsKey(lid)) continue;
                (resolved ??= new Dictionary<ulong, TitleRule>(wastelandTitles.Count))[lid] =
                    new TitleRule("", list[0].Suffix, "", TitlePlaces.All | TitlePlaces.UseWastelandAuto);
            }
        }

        return resolved is null || resolved.Count == 0
            ? FrozenDictionary<ulong, TitleRule>.Empty
            : resolved.ToFrozenDictionary();
    }

    public void Ready(World world, bool loaded)
    {
        bool loadedBeforeReady = _loadedFromRead;
        _loadedFromRead = false;
        bool isImport = world.Start.Kind == WorldStartKind.Import;
        int importedBeforePrune = 0;

        if (isImport && !loadedBeforeReady)
        {
            if (TryReadFromImportedSave(world.Start.SaveFolder))
                importedBeforePrune = _rules.Count;
            _loadedFromRead = false;
        }

        // Prune before minting fresh LastingIds so a save without character-ids.json cannot collide newly minted IDs with old rules.
        PruneMissingRules(world, world.Start.FromSave);
        EnsurePlayerLastingIds(world);
        if (isImport && importedBeforePrune > 0)
        {
            int dropped = importedBeforePrune - _rules.Count;
            TitlesMod.Log($"Save import retained {_rules.Count} character title(s) ({dropped} non-surviving dropped).");
        }
        _dirty = true;
        Publish(world);
    }

    public void Inputs(World world, IReadOnlyList<SimCommand> commands)
    {
        bool changed = false;
        foreach (var rawCmd in commands)
        {
            if (rawCmd is not SetTitlesCommand cmd || cmd.LastingIds.Count == 0) continue;

            var cleaned = cmd.Rule is { } r
                ? TitleRule.Clean(r.Prefix, r.Suffix, r.Replace, r.Places)
                : null;
            bool clear = cleaned is null || !cleaned.HasEffect;

            if (MpBridge.TrySeatOf(world, cmd) is not { } seat) continue;

            foreach (ulong lid in cmd.LastingIds)
            {
                if (lid == 0) continue;

                // Only allow modifying rules on characters controlled by the sending player's seat.
                var cid = world.LastingIds.Find(new LastingId(lid));
                if (!MpBridge.MayControlCharacter(world, seat, cid)) continue;

                if (clear)
                {
                    if (_rules.Remove(lid)) changed = true;
                    continue;
                }

                if (!_rules.TryGetValue(lid, out var existing) || existing != cleaned)
                {
                    _rules[lid] = cleaned!;
                    changed = true;
                }
            }
        }

        if (changed)
        {
            _dirty = true;
            Publish(world);
        }
    }

    public void SlowWorld(World world)
    {
        EnsurePlayerLastingIds(world);
        long fp = ComputeRosterFingerprint(world);
        bool twrAvail = WastelandBridge.Available;
        bool twrReady = twrAvail && WastelandBridge.IsReady;
        bool defaultAuto = TitlesMod.Settings.DefaultAutoWastelandTitles;
        bool shouldPollTwr = twrReady && (_dirty || !_wastelandReadyPolled || _lastWastelandPollTick == long.MinValue || world.Tick - _lastWastelandPollTick >= WastelandPollIntervalTicks);

        IReadOnlyDictionary<ulong, IReadOnlyList<WastelandTitleEntry>>? twrTitles = null;
        long twrFp = _wastelandFingerprint;
        if (shouldPollTwr)
        {
            _lastWastelandPollTick = world.Tick;
            _wastelandReadyPolled = true;
            var map = CollectWastelandTitles(world, out twrFp);
            twrTitles = map.Count == 0
                ? FrozenDictionary<ulong, IReadOnlyList<WastelandTitleEntry>>.Empty
                : map.ToFrozenDictionary();
            _lastWastelandMap = twrTitles;
        }
        else if (!twrAvail)
        {
            twrFp = 0;
            _wastelandReadyPolled = false;
            _lastWastelandMap = FrozenDictionary<ulong, IReadOnlyList<WastelandTitleEntry>>.Empty;
        }

        if (_dirty || fp != _rosterFingerprint || twrAvail != _lastWastelandAvailable || twrFp != _wastelandFingerprint || defaultAuto != _lastDefaultAuto)
        {
            _rosterFingerprint = fp;
            Publish(world, twrAvail, twrTitles ?? _lastWastelandMap, twrFp);
        }
    }

    /// <summary>
    /// Mod-to-mod API: sets or clears a display title rule for any live character (player or NPC).
    /// </summary>
    public bool SetTitleForMod(World world, CharacterId id, string prefix, string suffix, string replace = "", TitlePlaces places = TitlePlaces.All)
    {
        if (id.IsNone || !world.Characters.TryResolveNext(id, out int slot)) return false;
        if (world.Characters.Cold(slot) is null) return false;

        ulong lid = world.LastingIds.GetOrGive(id).Value;
        if (lid == 0) return false;

        var cleaned = TitleRule.Clean(prefix, suffix, replace, places);
        if (!cleaned.HasEffect)
        {
            if (_rules.Remove(lid)) _dirty = true;
            return true;
        }

        if (!_rules.TryGetValue(lid, out var existing) || existing != cleaned)
        {
            _rules[lid] = cleaned;
            _dirty = true;
        }
        return true;
    }

    /// <summary>
    /// Publishes an updated snapshot immediately if any rule was modified since the last publish.
    /// </summary>
    public void FlushIfDirty(World world)
    {
        if (_dirty) Publish(world);
    }

    static IEnumerable<Squad> PlayerSquads(World world)
    {
        // Active player squads first, followed by uncounted human-faction town squads (e.g. Fiefdom settlers/guards) so residents can be edited too.
        List<Squad>? townSquads = null;
        foreach (var sq in world.Squads.All)
        {
            if (sq.Dead || !MpBridge.IsHumanFaction(world, sq.Faction)) continue;
            if (sq.Members.Count == 0 || sq.Name == SquadManagement.DeadSquadName) continue;
            if (sq.Uncounted)
            {
                (townSquads ??= []).Add(sq);
                continue;
            }
            yield return sq;
        }
        if (townSquads is not null)
        {
            foreach (var sq in townSquads) yield return sq;
        }
    }

    void EnsurePlayerLastingIds(World world)
    {
        var table = world.Characters;
        foreach (var squad in PlayerSquads(world))
        {
            foreach (var cid in squad.Members)
            {
                if (!table.TryResolveNext(cid, out int slot)) continue;
                var cold = table.Cold(slot);
                if (cold is null || cold.Faction != squad.Faction) continue;
                if (cold.LastingId.IsNone)
                    world.LastingIds.GetOrGive(cid);
            }
        }
    }

    void PruneMissingRules(World world, bool isImport = false)
    {
        if (_rules.Count == 0) return;
        var kept = world.LastingIds.KeptIds();
        var keptSet = new HashSet<ulong>(kept.Count);
        foreach (var id in kept)
        {
            if (!id.IsNone) keptSet.Add(id.Value);
        }

        var table = world.Characters;
        for (int i = 0; i < table.Next.Length; i++)
        {
            if (table.Cold(i) is { LastingId.IsNone: false } cold)
                keptSet.Add(cold.LastingId.Value);
        }

        if (keptSet.Count == 0)
        {
            if (isImport) _rules.Clear();
            return;
        }

        List<ulong>? stale = null;
        foreach (ulong key in _rules.Keys)
        {
            if (!keptSet.Contains(key))
                (stale ??= []).Add(key);
        }
        if (stale is not null)
        {
            foreach (ulong key in stale) _rules.Remove(key);
        }
    }

    /// <summary>
    /// Reads Unintrusive Character Titles' saved binary entry directly from
    /// <c>&lt;saveFolder&gt;/meitou-mods/unintrusive-character-titles.dat</c> during a save import, because
    /// MeitouClient's <c>SaveImport</c> does not copy <c>SaveGame.ModData</c>.
    /// </summary>
    internal bool TryReadFromImportedSave(string? saveFolder)
    {
        if (string.IsNullOrWhiteSpace(saveFolder)) return false;
        string path = Path.Combine(saveFolder, "meitou-mods", $"{ModId}.dat");
        if (!File.Exists(path)) return false;

        try
        {
            byte[] fileBytes = File.ReadAllBytes(path);
            if (!TryExtractModSaveEntry(fileBytes, ModId, out byte[] payload))
            {
                TitlesMod.Log($"Import sidecar '{path}' has no '{ModId}' system entry; starting fresh.");
                return false;
            }
            using var ms = new MemoryStream(payload, writable: false);
            Read(ms);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or EndOfStreamException or FormatException or ArgumentOutOfRangeException)
        {
            _rules.Clear();
            TitlesMod.Log($"Import could not read '{path}' ({e.GetType().Name}: {e.Message}); starting fresh.");
            return false;
        }
    }

    /// <summary>
    /// Parses MeitouClient's documented <c>MTMD</c> mod sidecar format and extracts the raw payload for <paramref name="systemName"/>.
    /// </summary>
    internal static bool TryExtractModSaveEntry(byte[] fileBytes, string systemName, out byte[] payload)
    {
        payload = [];
        if (fileBytes is null || fileBytes.Length < 12)
            throw new InvalidDataException("mod data file cut short");

        using var ms = new MemoryStream(fileBytes, writable: false);
        using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
        uint magic = r.ReadUInt32();
        if (magic != ModSaveMagic)
            throw new InvalidDataException($"unexpected mod data magic 0x{magic:X8}");
        int version = r.ReadInt32();
        if (version != ModSaveFormatVersion)
            throw new InvalidDataException($"unsupported mod data container format {version}");
        int count = r.ReadInt32();
        if (count < 0 || count > 1024)
            throw new InvalidDataException($"invalid mod data entry count {count}");

        for (int i = 0; i < count; i++)
        {
            string name = r.ReadString();
            int length = r.ReadInt32();
            if (length < 0 || length > ms.Length - ms.Position)
                throw new InvalidDataException($"entry '{name}' has out-of-bounds length {length}");
            if (string.Equals(name, systemName, StringComparison.Ordinal))
            {
                payload = r.ReadBytes(length);
                return true;
            }
            ms.Position += length;
        }
        return false;
    }

    static long ComputeRosterFingerprint(World world)
    {
        unchecked
        {
            long h = 17;
            h = h * 31 + world.Player.Squad;
            var table = world.Characters;
            foreach (var sq in PlayerSquads(world))
            {
                h = h * 31 + sq.Id;
                h = h * 31 + (long)Rng.StableHash(sq.Name);
                h = h * 31 + sq.Members.Count;
                foreach (var cid in sq.Members)
                {
                    if (!table.TryResolveNext(cid, out int slot)) continue;
                    var cold = table.Cold(slot);
                    if (cold is null) continue;
                    h = h * 31 + (long)cold.LastingId.Value;
                    h = h * 31 + (long)Rng.StableHash(cold.Name);
                }
            }
            return h;
        }
    }

    static Dictionary<ulong, IReadOnlyList<WastelandTitleEntry>> CollectWastelandTitles(World world, out long fingerprint)
    {
        var map = new Dictionary<ulong, IReadOnlyList<WastelandTitleEntry>>();
        unchecked
        {
            long h = 23;
            var table = world.Characters;
            foreach (var sq in PlayerSquads(world))
            {
                foreach (var cid in sq.Members)
                {
                    if (!table.TryResolveNext(cid, out int slot)) continue;
                    var cold = table.Cold(slot);
                    if (cold is null || cold.Faction != sq.Faction) continue;
                    ulong lid = cold.LastingId.IsNone ? world.LastingIds.GetOrGive(cid).Value : cold.LastingId.Value;
                    if (lid == 0 || map.ContainsKey(lid)) continue;

                    var entries = WastelandBridge.QueryTitles(lid, cold.Name);
                    if (entries.Count == 0) continue;

                    map[lid] = entries;
                    h = h * 31 + (long)lid;
                    h = h * 31 + entries.Count;
                    for (int i = 0; i < entries.Count; i++)
                    {
                        var e = entries[i];
                        h = h * 31 + (long)Rng.StableHash(e.Id);
                        h = h * 31 + (long)Rng.StableHash(e.Suffix);
                        h = h * 31 + e.Rank;
                        h = h * 31 + (e.IsSquad ? 1 : 0);
                    }
                }
            }
            fingerprint = h;
        }
        return map;
    }

    void Publish(World world, bool? precomputedTwrAvail = null, IReadOnlyDictionary<ulong, IReadOnlyList<WastelandTitleEntry>>? precomputedTwr = null, long precomputedTwrFp = 0)
    {
        _dirty = false;
        _rosterFingerprint = ComputeRosterFingerprint(world);

        bool twrAvail = precomputedTwrAvail ?? WastelandBridge.Available;
        IReadOnlyDictionary<ulong, IReadOnlyList<WastelandTitleEntry>> wastelandCopy;
        long twrFp = precomputedTwrFp;
        if (!twrAvail)
        {
            wastelandCopy = FrozenDictionary<ulong, IReadOnlyList<WastelandTitleEntry>>.Empty;
            twrFp = 0;
            _wastelandReadyPolled = false;
        }
        else if (precomputedTwr is not null)
        {
            wastelandCopy = precomputedTwr;
        }
        else if (WastelandBridge.IsReady)
        {
            _lastWastelandPollTick = world.Tick;
            _wastelandReadyPolled = true;
            var map = CollectWastelandTitles(world, out twrFp);
            wastelandCopy = map.Count == 0
                ? FrozenDictionary<ulong, IReadOnlyList<WastelandTitleEntry>>.Empty
                : map.ToFrozenDictionary();
            _lastWastelandMap = wastelandCopy;
        }
        else
        {
            wastelandCopy = _lastWastelandMap;
            twrFp = _wastelandFingerprint;
        }

        _lastWastelandAvailable = twrAvail;
        _wastelandFingerprint = twrFp;

        var table = world.Characters;
        var squads = new List<SquadRosterView>();
        foreach (var sq in PlayerSquads(world))
        {
            var members = new List<MemberView>(sq.Members.Count);
            foreach (var cid in sq.Members)
            {
                if (!table.TryResolveNext(cid, out int slot)) continue;
                var cold = table.Cold(slot);
                if (cold is null || cold.Faction != sq.Faction) continue;
                ulong lid = cold.LastingId.IsNone ? world.LastingIds.GetOrGive(cid).Value : cold.LastingId.Value;
                members.Add(new MemberView(lid, cid, cold.Name, sq.Id));
            }
            string label = sq.Uncounted ? $"[Town] {sq.Name}" : sq.Name;
            squads.Add(new SquadRosterView(sq.Id, label, members, sq.Faction));
        }

        var savedCopy = _rules.Count == 0
            ? (IReadOnlyDictionary<ulong, TitleRule>)FrozenDictionary<ulong, TitleRule>.Empty
            : _rules.ToFrozenDictionary();

        lock (s_viewLock)
        {
            bool defaultAuto = TitlesMod.Settings.DefaultAutoWastelandTitles;
            _lastDefaultAuto = defaultAuto;
            _revision = Interlocked.Increment(ref s_nextRevision);
            var effectiveCopy = BuildEffectiveRules(savedCopy, wastelandCopy, defaultAuto);
            View = new TitlesSnapshot(_revision, effectiveCopy, squads, world.Player.Squad, savedCopy, twrAvail, defaultAuto, wastelandCopy, _worldId);
        }
    }

    public void Write(Stream stream)
    {
        using var w = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        w.Write(SaveFormatVersion);
        w.Write(_rules.Count);
        foreach (var (lid, rule) in _rules)
        {
            w.Write(lid);
            w.Write(rule.Prefix);
            w.Write(rule.Suffix);
            w.Write(rule.Replace);
            w.Write((ushort)rule.Places);
        }
    }

    public void Read(Stream stream)
    {
        _rules.Clear();
        _loadedFromRead = true;
        using var r = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        if (stream.Position >= stream.Length) return;
        int version = r.ReadInt32();
        if (version != SaveFormatVersion) return;

        int count = r.ReadInt32();
        if (count < 0 || count > MaxSavedRules)
            throw new InvalidDataException($"invalid saved title count {count}");
        for (int i = 0; i < count; i++)
        {
            ulong lid = r.ReadUInt64();
            string prefix = r.ReadString();
            string suffix = r.ReadString();
            string replace = r.ReadString();
            var places = (TitlePlaces)r.ReadUInt16();
            var rule = TitleRule.Clean(prefix, suffix, replace, places);
            if (lid != 0 && rule.HasEffect)
                _rules[lid] = rule;
        }
        _dirty = true;
    }

    public void Hash(ref StateHasher hasher)
    {
        hasher.Add(_rules.Count);
        foreach (var (lid, rule) in _rules)
        {
            hasher.Add(lid);
            hasher.Add(Rng.StableHash(rule.Prefix));
            hasher.Add(Rng.StableHash(rule.Suffix));
            hasher.Add(Rng.StableHash(rule.Replace));
            hasher.Add((int)rule.Places);
        }
    }
}
