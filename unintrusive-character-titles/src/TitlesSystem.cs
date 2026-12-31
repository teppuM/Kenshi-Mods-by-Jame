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
    int ActiveSquadId)
{
    public static readonly TitlesSnapshot Empty = new(
        0,
        FrozenDictionary<ulong, TitleRule>.Empty,
        [],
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

    static long s_nextRevision;
    readonly SortedDictionary<ulong, TitleRule> _rules = new();
    long _revision;
    long _rosterFingerprint;
    bool _dirty = true;
    bool _loadedFromRead;

    public static TitlesSystem? Current { get; private set; }
    public static volatile TitlesSnapshot View = TitlesSnapshot.Empty;

    public TitlesSystem() => Current = this;

    object? ISnapshotSource.Publish(World world) => View;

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
        if (_dirty || fp != _rosterFingerprint)
        {
            _rosterFingerprint = fp;
            Publish(world);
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
        if (cleaned.IsEmpty || cleaned.Places == TitlePlaces.None)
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

    void Publish(World world)
    {
        _dirty = false;
        _revision = Interlocked.Increment(ref s_nextRevision);
        _rosterFingerprint = ComputeRosterFingerprint(world);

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

        var rulesCopy = _rules.Count == 0
            ? (IReadOnlyDictionary<ulong, TitleRule>)FrozenDictionary<ulong, TitleRule>.Empty
            : _rules.ToFrozenDictionary();

        View = new TitlesSnapshot(_revision, rulesCopy, squads, world.Player.Squad);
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
