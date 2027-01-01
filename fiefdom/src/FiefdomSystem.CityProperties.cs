using System.Numerics;
using Meitou.Data.Gameplay.Construction;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Population;

namespace Fiefdom;

/// <summary>
/// Turns a non-player settlement where the player owns one or more purchased buildings into a scoped Fiefdom City Property, or stops managing it.
/// <paramref name="TownNumber"/> is the settlement's negative town panel number (<c>-(site.Index + 1)</c> when activating, or the active property's
/// negative number when stopping).
/// </summary>
public sealed record SetCityProperty(int TownNumber, bool On) : SimCommand, IPausedCommand;

/// <summary>
/// Enables or disables assigning City Property residents to public outdoor town machines (such as public farms and wells) in the host NPC settlement.
/// </summary>
public sealed record SetPublicTownJobs(int Town, bool On) : SimCommand, IPausedCommand;

/// <summary>
/// Persisted registration of a scoped City Property inside a non-player level settlement (saved in format 44).
/// Keyed by stable <see cref="SiteId"/> (never transient <see cref="TownSite.Index"/>) and owning faction so saves stay valid across mod-order
/// shifts and Free Clans multiplayer.
/// </summary>
sealed class CityPropertyEntry
{
    public required string Key { get; init; }
    public required string SiteId { get; init; }
    public required int OwnerFaction { get; init; }
    public bool Active { get; set; }
}

public sealed partial class FiefdomSystem
{
    /// <summary>
    /// All registered City Properties in this save, keyed by stable town key (<c>"city:&lt;serial&gt;"</c>).
    /// </summary>
    readonly SortedDictionary<string, CityPropertyEntry> _cityProperties = new(StringComparer.Ordinal);

    /// <summary>
    /// Monotonic revision bumped whenever <see cref="_cityProperties"/> changes so runtime caches rebuild immediately.
    /// </summary>
    long _cityPropertyRev;

    /// <summary>
    /// Per-tick/revision runtime index of active City Properties, their virtual <see cref="PlayerTown"/> proxies, synthesized shells for intact
    /// bought level buildings that have no <see cref="BuildSite"/> in <c>world.Buildings</c>, and indoor furniture host mappings.
    /// </summary>
    sealed class CityPropertyRuntime
    {
        public readonly Dictionary<int, PlayerTown> ByNumber = [];
        public readonly Dictionary<int, int> SiteIndexByNumber = [];
        public readonly Dictionary<string, PlayerTown> ByKey = new(StringComparer.Ordinal);
        public readonly Dictionary<string, BuildSite> ShellsByKey = new(StringComparer.Ordinal);
        public readonly Dictionary<string, int> SiteToTown = new(StringComparer.Ordinal);
        public readonly Dictionary<string, string> FurnitureCanonicalHost = new(StringComparer.Ordinal);
        public readonly List<(string HostKey, string InstanceId, Vector3 Pos, int OwnerFaction, int TownNumber)> OwnedHosts = [];
        public readonly Dictionary<int, List<BuildSite>> PublicMachinesByTown = [];
        public readonly List<(PlayerTown Town, CityPropertyEntry Entry)> ActiveList = [];

        // Registration can change while paused, even for sites with no owned houses yet.
        readonly List<(int Index, bool Registered)> hosts = [];
        readonly List<(string Key, int? Owner, bool? Public, bool Accessible)> legacyFixtures = [];

        public void Watch(FixtureRegistry fixtures, TownSite site, bool registered)
        {
            hosts.Add((site.Index, registered));
            if (s_fixtureOwnersRev is not null && s_fixtureAccessRev is not null && s_fixtureIdsRev is not null) return;
            // Older engines lack revision counters. Remember the actual inputs for just the relevant towns.
            foreach (var b in site.Buildings)
                legacyFixtures.Add((b.Key, fixtures.PropertyOwner(b.Key), fixtures.PublicOf(b.Key), fixtures.IsPublic(b.Key)));
        }

        public bool Matches(FixtureRegistry fixtures)
        {
            foreach (var host in hosts)
                if (host.Registered != fixtures.IsRegistered(host.Index)) return false;
            foreach (var b in legacyFixtures)
                if (b.Owner != fixtures.PropertyOwner(b.Key) || b.Public != fixtures.PublicOf(b.Key)
                    || b.Accessible != fixtures.IsPublic(b.Key)) return false;
            return true;
        }
    }

    static readonly Func<FixtureRegistry, long>? s_fixtureOwnersRev = LongPropertyGetter<FixtureRegistry>("OwnersRevision");
    static readonly Func<FixtureRegistry, long>? s_fixtureAccessRev = LongPropertyGetter<FixtureRegistry>("AccessRevision");
    static readonly Func<FixtureRegistry, long>? s_fixtureIdsRev = LongPropertyGetter<FixtureRegistry>("IdsRevision");
    static readonly Func<FixtureRegistry, long>? s_fixtureCustomNamesRev = LongPropertyGetter<FixtureRegistry>("CustomNamesRevision");
    (World? World, long Bucket, BuildingCacheStamp Buildings, long Machines, long Properties,
        long Owners, long Access, long Ids, long CustomNames, long Ruins, int Count) _cityRuntimeKey;
    CityPropertyRuntime _cityRuntime = new();
    readonly Dictionary<string, bool> _cityHostRegistered = new(StringComparer.Ordinal);

    /// <summary>
    /// Per-session cache of building keys last observed as owned by each City Property while its host NPC city was registered.
    /// Keeps unregistered multi-clan cities strictly isolated and preserves empty houses whose last rule was cleared while off-screen.
    /// Never persisted; cleared on reload.
    /// </summary>
    readonly Dictionary<string, HashSet<string>> _lastSeenCityBuildings = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether <paramref name="town"/> is a scoped City Property inside a non-player settlement rather than a player-built outpost.
    /// </summary>
    internal static bool IsCityProperty(PlayerTown town) => town.Number < 0;

    /// <summary>
    /// Whether <paramref name="number"/> is a negative City Property town number (never <see cref="TownStores.NoTown"/>).
    /// </summary>
    internal static bool IsCityPropertyNumber(int number) => number < 0 && number != TownStores.NoTown;

    /// <summary>
    /// Whether any positive human-owned <see cref="PlayerTown"/> in <paramref name="world"/> is a placed-town twin
    /// (<see cref="PlayerTown.Twin"/>), such as a claimed ruin whose standing level buildings need shell-and-host indexing.
    /// </summary>
    static bool AnyTwinPlayerTown(World world)
    {
        var towns = world.Buildings.Towns;
        for (int i = 0; i < towns.Count; i++)
            if (towns[i].Number > 0 && towns[i].Twin && IsHumanFaction(world, towns[i].Owner))
                return true;
        return false;
    }

    /// <summary>
    /// Whether level <see cref="TownSite"/> at <paramref name="siteIndex"/> is already owned by a human faction or paired with a
    /// <see cref="PlayerTown"/> twin (so it must be managed as an outpost/claimed ruin rather than a City Property).
    /// </summary>
    bool IsHumanOwnedOrTwinnedSite(World world, int siteIndex)
    {
        if (siteIndex < 0 || siteIndex >= _data.Sites.Count) return false;
        if (IsHumanFaction(world, _data.FactionOfSite(siteIndex))) return true;
        string sid = SiteStableId(_data.Sites[siteIndex]);
        if (string.IsNullOrEmpty(sid)) return false;
        var towns = world.Buildings.Towns;
        for (int i = 0; i < towns.Count; i++)
        {
            var pt = towns[i];
            if (pt.Number > 0 && pt.Twin && !string.IsNullOrEmpty(pt.SaveInstance)
                && string.Equals(pt.SaveInstance, sid, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Whether any human-owned twinned <see cref="PlayerTown"/> currently has its backing <see cref="TownSite"/> unregistered in
    /// <c>world.Fixtures</c> (off-screen or mid-load), so <see cref="Forget"/> preserves building rules until the site streams in.
    /// </summary>
    bool IsUnregisteredTwinSite(World world)
    {
        var towns = world.Buildings.Towns;
        for (int i = 0; i < towns.Count; i++)
        {
            var pt = towns[i];
            if (pt.Number <= 0 || !pt.Twin || !IsHumanFaction(world, pt.Owner) || string.IsNullOrEmpty(pt.SaveInstance))
                continue;
            foreach (var site in _data.Sites)
            {
                if (!string.Equals(SiteStableId(site), pt.SaveInstance, StringComparison.Ordinal)) continue;
                if (!world.Fixtures.IsRegistered(site.Index)) return true;
                break;
            }
        }
        return false;
    }

    /// <summary>
    /// Stable persisted identifier for a level <see cref="TownSite"/>.
    /// </summary>
    internal static string SiteStableId(TownSite site) =>
        !string.IsNullOrEmpty(site.InstanceId) ? site.InstanceId : site.Town.Id;

    /// <summary>
    /// Allocates a collision-free negative runtime town number for a City Property at <paramref name="siteIndex"/> owned by
    /// <paramref name="ownerFaction"/>. Primary clan gets <c>-(siteIndex + 1)</c> (matching MeitouClient's Town Panel); additional clans in Free
    /// Clans multiplayer sharing the same city receive deterministic negative offsets.
    /// </summary>
    internal static int ComputeCityPropertyNumber(int siteIndex, int ownerFaction, IReadOnlySet<int> usedNumbers)
    {
        int baseNum = -(siteIndex + 1);
        if (!usedNumbers.Contains(baseNum) && baseNum != TownStores.NoTown) return baseNum;
        int secondary = baseNum - (Math.Max(0, ownerFaction) + 1) * 10000;
        while (usedNumbers.Contains(secondary) || secondary == TownStores.NoTown)
            secondary -= 10000;
        return secondary;
    }

    /// <summary>
    /// Whether <paramref name="living"/> is permitted on a bought building inside a scoped City Property (residents, guest inns, or nobody; no guard barracks).
    /// </summary>
    internal static bool IsAllowedCityLiving(Living living) => living is Living.Residents or Living.Guests or Living.Nobody;

    /// <summary>
    /// Whether <paramref name="kind"/> is permitted on a custom job inside a scoped City Property (indoor work, public town farming, logistics,
    /// medicine, steward duties, and rest; no guard/jailor/beast/outdoor mining/butcher duties).
    /// </summary>
    internal static bool IsAllowedCityCustomDuty(CustomDutyKind kind) => kind is
        CustomDutyKind.FirstAid
        or CustomDutyKind.Robotics
        or CustomDutyKind.Rescue
        or CustomDutyKind.Engineer
        or CustomDutyKind.DeliverMeals
        or CustomDutyKind.TidyItems
        or CustomDutyKind.Jailor
        or CustomDutyKind.OperateMachine
        or CustomDutyKind.StandPost
        or CustomDutyKind.HaulStorage
        or CustomDutyKind.ModOffer
        or CustomDutyKind.HaulAllStorage
        or CustomDutyKind.FillWorkstations
        or CustomDutyKind.TownResearch
        or CustomDutyKind.TownFarming
        or CustomDutyKind.StewardDuties
        or CustomDutyKind.Incinerate
        or CustomDutyKind.Rest
        or CustomDutyKind.Bodyguard
        or CustomDutyKind.Spar
        or CustomDutyKind.CombatInstructor
        or CustomDutyKind.GuardTrainee;

    void ClearCityPropertyRuntime()
    {
        _cityRuntimeKey = default;
        _cityRuntime = new CityPropertyRuntime();
        _cityHostRegistered.Clear();
        _lastSeenCityBuildings.Clear();
    }

    void ClearCityPropertyState()
    {
        _cityProperties.Clear();
        _cityPropertyRev++;
        ClearCityPropertyRuntime();
    }

    /// <summary>
    /// Whether <paramref name="faction"/> currently owns any static house, repaired ruin, or admin-placed <c>TownBuilt</c> house in
    /// <paramref name="townSite"/>.
    /// </summary>
    bool OwnsAnyBuildingInSite(World world, TownSite townSite, int faction)
    {
        if (world.Fixtures.OwnsPropertyIn(townSite.Index, faction)) return true;
        foreach (var site in world.Buildings.All)
        {
            if (site.Destroyed || site.Owner != faction) continue;
            if (string.IsNullOrEmpty(site.Parent) && EngineHooks.IsTownBuiltSite(site)
                && EngineHooks.TownSiteIndexOf(site) == townSite.Index)
                return true;
        }
        foreach (var b in townSite.Buildings)
            if (world.Buildings.Find(b.Key) is { Destroyed: false } rb && rb.Owner == faction)
                return true;
        return false;
    }

    /// <summary>
    /// Whether any human faction currently owns level building <paramref name="buildingKey"/> (preventing Free Clans multiplayer peers from treating
    /// another clan's purchased house as a public host-city work machine).
    /// </summary>
    bool IsBuildingOwnedByAnyHuman(World world, string buildingKey)
    {
        int count = _data.Factions.Count;
        for (int f = 0; f < count; f++)
            if (IsHumanFaction(world, f) && world.Fixtures.OwnsBuilding(buildingKey, f)) return true;
        foreach (var entry in _cityProperties.Values)
            if (entry.OwnerFaction >= count && IsHumanFaction(world, entry.OwnerFaction) && world.Fixtures.OwnsBuilding(buildingKey, entry.OwnerFaction))
                return true;
        return false;
    }

    /// <summary>
    /// Whether a level town building <paramref name="b"/> qualifies as a standing outdoor public operable town machine for a City Property.
    /// </summary>
    bool IsPublicCityWorkBuilding(World world, Meitou.Data.World.TownBuilding b)
    {
        if (_production is null) return false;
        if (IsBuildingOwnedByAnyHuman(world, b.Key)) return false;
        if (world.Fixtures.IsDestroyed(b)) return false;
        if (!string.IsNullOrEmpty(b.InsideOf)) return false;
        if (!world.Fixtures.IsPublic(b.Key)) return false;
        if (_production.Data(b.BuildingId) is not { } mdata) return false;
        if (!IsOperableMachine(mdata)) return false;
        if (mdata.Function == ObjectRanges.TurretFunction || mdata.Function == ShopCounterFunction || mdata.IsStorage) return false;
        return mdata.Farm is not null || mdata.IsProducer || mdata.IsCrafting;
    }

    /// <summary>
    /// Deterministic serial step (called from <see cref="SlowWorldSteps"/> alongside <see cref="EnsureTownNaturalResourceMachines"/>):
    /// materializes <c>townwork:</c> machines for standing outdoor public operable buildings in registered active City Properties so
    /// <see cref="EnsureCityPropertyRuntime"/> remains strictly read-only and never mutates world state from UI or command-gate threads.
    /// </summary>
    void EnsureCityPropertyPublicMachines(World world)
    {
        if (_cityProperties.Count == 0 || _production is null) return;

        bool anyCreated = false;
        var sitesById = new Dictionary<string, TownSite>(StringComparer.Ordinal);
        foreach (var site in _data.Sites)
        {
            string sid = SiteStableId(site);
            if (!string.IsNullOrEmpty(sid)) sitesById.TryAdd(sid, site);
        }

        foreach (var entry in _cityProperties.Values)
        {
            if (!entry.Active || !IsHumanFaction(world, entry.OwnerFaction)) continue;
            if (!sitesById.TryGetValue(entry.SiteId, out var townSite)) continue;
            bool registered = world.Fixtures.IsRegistered(townSite.Index);
            if (!_cityHostRegistered.TryGetValue(entry.Key, out bool prevReg) || prevReg != registered)
            {
                _cityHostRegistered[entry.Key] = registered;
                anyCreated = true;
            }
            if (!registered) continue;
            if (!TownOf(entry.Key).PublicTownJobs) continue;
            if (!OwnsAnyBuildingInSite(world, townSite, entry.OwnerFaction)) continue;

            int hostFaction = _data.FactionOfSite(townSite.Index);
            bool hostHostile = hostFaction >= 0 && hostFaction != entry.OwnerFaction
                && (IsLiveEnemy(hostFaction, entry.OwnerFaction)
                    || (_aggro is not null && (_aggro.Relations.IsHostile(hostFaction, entry.OwnerFaction)
                        || _aggro.Relations.AtWar(hostFaction, entry.OwnerFaction))));
            if (hostHostile) continue;

            foreach (var b in townSite.Buildings)
            {
                if (!IsPublicCityWorkBuilding(world, b)) continue;
                string workId = Meitou.Simulation.Production.ProductionSystem.TownWorkId(b);
                if (world.Machines.Find(workId) is null && _production.TownWork(world, b, hostFaction) is not null)
                    anyCreated = true;
            }
        }

        if (anyCreated)
        {
            _cityPropertyRev++;
            InvalidateWorldIndex();
            _dirty = true;
        }
    }

    /// <summary>
    /// Whether <paramref name="townKey"/> is a registered City Property whose host NPC settlement is currently unregistered (not yet streamed in
    /// or mid-load). Always returns <c>false</c> for normal player outposts.
    /// </summary>
    bool IsCityPropertyHostUnregistered(World world, string townKey)
    {
        if (!_cityProperties.TryGetValue(townKey, out var entry)) return false;
        foreach (var site in _data.Sites)
        {
            if (string.Equals(SiteStableId(site), entry.SiteId, StringComparison.Ordinal))
                return !world.Fixtures.IsRegistered(site.Index);
        }
        return false;
    }

    /// <summary>
    /// Rebuilds the per-tick/revision read-only runtime index of active City Properties, their owned buildings, indoor furniture bindings, and
    /// already-materialized public town machines. Zero-cost early return when no City Properties exist in this save; never mutates world state.
    /// </summary>
    CityPropertyRuntime EnsureCityPropertyRuntime(World world)
    {
        if (world.Characters.Phase == TablePhase.Parallel)
            return _cityRuntime;

        bool hasTwins = AnyTwinPlayerTown(world);
        if (_cityProperties.Count == 0 && !hasTwins)
        {
            if (_cityRuntime.ActiveList.Count > 0 || _cityRuntime.ShellsByKey.Count > 0 || _cityRuntime.SiteToTown.Count > 0)
                ClearCityPropertyRuntime();
            return _cityRuntime;
        }

        var fx = world.Fixtures;
        var key = (world, CityBucket(world), BuildingStampOf(world), s_machineRevision(world.Machines), _cityPropertyRev,
            s_fixtureOwnersRev?.Invoke(fx) ?? 0, s_fixtureAccessRev?.Invoke(fx) ?? 0, s_fixtureIdsRev?.Invoke(fx) ?? 0,
            s_fixtureCustomNamesRev?.Invoke(fx) ?? 0, fx.RuinsRevision, fx.Count);
        if (_cityRuntimeKey == key && _cityRuntime.Matches(fx)) return _cityRuntime;

        var rt = new CityPropertyRuntime();
        var usedNumbers = new HashSet<int>();

        // Index level sites by stable id once per rebuild.
        var sitesById = new Dictionary<string, TownSite>(StringComparer.Ordinal);
        foreach (var site in _data.Sites)
        {
            string sid = SiteStableId(site);
            if (!string.IsNullOrEmpty(sid)) sitesById.TryAdd(sid, site);
        }

        // Index standing ruin/level buildings and repaired sites for positive twinned PlayerTowns (e.g. claimed ruins).
        List<PlayerTown>? twinTowns = null;
        if (hasTwins)
        {
            foreach (var pt in world.Buildings.Towns)
            {
                if (pt.Number <= 0 || !pt.Twin || !IsHumanFaction(world, pt.Owner)) continue;
                TownSite? townSite = null;
                if (!string.IsNullOrEmpty(pt.SaveInstance) && sitesById.TryGetValue(pt.SaveInstance, out var byInst))
                    townSite = byInst;
                else
                {
                    foreach (var s in _data.Sites)
                    {
                        if (_data.FactionOfSite(s.Index) != pt.Owner) continue;
                        if (Vector2.DistanceSquared(new(s.Position.X, s.Position.Z), new(pt.Position.X, pt.Position.Z)) <= 16f)
                        {
                            townSite = s;
                            break;
                        }
                    }
                }
                if (townSite is null) continue;
                bool siteOwnedByTwin = _data.FactionOfSite(townSite.Index) == pt.Owner
                    || world.Fixtures.OwnsPropertyIn(townSite.Index, pt.Owner);
                bool hostRegistered = world.Fixtures.IsRegistered(townSite.Index);
                rt.Watch(fx, townSite, hostRegistered);
                if (hostRegistered && !siteOwnedByTwin) continue;

                (twinTowns ??= []).Add(pt);
                foreach (var b in townSite.Buildings)
                {
                    if (world.Fixtures.IsDestroyed(b)) continue;
                    bool bOwned = _data.FactionOfSite(townSite.Index) == pt.Owner
                        || world.Fixtures.OwnsBuilding(b.Key, pt.Owner)
                        || (world.Buildings.Find(b.Key) is { } rb && rb.Owner == pt.Owner);
                    if (!bOwned) continue;

                    rt.SiteToTown[b.Key] = pt.Number;
                    rt.OwnedHosts.Add((b.Key, b.InstanceId, b.Position, pt.Owner, pt.Number));

                    if (world.Buildings.Find(b.Key) is null)
                    {
                        bool pub = world.Fixtures.PublicOf(b.Key) ?? pt.Public;
                        var shell = new BuildSite
                        {
                            Id = b.Key,
                            Record = b.BuildingId,
                            Name = b.Name,
                            Position = b.Position,
                            Owner = pt.Owner,
                            Town = pt.Number,
                            Complete = true,
                            Destroyed = false,
                            Public = pub,
                            Materials = [],
                            CustomName = EngineHooks.FixtureCustomName(world.Fixtures, b.Key),
                            LevelTown = townSite.Town,
                        };
                        rt.ShellsByKey[b.Key] = shell;
                    }
                }
            }
        }

        Dictionary<string, int>? activeCountBySite = null;
        if (_cityProperties.Count > 1)
        {
            activeCountBySite = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var e in _cityProperties.Values)
            {
                if (!e.Active || !IsHumanFaction(world, e.OwnerFaction)) continue;
                activeCountBySite[e.SiteId] = activeCountBySite.GetValueOrDefault(e.SiteId) + 1;
            }
        }

        foreach (var entry in _cityProperties.Values)
        {
            if (!entry.Active || !IsHumanFaction(world, entry.OwnerFaction)) continue;
            if (!sitesById.TryGetValue(entry.SiteId, out var townSite)) continue;
            // While the host city's zone has not streamed into FixtureRegistry yet (e.g. on save load or while off-screen),
            // OwnsPropertyIn returns false even though the player still owns buildings there. Keep the City Property proxy
            // active until the host city is registered, so save reloads never turn back incoming applicants or hide the property.
            bool hostRegistered = world.Fixtures.IsRegistered(townSite.Index);
            rt.Watch(fx, townSite, hostRegistered);
            if (hostRegistered && !OwnsAnyBuildingInSite(world, townSite, entry.OwnerFaction))
            {
                _lastSeenCityBuildings.Remove(entry.Key);
                continue;
            }

            int num = ComputeCityPropertyNumber(townSite.Index, entry.OwnerFaction, usedNumbers);
            usedNumbers.Add(num);

            bool multiClanSite = activeCountBySite is not null && activeCountBySite.GetValueOrDefault(entry.SiteId) > 1;
            var knownUnregistered = !hostRegistered
                ? CollectKnownUnregisteredCityBuildings(world, entry, townSite, multiClanSite)
                : null;
            bool OwnsCityBuilding(Meitou.Data.World.TownBuilding b) =>
                hostRegistered
                    ? (world.Fixtures.OwnsBuilding(b.Key, entry.OwnerFaction)
                        || (world.Buildings.Find(b.Key) is { Destroyed: false } rb && rb.Owner == entry.OwnerFaction))
                    : (knownUnregistered is not null && knownUnregistered.Contains(b.Key));

            List<BuildSite>? ownedTownBuilt = null;
            foreach (var tb in world.Buildings.All)
            {
                if (tb.Destroyed || tb.Owner != entry.OwnerFaction || !string.IsNullOrEmpty(tb.Parent)) continue;
                if (EngineHooks.IsTownBuiltSite(tb) && EngineHooks.TownSiteIndexOf(tb) == townSite.Index)
                    (ownedTownBuilt ??= []).Add(tb);
            }

            float maxOwnedDist = 0f;
            foreach (var b in townSite.Buildings)
            {
                if (!OwnsCityBuilding(b)) continue;
                float dx = b.Position.X - townSite.Position.X;
                float dz = b.Position.Z - townSite.Position.Z;
                float d = MathF.Sqrt(dx * dx + dz * dz);
                if (d > maxOwnedDist) maxOwnedDist = d;
            }
            if (ownedTownBuilt is not null)
            {
                for (int i = 0; i < ownedTownBuilt.Count; i++)
                {
                    var tb = ownedTownBuilt[i];
                    float dx = tb.Position.X - townSite.Position.X;
                    float dz = tb.Position.Z - townSite.Position.Z;
                    float d = MathF.Sqrt(dx * dx + dz * dz);
                    if (d > maxOwnedDist) maxOwnedDist = d;
                }
            }

            // Index already-materialized standing outdoor public operable town machines in non-hostile host cities (strictly read-only).
            List<BuildSite>? publicMachines = null;
            bool allowPublic = TownOf(entry.Key).PublicTownJobs;
            int hostFaction = _data.FactionOfSite(townSite.Index);
            bool hostHostile = hostFaction >= 0 && hostFaction != entry.OwnerFaction
                && (IsLiveEnemy(hostFaction, entry.OwnerFaction)
                    || (_aggro is not null && (_aggro.Relations.IsHostile(hostFaction, entry.OwnerFaction)
                        || _aggro.Relations.AtWar(hostFaction, entry.OwnerFaction))));
            if (allowPublic && !hostHostile && _production is not null && world.Fixtures.IsRegistered(townSite.Index))
            {
                foreach (var b in townSite.Buildings)
                {
                    if (!IsPublicCityWorkBuilding(world, b)) continue;
                    string workId = Meitou.Simulation.Production.ProductionSystem.TownWorkId(b);
                    if (world.Machines.Find(workId) is null) continue;

                    float pdx = b.Position.X - townSite.Position.X;
                    float pdz = b.Position.Z - townSite.Position.Z;
                    float pd = MathF.Sqrt(pdx * pdx + pdz * pdz);
                    if (pd > maxOwnedDist) maxOwnedDist = pd;

                    var pubShell = new BuildSite
                    {
                        Id = workId,
                        Record = b.BuildingId,
                        Name = _data.Db.Find(b.BuildingId)?.Name ?? b.Name,
                        Position = b.Position,
                        Owner = hostFaction,
                        Complete = true,
                        Destroyed = false,
                        Public = true,
                        Materials = [],
                        LevelTown = townSite.Town,
                    };
                    (publicMachines ??= []).Add(pubShell);
                    rt.ShellsByKey[workId] = pubShell;
                }
                if (publicMachines is { Count: > 1 })
                    publicMachines.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
            }

            var proxy = new PlayerTown
            {
                Number = num,
                Name = townSite.Town.ShownName(),
                Position = townSite.Position,
                Override = MathF.Max(MathF.Max(townSite.Town.Radius, 400f), maxOwnedDist + 160f),
                Owner = entry.OwnerFaction,
                Public = townSite.Town.IsPublic,
            };
            proxy.ModTags[ModId] = OnPrefix + entry.Key;

            rt.ByNumber[num] = proxy;
            rt.SiteIndexByNumber[num] = townSite.Index;
            rt.ByKey[entry.Key] = proxy;
            if (publicMachines is { Count: > 0 }) rt.PublicMachinesByTown[num] = publicMachines;
            rt.ActiveList.Add((proxy, entry));

            HashSet<string>? seenNow = hostRegistered ? new HashSet<string>(StringComparer.Ordinal) : null;
            foreach (var b in townSite.Buildings)
            {
                if (!OwnsCityBuilding(b)) continue;
                seenNow?.Add(b.Key);
                rt.SiteToTown[b.Key] = num;
                rt.OwnedHosts.Add((b.Key, b.InstanceId, b.Position, entry.OwnerFaction, num));

                if (world.Buildings.Find(b.Key) is null)
                {
                    bool pub = world.Fixtures.PublicOf(b.Key) ?? false;
                    var shell = new BuildSite
                    {
                        Id = b.Key,
                        Record = b.BuildingId,
                        Name = b.Name,
                        Position = b.Position,
                        Owner = entry.OwnerFaction,
                        Complete = true,
                        Destroyed = false,
                        Public = pub,
                        Materials = [],
                        CustomName = EngineHooks.FixtureCustomName(world.Fixtures, b.Key),
                        LevelTown = townSite.Town,
                    };
                    rt.ShellsByKey[b.Key] = shell;
                }
            }
            if (ownedTownBuilt is not null)
            {
                for (int i = 0; i < ownedTownBuilt.Count; i++)
                {
                    var tb = ownedTownBuilt[i];
                    seenNow?.Add(tb.Id);
                    rt.SiteToTown[tb.Id] = num;
                    rt.OwnedHosts.Add((tb.Id, "", tb.Position, entry.OwnerFaction, num));
                }
            }
            if (seenNow is not null) _lastSeenCityBuildings[entry.Key] = seenNow;
        }

        // Bind player-owned indoor furniture placed inside bought city buildings or twinned ruin shells
        // (handling both canonical b.Key and bare b.InstanceId parents), plus repaired ruin BuildSites with Town == 0.
        if (rt.OwnedHosts.Count > 0 || twinTowns is { Count: > 0 })
        {
            foreach (var site in world.Buildings.All)
            {
                if (site.Town > 0 || !IsHumanFaction(world, site.Owner)) continue;
                if (!string.IsNullOrEmpty(site.Parent))
                {
                    if (rt.OwnedHosts.Count > 0 && TryMatchCityHost(rt.OwnedHosts, site, out int hostTown, out string hostKey))
                    {
                        rt.SiteToTown[site.Id] = hostTown;
                        rt.FurnitureCanonicalHost[site.Id] = hostKey;
                    }
                }
                else if (twinTowns is { Count: > 0 } && !rt.SiteToTown.ContainsKey(site.Id) && !IsFoliageResourceRecord(site.Record))
                {
                    for (int ti = 0; ti < twinTowns.Count; ti++)
                    {
                        var pt = twinTowns[ti];
                        if (site.Owner != pt.Owner) continue;
                        float dx = site.Position.X - pt.Position.X;
                        float dz = site.Position.Z - pt.Position.Z;
                        float r = pt.Radius;
                        if (r > 0f && dx * dx + dz * dz <= r * r)
                        {
                            rt.SiteToTown[site.Id] = pt.Number;
                            break;
                        }
                    }
                }
            }
        }

        _cityRuntime = rt;
        _cityRuntimeKey = key;
        return rt;
    }

    static bool TryMatchCityHost(
        List<(string HostKey, string InstanceId, Vector3 Pos, int OwnerFaction, int TownNumber)> hosts,
        BuildSite furniture,
        out int townNumber,
        out string canonicalHostKey)
    {
        string parent = furniture.Parent!;
        const float maxDistSq = 250f * 250f;
        for (int i = 0; i < hosts.Count; i++)
        {
            var h = hosts[i];
            if (h.OwnerFaction != furniture.Owner) continue;
            if (string.Equals(parent, h.HostKey, StringComparison.Ordinal))
            {
                townNumber = h.TownNumber;
                canonicalHostKey = h.HostKey;
                return true;
            }
            if (!string.IsNullOrEmpty(h.InstanceId) && string.Equals(parent, h.InstanceId, StringComparison.Ordinal))
            {
                float dx = furniture.Position.X - h.Pos.X;
                float dz = furniture.Position.Z - h.Pos.Z;
                if (dx * dx + dz * dz <= maxDistSq)
                {
                    townNumber = h.TownNumber;
                    canonicalHostKey = h.HostKey;
                    return true;
                }
            }
        }
        townNumber = 0;
        canonicalHostKey = "";
        return false;
    }

    /// <summary>
    /// While a City Property's host <paramref name="townSite"/> is not yet registered in <c>world.Fixtures</c> (on save load or when off-screen),
    /// identifies every building in <paramref name="townSite"/> owned by <paramref name="entry"/>'s faction from per-clan session cache, saved
    /// Fiefdom references, home squads, rebuild sites, and player-owned indoor furniture so shells, rules, storage marks, and indoor job posts
    /// stay intact until the host city streams in. Never leaks another clan's buildings in Free Clans multi-clan cities and never resurrects a
    /// building whose live <see cref="BuildSite"/> now belongs to another faction.
    /// </summary>
    HashSet<string> CollectKnownUnregisteredCityBuildings(World world, CityPropertyEntry entry, TownSite townSite, bool multiClanSite)
    {
        var known = new HashSet<string>(StringComparer.Ordinal);
        var refs = new HashSet<string>(StringComparer.Ordinal);
        if (_lastSeenCityBuildings.TryGetValue(entry.Key, out var cached))
            foreach (string ck in cached) refs.Add(ck);
        foreach (var res in _residents.Values)
            if (res.Town == entry.Key && !string.IsNullOrEmpty(res.Home)) refs.Add(res.Home);
        foreach (var def in _customJobs.Values)
            if (def.Town == entry.Key && !string.IsNullOrEmpty(def.SparRingSite)) refs.Add(def.SparRingSite);
        foreach (var lent in _lent.Values)
            if (lent.TownKey == entry.Key && !string.IsNullOrEmpty(lent.HomeSite)) refs.Add(lent.HomeSite);
        foreach (var stay in _cityInnStays.Values)
            if (stay.TownKey == entry.Key && !string.IsNullOrEmpty(stay.BuildingId)) refs.Add(stay.BuildingId);
        foreach (var sq in world.Squads.All)
        {
            if (sq.Dead || sq.Faction != entry.OwnerFaction || !sq.ModTags.TryGetValue(ModId, out string? tag)) continue;
            if (ParseHomeSite(tag) is { Length: > 0 } hs) refs.Add(hs);
        }
        // Global _rules keys have no per-faction column: safe to include as a fallback when this clan is the sole City Property in the city,
        // and skipped when multiple clans share the same unregistered NPC city so one clan never claims another clan's house.
        if (!multiClanSite)
            foreach (string rk in _rules.Keys) refs.Add(rk);

        Dictionary<string, List<Vector3>>? ownedParents = null;
        foreach (var site in world.Buildings.All)
        {
            if (site.Town > 0 || site.Owner != entry.OwnerFaction || string.IsNullOrEmpty(site.Parent)) continue;
            ownedParents ??= new Dictionary<string, List<Vector3>>(StringComparer.Ordinal);
            if (!ownedParents.TryGetValue(site.Parent, out var positions))
                ownedParents[site.Parent] = positions = [];
            positions.Add(site.Position);
        }

        const float maxDistSq = 250f * 250f;
        foreach (var b in townSite.Buildings)
        {
            var realSite = world.Buildings.Find(b.Key);
            if (realSite is not null)
            {
                // A live BuildSite (e.g., repaired ruin or sold ruin) is authoritative: never resurrect it if sold to another faction or destroyed.
                if (!realSite.Destroyed && realSite.Owner == entry.OwnerFaction)
                    known.Add(b.Key);
                continue;
            }
            if (refs.Contains(b.Key))
            {
                known.Add(b.Key);
                continue;
            }
            if (ownedParents is null) continue;
            if (ownedParents.ContainsKey(b.Key))
            {
                known.Add(b.Key);
                continue;
            }
            if (!string.IsNullOrEmpty(b.InstanceId) && ownedParents.TryGetValue(b.InstanceId, out var instPositions))
            {
                for (int i = 0; i < instPositions.Count; i++)
                {
                    var pos = instPositions[i];
                    float dx = pos.X - b.Position.X;
                    float dz = pos.Z - b.Position.Z;
                    if (dx * dx + dz * dz <= maxDistSq)
                    {
                        known.Add(b.Key);
                        break;
                    }
                }
            }
        }
        return known;
    }

    /// <summary>
    /// Whether <paramref name="buildingId"/> belongs to a bought City Property building (active or inactive) or to an unregistered host NPC
    /// settlement of any registered City Property, so <see cref="Forget"/> preserves its saved building rules across reloads and off-screen travel.
    /// Never preserves rules on a live <see cref="BuildSite"/> whose ownership transferred to a non-human faction (e.g., a sold repaired ruin).
    /// </summary>
    bool IsPreservedCityBuildingKey(World world, string buildingId)
    {
        if (_cityProperties.Count == 0 || string.IsNullOrEmpty(buildingId)) return false;
        if (world.Buildings.Find(buildingId) is { } rb)
            return !rb.Destroyed && IsHumanFaction(world, rb.Owner);
        foreach (var entry in _cityProperties.Values)
            if (world.Fixtures.OwnsBuilding(buildingId, entry.OwnerFaction)) return true;
        foreach (var entry in _cityProperties.Values)
        {
            foreach (var site in _data.Sites)
            {
                if (!string.Equals(SiteStableId(site), entry.SiteId, StringComparison.Ordinal)) continue;
                if (!world.Fixtures.IsRegistered(site.Index))
                {
                    foreach (var b in site.Buildings)
                        if (string.Equals(b.Key, buildingId, StringComparison.Ordinal))
                            return true;
                }
                break;
            }
        }
        return false;
    }

    /// <summary>
    /// Whether <paramref name="site"/> is indoor furniture whose <c>_neverSellBoxes</c> mark must be preserved by <see cref="Forget"/>:
    /// inside an unregistered twinned ruin, inside an unregistered City Property host settlement, or inside a <see cref="BuildingRule.TownStock"/>
    /// building of a temporarily turned-off City Property whose canonical parent mapping is currently inactive.
    /// </summary>
    bool IsPreservedNeverSellBox(World world, BuildSite site, bool holdUnregisteredTwin)
    {
        if (holdUnregisteredTwin) return true;
        if (_cityProperties.Count == 0 || site.Town > 0 || string.IsNullOrEmpty(site.Parent)) return false;
        const float maxDistSq = 250f * 250f;
        foreach (var entry in _cityProperties.Values)
        {
            if (entry.OwnerFaction != site.Owner) continue;
            foreach (var townSite in _data.Sites)
            {
                if (!string.Equals(SiteStableId(townSite), entry.SiteId, StringComparison.Ordinal)) continue;
                bool unregistered = !world.Fixtures.IsRegistered(townSite.Index);
                if (!unregistered && entry.Active) break;

                if (world.Buildings.Find(site.Parent) is { Destroyed: false } parentSite
                    && parentSite.Owner == site.Owner
                    && EngineHooks.IsTownBuiltSite(parentSite)
                    && EngineHooks.TownSiteIndexOf(parentSite) == townSite.Index
                    && (unregistered || (_rules.GetValueOrDefault(parentSite.Id) & BuildingRule.TownStock) != 0))
                    return true;

                foreach (var b in townSite.Buildings)
                {
                    bool matched = string.Equals(site.Parent, b.Key, StringComparison.Ordinal);
                    if (!matched && !string.IsNullOrEmpty(b.InstanceId) && string.Equals(site.Parent, b.InstanceId, StringComparison.Ordinal))
                    {
                        float dx = site.Position.X - b.Position.X;
                        float dz = site.Position.Z - b.Position.Z;
                        matched = dx * dx + dz * dz <= maxDistSq;
                    }
                    if (!matched) continue;
                    if (unregistered) return true;
                    if (!entry.Active && (_rules.GetValueOrDefault(b.Key) & BuildingRule.TownStock) != 0) return true;
                }
                break;
            }
        }
        return false;
    }

    /// <summary>
    /// Resolves any managed town number: positive player outpost via <c>world.Buildings.FindTown</c>, or negative active City Property proxy.
    /// </summary>
    PlayerTown? FindTownByNumber(World world, int number)
    {
        if (number > 0) return world.Buildings.FindTown(number);
        if (number < 0 && number != TownStores.NoTown && _cityProperties.Count > 0)
            return EnsureCityPropertyRuntime(world).ByNumber.GetValueOrDefault(number);
        return null;
    }

    /// <summary>
    /// Resolves a building <see cref="BuildSite"/> from <c>world.Buildings</c>, falling back to a synthesized shell for an intact bought city house.
    /// </summary>
    BuildSite? FindSiteOrShell(World world, string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        if (world.Buildings.Find(id) is { } real) return real;
        if ((_cityProperties.Count > 0 || AnyTwinPlayerTown(world)) && EnsureCityPropertyRuntime(world).ShellsByKey.TryGetValue(id, out var shell))
            return shell;
        return null;
    }

    /// <summary>
    /// Resolves the canonical parent building key for <paramref name="site"/> (turning a bare level instance id on indoor city or twin-ruin
    /// furniture into its zone-qualified <c>b.Key</c>).
    /// </summary>
    string? ResolveCanonicalParentKey(World world, BuildSite site)
    {
        if (string.IsNullOrEmpty(site.Parent)) return null;
        var rt = (_cityProperties.Count > 0 || AnyTwinPlayerTown(world)) ? EnsureCityPropertyRuntime(world) : _cityRuntime;
        if (rt.FurnitureCanonicalHost.TryGetValue(site.Id, out string? canon)) return canon;
        return site.Parent;
    }

    /// <summary>
    /// Resolves the parent building (<see cref="BuildSite"/> or bought city shell) of <paramref name="site"/>.
    /// </summary>
    BuildSite? FindParentSiteOrShell(World world, BuildSite site)
    {
        string? parentKey = ResolveCanonicalParentKey(world, site);
        return string.IsNullOrEmpty(parentKey) ? null : FindSiteOrShell(world, parentKey);
    }

    /// <summary>
    /// The level <see cref="TownSite.Index"/> for a City Property town number, or <c>-1</c> for player outposts.
    /// </summary>
    int CitySiteIndexOf(World world, int townNumber) =>
        townNumber < 0 && _cityProperties.Count > 0
            ? EnsureCityPropertyRuntime(world).SiteIndexByNumber.GetValueOrDefault(townNumber, -1)
            : -1;

    /// <summary>
    /// Multiplayer authorization gate for <see cref="SetCityProperty"/>: requires faction Owner/Leader standing and ownership of at least one
    /// building in that city (when enabling) or ownership of the active City Property (when disabling).
    /// </summary>
    bool CanToggleCityProperty(World world, SetCityProperty cmd, MpBridge.SeatInfo seat)
    {
        if (!seat.FactionExists || !seat.Leads) return false;
        if (cmd.On)
        {
            int siteIndex = -cmd.TownNumber - 1;
            if (cmd.TownNumber >= 0 || siteIndex < 0 || siteIndex >= _data.Sites.Count) return false;
            if (IsHumanOwnedOrTwinnedSite(world, siteIndex)) return false;
            return OwnsAnyBuildingInSite(world, _data.Sites[siteIndex], seat.FactionIndex);
        }
        return FindTownByNumber(world, cmd.TownNumber) is { } town && IsCityProperty(town) && town.Owner == seat.FactionIndex;
    }

    void ApplySetCityProperty(World world, SetCityProperty cmd)
    {
        int ownerFaction = MpBridge.CommandSeat(cmd) > 0 ? SeatOf(world, cmd).FactionIndex : world.Player.Faction;
        if (!IsHumanFaction(world, ownerFaction)) return;

        if (cmd.On)
        {
            int siteIndex = -cmd.TownNumber - 1;
            if (cmd.TownNumber >= 0 || siteIndex < 0 || siteIndex >= _data.Sites.Count) return;
            if (IsHumanOwnedOrTwinnedSite(world, siteIndex)) return;
            if (!OwnsAnyBuildingInSite(world, _data.Sites[siteIndex], ownerFaction)) return;

            var townSite = _data.Sites[siteIndex];
            string sid = SiteStableId(townSite);
            CityPropertyEntry? existing = null;
            foreach (var e in _cityProperties.Values)
            {
                if (e.OwnerFaction == ownerFaction && string.Equals(e.SiteId, sid, StringComparison.Ordinal))
                {
                    existing = e;
                    break;
                }
            }

            bool isNew = false;
            if (existing is not null)
            {
                if (existing.Active) return;
                existing.Active = true;
            }
            else
            {
                isNew = true;
                string key = $"city:{++_serial}";
                existing = new CityPropertyEntry
                {
                    Key = key,
                    SiteId = sid,
                    OwnerFaction = ownerFaction,
                    Active = true,
                };
                _cityProperties[key] = existing;
            }

            _cityPropertyRev++;
            InvalidateWorldIndex();
            var state = TownOf(existing.Key);
            state.OwnerFaction = ownerFaction;
            state.Open = false;
            if (isNew) state.Cap = 12;
            state.Tell(world.GameHours, $"{ActorPrefix(world, cmd)}managed city property opened in {townSite.Town.ShownName()}");
            Log($"{townSite.Town.ShownName()}: city property {existing.Key} turned on (faction {ownerFaction})");
            _dirty = true;
            return;
        }

        // Turn off an active City Property cleanly (preserving saved rules, marks, and settings if re-enabled later).
        var activeTown = FindTownByNumber(world, cmd.TownNumber);
        if (activeTown is null || !IsCityProperty(activeTown) || activeTown.Owner != ownerFaction) return;
        string? keyOff = KeyOf(activeTown);
        if (keyOff is null || !_cityProperties.TryGetValue(keyOff, out var entryOff) || !entryOff.Active) return;

        var stateOff = TownOf(keyOff);
        foreach (var g in _groups.Values.Where(g => g.Town == keyOff).ToList())
            Release(world, g, stateOff, "turned back: city property turned off");
        CancelCityPropertyShopper(world, keyOff);
        CancelNpcMealWalksForTown(world, keyOff);
        WakeCityInnGuestsIn(world, townKey: keyOff);
        ReturnLentForTown(world, keyOff, "city property turned off");
        var table = world.Characters;
        foreach (var (rid, res) in _residents)
        {
            if (res.Town != keyOff) continue;
            var c = world.LastingIds.Find(new LastingId(rid));
            if (!c.IsNone && table.TryResolveNext(c, out int slot) && table.Cold(slot) is { } cold
                && (cold.Orders & Meitou.Simulation.Player.CharacterOrders.Passive) != 0)
            {
                cold.Orders &= ~Meitou.Simulation.Player.CharacterOrders.Passive;
                Meitou.Simulation.Ai.DecisionSystem.Request(cold);
            }
        }
        foreach (var id in _residents.Where(p => p.Value.Town == keyOff).Select(p => p.Key).ToList())
            ClearOtherRoles(world, id);
        entryOff.Active = false;
        _cityPropertyRev++;
        InvalidateWorldIndex();
        Log($"{activeTown.Name}: city property {keyOff} turned off");
        _dirty = true;
    }

    void ApplySetPublicTownJobs(World world, SetPublicTownJobs cmd)
    {
        if (FindTownByNumber(world, cmd.Town) is not { } town || !IsCityProperty(town) || !IsFiefdom(world, town) || KeyOf(town) is not { } key)
            return;
        var state = TownOf(key);
        if (state.PublicTownJobs == cmd.On) return;
        state.PublicTownJobs = cmd.On;
        if (!cmd.On)
        {
            foreach (var (id, h) in _holders.Where(p => p.Value.Town == key && Meitou.Simulation.Production.ProductionSystem.IsTownWork(p.Value.Site)).ToList())
                LosePost(world, id, h, _residents.GetValueOrDefault(id), town);
        }
        _cityPropertyRev++;
        InvalidateWorldIndex();
        if (!cmd.On)
        {
            TrimFarmersToPlaces(world, town, key, []);
            PruneCustomJobs(world);
        }
        state.Tell(world.GameHours, $"{ActorPrefix(world, cmd)}public town jobs {(cmd.On ? "enabled" : "disabled")}");
        Log($"{town.Name}: public town jobs {(cmd.On ? "enabled" : "disabled")}");
        _dirty = true;
    }

    void WriteCityProperties(BinaryWriter w)
    {
        w.Write(_cityProperties.Count);
        foreach (var entry in _cityProperties.Values)
        {
            w.Write(entry.Key);
            w.Write(entry.SiteId);
            w.Write(entry.OwnerFaction);
            w.Write(entry.Active);
        }
    }

    void ReadCityProperties(BinaryReader r)
    {
        _cityProperties.Clear();
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            string key = r.ReadString();
            string siteId = r.ReadString();
            int owner = r.ReadInt32();
            bool active = r.ReadBoolean();
            _cityProperties[key] = new CityPropertyEntry
            {
                Key = key,
                SiteId = siteId,
                OwnerFaction = owner,
                Active = active,
            };
        }
        _cityPropertyRev++;
        ClearCityPropertyRuntime();
    }

    void HashCityProperties(ref StateHasher h)
    {
        h.Add(_cityProperties.Count + 4400);
        foreach (var entry in _cityProperties.Values)
        {
            h.Add(Rng.StableHash(entry.Key));
            h.Add(Rng.StableHash(entry.SiteId));
            h.Add(entry.OwnerFaction);
            h.Add(entry.Active ? 1 : 0);
        }
    }
}
