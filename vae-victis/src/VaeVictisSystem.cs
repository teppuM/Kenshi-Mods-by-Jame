using System.Globalization;
using System.Text;
using Meitou.Data;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Data.Save;
using Meitou.Data.World;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Crime;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Population;
using Meitou.Simulation.Saving;

namespace VaeVictis;

/// <summary>
/// Pending first-visit aftermath action tied to a tagged platoon or town site.
/// </summary>
public enum PendingAftermathKind : byte
{
    Cage = 1,
    Enslave = 2,
    PlaceDead = 3,
    PopulateEmptyHomes = 4,
}

/// <summary>
/// Saved record of a platoon or town waiting for first visit to finalize aftermath (caging, enslaving, placing fallen bodies, or populating empty
/// homes).
/// </summary>
public sealed class PendingAftermath
{
    public required int SiteIndex { get; init; }
    public required string PlatoonTag { get; init; }
    public required PendingAftermathKind Kind { get; init; }
    public int OwnerFaction { get; set; }
    public required double CreatedGameHours { get; init; }
    public required int MaxBodies { get; init; }
    public int WaitTicks { get; set; }
    public int WindowDays { get; init; } = -1;
}

/// <summary>
/// Core deterministic simulation system for Vae Victis - World State Overhaul.
/// Holds towns with overrides, chooses versions without mod cut-offs or loops, classifies and handles every former resident while unloaded,
/// preserves player-owned buildings, populates empty homes on first visit, and finishes aftermath (corpses, cages, slaves) across saves and
/// multiplayer.
/// </summary>
public sealed class VaeVictisSystem
    : ITickSystem, IWorldReady, IModSaveData, ICharacterDeathObserver, IHeldStateObserver, IBountyPaymentObserver
{
    const int SaveFormatVersion = 4;
    const int CheckIntervalTicks = 60;
    const int BurstIntervalTicks = 5;
    const int StartupNewsQuietTicks = 300;
    const int MaxLogEntries = 64;
    const int EnslaveMasterWaitLimit = 30;

    readonly PopulationData _data;
    readonly VaeVictisSettings _settings;
    readonly DialogueHatredScanner _scanner;
    readonly VersionChooser _chooser;
    readonly FatePlanner _planner;
    readonly Action<string> _log;

    readonly HashSet<int> _heldSites = [];
    readonly List<int> _heldSiteOrder = [];
    readonly List<PendingAftermath> _pending = [];
    readonly List<ChangeoverReport> _logHistory = [];

    int _nextTagSeq = 1;
    int _scanCursor;
    bool _burstPending;
    bool _loadedFromSave;
    bool _holdsApplied;
    bool _manualCheckRequested;
    string _manualCheckFilter = "";
    List<SiteWatchSnapshot>? _deferredWatchRestore;

    public VaeVictisSystem(
        PopulationData data,
        VaeVictisSettings settings,
        DialogueHatredScanner scanner,
        Action<string> log)
    {
        _data = data;
        _settings = settings;
        _scanner = scanner;
        _chooser = new VersionChooser();
        _planner = new FatePlanner(scanner);
        _log = log;
    }

    public DialogueHatredScanner Scanner => _scanner;
    public IReadOnlyList<ChangeoverReport> History => _logHistory;
    public IReadOnlyList<PendingAftermath> Pending => _pending;
    public IReadOnlyCollection<int> HeldSites => _heldSites;

    public void Ready(World world, bool loaded)
    {
        _holdsApplied = false;
        if (!_loadedFromSave)
        {
            _scanCursor = 0;
            _burstPending = false;
        }

        // If added to an existing save with no Vae Victis data, settle already-changed towns so we do not re-run their old takeover.
        if (loaded && !_loadedFromSave)
        {
            var states = world.SystemOf<PopulationSystem>()?.States;
            if (states is not null)
            {
                foreach (var site in _data.Sites)
                {
                    if (site.Replacement is not null && _chooser.HasOverrides(_data.Db, site))
                        _chooser.MarkSettledExisting(_data.Db, site, states);
                }
            }
        }

        SyncTownHolds(world);
    }

    public void Inputs(World world, IReadOnlyList<SimCommand> commands)
    {
        foreach (var c in commands)
        {
            if (c is not VaeVictisCommand cmd) continue;
            string reply = ExecuteCommand(world, cmd.Verb, cmd.Args);
            VaeVictisMod.PublishCommandReply(reply);
        }
    }

    public void SlowWorld(World world)
    {
        var pop = world.SystemOf<PopulationSystem>();
        if (pop is null) return;

        // Respect server --no-takeovers and the Enabled toggle at all times.
        if (!_settings.Enabled || world.NoTakeovers)
        {
            if (_heldSites.Count > 0) ReleaseAllHolds(pop);
            return;
        }

        if (!_holdsApplied) SyncTownHolds(world);

        // Finalize any pending first-visit aftermath (and prune expired unnamed corpse platoons off-screen).
        if (_pending.Count > 0) StepPendingAftermath(world, pop);

        if (_manualCheckRequested)
        {
            _manualCheckRequested = false;
            string reply = RunManualCheck(world, pop, _manualCheckFilter);
            _manualCheckFilter = "";
            VaeVictisMod.PublishCommandReply(reply);
        }

        // Periodically check held unloaded towns, executing at most one changeover per tick to avoid hitches.
        int interval = _burstPending ? BurstIntervalTicks : CheckIntervalTicks;
        if (world.Tick % interval != 0) return;

        _burstPending = StepTownChecks(world, pop);
    }

    public void Died(World world, in CharacterDeath death)
    {
        if (death.Record.Length > 0 && death.KillerFaction >= 0)
            _chooser.RecordLeaderDown(death.Record, death.KillerFaction);
    }

    public void HeldStateChanged(World world, in HeldStateChange change)
    {
        if (change.After != HeldState.Imprisoned || change.Fixture is not { Length: > 0 } fixId) return;
        if (world.Fixtures.Find(fixId) is not { Owner: >= 0 } cage) return;
        if (!world.Characters.TryResolveNext(change.Character, out int slot)) return;
        if (world.Characters.Cold(slot) is not { RecordId.Length: > 0 } cold) return;

        _chooser.RecordLeaderDown(cold.RecordId, cage.Owner);
    }

    public void BountyPaid(World world, in BountyPayment payment)
    {
        if (payment.PayingFaction < 0) return;
        if (!world.Characters.TryResolveNext(payment.Target, out int slot)) return;
        if (world.Characters.Cold(slot) is not { RecordId.Length: > 0 } cold) return;

        _chooser.RecordLeaderDown(cold.RecordId, payment.PayingFaction);
    }

    public void HashState(ref StateHasher h)
    {
        h.Add(0x56414556);
        h.Add(_nextTagSeq);
        h.Add(_scanCursor);
        h.Add(_burstPending);
        h.Add(_heldSites.Count);
        foreach (int s in _heldSites.Order()) h.Add(s);

        h.Add(_pending.Count);
        foreach (var p in _pending)
        {
            h.Add(p.SiteIndex);
            h.Add(Rng.StableHash(p.PlatoonTag));
            h.Add((int)p.Kind);
            h.Add(p.OwnerFaction);
            h.Add((long)Math.Round(p.CreatedGameHours * 60.0));
            h.Add(p.MaxBodies);
            h.Add(p.WaitTicks);
            h.Add(p.WindowDays);
        }

        var leaders = _chooser.LeaderAttributions.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToList();
        h.Add(leaders.Count);
        foreach (var (k, v) in leaders)
        {
            h.Add(Rng.StableHash(k));
            h.Add(v);
        }

        _chooser.HashWatchStates(ref h);
    }

    public void Write(Stream stream)
    {
        using var w = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        w.Write(SaveFormatVersion);
        w.Write(_nextTagSeq);
        w.Write(_scanCursor);
        w.Write(_burstPending);

        w.Write(_pending.Count);
        foreach (var p in _pending)
        {
            w.Write(p.SiteIndex);
            w.Write(p.PlatoonTag);
            w.Write((byte)p.Kind);
            w.Write(p.OwnerFaction);
            w.Write(p.CreatedGameHours);
            w.Write(p.MaxBodies);
            w.Write(p.WaitTicks);
            w.Write(p.WindowDays);
        }

        var leaders = _chooser.LeaderAttributions.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToList();
        w.Write(leaders.Count);
        foreach (var (k, v) in leaders)
        {
            w.Write(k);
            w.Write(v);
        }

        var watches = _chooser.ExportWatchStates().OrderBy(v => v.Site).ToList();
        w.Write(watches.Count);
        foreach (var item in watches)
        {
            w.Write(item.Site);
            w.Write(item.Settled);
            w.Write(item.LastAnswerHash);
            w.Write(item.Visited.Length);
            foreach (string id in item.Visited) w.Write(id);
        }
    }

    public void Read(Stream stream)
    {
        using var r = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        int ver = r.ReadInt32();
        if (ver is < 1 or > SaveFormatVersion) return;

        _loadedFromSave = true;
        _nextTagSeq = Math.Max(1, r.ReadInt32());
        if (ver >= 2)
        {
            _scanCursor = Math.Max(0, r.ReadInt32());
            _burstPending = r.ReadBoolean();
        }

        _pending.Clear();
        int pendingCount = r.ReadInt32();
        if (pendingCount < 0) return;
        for (int i = 0; i < pendingCount; i++)
        {
            int siteIndex = r.ReadInt32();
            string tag = r.ReadString();
            var kind = (PendingAftermathKind)r.ReadByte();
            int ownerFac = r.ReadInt32();
            double createdHours = r.ReadDouble();
            int maxBodies = r.ReadInt32();
            int waitTicks = ver >= 2 ? r.ReadInt32() : 0;
            int windowDays = ver >= 4 ? r.ReadInt32() : -1;

            if ((uint)siteIndex >= (uint)_data.Sites.Count) continue;
            _pending.Add(new PendingAftermath
            {
                SiteIndex = siteIndex,
                PlatoonTag = tag,
                Kind = kind,
                OwnerFaction = ownerFac,
                CreatedGameHours = createdHours,
                MaxBodies = maxBodies,
                WaitTicks = waitTicks,
                WindowDays = windowDays,
            });
        }

        int leaderCount = r.ReadInt32();
        if (leaderCount < 0) return;
        var leaders = new List<KeyValuePair<string, int>>(leaderCount);
        for (int i = 0; i < leaderCount; i++)
            leaders.Add(new KeyValuePair<string, int>(r.ReadString(), r.ReadInt32()));
        _chooser.RestoreLeaderAttributions(leaders);

        int watchCount = r.ReadInt32();
        if (watchCount < 0) return;
        var watches = new List<SiteWatchSnapshot>(watchCount);
        for (int i = 0; i < watchCount; i++)
        {
            int site = r.ReadInt32();
            bool settled = ver >= 3 && r.ReadBoolean();
            long answerHash = ver >= 3 ? r.ReadInt64() : 0;
            int len = r.ReadInt32();
            if (len < 0) return;
            var arr = new string[len];
            for (int j = 0; j < len; j++) arr[j] = r.ReadString();
            if ((uint)site < (uint)_data.Sites.Count)
                watches.Add(new SiteWatchSnapshot(site, settled, answerHash, arr));
        }

        _deferredWatchRestore = watches;
    }

    bool IsExternallyOwnedOrLocked(World world, PopulationSystem pop, TownSite site)
    {
        if (site.Record.Removed || site.UnknownReplacement is not null) return true;
        int owner = _data.FactionOfSite(site.Index);
        if (owner >= 0 && _data.IsPlayerFaction(world, owner)) return true;
        if (pop.TownClaimOwner(site.Index) is { Length: > 0 } claimant && claimant != VaeVictisMod.ModId) return true;
        if (pop.TownHoldOwner(site.Index) is { Length: > 0 } holder && holder != VaeVictisMod.ModId) return true;
        return VaeVictisApi.ShouldLeaveTownAlone(site.Record.Id, site.InstanceId, site.Replacement?.Id);
    }

    void SyncTownHolds(World world)
    {
        var pop = world.SystemOf<PopulationSystem>();
        if (pop is null) return;

        if (_deferredWatchRestore is not null && pop.States is { } st)
        {
            _chooser.RestoreWatchStates(_data, st, _deferredWatchRestore);
            _deferredWatchRestore = null;
        }

        if (!_settings.Enabled || world.NoTakeovers)
        {
            ReleaseAllHolds(pop);
            return;
        }

        foreach (var site in _data.Sites)
        {
            if (site.Record.Removed || !_chooser.HasOverrides(_data.Db, site)) continue;

            if (IsExternallyOwnedOrLocked(world, pop, site))
            {
                if (_heldSites.Remove(site.Index))
                    pop.HoldTown(site.Index, VaeVictisMod.ModId, held: false);
                continue;
            }

            if (pop.HoldTown(site.Index, VaeVictisMod.ModId, held: true))
                _heldSites.Add(site.Index);
        }

        _heldSiteOrder.Clear();
        _heldSiteOrder.AddRange(_heldSites.Order());
        if (_heldSiteOrder.Count > 0) _scanCursor %= _heldSiteOrder.Count;
        else _scanCursor = 0;
        _holdsApplied = true;
    }

    void ReleaseAllHolds(PopulationSystem pop)
    {
        foreach (int site in _heldSites)
            pop.HoldTown(site, VaeVictisMod.ModId, held: false);
        _heldSites.Clear();
        _heldSiteOrder.Clear();
        _holdsApplied = false;
    }

    bool StepTownChecks(World world, PopulationSystem pop)
    {
        if (pop.States is not { } states) return false;
        int total = _heldSiteOrder.Count;
        if (total == 0) return false;

        // Scan held towns round-robin (checking world-state hashes is cheap), stopping as soon as one changeover runs this tick.
        for (int n = 0; n < total; n++)
        {
            int idx = _heldSiteOrder[(_scanCursor + n) % total];
            if (!_heldSites.Contains(idx)) continue;
            if (pop.TownHoldOwner(idx) != VaeVictisMod.ModId) continue;

            var site = _data.Sites[idx];
            if (site.Record.Removed) continue;
            if (pop.StatusOf(idx) != SiteStatus.Unloaded || HasUnsettledTownPlatoons(world, idx)) continue;

            // Leave player-owned, mod-claimed, removed-mod, or left-alone towns untouched (and release our hold if ownership shifted mid-game).
            if (IsExternallyOwnedOrLocked(world, pop, site))
            {
                pop.HoldTown(idx, VaeVictisMod.ModId, held: false);
                _heldSites.Remove(idx);
                continue;
            }

            var chosen = _chooser.ChooseVersion(world, _data, states, site, _settings.ResolveTiesAndLoops);
            if (chosen is null) continue;

            _scanCursor = (_scanCursor + n + 1) % total;
            if (ExecuteChangeover(world, pop, states, site, chosen))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Executes one full town changeover while the town is unloaded, applying resident fates, building updates, and scheduling first-visit
    /// empty-home population and aftermath.
    /// </summary>
    internal bool ExecuteChangeover(World world, PopulationSystem pop, IWorldStates states, TownSite site, TownData targetVersion)
    {
        if (IsExternallyOwnedOrLocked(world, pop, site)) return false;
        if (pop.StatusOf(site.Index) != SiteStatus.Unloaded) return false;
        if (world.ActiveZones?.Contains(site.Zone) == true) return false;
        if (HasUnsettledTownPlatoons(world, site.Index)) return false;

        // Guard BEFORE mutating any platoons: confirm targetVersion exists and differs from what is already in place.
        string fromId = site.Replacement?.Id ?? site.Record.Id;
        if (string.Equals(targetVersion.Id, fromId, StringComparison.Ordinal)) return false;
        if (_data.Db.Find(targetVersion.Id) is not { Type: FcsRecordType.Town }) return false;

        string? fromRepId = site.Replacement?.Id;
        int oldFaction = _data.FactionOfSite(site.Index);
        int newFaction = targetVersion.Faction is { Length: > 0 } facId ? _data.FactionIndex(facId) : -1;
        string oldFacName = FactionName(oldFaction);
        string newFacName = FactionName(newFaction);

        VaeVictisApi.NotifyStarting(site.Index, targetVersion.Id);

        // Reconcile any still-pending Cage, Enslave, or PopulateEmptyHomes items at this town from an earlier changeover before first visit.
        bool targetAbandoned = newFaction < 0 || targetVersion.Type == TownType.Ruins;
        string newFacIdStr = newFaction >= 0 && newFaction < _data.Factions.Count ? _data.FactionRecord(newFaction).Id : "";
        bool newOwnerAntiSlavery = newFacIdStr.Length > 0 && _scanner.Profiles.TryGetValue(newFacIdStr, out var np) && np.AntiSlavery;

        for (int i = _pending.Count - 1; i >= 0; i--)
        {
            var existing = _pending[i];
            if (existing.SiteIndex != site.Index) continue;

            if (existing.Kind == PendingAftermathKind.PopulateEmptyHomes)
            {
                if (targetAbandoned) _pending.RemoveAt(i);
                else existing.OwnerFaction = newFaction;
                continue;
            }

            if (existing.Kind is not (PendingAftermathKind.Cage or PendingAftermathKind.Enslave)) continue;

            var captivePlatoon = world.Platoons.FindByTag(VaeVictisMod.ModId, existing.PlatoonTag);
            if (captivePlatoon is null || captivePlatoon.Dead)
            {
                _pending.RemoveAt(i);
                continue;
            }

            bool liberated = !targetAbandoned
                && (captivePlatoon.Faction == newFaction
                    || (captivePlatoon.Faction >= 0 && _data.Relations.Knows(captivePlatoon.Faction) && _data.Relations.Knows(newFaction)
                        && _data.Relations.IsAlly(captivePlatoon.Faction, newFaction)));

            if (targetAbandoned)
            {
                // Town became abandoned/ruined before first visit: untag captives and send them to a haven so nobody is caged/enslaved in ruins.
                captivePlatoon.ModTags.Remove(VaeVictisMod.ModId);
                if (captivePlatoon.State == PlatoonState.Unloaded && FindAnyUnloadedHaven(world, pop, site) is { } haven)
                    pop.RehomePlatoon(world, captivePlatoon.Id, haven.Index);
                _pending.RemoveAt(i);
            }
            else if (liberated || (existing.Kind == PendingAftermathKind.Enslave && newOwnerAntiSlavery))
            {
                // Captives' own side/ally retook the town (or an anti-slavery faction took over a slave camp): free them instead of caging/enslaving.
                captivePlatoon.ModTags.Remove(VaeVictisMod.ModId);
                _pending.RemoveAt(i);
            }
            else
            {
                existing.OwnerFaction = newFaction;
            }
        }

        // Gather materialized, living, non-pending, town-owned unloaded resident platoons (excluding Unmade, Guests, Captives, Wild, Player,
        // Campaigns, Dead, and already-scheduled aftermath platoons).
        var townPlatoons = world.Platoons.All
            .Where(p => p.Origin == site.Index
                && p.Pinned
                && !p.Guest
                && !p.Captive
                && !p.Wild
                && !p.Unmade
                && p.Campaign is null
                && !p.Dead
                && !(p.Faction >= 0 && _data.IsPlayerFaction(world, p.Faction))
                && p.State == PlatoonState.Unloaded
                && !p.ModTags.ContainsKey(VaeVictisMod.ModId))
            .OrderBy(p => p.Id)
            .ToList();

        bool hasPendingHere = _pending.Any(x => x.SiteIndex == site.Index && x.Kind != PendingAftermathKind.PopulateEmptyHomes);
        bool visitedBefore = townPlatoons.Count > 0 || hasPendingHere;

        // Case A: Nobody materialized has ever lived here (e.g. unvisited town or only Unmade templates) -> plain engine switch.
        if (!visitedBefore)
        {
            _pending.RemoveAll(x => x.SiteIndex == site.Index && x.Kind == PendingAftermathKind.PopulateEmptyHomes);
            if (!pop.ApplyTownVersion(world, site.Index, targetVersion.Id, keepResidents: false)) return false;
            FinishChangeover(world, states, site, fromId, fromRepId, targetVersion, oldFacName, newFacName, []);
            return true;
        }

        // Drop any stray Unmade old-version platoons so they do not get retagged into the conquered town.
        foreach (var unmade in world.Platoons.All
            .Where(p => p.Origin == site.Index && p.Unmade && !p.Guest && p.State == PlatoonState.Unloaded)
            .ToList())
        {
            unmade.MovedOut = true;
            pop.DespawnPlatoon(world, unmade.Id);
        }

        var fateEntries = new List<FateEntry>();
        var keptHomes = new HashSet<string>(StringComparer.Ordinal);

        // Case B: Same valid owner -> nobody is conquered; keep standing residents, only rehome those whose home is ruined or meant to be empty.
        if (oldFaction >= 0 && oldFaction == newFaction)
        {
            HandleSameOwnerSwitch(world, pop, site, targetVersion, oldFaction, townPlatoons, keptHomes, fateEntries);

            if (!pop.ApplyTownVersion(world, site.Index, targetVersion.Id, keepResidents: true)) return false;
            if (_settings.UpdateBuildings) pop.ApplyTownBuildings(world, site.Index, keptHomes);
            if (_settings.PopulateEmptyHomes) SchedulePopulateEmptyHomes(site.Index, newFaction, world.GameHours);

            FinishChangeover(world, states, site, fromId, fromRepId, targetVersion, oldFacName, newFacName, fateEntries);
            return true;
        }

        // Case C: New owner (or abandoned/ruined version) -> inspect every resident, run FatePlanner, and apply every fate off-screen.
        var allMembers = new List<UnloadedMemberInfo>();
        var byPlatoon = new Dictionary<int, Platoon>();
        foreach (var p in townPlatoons)
        {
            byPlatoon[p.Id] = p;
            allMembers.AddRange(_planner.InspectPlatoon(_data, p, oldFaction, newFaction));
        }

        var decisions = _planner.PlanTakeover(world, _data, site, targetVersion, oldFaction, newFaction, allMembers, _settings);
        int maxCorpses = VaeVictisApi.ResolveMaxCorpses(site.Record.Id, site.InstanceId, targetVersion.Id) ?? _settings.MaxCorpsesOnVisit;
        int? overrideWindowDays = VaeVictisApi.ResolveCorpseWindowDays(site.Record.Id, site.InstanceId, targetVersion.Id, newFacIdStr);
        int effectiveWindowDays = overrideWindowDays ?? _settings.CorpseWindowDays;
        int savedWindowDays = overrideWindowDays ?? -1;
        int corpsesScheduled = 0;

        // Group decisions by source platoon so uniform platoons act directly and mixed platoons split cleanly.
        foreach (var group in decisions.GroupBy(d => d.Member.PlatoonId).OrderBy(g => g.Key))
        {
            if (!byPlatoon.TryGetValue(group.Key, out var platoon)) continue;

            var buckets = group
                .GroupBy(d => (d.Fate, d.DestinationSite, d.KeepOwnFaction))
                .OrderByDescending(b => b.Key.Fate == ResidentFate.Stay)
                .ThenByDescending(b => b.Count())
                .ThenBy(b => (int)b.Key.Fate)
                .ThenBy(b => b.Key.DestinationSite)
                .ToList();

            if (buckets.Count == 0) continue;

            var primaryKey = buckets[0].Key;
            var primaryMembers = buckets[0].ToList();
            var splitAssignments = new List<(int PlatoonId, ResidentFate Fate, int DestSite, bool KeepOwnFac, List<MemberDecision> Members)>();

            if (buckets.Count > 1)
            {
                if (platoon.Stored is not null)
                {
                    // Key by CharacterCold reference identity: EnsureStoredLeader clones StoredMember records with Leader=true when the old leader
                    // is split out, so matching by StoredMember value equality would miss a promoted member on bucket b >= 2.
                    var coldByIdx = new Dictionary<int, CharacterCold>();
                    for (int i = 0; i < platoon.Stored.Members.Count; i++) coldByIdx[i] = platoon.Stored.Members[i].Cold;

                    for (int b = 1; b < buckets.Count; b++)
                    {
                        var bucket = buckets[b];
                        var targetColds = bucket.Select(d => coldByIdx[d.Member.MemberIndex]).ToHashSet(ReferenceEqualityComparer.Instance);
                        var liveIndices = new List<int>();
                        for (int i = 0; i < platoon.Stored.Members.Count; i++)
                        {
                            if (targetColds.Contains(platoon.Stored.Members[i].Cold)) liveIndices.Add(i);
                        }

                        int newPid = liveIndices.Count > 0 ? pop.SplitUnloadedPlatoon(world, platoon.Id, liveIndices) : -1;
                        if (newPid >= 0)
                            splitAssignments.Add((newPid, bucket.Key.Fate, bucket.Key.DestinationSite, bucket.Key.KeepOwnFaction, bucket.ToList()));
                        else
                            primaryMembers.AddRange(bucket);   // fallback: keep in primary platoon and never drop from report
                    }
                }
                else
                {
                    for (int b = 1; b < buckets.Count; b++)
                    {
                        var bucket = buckets[b];
                        var indices = bucket.Select(d => d.Member.MemberIndex).ToList();
                        int newPid = indices.Count > 0 ? pop.SplitUnloadedPlatoon(world, platoon.Id, indices) : -1;
                        if (newPid >= 0)
                            splitAssignments.Add((newPid, bucket.Key.Fate, bucket.Key.DestinationSite, bucket.Key.KeepOwnFaction, bucket.ToList()));
                        else
                            primaryMembers.AddRange(bucket);
                    }
                }
            }

            // Safety: if a split failed and merged a named member into a Kill primary bucket, upgrade primary fate to Capture/Wander so a named
            // person is never killed by default.
            var finalPrimaryFate = primaryKey.Fate;
            if (finalPrimaryFate == ResidentFate.Kill && primaryMembers.Any(m => m.Member.IsNamed && m.Fate != ResidentFate.Kill))
                finalPrimaryFate = newFaction >= 0 ? ResidentFate.Capture : ResidentFate.Wander;

            ApplyPlatoonFate(world, pop, site, platoon.Id, finalPrimaryFate, primaryKey.DestinationSite, newFaction, primaryKey.KeepOwnFaction,
                primaryMembers, keptHomes, maxCorpses, effectiveWindowDays, savedWindowDays, ref corpsesScheduled, fateEntries);

            foreach (var (pid, fate, dest, keepOwn, mems) in splitAssignments)
            {
                ApplyPlatoonFate(world, pop, site, pid, fate, dest, newFaction, keepOwn, mems, keptHomes, maxCorpses, effectiveWindowDays,
                    savedWindowDays, ref corpsesScheduled, fateEntries);
            }
        }

        // Apply the version keeping surviving/pending residents, update non-kept non-player buildings, and schedule first-visit empty-home population.
        if (!pop.ApplyTownVersion(world, site.Index, targetVersion.Id, keepResidents: true)) return false;
        if (_settings.UpdateBuildings) pop.ApplyTownBuildings(world, site.Index, keptHomes);
        if (_settings.PopulateEmptyHomes && !targetAbandoned) SchedulePopulateEmptyHomes(site.Index, newFaction, world.GameHours);
        else _pending.RemoveAll(x => x.SiteIndex == site.Index && x.Kind == PendingAftermathKind.PopulateEmptyHomes);

        FinishChangeover(world, states, site, fromId, fromRepId, targetVersion, oldFacName, newFacName, fateEntries);
        return true;
    }

    void HandleSameOwnerSwitch(
        World world, PopulationSystem pop, TownSite site, TownData targetVersion, int ownerFaction,
        List<Platoon> townPlatoons, HashSet<string> keptHomes, List<FateEntry> entries)
    {
        var ownerRec = ownerFaction >= 0 && ownerFaction < _data.Factions.Count ? _data.FactionRecord(ownerFaction) : null;
        string? playerId = _data.PlayerFaction >= 0 ? _data.FactionRecord(_data.PlayerFaction).Id : null;
        var playerHomes = _data.PlayerOwnedIn(world, site.Index);
        var nextHomes = ResidentRuins.HomeTemplates(_data.Db, targetVersion, ownerRec, site.Buildings, playerId, playerHomes, null);
        var refuges = FatePlanner.FindRefuges(world, pop, _data, site, ownerFaction);
        var guestCounts = new Dictionary<int, int>();
        foreach (var existing in world.Platoons.All)
        {
            if (existing.Guest && existing.Origin >= 0 && !existing.Dead)
                guestCounts[existing.Origin] = guestCounts.GetValueOrDefault(existing.Origin) + 1;
        }

        string ownerFacId = ownerRec?.Id ?? "";
        string? apiRefuge = VaeVictisApi.ResolvePreferredRefugeTown(site.Record.Id, site.InstanceId, targetVersion.Id, ownerFacId);
        int maxRefugeCap = VaeVictisApi.ResolveMaxRefugeSquads(site.Record.Id, site.InstanceId, targetVersion.Id, ownerFacId)
            ?? _settings.MaxRefugeSquadsPerTown;

        foreach (var p in townPlatoons)
        {
            var members = _planner.InspectPlatoon(_data, p, ownerFaction, ownerFaction);
            string? homeKey = HomeBuildingKeyOf(world, p, site);
            bool homeLost = false;
            string lostReason = "same owner";
            if (homeKey is not null && site.Buildings.FirstOrDefault(b => b.Key == homeKey) is { } bld)
            {
                if (!nextHomes.TryGetValue(homeKey, out var tmpl))
                {
                    homeLost = true;
                    lostReason = "home emptied under new version";
                }
                else if (ResidentRuins.Ruins(_data.Db, tmpl, bld))
                {
                    homeLost = true;
                    lostReason = "home ruined under new version";
                }
            }

            if (homeLost)
            {
                TownSite? chosen = null;
                if (apiRefuge is { Length: > 0 })
                {
                    var match = _data.Sites.FirstOrDefault(s =>
                        s.Index != site.Index
                        && !s.Record.Removed
                        && s.UnknownReplacement is null
                        && s.Town.Type != TownType.Ruins
                        && !(s.Buildings.Count > 0 && s.Buildings.All(b => b.Destroyed))
                        && pop.StatusOf(s.Index) == SiteStatus.Unloaded
                        && world.ActiveZones?.Contains(s.Zone) != true
                        && (string.Equals(s.InstanceId, apiRefuge, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(s.Record.Id, apiRefuge, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(s.Town.Name, apiRefuge, StringComparison.OrdinalIgnoreCase)));
                    if (match is not null && guestCounts.GetValueOrDefault(match.Index) < maxRefugeCap)
                        chosen = match;
                }

                chosen ??= refuges.FirstOrDefault(r => guestCounts.GetValueOrDefault(r.Index) < maxRefugeCap);

                if (chosen is not null && pop.RehomePlatoon(world, p.Id, chosen.Index))
                {
                    guestCounts[chosen.Index] = guestCounts.GetValueOrDefault(chosen.Index) + 1;
                    foreach (var m in members)
                    {
                        entries.Add(new FateEntry(m.Name, m.RecordId, m.RaceId, m.IsNamed, ownerFaction, ownerFaction,
                            ResidentFate.Refuge, chosen.Record.Id, chosen.Town.Name, lostReason));
                    }

                    continue;
                }
            }

            if (homeKey is not null) keptHomes.Add(homeKey);
            foreach (var m in members)
            {
                entries.Add(new FateEntry(m.Name, m.RecordId, m.RaceId, m.IsNamed, ownerFaction, ownerFaction,
                    ResidentFate.Stay, site.Record.Id, site.Town.Name, "same owner"));
            }
        }
    }

    void ApplyPlatoonFate(
        World world, PopulationSystem pop, TownSite site, int platoonId, ResidentFate fate, int destSite, int newFaction, bool keepOwnFaction,
        List<MemberDecision> members, HashSet<string> keptHomes, int maxCorpses, int effectiveWindowDays, int savedWindowDays,
        ref int corpsesScheduled, List<FateEntry> entries)
    {
        var p = world.Platoons.Find(platoonId);
        if (p is null) return;

        switch (fate)
        {
            case ResidentFate.Stay:
            {
                if (!keepOwnFaction && newFaction >= 0 && p.Faction != newFaction)
                    pop.DefectPlatoon(world, p.Id, newFaction);
                if (HomeBuildingKeyOf(world, p, site) is { Length: > 0 } hk) keptHomes.Add(hk);
                RecordDecisions(entries, members, p.Faction, site.Record.Id, site.Town.Name, ResidentFate.Stay);
                break;
            }
            case ResidentFate.Refuge:
            {
                if (destSite >= 0 && destSite != site.Index && pop.RehomePlatoon(world, p.Id, destSite))
                {
                    var dst = _data.Sites[destSite];
                    RecordDecisions(entries, members, p.Faction, dst.Record.Id, dst.Town.Name, ResidentFate.Refuge);
                }
                else
                {
                    // Fallback: try any other unloaded refuge for their faction before caging.
                    var backup = FatePlanner.FindRefuges(world, pop, _data, site, p.Faction).FirstOrDefault(r => r.Index != destSite);
                    if (backup is not null && pop.RehomePlatoon(world, p.Id, backup.Index))
                    {
                        RecordDecisions(entries, members, p.Faction, backup.Record.Id, backup.Town.Name, ResidentFate.Refuge, "backup refuge");
                    }
                    else
                    {
                        DetachHomeAndRegen(p);
                        SchedulePending(p, site.Index, PendingAftermathKind.Cage, newFaction, world.GameHours, members.Count);
                        RecordDecisions(entries, members, p.Faction, site.Record.Id, site.Town.Name, ResidentFate.Capture, "refuge busy -> caged");
                    }
                }

                break;
            }
            case ResidentFate.Wander:
            {
                // Move named overflow / wanderers to the nearest unloaded non-human, non-ruined town so no named person ever vanishes.
                var fallback = FindAnyUnloadedHaven(world, pop, site);
                if (fallback is not null && pop.RehomePlatoon(world, p.Id, fallback.Index))
                {
                    RecordDecisions(entries, members, p.Faction, fallback.Record.Id, fallback.Town.Name, ResidentFate.Wander);
                }
                else
                {
                    DetachHomeAndRegen(p);
                    p.Guest = true;
                    p.BaseTown = null;
                    RecordDecisions(entries, members, p.Faction, site.Record.Id, site.Town.Name, ResidentFate.Wander);
                }

                break;
            }
            case ResidentFate.Enslave:
            {
                if (destSite == site.Index)
                {
                    DetachHomeAndRegen(p);
                    SchedulePending(p, site.Index, PendingAftermathKind.Enslave, newFaction, world.GameHours, members.Count);
                    RecordDecisions(entries, members, p.Faction, site.Record.Id, site.Town.Name, ResidentFate.Enslave);
                }
                else if (destSite >= 0 && pop.RehomePlatoon(world, p.Id, destSite))
                {
                    var camp = _data.Sites[destSite];
                    int campOwner = _data.FactionOfSite(destSite);
                    p.CanRegenerate = false;
                    SchedulePending(p, destSite, PendingAftermathKind.Enslave, campOwner >= 0 ? campOwner : newFaction, world.GameHours,
                        members.Count);
                    RecordDecisions(entries, members, p.Faction, camp.Record.Id, camp.Town.Name, ResidentFate.Enslave);
                }
                else
                {
                    DetachHomeAndRegen(p);
                    SchedulePending(p, site.Index, PendingAftermathKind.Cage, newFaction, world.GameHours, members.Count);
                    RecordDecisions(entries, members, p.Faction, site.Record.Id, site.Town.Name, ResidentFate.Capture, "camp busy -> caged");
                }

                break;
            }
            case ResidentFate.Capture:
            {
                DetachHomeAndRegen(p);
                SchedulePending(p, site.Index, PendingAftermathKind.Cage, newFaction, world.GameHours, members.Count);
                RecordDecisions(entries, members, p.Faction, site.Record.Id, site.Town.Name, ResidentFate.Capture);
                break;
            }
            case ResidentFate.Kill:
            {
                DetachHomeAndRegen(p);
                bool hasNamedKill = members.Any(m => m.Member.IsNamed);
                int remaining = Math.Max(0, maxCorpses - corpsesScheduled);
                if (remaining > 0 && effectiveWindowDays > 0)
                {
                    int bodyBudget = Math.Min(remaining, members.Count);
                    corpsesScheduled += bodyBudget;
                    SchedulePending(p, site.Index, PendingAftermathKind.PlaceDead, newFaction, world.GameHours, bodyBudget, savedWindowDays);
                }
                else if (hasNamedKill)
                {
                    // Never despawn an explicit API-killed named character (despawn would release their unique); kill on visit so WorldStates marks dead.
                    SchedulePending(p, site.Index, PendingAftermathKind.PlaceDead, newFaction, world.GameHours, members.Count, savedWindowDays);
                }
                else
                {
                    // Unnamed over corpse cap (or corpse window disabled): remove off-screen so they never spawn alive.
                    p.MovedOut = true;
                    if (!pop.DespawnPlatoon(world, p.Id))
                    {
                        p.MovedOut = false;
                        SchedulePending(p, site.Index, PendingAftermathKind.PlaceDead, newFaction, world.GameHours, 0, savedWindowDays);
                    }
                }

                RecordDecisions(entries, members, p.Faction, site.Record.Id, site.Town.Name, ResidentFate.Kill);
                break;
            }
        }
    }

    /// <summary>
    /// Strips home ownership, shop ownership, and town-regeneration from a platoon slated for death, caging, or wandering,
    /// so it does not block <see cref="PopulationSystem.PopulateEmptyHomes"/> or respawn alive under the conquered town.
    /// </summary>
    static void DetachHomeAndRegen(Platoon p)
    {
        p.CanRegenerate = false;
        p.Guest = true;
        p.BaseTown = null;
        if (p.Stored is { } st)
        {
            st.HomeBuilding = null;
            st.Shop = null;
        }
        else if (p.Saved is { } sp)
        {
            sp.Shop = null;
        }
    }

    void SchedulePending(Platoon p, int siteIndex, PendingAftermathKind kind, int ownerFaction, double hours, int maxBodies, int windowDays = -1)
    {
        string tag = string.Create(CultureInfo.InvariantCulture, $"vv_{_nextTagSeq++}");
        p.ModTags[VaeVictisMod.ModId] = tag;
        _pending.Add(new PendingAftermath
        {
            SiteIndex = siteIndex,
            PlatoonTag = tag,
            Kind = kind,
            OwnerFaction = ownerFaction,
            CreatedGameHours = hours,
            MaxBodies = maxBodies,
            WindowDays = windowDays,
        });
    }

    void SchedulePopulateEmptyHomes(int siteIndex, int ownerFaction, double hours)
    {
        if (_pending.Any(p => p.SiteIndex == siteIndex && p.Kind == PendingAftermathKind.PopulateEmptyHomes))
            return;

        _pending.Add(new PendingAftermath
        {
            SiteIndex = siteIndex,
            PlatoonTag = "",
            Kind = PendingAftermathKind.PopulateEmptyHomes,
            OwnerFaction = ownerFaction,
            CreatedGameHours = hours,
            MaxBodies = 0,
        });
    }

    void StepPendingAftermath(World world, PopulationSystem pop)
    {
        // Pass 1: Prune expired unnamed PlaceDead platoons while still unloaded (past CorpseWindowDays -> no bodies left).
        for (int i = _pending.Count - 1; i >= 0; i--)
        {
            var item = _pending[i];
            if ((uint)item.SiteIndex >= (uint)_data.Sites.Count)
            {
                _pending.RemoveAt(i);
                continue;
            }

            if (item.Kind != PendingAftermathKind.PlaceDead) continue;
            if (pop.StatusOf(item.SiteIndex) != SiteStatus.Unloaded) continue;

            double ageDays = (world.GameHours - item.CreatedGameHours) / 24.0;
            int windowDays = item.WindowDays >= 0 ? item.WindowDays : _settings.CorpseWindowDays;
            bool expired = item.MaxBodies <= 0 || ageDays > windowDays;
            if (!expired) continue;

            var p = world.Platoons.FindByTag(VaeVictisMod.ModId, item.PlatoonTag);
            if (p is null || p.Dead)
            {
                _pending.RemoveAt(i);
                continue;
            }

            if (p.State == PlatoonState.Unloaded && !PlatoonHasUnique(world, p))
            {
                p.MovedOut = true;
                if (pop.DespawnPlatoon(world, p.Id)) _pending.RemoveAt(i);
                else p.MovedOut = false;
            }
        }

        // Pass 2: Process loaded PlaceDead, Cage (named-priority), and Enslave items before PopulateEmptyHomes.
        var cageIndices = new List<int>();
        for (int i = 0; i < _pending.Count; i++)
        {
            var item = _pending[i];
            if (item.Kind == PendingAftermathKind.Cage && pop.StatusOf(item.SiteIndex) == SiteStatus.Loaded)
                cageIndices.Add(i);
        }

        // Order Cage platoons so platoons containing named characters claim free cages first.
        cageIndices.Sort((a, b) =>
        {
            bool aNamed = PlatoonHasUnique(world, world.Platoons.FindByTag(VaeVictisMod.ModId, _pending[a].PlatoonTag));
            bool bNamed = PlatoonHasUnique(world, world.Platoons.FindByTag(VaeVictisMod.ModId, _pending[b].PlatoonTag));
            int cmp = bNamed.CompareTo(aNamed);
            return cmp != 0 ? cmp : a.CompareTo(b);
        });

        var done = new HashSet<int>();
        foreach (int idx in cageIndices)
        {
            if (TryFinishPlatoonAftermath(world, pop, _pending[idx]))
                done.Add(idx);
        }

        for (int i = 0; i < _pending.Count; i++)
        {
            if (done.Contains(i)) continue;
            var item = _pending[i];
            if (item.Kind is PendingAftermathKind.Cage or PendingAftermathKind.PopulateEmptyHomes) continue;
            if (pop.StatusOf(item.SiteIndex) != SiteStatus.Loaded) continue;

            if (TryFinishPlatoonAftermath(world, pop, item))
                done.Add(i);
        }

        if (done.Count > 0)
        {
            foreach (int idx in done.OrderByDescending(x => x))
                _pending.RemoveAt(idx);
        }

        // Pass 3: Run deferred PopulateEmptyHomes once the site is Loaded and all non-waiting resident aftermath at that site has finished.
        // An Enslave item whose platoon is already loaded and detached from its old home does NOT block PopulateEmptyHomes (otherwise a town
        // converted into a Slave Camp deadlocks waiting for its new slaver master squad to spawn).
        for (int i = _pending.Count - 1; i >= 0; i--)
        {
            var item = _pending[i];
            if (item.Kind != PendingAftermathKind.PopulateEmptyHomes) continue;
            if (pop.StatusOf(item.SiteIndex) != SiteStatus.Loaded) continue;

            bool waitingOnResidents = _pending.Any(other =>
                other.SiteIndex == item.SiteIndex
                && other.Kind != PendingAftermathKind.PopulateEmptyHomes
                && !(other.Kind == PendingAftermathKind.Enslave && other.WaitTicks > 0));
            if (waitingOnResidents) continue;

            pop.PopulateEmptyHomes(world, item.SiteIndex);
            _pending.RemoveAt(i);
        }
    }

    bool TryFinishPlatoonAftermath(World world, PopulationSystem pop, PendingAftermath item)
    {
        var p = world.Platoons.FindByTag(VaeVictisMod.ModId, item.PlatoonTag);
        if (p is null || p.Dead) return true;
        if (p.State != PlatoonState.Loaded || world.Squads.Find(p.SquadId) is not { } sq) return false;

        if (item.Kind == PendingAftermathKind.Enslave)
        {
            // Detach old home/shop immediately so PopulateEmptyHomes can spawn the new slaver master squads without deadlocking.
            sq.HomeBuilding = null;
            sq.Shop = null;

            int campMaster = FindCampMasterSquad(world, item.SiteIndex, item.OwnerFaction);
            if (campMaster < 0 && item.WaitTicks < EnslaveMasterWaitLimit)
            {
                item.WaitTicks++;
                return false;
            }
        }

        ApplyLoadedAftermath(world, pop, item, p, sq);
        p.ModTags.Remove(VaeVictisMod.ModId);
        return true;
    }

    void ApplyLoadedAftermath(World world, PopulationSystem pop, PendingAftermath item, Platoon p, Squad sq)
    {
        // Clear any home/shop link restored from a SavedPlatoon record so PopulateEmptyHomes sees the old building as free.
        sq.HomeBuilding = null;
        sq.Shop = null;

        var members = sq.Members.ToList();
        if (members.Count == 0) return;

        switch (item.Kind)
        {
            case PendingAftermathKind.PlaceDead:
            {
                double ageDays = (world.GameHours - item.CreatedGameHours) / 24.0;
                int windowDays = item.WindowDays >= 0 ? item.WindowDays : _settings.CorpseWindowDays;
                bool showBodies = item.MaxBodies > 0 && ageDays <= windowDays;
                int placed = 0;
                bool anyKeptDead = false;
                foreach (var id in members)
                {
                    bool isNamed = IsNamedLive(world, id);
                    if (isNamed || (showBodies && placed < item.MaxBodies))
                    {
                        Deaths.Kill(world, id);
                        placed++;
                        anyKeptDead = true;
                    }
                    else
                    {
                        // Over body cap or past corpse window: remove unnamed character cleanly without leaving excess bodies.
                        sq.Members.Remove(id);
                        world.Characters.Remove(id);
                    }
                }

                if (sq.Members.Count > 0 && !sq.Members.Contains(sq.Leader))
                    sq.Leader = sq.Members[0];
                else if (sq.Members.Count == 0)
                    sq.Leader = CharacterId.None;

                if (!anyKeptDead && sq.Members.Count == 0)
                {
                    p.MovedOut = true;
                    if (!pop.DespawnPlatoon(world, p.Id)) p.MovedOut = false;
                }

                break;
            }
            case PendingAftermathKind.Cage:
            {
                // Sort named captives first so they always take priority for free cages.
                var ordered = members
                    .OrderByDescending(id => IsNamedLive(world, id))
                    .ToList();
                var cages = FindFreeCages(world, item.SiteIndex, item.OwnerFaction);
                int ci = 0;
                foreach (var id in ordered)
                {
                    if (ci < cages.Count && world.Fixtures.Imprison(world, id, cages[ci], prisonTime: 72f))
                    {
                        ci++;
                        continue;
                    }

                    // Cages ran out at visit time: spare named people (they slip away), unnamed fall.
                    if (!IsNamedLive(world, id)) Deaths.Kill(world, id);
                }

                break;
            }
            case PendingAftermathKind.Enslave:
            {
                int campMaster = FindCampMasterSquad(world, item.SiteIndex, item.OwnerFaction);
                var cages = FindFreeCages(world, item.SiteIndex, item.OwnerFaction);
                int ci = 0;
                foreach (var id in members)
                {
                    if (!world.Characters.TryResolveNext(id, out int s) || world.Characters.Cold(s) is not { } cold) continue;
                    FixtureRegistry.Enslave(world, cold, item.OwnerFaction, campMaster);
                    if (ci < cages.Count && world.Fixtures.Imprison(world, id, cages[ci], prisonTime: 72f))
                        ci++;
                }

                break;
            }
        }
    }

    bool IsNamedLive(World world, CharacterId id) =>
        world.Characters.TryResolveNext(id, out int s)
        && world.Characters.Cold(s) is { } cold
        && !cold.FormerUnique
        && UniqueCharacters.IsUnique(_data.Db.Find(cold.RecordId));

    bool PlatoonHasUnique(World world, Platoon? p)
    {
        if (p is null) return false;
        if (p.State == PlatoonState.Loaded && world.Squads.Find(p.SquadId) is { } sq)
            return sq.Members.Any(id => IsNamedLive(world, id));
        if (p.Stored is { } st)
            return st.Members.Any(m => !m.Cold.FormerUnique && UniqueCharacters.IsUnique(_data.Db.Find(m.Cold.RecordId)));
        if (p.Saved is { } sp)
            return sp.Members.Any(m => !m.Gone && !FormerUniqueSave.Marked(m) && UniqueCharacters.IsUnique(_data.Db.Find(m.Source.RecordId)));
        return false;
    }

    List<Fixture> FindFreeCages(World world, int siteIndex, int preferredOwner)
    {
        var site = _data.Sites[siteIndex];
        var humanHomes = _data.PlayerOwnedIn(world, siteIndex);
        var preferred = new List<Fixture>();
        var other = new List<Fixture>();

        foreach (var b in site.Buildings)
        {
            if (humanHomes.Contains(b.Key) || world.Players.Of(world.Fixtures.OwnerOf(b.Key)) is not null) continue;
            foreach (var f in world.Fixtures.OfBuilding(b.Key))
            {
                if (f.Kind != FixtureKind.Cage || !FixtureRegistry.IsFree(world.Characters, f)) continue;
                if (f.Owner == preferredOwner) preferred.Add(f);
                else other.Add(f);
            }
        }

        preferred.AddRange(other);
        return preferred;
    }

    static int FindCampMasterSquad(World world, int siteIndex, int ownerFaction)
    {
        foreach (var sq in world.Squads.All)
        {
            if (sq.Town == siteIndex && sq.Faction == ownerFaction && !sq.Dead && sq.Members.Count > 0)
                return sq.Id;
        }

        return -1;
    }

    TownSite? FindAnyUnloadedHaven(World world, PopulationSystem pop, TownSite origin)
    {
        TownSite? best = null;
        float bestDist = float.PositiveInfinity;
        var from = new System.Numerics.Vector2(origin.Position.X, origin.Position.Z);

        foreach (var s in _data.Sites)
        {
            if (s.Index == origin.Index || s.Record.Removed || s.Town.Type == TownType.Ruins) continue;
            if (pop.StatusOf(s.Index) != SiteStatus.Unloaded || world.ActiveZones?.Contains(s.Zone) == true) continue;
            int owner = _data.FactionOfSite(s.Index);
            if (owner < 0 || _data.IsPlayerFaction(world, owner)) continue;

            float d2 = System.Numerics.Vector2.DistanceSquared(from, new System.Numerics.Vector2(s.Position.X, s.Position.Z));
            if (d2 < bestDist)
            {
                bestDist = d2;
                best = s;
            }
        }

        return best;
    }

    /// <summary>
    /// Whether any non-guest resident platoon of <paramref name="siteIndex"/> is still loaded or activating (waiting out its out-of-zone unload
    /// grace after the town site flipped to Unloaded on a revisit). Waiting prevents misclassifying a visited town as unvisited.
    /// </summary>
    static bool HasUnsettledTownPlatoons(World world, int siteIndex) =>
        world.Platoons.All.Any(p =>
            p.Origin == siteIndex
            && p.Pinned
            && !p.Guest
            && !p.Dead
            && p.State != PlatoonState.Unloaded);

    static string? HomeBuildingKeyOf(World world, Platoon p, TownSite site)
    {
        if (p.Stored?.HomeBuilding is { } hb) return hb.Key;
        if (p.Saved is not { } sp || site.Buildings.Count == 0) return null;

        if (sp.Source.Record.Strings.TryGetValue("meitou project home", out var projKey) && projKey.Length > 0)
            return site.Buildings.FirstOrDefault(b => b.Key == projKey)?.Key;

        // Decode the save's homebuilding handle (matching SavedCharacters.SavedHome).
        var h = Hand.Read(sp.Source.Record, "homebuilding");
        if (h.IsNull || h.Type != (int)FcsRecordType.Building) return null;

        int c = h.C - 1;
        var zone = new ZoneCoordinate(c % WorldLayout.ZoneCount, c / WorldLayout.ZoneCount);
        if (world.Saved?.Handles.Building(h) is { } state && state.StringId.EndsWith("-S23", StringComparison.Ordinal))
        {
            string instance = state.StringId[..^4];
            foreach (var b in site.Buildings)
                if (b.Zone == zone && b.InstanceId == instance) return b.Key;
            return null;
        }

        foreach (var b in site.Buildings)
            if (b.Zone == zone && b.HandleSlot == h.I && b.HandleSerial == h.S) return b.Key;

        return null;
    }

    void FinishChangeover(
        World world, IWorldStates states, TownSite site, string fromId, string? fromRepId, TownData targetVersion,
        string oldFacName, string newFacName, List<FateEntry> entries)
    {
        _chooser.NoteSwitched(_data.Db, site, states, fromId, targetVersion.Id);

        var report = new ChangeoverReport(
            world.Tick,
            world.GameHours,
            site.Index,
            site.Town.Name,
            site.InstanceId,
            fromRepId,
            targetVersion.Id,
            oldFacName,
            newFacName,
            entries);

        if (_logHistory.Count >= MaxLogEntries) _logHistory.RemoveAt(0);
        _logHistory.Add(report);

        int stayed = entries.Count(e => e.Fate == ResidentFate.Stay);
        int fled = entries.Count(e => e.Fate == ResidentFate.Refuge);
        int caged = entries.Count(e => e.Fate == ResidentFate.Capture);
        int enslaved = entries.Count(e => e.Fate == ResidentFate.Enslave);
        int killed = entries.Count(e => e.Fate == ResidentFate.Kill);
        int wandered = entries.Count(e => e.Fate == ResidentFate.Wander);

        _log(string.Create(CultureInfo.InvariantCulture,
            $"[VaeVictis] {site.Town.Name}: {fromId} -> {targetVersion.Id} ({oldFacName} -> {newFacName}) | " +
            $"stay={stayed} refuge={fled} cage={caged} enslave={enslaved} kill={killed} wander={wandered}"));

        bool quietStartup = !_loadedFromSave && world.Tick < StartupNewsQuietTicks && entries.Count == 0;
        if (_settings.ShowTakeoverNews && !quietStartup)
        {
            string news = oldFacName != newFacName && newFacName != "None"
                ? $"{site.Town.Name} has fallen to {newFacName}."
                : $"{site.Town.Name} has changed ({targetVersion.Name}).";
            world.PostAll(news);
        }

        VaeVictisApi.NotifyFinished(report);
    }

    static void RecordDecisions(
        List<FateEntry> entries, List<MemberDecision> members, int finalFaction,
        string destId, string destName, ResidentFate finalFate, string? reasonOverride = null)
    {
        foreach (var d in members)
        {
            entries.Add(new FateEntry(
                d.Member.Name,
                d.Member.RecordId,
                d.Member.RaceId,
                d.Member.IsNamed,
                d.Member.MemberFaction,
                finalFaction,
                finalFate,
                destId,
                destName,
                reasonOverride ?? d.Reason));
        }
    }

    string FactionName(int index) =>
        index >= 0 && index < _data.Factions.Count ? _data.FactionRecord(index).Name : "None";

    string ExecuteCommand(World world, string verb, string[] args)
    {
        var pop = world.SystemOf<PopulationSystem>();
        if (pop is null) return "PopulationSystem unavailable.";

        switch (verb)
        {
            case "status":
                return string.Create(CultureInfo.InvariantCulture,
                    $"Vae Victis: enabled={_settings.Enabled} noTakeovers={world.NoTakeovers} held={_heldSites.Count} " +
                    $"pending={_pending.Count} history={_logHistory.Count} profiles={_scanner.Profiles.Count}");

            case "history":
            {
                if (_logHistory.Count == 0) return "No town changeovers recorded yet.";
                var sb = new StringBuilder();
                foreach (var r in _logHistory)
                {
                    sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                        $"{r.TownName} (site {r.SiteIndex}): {r.FromVersionId ?? "base"} -> {r.ToVersionId} ({r.OldFactionName} -> {r.NewFactionName}), {r.Entries.Count} residents"));
                    foreach (var e in r.Entries)
                    {
                        sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                            $"  - {e.CharacterName} [{e.RaceId}] named={e.IsNamed} -> {e.Fate} @ {e.DestinationTownName} ({e.Reason})"));
                    }
                }

                return sb.ToString().TrimEnd();
            }

            case "pending":
            {
                if (_pending.Count == 0) return "No pending aftermath items.";
                var sb = new StringBuilder();
                foreach (var p in _pending)
                {
                    string tname = (uint)p.SiteIndex < (uint)_data.Sites.Count ? _data.Sites[p.SiteIndex].Town.Name : "?";
                    sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                        $"site={p.SiteIndex}({tname}) tag={p.PlatoonTag} kind={p.Kind} owner={FactionName(p.OwnerFaction)} maxBodies={p.MaxBodies}"));
                }

                return sb.ToString().TrimEnd();
            }

            case "hatred":
            {
                string filter = args.Length > 0 ? string.Join(" ", args) : "";
                var sb = new StringBuilder();
                foreach (var prof in _scanner.Profiles.Values.OrderBy(p => p.FactionName, StringComparer.OrdinalIgnoreCase))
                {
                    if (filter.Length > 0 && !prof.FactionName.Contains(filter, StringComparison.OrdinalIgnoreCase)
                        && !prof.FactionId.Equals(filter, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (filter.Length == 0 && prof.KillRaces.Count == 0 && prof.CaptureRaces.Count == 0 && prof.RobotLimbsAttitude == SightAttitude.None)
                        continue;

                    sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                        $"{prof.FactionName} ({prof.FactionId}) antiSlavery={prof.AntiSlavery} listed={prof.ListedRaces.Count} " +
                        $"townRaces={prof.TownRaces.Count} robotLimbs={prof.RobotLimbsAttitude} " +
                        $"kill=[{string.Join(",", prof.KillRaces)}] capture=[{string.Join(",", prof.CaptureRaces)}]"));
                }

                return sb.Length > 0 ? sb.ToString().TrimEnd() : "No matching faction profiles.";
            }

            case "check":
            {
                if (!_settings.Enabled || world.NoTakeovers) return "Vae Victis is disabled or --no-takeovers is active.";
                _manualCheckRequested = true;
                _manualCheckFilter = args.Length > 0 ? string.Join(" ", args) : "";
                return "Queued manual held-town check for SlowWorld.";
            }

            default:
                return "Usage: vaevictis <status|history|pending|hatred [faction]|check [town]|reply>";
        }
    }

    string RunManualCheck(World world, PopulationSystem pop, string filter)
    {
        if (!_settings.Enabled || world.NoTakeovers) return "Vae Victis is disabled or --no-takeovers is active.";
        if (pop.States is not { } states) return "World states unavailable.";
        int switched = 0;
        foreach (int idx in _heldSites.Order())
        {
            if (pop.TownHoldOwner(idx) != VaeVictisMod.ModId) continue;
            var site = _data.Sites[idx];
            if (IsExternallyOwnedOrLocked(world, pop, site)) continue;
            if (filter.Length > 0 && !site.Town.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                && !site.Record.Id.Equals(filter, StringComparison.OrdinalIgnoreCase))
                continue;
            if (pop.StatusOf(idx) != SiteStatus.Unloaded || HasUnsettledTownPlatoons(world, idx)) continue;
            var chosen = _chooser.ChooseVersion(world, _data, states, site, _settings.ResolveTiesAndLoops);
            if (chosen is not null && ExecuteChangeover(world, pop, states, site, chosen))
                switched++;
        }

        return string.Create(CultureInfo.InvariantCulture, $"Checked held towns: {switched} changeover(s) executed.");
    }
}

sealed record VaeVictisCommand(string Verb, string[] Args) : SimCommand;

sealed class VaeVictisCommandCodec : Meitou.Simulation.Network.ICommandCodec<VaeVictisCommand>
{
    public void Write(BinaryWriter w, VaeVictisCommand cmd)
    {
        w.Write(cmd.Verb);
        int count = Math.Min(cmd.Args.Length, 16);
        w.Write(count);
        for (int i = 0; i < count; i++) w.Write(cmd.Args[i]);
    }

    public VaeVictisCommand Read(BinaryReader r, long tick)
    {
        string verb = r.ReadString();
        int n = Math.Clamp(r.ReadInt32(), 0, 16);
        var args = new string[n];
        for (int i = 0; i < n; i++) args[i] = r.ReadString();
        return new VaeVictisCommand(verb, args) { Tick = tick };
    }
}
