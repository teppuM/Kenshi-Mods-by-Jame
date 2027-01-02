using Meitou.Data.Fcs;
using Meitou.Simulation;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Items;

namespace Fiefdom;

/// <summary>
/// Which of the player's storage boxes Fiefdom's townspeople may use when the game picks one for them, built in the serial slow step and read from
/// the AI's worker threads: each of the mod's squads (homes and guardhouses) with its town, each of the player's complete storage boxes with
/// the town whose town stock it is (0 for a box kept for the player), and which of those boxes are specialized (restricted by item list or item
/// type rather than general storage). Never changed once built; a new one replaces it, so reading it from any thread is safe.
/// </summary>
sealed class TownStores
{
    /// <summary>
    /// A mod squad's town when its home or guardhouse is gone: no box of the player's matches it.
    /// Uses <see cref="int.MinValue"/> so negative City Property town numbers (<c>-1, -2, ...</c>) never collide.
    /// </summary>
    public const int NoTown = int.MinValue;

    /// <summary>
    /// None: no Fiefdom squads or town slaves, so every storage is allowed.
    /// </summary>
    public static readonly TownStores Empty = new([], [], new Dictionary<string, int>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));

    /// <summary>
    /// Each of the mod's squads, by squad id, with its town's number (<see cref="NoTown"/> when its building is gone).
    /// </summary>
    readonly Dictionary<int, int> _squadTown;

    /// <summary>
    /// Each live enslaved town worker, by character id, with their town's number.
    /// </summary>
    readonly Dictionary<CharacterId, int> _slaveTown;

    /// <summary>
    /// Each of the player's complete storage boxes, by building id, with the number of the town whose town stock it is (0 for a kept box).
    /// </summary>
    readonly Dictionary<string, int> _boxTown;

    /// <summary>
    /// Complete player storage boxes that are specialized (<c>StorageLimit.Count &gt; 0</c> or <c>ItemTypeLimit != Item</c>).
    /// </summary>
    readonly HashSet<string> _specialized;

    /// <summary>
    /// Complete player storage boxes marked as Drop Storage: autonomous workers may take inputs out of them, never put items back into them.
    /// </summary>
    readonly HashSet<string> _dropBoxes;

    /// <summary>
    /// Per-town dedicated storage coverage (item records and non-Item record types that have at least one specialized non-armory Town Stock
    /// container in that town), preventing bulk resources from spilling into general storage chests when their dedicated containers are full.
    /// </summary>
    readonly Dictionary<int, (HashSet<string> Records, HashSet<FcsRecordType> Types)>? _dedicatedByTown;

    /// <summary>
    /// Immutable lookup from non-Item record id (Weapon, Armour, Crossbow, Container, LimbReplacement) to its <see cref="FcsRecordType"/>.
    /// </summary>
    readonly IReadOnlyDictionary<string, FcsRecordType>? _nonItemRecordTypes;

    /// <summary>
    /// A snapshot of the squads, town slaves, boxes, specialized box ids, drop boxes, and per-town dedicated-storage coverage;
    /// the collections are never changed afterwards.
    /// </summary>
    public TownStores(Dictionary<int, int> squadTown, Dictionary<CharacterId, int> slaveTown, Dictionary<string, int> boxTown,
        HashSet<string> specialized, HashSet<string>? dropBoxes = null,
        Dictionary<int, (HashSet<string> Records, HashSet<FcsRecordType> Types)>? dedicatedByTown = null,
        IReadOnlyDictionary<string, FcsRecordType>? nonItemRecordTypes = null)
    {
        _squadTown = squadTown;
        _slaveTown = slaveTown;
        _boxTown = boxTown;
        _specialized = specialized;
        _dropBoxes = dropBoxes ?? new HashSet<string>(StringComparer.Ordinal);
        _dedicatedByTown = dedicatedByTown;
        _nonItemRecordTypes = nonItemRecordTypes;
    }

    bool HasDedicatedStorageFor(int town, string? record)
    {
        if (string.IsNullOrEmpty(record) || _dedicatedByTown is null || !_dedicatedByTown.TryGetValue(town, out var cov))
            return false;
        if (cov.Records.Count > 0 && cov.Records.Contains(record)) return true;
        if (cov.Types.Count > 0 && _nonItemRecordTypes is not null
            && _nonItemRecordTypes.TryGetValue(record, out var recType) && cov.Types.Contains(recType))
            return true;
        return false;
    }

    bool TryTownOf(World world, CharacterId who, out int town)
    {
        if (_slaveTown.Count > 0 && _slaveTown.TryGetValue(who, out town)) return true;
        if (_squadTown.Count > 0)
        {
            var table = world.Characters;
            if (table.IsAlive(who) && table.Cold(who.Slot) is { } cold && _squadTown.TryGetValue(cold.SquadId, out town))
                return true;
        }
        town = 0;
        return false;
    }

    /// <summary>
    /// Whether <paramref name="who"/> may use <paramref name="storage"/>: anyone not of the mod's squads or town slaves may use anything (the
    /// game's own rules); a townsperson, guard, or enslaved town worker may use any storage that is not one of the player's boxes (a machine,
    /// someone else's container) and, of the player's boxes, only the town stock of their own town. When putting a specific item into a
    /// non-specialized (general) town-stock box, refuses spillover if that town already has a dedicated town-stock container for that item.
    /// Thread-safe, and allocates nothing.
    /// </summary>
    public bool Allows(World world, CharacterId who, string storage, StorageUse use = StorageUse.Take, string? record = null)
    {
        if (_squadTown.Count == 0 && _slaveTown.Count == 0) return true;
        if (!TryTownOf(world, who, out int town)) return true;
        return AllowsForTown(town, storage, use, record);
    }

    internal bool AllowsForTown(int town, string storage, StorageUse use, string? record = null)
    {
        if (!_boxTown.TryGetValue(storage, out int boxTown)) return true;
        if (use == StorageUse.Put && _dropBoxes.Contains(storage)) return false;
        if (boxTown != town) return false;
        if (use == StorageUse.Put && !_specialized.Contains(storage) && HasDedicatedStorageFor(town, record)) return false;
        return true;
    }

    /// <summary>
    /// For <see cref="StorageUse.Put"/> by a Fiefdom townsperson or enslaved worker into their own town's town stock, ranks general storage chests
    /// (and guardhouse armories) as <see cref="StoragePriority.Deferred"/> so specialized storage containers (<see cref="StoragePriority.Normal"/>)
    /// win over them regardless of distance, while blocking spillover into general chests when dedicated town stock exists for <paramref name="record"/>.
    /// Thread-safe, and allocates nothing.
    /// </summary>
    public StoragePriority Priority(World world, CharacterId who, string storage, StorageUse use, string? record = null)
    {
        if (use != StorageUse.Put || (_squadTown.Count == 0 && _slaveTown.Count == 0)) return StoragePriority.Normal;
        if (!TryTownOf(world, who, out int town)) return StoragePriority.Normal;
        return PriorityForTown(town, storage, use, record);
    }

    internal StoragePriority PriorityForTown(int town, string storage, StorageUse use, string? record = null)
    {
        if (use != StorageUse.Put || !_boxTown.TryGetValue(storage, out int boxTown)) return StoragePriority.Normal;
        if (boxTown != town || _dropBoxes.Contains(storage)) return StoragePriority.Forbidden;
        if (_specialized.Contains(storage)) return StoragePriority.Normal;
        if (HasDedicatedStorageFor(town, record)) return StoragePriority.Forbidden;
        return StoragePriority.Deferred;
    }
}

/// <summary>
/// Immutable, lock-free snapshot of active per-item production caps per town and site, read by <see cref="FiefdomSystem.CheckProductionHold"/>
/// on parallel AI worker threads as well as serial ticks. Zero allocations on query.
/// </summary>
sealed class ProductionHoldSnapshot
{
    public static readonly ProductionHoldSnapshot Empty = new([], []);

    readonly Dictionary<int, HashSet<string>> _cappedByTown;
    readonly Dictionary<string, HashSet<string>> _cappedBySite;

    public ProductionHoldSnapshot(Dictionary<int, HashSet<string>> cappedByTown, Dictionary<string, HashSet<string>> cappedBySite)
    {
        _cappedByTown = cappedByTown;
        _cappedBySite = cappedBySite;
    }

    public bool IsEmpty => _cappedByTown.Count == 0 && _cappedBySite.Count == 0;

    public bool Holds(World world, string site, string item)
    {
        if (IsEmpty || string.IsNullOrEmpty(site) || string.IsNullOrEmpty(item)) return false;
        if (_cappedBySite.Count > 0 && _cappedBySite.TryGetValue(site, out var bySite))
            return bySite.Contains(item);
        if (_cappedByTown.Count > 0 && world.Buildings.Find(site) is { } b)
        {
            int bTown = b.Town;
            if (bTown <= 0 && !string.IsNullOrEmpty(b.Parent) && world.Buildings.Find(b.Parent) is { Town: > 0 } p)
                bTown = p.Town;
            if (bTown > 0 && _cappedByTown.TryGetValue(bTown, out var byTown))
                return byTown.Contains(item);
        }
        return false;
    }

    public bool IsItemCappedInTown(int townNumber, string item) =>
        _cappedByTown.Count > 0 && _cappedByTown.TryGetValue(townNumber, out var set) && set.Contains(item);
}

public sealed partial class FiefdomSystem : IStorageFilter, IStoragePriority, IDitchItemFilter
{
    #region Storage use

    /// <summary>
    /// The news line a town with townspeople and no town stock gets.
    /// </summary>
    const string NoStockLine = "No town stock: townspeople eat and work only from boxes marked Town stock, never from yours";

    /// <summary>
    /// The latest snapshot of which boxes the townspeople may use, for the storage searches on any thread.
    /// </summary>
    volatile TownStores _stores = TownStores.Empty;

    /// <summary>
    /// Lock-free snapshot of active per-item production holds (<see cref="TownState.ProductionCaps"/>), read on any thread by
    /// <see cref="CheckProductionHold"/>.
    /// </summary>
    volatile ProductionHoldSnapshot _productionHolds = ProductionHoldSnapshot.Empty;
    bool _holdsDirty = true;
    long _lastHoldMachinesVersion = -1;
    long _lastHoldMachinesRev = -1;
    BuildingCacheStamp _lastHoldBuildingStamp;
    long _lastHoldCityPropertyRev = -1;
    long _lastHoldHoldersRev = -1;
    bool _hasHoldStamp;
    IReadOnlyDictionary<string, FcsRecordType>? _nonItemRecordTypes;

    /// <summary>
    /// Called by the dynamically registered <c>IProductionHold</c> adapter (on MeitouClient 0.27.1+) on any thread to check whether production
    /// or automatic-machine emptying of <paramref name="item"/> at <paramref name="site"/> is paused by a Fiefdom town stock cap.
    /// </summary>
    public static bool CheckProductionHold(World world, string site, string item) =>
        s_byWorld.TryGetValue(world, out var sys) && sys._productionHolds.Holds(world, site, item);

    /// <summary>
    /// Rebuilds the lock-free <see cref="_productionHolds"/> snapshot when any town has <see cref="TownState.ProductionCaps"/> configured and
    /// storage contents, buildings, or cap settings have changed. Zero allocations when no caps are active.
    /// </summary>
    internal void RefreshProductionHolds(World world, bool force = false)
    {
        s_byWorld.AddOrUpdate(world, this);
        bool anyCaps = false;
        foreach (var st in _towns.Values)
            if (st.ProductionCaps.Count > 0) { anyCaps = true; break; }
        if (!anyCaps)
        {
            if (!_productionHolds.IsEmpty) _productionHolds = ProductionHoldSnapshot.Empty;
            _holdsDirty = false;
            return;
        }

        long mVer = world.Machines.Version;
        long mRev = s_machineRevision(world.Machines);
        var bStamp = BuildingStampOf(world);
        if (!force && !_holdsDirty && _hasHoldStamp && mVer == _lastHoldMachinesVersion && mRev == _lastHoldMachinesRev
            && bStamp == _lastHoldBuildingStamp && _cityPropertyRev == _lastHoldCityPropertyRev && _holdersRev == _lastHoldHoldersRev)
            return;
        _holdsDirty = false;
        _hasHoldStamp = true;
        _lastHoldMachinesVersion = mVer;
        _lastHoldMachinesRev = mRev;
        _lastHoldBuildingStamp = bStamp;
        _lastHoldCityPropertyRev = _cityPropertyRev;
        _lastHoldHoldersRev = _holdersRev;

        var cappedByTown = new Dictionary<int, HashSet<string>>();
        var cappedBySite = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var widx = GetWorldIndex(world);

        static void AddSiteCaps(Dictionary<string, HashSet<string>> map, string siteId, HashSet<string> capped)
        {
            if (!map.TryGetValue(siteId, out var existing))
            {
                map[siteId] = capped;
                return;
            }
            if (ReferenceEquals(existing, capped)) return;
            var merged = new HashSet<string>(existing, StringComparer.Ordinal);
            merged.UnionWith(capped);
            map[siteId] = merged;
        }

        foreach (var (town, state) in LiveTowns(world))
        {
            if (state.ProductionCaps.Count == 0) continue;
            var have = new Dictionary<string, int>(state.ProductionCaps.Count, StringComparer.Ordinal);
            foreach (var (_, stock) in TownStock(world, town.Number))
            {
                var items = stock.Items;
                for (int i = 0; i < items.Count; i++)
                {
                    var it = items[i];
                    if (it.Quantity <= 0 || !state.ProductionCaps.ContainsKey(it.Record)) continue;
                    have[it.Record] = have.GetValueOrDefault(it.Record) + it.Quantity;
                }
            }

            HashSet<string>? capped = null;
            foreach (var (rec, cap) in state.ProductionCaps)
            {
                if (cap > 0 && have.GetValueOrDefault(rec) >= cap)
                    (capped ??= new HashSet<string>(StringComparer.Ordinal)).Add(rec);
            }
            if (capped is null) continue;

            if (!IsCityProperty(town) && town.Number > 0)
            {
                cappedByTown[town.Number] = capped;
                // Foliage rock mines and interior benches with BuildSite.Town == 0 live in CompleteMachines; register them explicitly by site id.
                foreach (var (_, site) in widx.ForTown(town.Number).CompleteMachines)
                {
                    if (site.Town != town.Number)
                        AddSiteCaps(cappedBySite, site.Id, capped);
                }
                // Unbound natural resource rocks have no BuildSite in world.Buildings, so register their "natural:" keys in cappedBySite.
                foreach (var nm in widx.UnboundOperableMachines)
                {
                    if (TryMakeNaturalSite(world, nm.Site, town, out _))
                        AddSiteCaps(cappedBySite, nm.Site, capped);
                }
            }
            else
            {
                foreach (var (_, site) in widx.ForTown(town.Number).CompleteMachines)
                    AddSiteCaps(cappedBySite, site.Id, capped);
                if (EnsureCityPropertyRuntime(world).PublicMachinesByTown.TryGetValue(town.Number, out var pubSites))
                {
                    for (int i = 0; i < pubSites.Count; i++)
                        AddSiteCaps(cappedBySite, pubSites[i].Id, capped);
                }
            }
        }

        _productionHolds = (cappedByTown.Count == 0 && cappedBySite.Count == 0)
            ? ProductionHoldSnapshot.Empty
            : new ProductionHoldSnapshot(cappedByTown, cappedBySite);
    }

    IReadOnlyDictionary<string, FcsRecordType> GetNonItemRecordTypes()
    {
        if (_nonItemRecordTypes is not null) return _nonItemRecordTypes;
        var map = new Dictionary<string, FcsRecordType>(StringComparer.Ordinal);
        if (_data?.Db is { } db)
        {
            FcsRecordType[] nonItemTypes =
            [
                FcsRecordType.Weapon,
                FcsRecordType.Armour,
                FcsRecordType.Crossbow,
                FcsRecordType.Container,
                FcsRecordType.LimbReplacement,
            ];
            for (int ti = 0; ti < nonItemTypes.Length; ti++)
            {
                var rt = nonItemTypes[ti];
                foreach (var rec in db.OfType(rt))
                    map.TryAdd(rec.StringId, rt);
            }
        }
        return _nonItemRecordTypes = map;
    }

    /// <summary>
    /// Characters whose carried items are kept out of automatic resource ditching (all assigned caravan traders, plus active porters, jailors and
    /// beast handlers). Replaced atomically once a game second for lock-free parallel reads.
    /// </summary>
    volatile HashSet<CharacterId> _keepDitch = [];

    /// <summary>
    /// Per-world lookup from <see cref="World"/> to its <see cref="FiefdomSystem"/> so <see cref="IsTownSlave"/> stays strictly per-world even
    /// when multiple worlds run concurrently in one process.
    /// </summary>
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<World, FiefdomSystem> s_byWorld = new();

    /// <summary>
    /// Live enslaved town workers' <see cref="CharacterId"/>s mapped to their owning faction index, for lock-free reads by the inventory access hook.
    /// </summary>
    volatile Dictionary<CharacterId, int> _townSlaveOwners = [];

    /// <summary>
    /// Grants free inventory access to managed Fiefdom town slaves for characters of the slave's owning faction only (so rival clans in Free Clans
    /// mode cannot loot another faction's town slaves without theft).
    /// </summary>
    public Meitou.Simulation.Carrying.InventoryAccess Access(World world, in Meitou.Simulation.Carrying.InventoryAccessAsk ask)
    {
        var map = _townSlaveOwners;
        if (map.Count > 0 && map.TryGetValue(ask.Target, out int ownerFaction))
        {
            if (ask.Opener.IsNone) return new Meitou.Simulation.Carrying.InventoryAccess(true, true);
            if (world.Characters.TryResolveNext(ask.Opener, out int oSlot) && world.Characters.Cold(oSlot) is { } oCold && oCold.Faction == ownerFaction)
                return new Meitou.Simulation.Carrying.InventoryAccess(true, true);
        }
        return ask.Access;
    }

    /// <summary>
    /// Whether <paramref name="target"/> is currently a managed Fiefdom town slave in <paramref name="world"/> (lock-free, safe on any thread).
    /// </summary>
    public static bool IsTownSlave(World world, CharacterId target)
    {
        if (!s_byWorld.TryGetValue(world, out var sys)) return false;
        var map = sys._townSlaveOwners;
        return map.Count > 0 && map.ContainsKey(target);
    }

    /// <summary>
    /// Live Fiefdom residents, animals and town slaves' <see cref="CharacterId"/>s (excluding mobile patrols, caravans, convoys, and relocating
    /// residents) whose map pins hide when <see cref="FiefdomSettings.HideSettlersOnMap"/> is enabled.
    /// </summary>
    internal static volatile HashSet<CharacterId> MapHiddenCharacters = [];

    /// <summary>
    /// Live mobile Fiefdom characters (patrols, caravans, pack/guard animals, prisoner convoy escorts, in-transit captives, and relocating
    /// residents) mapped to their owning faction index, drawn in bright cyan on the world map regardless of resident hiding.
    /// </summary>
    internal static volatile Dictionary<CharacterId, int> MapMobileCharacters = [];

    /// <summary>
    /// Immediately adds <paramref name="lastingId"/> to <see cref="_keepDitch"/> so a newly assigned trader never gets hijacked by resource ditching
    /// before the next 1-second <see cref="BuildStores"/> refresh.
    /// </summary>
    void ProtectFromDitchNow(World world, ulong lastingId)
    {
        if (world.LastingIds.Find(new LastingId(lastingId)) is not { IsNone: false } c) return;
        var next = new HashSet<CharacterId>(_keepDitch) { c };
        _keepDitch = next;
    }

    /// <summary>
    /// Keeps carried items with town traders, porters, jailors and beast handlers so resident resource ditching never dumps their cargo.
    /// </summary>
    public bool Keeps(World world, in DitchItemAsk ask) => _keepDitch.Count > 0 && _keepDitch.Contains(ask.Character);

    /// <summary>
    /// Asked by the game for each storage its own searches would pick for a character (a meal, a machine's input or output, a stash, building
    /// materials): Fiefdom's townspeople and guards use only their own town's town stock among the player's boxes, so a box marked Keep for me
    /// stays the player's. The player's own characters, other squads and what the player does by hand are never refused. Called on the AI's
    /// worker threads, up to many times a tick; with no Fiefdom squads it is one count check.
    /// </summary>
    public bool Allows(World world, CharacterId who, string storage, StorageUse use, string? record) => _stores.Allows(world, who, storage, use, record);

    /// <summary>
    /// Ranks specialized town-stock storage ahead of general storage chests when a Fiefdom townsperson deposits items (<see cref="StorageUse.Put"/>),
    /// and blocks spillover into general chests when dedicated town stock exists for the item. Player-set box priorities still win among allowed boxes.
    /// </summary>
    public StoragePriority Priority(World world, CharacterId who, string storage, StorageUse use, string? record) =>
        _stores.Priority(world, who, storage, use, record);

    /// <summary>
    /// Builds a new snapshot from the mod's squads and the player's boxes, and tells a Fiefdom town with townspeople and no town stock how to
    /// give them some. Runs in the serial slow step once a game second, and when a save has loaded or a new game started.
    /// </summary>
    ulong _lastStoresSignature;
    bool _hasStoresSignature;
    long _lastStoresBoxTick = -1000;

    void ResetStoreCache()
    {
        _lastStoresSignature = 0;
        _hasStoresSignature = false;
        _lastStoresBoxTick = -1000;
        _holdsDirty = true;
        InvalidateBuyCaches();
    }

    ulong ComputeStoreSignature(World world)
    {
        ulong sig = 14695981039346656037UL;
        foreach (var squad in world.Squads.All)
        {
            if (squad.Dead || !squad.ModTags.TryGetValue(ModId, out string? tag)) continue;
            sig ^= (ulong)squad.Id * 1099511628211UL ^ Rng.StableHash(tag);
            sig *= 1099511628211UL;
        }
        foreach (var (slaveId, rec) in _slaves)
        {
            sig ^= slaveId ^ Rng.StableHash(rec.Town);
            sig *= 1099511628211UL;
        }
        foreach (var def in _customJobs.Values)
            foreach (var d in def.Duties)
                if (d.Kind == CustomDutyKind.HaulStorage && d.Site.Length > 0)
                    sig = (sig ^ Rng.StableHash(d.Site)) * 1099511628211UL;
        return sig;
    }

    bool StoresBoxesDue(World world) =>
        !_hasStoresSignature
        || world.Tick < _lastStoresBoxTick
        || world.Tick - _lastStoresBoxTick >= SettlerEvery * 5
        || ComputeStoreSignature(world) != _lastStoresSignature;

    /// <summary>
    /// Refreshes lock-free character sets every second, and rebuilds the town squad/box snapshot when buildings, rules, marks, squads, slaves,
    /// custom hauling duties, or the periodic safety interval require it.
    /// </summary>
    void BuildStores(World world, bool rebuildBoxes = true, bool publishMapSets = true)
    {
        if (_traders.Count == 0 && _traderTrips.Count == 0 && _rounds.Count == 0 && _jailorRounds.Count == 0 && _handlerRounds.Count == 0 && _unloadRounds.Count == 0 && _butcherRounds.Count == 0 && _incinerateRounds.Count == 0 && _carrying.Count == 0)
        {
            if (_keepDitch.Count > 0) _keepDitch = [];
        }
        else
        {
            var keep = new HashSet<CharacterId>();
            foreach (ulong id in _traders.Keys)
                if (world.LastingIds.Find(new LastingId(id)) is { IsNone: false } c) keep.Add(c);
            foreach (ulong id in _traderTrips.Keys)
                if (world.LastingIds.Find(new LastingId(id)) is { IsNone: false } c) keep.Add(c);
            foreach (ulong id in _rounds.Keys)
                if (world.LastingIds.Find(new LastingId(id)) is { IsNone: false } c) keep.Add(c);
            foreach (ulong id in _jailorRounds.Keys)
                if (world.LastingIds.Find(new LastingId(id)) is { IsNone: false } c) keep.Add(c);
            foreach (ulong id in _handlerRounds.Keys)
                if (world.LastingIds.Find(new LastingId(id)) is { IsNone: false } c) keep.Add(c);
            foreach (ulong id in _unloadRounds.Keys)
                if (world.LastingIds.Find(new LastingId(id)) is { IsNone: false } c) keep.Add(c);
            foreach (ulong id in _butcherRounds.Keys)
                if (world.LastingIds.Find(new LastingId(id)) is { IsNone: false } c) keep.Add(c);
            foreach (ulong id in _incinerateRounds.Keys)
                if (world.LastingIds.Find(new LastingId(id)) is { IsNone: false } c) keep.Add(c);
            foreach (var (id, goods) in _carrying)
            {
                bool any = false;
                foreach (int u in goods.Values)
                    if (u > 0) { any = true; break; }
                if (any && world.LastingIds.Find(new LastingId(id)) is { IsNone: false } c) keep.Add(c);
            }
            _keepDitch = keep;
        }

        // Refresh per-world lock-free CharacterId sets for inventory access and world map marker filter hooks.
        s_byWorld.AddOrUpdate(world, this);
        if (_slaves.Count == 0)
        {
            if (_townSlaveOwners.Count > 0) _townSlaveOwners = [];
        }
        else
        {
            var slaveOwners = new Dictionary<CharacterId, int>();
            foreach (var (id, rec) in _slaves)
                if (world.LastingIds.Find(new LastingId(id)) is { IsNone: false } c)
                    slaveOwners[c] = TownOwnerIndex(world, rec.Town);
            _townSlaveOwners = slaveOwners;
        }

        // Only publish world-map marker hiding and cyan mobile tracking from the active UI world when multiple World instances exist.
        // Skip when PublishBuiltView is about to publish the exact same sets on the same tick.
        if (IsUiSystem && publishMapSets)
        {
            if (_residents.Count == 0 && _animals.Count == 0 && _slaves.Count == 0
                && _prisonerConvoys.Count == 0 && _relocations.Count == 0)
            {
                if (MapHiddenCharacters.Count > 0) MapHiddenCharacters = [];
                if (MapMobileCharacters.Count > 0) MapMobileCharacters = [];
            }
            else
            {
                MapHiddenCharacters = BuildMapHiddenSet(world);
                MapMobileCharacters = BuildMapMobileMap(world);
            }
        }

        if (!rebuildBoxes) return;

        _lastStoresSignature = ComputeStoreSignature(world);
        _hasStoresSignature = true;
        _lastStoresBoxTick = world.Tick;

        var squads = SquadTowns(world);
        var slaves = SlaveTowns(world);
        if (squads.Count == 0 && slaves.Count == 0)
        {
            _stores = TownStores.Empty;
            return;
        }

        var (boxes, specialized, dropBoxes, dedicated) = BoxTowns(world);
        _stores = new TownStores(squads, slaves, boxes, specialized, dropBoxes, dedicated, GetNonItemRecordTypes());
        TellNoStock(world, squads, boxes);
    }

    /// <summary>
    /// Whether <paramref name="lastingId"/> belongs to a mobile team (road patrol, caravan trader/guard, pack/caravan-guard animal, active
    /// prisoner convoy escort, in-transit captive, or relocating resident) that stays visible on the world map as a cyan dot.
    /// </summary>
    bool IsMobileMapCharacter(ulong lastingId) =>
        _patrolLeaders.ContainsKey(lastingId)
        || _roadGuards.ContainsKey(lastingId)
        || _traders.ContainsKey(lastingId)
        || _caravanGuards.ContainsKey(lastingId)
        || (_animals.TryGetValue(lastingId, out var a) && a.Role is AnimalRole.Pack or AnimalRole.CaravanGuard)
        || (_activeConvoyEscorts.Count > 0 && _activeConvoyEscorts.Contains(lastingId))
        || (_activeConvoyAnimals.Count > 0 && _activeConvoyAnimals.Contains(lastingId))
        || IsCaptiveInTransit(lastingId)
        || _relocations.ContainsKey(lastingId)
        || HasCustomDuty(lastingId, CustomDutyKind.Bodyguard);

    bool HasMobileMapCharacters() =>
        _patrolLeaders.Count > 0 || _roadGuards.Count > 0 || _traders.Count > 0 || _caravanGuards.Count > 0
        || _animals.Count > 0 || _activeConvoyEscorts.Count > 0 || _activeConvoyAnimals.Count > 0
        || _inTransitCaptives.Count > 0 || _relocations.Count > 0 || _customJobHolders.Count > 0;

    /// <summary>
    /// Maps every live mobile Fiefdom character (patrols, caravans, pack/caravan-guard animals, prisoner convoy escorts, in-transit captives,
    /// relocating residents, and bodyguards) to its owning town's faction index for cyan world-map highlighting, along with replicated world-map
    /// coordinates and labels when <paramref name="includePins"/> is true so multiplayer clients keep seeing them outside streamed zones.
    /// </summary>
    internal (Dictionary<CharacterId, int> Map, List<MobileMapPin> Pins) BuildMapMobileData(World world, bool includePins = true)
    {
        if (!HasMobileMapCharacters())
            return ([], []);

        var map = new Dictionary<CharacterId, int>();
        var pins = includePins ? new List<MobileMapPin>() : null;
        var table = world.Characters;
        var ownerByTown = new Dictionary<string, int>(StringComparer.Ordinal);
        int OwnerOfTown(string townKey)
        {
            if (ownerByTown.TryGetValue(townKey, out int cached)) return cached;
            int owner = FindTown(world, townKey)?.Owner ?? -1;
            ownerByTown[townKey] = owner;
            return owner;
        }

        void AddMobile(ulong id, string townKey, string? roleLabel)
        {
            int owner = OwnerOfTown(townKey);
            if (owner < 0) return;
            if (world.LastingIds.Find(new LastingId(id)) is not { IsNone: false } c) return;
            if (!table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive || table.Cold(slot) is not { DiedTick: < 0 } cold) return;
            if (!map.TryAdd(c, owner)) return;
            if (pins is null) return;
            // Suppress stacked fallback pin when carried by an already-tracked mobile escort so no duplicate dot draws on top of the carrier.
            if (!cold.CarriedBy.IsNone && map.ContainsKey(cold.CarriedBy)) return;
            var pos = table.Next[slot].Position;
            if (!float.IsFinite(pos.X) || !float.IsFinite(pos.Z)) return;
            string role = roleLabel ?? "";
            string name = string.IsNullOrEmpty(cold.Name) ? role : (role.Length > 0 ? $"{cold.Name} ({role})" : cold.Name);
            pins.Add(new MobileMapPin(c, owner, new System.Numerics.Vector2(pos.X, pos.Z), name));
        }

        // Active trips take label priority over standing roles, and convoy escorts are added before captives so carried captives suppress stacked dots.
        foreach (var (id, rel) in _relocations) AddMobile(id, rel.OriginTown, includePins ? "Relocating" : null);
        foreach (ulong id in _activeConvoyEscorts)
            if (_residents.TryGetValue(id, out var res)) AddMobile(id, res.Town, includePins ? "Prisoner convoy" : null);
        foreach (ulong id in _activeConvoyAnimals)
            if (_animals.TryGetValue(id, out var ca)) AddMobile(id, ca.Town, includePins ? "Prisoner convoy" : null);
        foreach (var cv in _prisonerConvoys.Values)
            foreach (var cap in cv.Captives)
                if (cap.CaptiveId != 0 && !cap.Delivered) AddMobile(cap.CaptiveId, cv.OriginTown, includePins ? "Prisoner in transit" : null);
        foreach (var (id, tk) in _traders)
        {
            string? role = null;
            if (includePins)
            {
                string stage = TripStage(id);
                role = stage.Length > 0 ? $"Caravan trader: {stage}" : "Caravan trader";
            }
            AddMobile(id, tk, role);
        }
        foreach (var (id, tk) in _caravanGuards) AddMobile(id, tk, includePins ? "Caravan guard" : null);
        foreach (var (id, tk) in _patrolLeaders) AddMobile(id, tk, includePins ? "Road patrol" : null);
        foreach (var (id, tk) in _roadGuards) AddMobile(id, tk, includePins ? "Road patrol" : null);
        foreach (var (id, a) in _animals)
        {
            if (a.Role == AnimalRole.Pack) AddMobile(id, a.Town, includePins ? "Pack animal" : null);
            else if (a.Role == AnimalRole.CaravanGuard) AddMobile(id, a.Town, includePins ? "Caravan guard animal" : null);
        }
        foreach (var (id, _) in _customJobHolders)
            if (HasCustomDuty(id, CustomDutyKind.Bodyguard) && _residents.TryGetValue(id, out var bgRes))
                AddMobile(id, bgRes.Town, includePins ? "Bodyguard" : null);

        if (pins is { Count: > 1 })
            pins.Sort(static (a, b) =>
            {
                int cmp = a.Character.Slot.CompareTo(b.Character.Slot);
                return cmp != 0 ? cmp : a.Character.Generation.CompareTo(b.Character.Generation);
            });
        return (map, pins ?? []);
    }

    internal Dictionary<CharacterId, int> BuildMapMobileMap(World world) => BuildMapMobileData(world, includePins: false).Map;

    /// <summary>
    /// Builds the current set of living, non-captive, non-mobile Fiefdom town residents, town animals, and town slaves whose map pins hide when
    /// <see cref="FiefdomSettings.HideSettlersOnMap"/> is enabled. Enslaved, imprisoned, carried, and mobile residents stay visible.
    /// </summary>
    internal HashSet<CharacterId> BuildMapHiddenSet(World world)
    {
        if (_residents.Count == 0 && _animals.Count == 0 && _slaves.Count == 0) return [];

        var hidden = new HashSet<CharacterId>(_residents.Count + _animals.Count + _slaves.Count);
        var chars = world.Characters;
        foreach (ulong id in _residents.Keys)
        {
            if (IsMobileMapCharacter(id)) continue;
            if (world.LastingIds.Find(new LastingId(id)) is not { IsNone: false } c) continue;
            if (chars.TryResolveNext(c, out int rslot) && chars.Cold(rslot) is { } rcold
                && (rcold.SlaveState > 0 || rcold.IsImprisoned || !rcold.CarriedBy.IsNone))
                continue;
            hidden.Add(c);
        }
        foreach (ulong id in _animals.Keys)
            if (!IsMobileMapCharacter(id) && world.LastingIds.Find(new LastingId(id)) is { IsNone: false } c) hidden.Add(c);
        foreach (ulong id in _slaves.Keys)
            if (!IsMobileMapCharacter(id) && world.LastingIds.Find(new LastingId(id)) is { IsNone: false } c) hidden.Add(c);
        return hidden;
    }

    /// <summary>
    /// Each live enslaved town worker with the number of the town they belong to (<see cref="TownStores.NoTown"/> when that town is gone).
    /// </summary>
    Dictionary<CharacterId, int> SlaveTowns(World world)
    {
        var map = new Dictionary<CharacterId, int>();
        if (_slaves.Count == 0) return map;
        foreach (var (id, rec) in _slaves)
        {
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone) continue;
            map[c] = FindTown(world, rec.Town) is { } town ? town.Number : TownStores.NoTown;
        }
        return map;
    }

    /// <summary>
    /// Each living squad of the mod (a home's or a guardhouse's) with the number of the town its building stands in, whether or not that town is a
    /// Fiefdom town now (one switched off keeps its marks, and its people stay out of the player's kept boxes); <see cref="TownStores.NoTown"/>
    /// when the building is gone.
    /// </summary>
    Dictionary<int, int> SquadTowns(World world)
    {
        var towns = new Dictionary<int, int>();
        foreach (var squad in world.Squads.All)
        {
            if (squad.Dead || !IsHumanFaction(world, squad.Faction) || !squad.ModTags.TryGetValue(ModId, out string? tag)) continue;
            if (ParseAnimalTown(tag) is { } townKey)
            {
                towns[squad.Id] = FindTown(world, townKey) is { } animalTown ? animalTown.Number : TownStores.NoTown;
                continue;
            }
            if (ParseRobotSquadTown(tag, out _) is { } robotTown)
            {
                towns[squad.Id] = FindTown(world, robotTown) is { } rTown ? rTown.Number : TownStores.NoTown;
                continue;
            }
            if (ParseRelocateSquadTown(tag) is { } relocateTown)
            {
                towns[squad.Id] = FindTown(world, relocateTown) is { } mTown ? mTown.Number : TownStores.NoTown;
                continue;
            }
            if (TownOfRoadTag(tag) is { } roadTown)
            {
                towns[squad.Id] = FindTown(world, roadTown) is { } caravanTown ? caravanTown.Number : TownStores.NoTown;
                continue;
            }
            if (SiteOfTag(tag) is not { } id) continue;

            towns[squad.Id] = FindSiteOrShell(world, id) is { } site && TownOf(world, site) is not 0 and var town ? town : TownStores.NoTown;
        }
        return towns;
    }

    /// <summary>
    /// The building id in a squad's tag (home, guardhouse or merchant shop), or null for another tag.
    /// </summary>
    internal static string? SiteOfTag(string tag)
    {
        if (ParseHomeSite(tag) is { } home) return home;
        if (ParseGuardSite(tag) is { } guard) return guard;
        if (tag.StartsWith(ShopTag, StringComparison.Ordinal)) return tag[ShopTag.Length..];
        return null;
    }

    /// <summary>
    /// Each of the player's complete storage boxes, with the number of the town whose town stock it is (0 when kept for the player or standing in
    /// no town), the set of boxes that are specialized (restricted by item list or item type), drop boxes, and per-town dedicated storage coverage.
    /// </summary>
    (Dictionary<string, int> Boxes, HashSet<string> Specialized, HashSet<string> DropBoxes,
        Dictionary<int, (HashSet<string> Records, HashSet<FcsRecordType> Types)> Dedicated) BoxTowns(World world)
    {
        var boxes = new Dictionary<string, int>(StringComparer.Ordinal);
        var specialized = new HashSet<string>(StringComparer.Ordinal);
        var dropBoxes = new HashSet<string>(StringComparer.Ordinal);
        var dedicated = new Dictionary<int, (HashSet<string> Records, HashSet<FcsRecordType> Types)>();
        var customHaulSites = new HashSet<string>(StringComparer.Ordinal);
        foreach (var def in _customJobs.Values)
            foreach (var d in def.Duties)
                if (d.Kind == CustomDutyKind.HaulStorage && d.Site.Length > 0)
                    customHaulSites.Add(d.Site);

        foreach (var (m, site) in GetWorldIndex(world).HumanStorageMachines)
        {
            if (IsDropBox(site.Id) && !IsArmory(site) && !IsDisposalBox(site.Id))
            {
                boxes[site.Id] = TownOf(world, site);
                dropBoxes.Add(site.Id);
                continue;
            }
            bool isStock = !IsDisposalBox(site.Id) && IsTownStock(world, site);
            int boxTown = IsDisposalBox(site.Id) ? 0
                : (isStock || customHaulSites.Contains(site.Id) ? TownOf(world, site) : 0);
            boxes[site.Id] = boxTown;
            if (!IsArmory(site) && (m.Data.StorageLimit.Count > 0 || m.Data.ItemTypeLimit != FcsRecordType.Item))
            {
                specialized.Add(site.Id);
                if (isStock && boxTown != 0 && !m.Closed)
                {
                    if (!dedicated.TryGetValue(boxTown, out var cov))
                        dedicated[boxTown] = cov = (new HashSet<string>(StringComparer.Ordinal), []);
                    if (m.Data.StorageLimit.Count > 0)
                    {
                        for (int li = 0; li < m.Data.StorageLimit.Count; li++)
                            cov.Records.Add(m.Data.StorageLimit[li]);
                    }
                    else if (m.Data.ItemTypeLimit != FcsRecordType.Item)
                    {
                        cov.Types.Add(m.Data.ItemTypeLimit);
                    }
                }
            }
        }
        return (boxes, specialized, dropBoxes, dedicated);
    }

    /// <summary>
    /// Whether a box is town stock: marked so, or standing in a building whose boxes are all town stock (never Disposal or Drop Storage).
    /// </summary>
    bool IsTownStock(World world, BuildSite box) =>
        !IsDisposalBox(box.Id)
        && !IsDropBox(box.Id)
        && (_marks.GetValueOrDefault(box.Id) == StorageMark.TownStock
            || (box.Parent is { } parent && (_rules.GetValueOrDefault(parent) & BuildingRule.TownStock) != 0)
            || (ResolveCanonicalParentKey(world, box) is { } canon && (_rules.GetValueOrDefault(canon) & BuildingRule.TownStock) != 0));

    /// <summary>
    /// Tells each Fiefdom town that has townspeople but no town stock box that its people take nothing from the player's kept boxes, unless its
    /// news already says so.
    /// </summary>
    void TellNoStock(World world, Dictionary<int, int> squads, Dictionary<string, int> boxes)
    {
        foreach (var (town, state) in LiveTowns(world))
        {
            if (!squads.ContainsValue(town.Number) || boxes.ContainsValue(town.Number)) continue;
            if (state.News.Exists(n => n.EndsWith(NoStockLine, StringComparison.Ordinal))) continue;

            state.Tell(world.GameHours, NoStockLine);
            Log($"{town.Name}: no town stock box; townspeople keep out of the player's boxes");
        }
    }

    #endregion
}
