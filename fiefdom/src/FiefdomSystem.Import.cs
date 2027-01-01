using System.IO;
using System.Text;
using Meitou.Simulation;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Player;

namespace Fiefdom;

public sealed partial class FiefdomSystem
{
    const uint ModSaveMagic = 0x444D544Du; // "MTMD"
    const int ModSaveFormatVersion = 1;

    /// <summary>
    /// Reads Fiefdom's saved binary entry directly from <c>&lt;saveFolder&gt;/meitou-mods/fiefdom.dat</c> during a save import,
    /// because MeitouClient's <c>SaveImport</c> does not copy <c>SaveGame.ModData</c>.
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
                Log($"save import sidecar '{path}' has no '{ModId}' system entry; starting fresh");
                return false;
            }
            using var ms = new MemoryStream(payload, writable: false);
            Read(ms);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or EndOfStreamException or FormatException or ArgumentOutOfRangeException)
        {
            ResetPersistedStateForImportError();
            Log($"save import could not read '{path}' ({e.GetType().Name}: {e.Message}); starting fresh");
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

    void ResetPersistedStateForImportError()
    {
        // Feed a future format header so Read() clears every persisted dictionary/field cleanly and exits without throwing EndOfStreamException.
        using var reset = new MemoryStream(BitConverter.GetBytes(int.MaxValue), writable: false);
        Read(reset);
        _loadedFromRead = false;
    }

    /// <summary>
    /// Reconciles Fiefdom state loaded from an imported save against what <c>SaveImport</c> preserved in <paramref name="world"/>:
    /// clears non-player platoons, prisoners, slaves, visitors, and transient trips; retains surviving outposts, City Properties,
    /// residents, animals, jobs, uniforms, titles, and rules when buildings were imported; and cleanly releases orphaned townspeople
    /// if a player imported without buildings.
    /// </summary>
    internal void ReconcileAfterImport(World world)
    {
        // 1. Always wipe non-player platoons, prisoners, slaves, external lent squads, and world-tied transient activity.
        _groups.Clear();
        _platoons.Clear();
        _seenStates.Clear();
        _visitorShopPlans.Clear();
        _visitorShopDoneAt.Clear();
        _slaves.Clear();
        _enslavedAt.Clear();
        _sentences.Clear();
        _policySentences.Clear();
        _recruitTries.Clear();
        _townSlaveOwners = [];
        ClearPrisonerConvoyState();
        ClearCrimeState();
        _errands.Clear();
        _traderTrips.Clear();
        _caravanTradedAt.Clear();
        _caravans.Clear();
        _benchedGuards.Clear();
        _benchedAnimals.Clear();
        _roadHomeless.Clear();
        ClearPatrols();
        ClearRelocationState();
        _lent.Clear();
        _loadedLent = null;
        _carrying.Clear();
        _hijackedHaulRecords.Clear();
        ClearReleaseAmnesty();
        ClearSparringState();
        ClearTransientRuntimeState();

        // 2. Collect surviving town keys (outposts + owned City Properties).
        bool anyCityDeed = false;
        if (_cityProperties.Count > 0 && _data is not null)
        {
            foreach (var entry in _cityProperties.Values)
            {
                if (!entry.Active || !IsHumanFaction(world, entry.OwnerFaction)) continue;
                foreach (var site in _data.Sites)
                {
                    if (!string.Equals(SiteStableId(site), entry.SiteId, StringComparison.Ordinal)) continue;
                    if (OwnsAnyBuildingInSite(world, site, entry.OwnerFaction))
                    {
                        anyCityDeed = true;
                        break;
                    }
                }
                if (anyCityDeed) break;
            }
        }
        bool buildingsImported = world.Buildings.Towns.Count > 0 || world.Buildings.All.Count > 0 || anyCityDeed;

        var survivingTowns = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pt in world.Buildings.Towns)
        {
            if (IsHumanFaction(world, pt.Owner) && KeyOf(pt) is { } k)
                survivingTowns.Add(k);
        }

        if (!buildingsImported)
        {
            ClearCityPropertyState();
        }
        else if (_cityProperties.Count > 0 && _data is not null)
        {
            var dropCities = new List<string>();
            foreach (var (k, entry) in _cityProperties)
            {
                bool keepCity = false;
                if (IsHumanFaction(world, entry.OwnerFaction))
                {
                    foreach (var site in _data.Sites)
                    {
                        if (!string.Equals(SiteStableId(site), entry.SiteId, StringComparison.Ordinal)) continue;
                        if (!world.Fixtures.IsRegistered(site.Index) || OwnsAnyBuildingInSite(world, site, entry.OwnerFaction))
                            keepCity = true;
                        break;
                    }
                }
                if (keepCity) survivingTowns.Add(k);
                else dropCities.Add(k);
            }
            if (dropCities.Count > 0)
            {
                foreach (string k in dropCities) _cityProperties.Remove(k);
                _cityPropertyRev++;
                ClearCityPropertyRuntime();
            }
        }

        // 3. Collect surviving LastingIds before minting any fresh ones.
        var kept = world.LastingIds.KeptIds();
        var survivors = new HashSet<ulong>(kept.Count);
        foreach (var id in kept)
            if (!id.IsNone) survivors.Add(id.Value);

        // 4. Prune _towns to surviving towns (refunding any unspent BuyingBudget) and reset transient arrival/sighting timers.
        foreach (string k in _towns.Keys.Where(k => !survivingTowns.Contains(k)).ToList())
        {
            if (_towns.TryGetValue(k, out var removedState) && removedState.BuyingBudget > 0)
            {
                int ownerFac = removedState.OwnerFaction >= 0 ? removedState.OwnerFaction : world.Player.Faction;
                MpBridge.AddMoney(world, ownerFac, removedState.BuyingBudget);
                Log($"save import refunded {removedState.BuyingBudget}c buying budget from removed town {k}");
            }
            _towns.Remove(k);
        }
        foreach (var state in _towns.Values)
        {
            state.NextArrival = double.NaN;
            state.NextVisit = double.NaN;
            state.NextCaravan = double.NaN;
            state.Seen.Clear();
            state.SeenFactions.Clear();
            if (state.Steward != 0 && (!survivors.Contains(state.Steward) || !_residents.ContainsKey(state.Steward)))
                state.Steward = 0;
            if (state.Captain != 0 && (!survivors.Contains(state.Captain) || !_residents.ContainsKey(state.Captain)))
                state.Captain = 0;
        }

        // 5. Reconcile residents: keep survivors in surviving towns; release orphaned residents whose town was not imported.
        int keptResidents = 0, droppedResidents = 0, releasedOrphans = 0;
        foreach (var (rid, res) in _residents.ToList())
        {
            if (!survivors.Contains(rid))
            {
                PurgeDepartedResident(world, rid, res.Town);
                droppedResidents++;
                continue;
            }
            if (!survivingTowns.Contains(res.Town))
            {
                ReleaseImportedOrphanResident(world, rid, res);
                PurgeDepartedResident(world, rid, res.Town);
                releasedOrphans++;
                continue;
            }
            // Keep resident; if their saved home site no longer exists in an outpost, clear Home so they still count and can take a bed.
            if (!string.IsNullOrEmpty(res.Home) && FindSiteOrShell(world, res.Home) is null
                && !IsCityPropertyHostUnregistered(world, res.Town))
            {
                _residents[rid] = res with { Home = "" };
            }
            // If they were saved in a road squad (caravan/patrol/convoy/relocate), pull them back to their home or guard squad.
            var c = world.LastingIds.Find(new LastingId(rid));
            if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold
                && InRoadSquad(world, cold.SquadId))
            {
                if (FindTown(world, res.Town) is { } homeTown)
                    ReturnRoadMemberHome(world, homeTown, rid, c, cold, _residents[rid]);
            }
            keptResidents++;
        }

        // 6. Reconcile settled animals.
        foreach (var (aid, animal) in _animals.ToList())
        {
            if (!survivors.Contains(aid) || !survivingTowns.Contains(animal.Town))
            {
                if (survivors.Contains(aid) && !survivingTowns.Contains(animal.Town))
                    ReleaseImportedOrphanAnimal(world, aid);
                _animals.Remove(aid);
            }
        }

        // 7. Prune roles, holders, custom jobs, and missing site records.
        foreach (ulong id in _holders.Keys.Where(id => !_residents.ContainsKey(id)).ToList()) RemoveHolder(id);
        foreach (ulong id in _runners.Keys.Where(id => !_residents.ContainsKey(id)).ToList()) _runners.Remove(id);
        foreach (ulong id in _farmers.Keys.Where(id => !_residents.ContainsKey(id)).ToList()) _farmers.Remove(id);
        foreach (ulong id in _stewards.Keys.Where(id => !_residents.ContainsKey(id)).ToList()) _stewards.Remove(id);
        foreach (ulong id in _captains.Keys.Where(id => !_residents.ContainsKey(id)).ToList()) _captains.Remove(id);
        foreach (ulong id in _jailors.Keys.Where(id => !_residents.ContainsKey(id)).ToList()) _jailors.Remove(id);
        foreach (ulong id in _patrolGuards.Keys.Where(id => !_residents.ContainsKey(id)).ToList()) _patrolGuards.Remove(id);
        foreach (ulong id in _gateGuards.Keys.Where(id => !_residents.ContainsKey(id)).ToList()) _gateGuards.Remove(id);
        foreach (ulong id in _traders.Keys.Where(id => !_residents.ContainsKey(id)).ToList()) _traders.Remove(id);
        foreach (ulong id in _caravanGuards.Keys.Where(id => !_residents.ContainsKey(id)).ToList()) _caravanGuards.Remove(id);
        foreach (ulong id in _patrolLeaders.Keys.Where(id => !_residents.ContainsKey(id)).ToList()) _patrolLeaders.Remove(id);
        foreach (ulong id in _roadGuards.Keys.Where(id => !_residents.ContainsKey(id)).ToList()) _roadGuards.Remove(id);
        foreach (ulong id in _handlers.Keys.Where(id => !_residents.ContainsKey(id)).ToList()) _handlers.Remove(id);
        foreach (ulong id in _customJobHolders.Keys.Where(id => !_residents.ContainsKey(id)).ToList()) _customJobHolders.Remove(id);
        foreach (ulong id in _pay.Keys.Where(id => !_residents.ContainsKey(id)).ToList()) _pay.Remove(id);
        foreach (ulong id in _starvingSince.Keys.Where(id => !_residents.ContainsKey(id)).ToList()) _starvingSince.Remove(id);
        foreach (ulong id in _shareOwed.Keys.Where(id => !_residents.ContainsKey(id)).ToList()) _shareOwed.Remove(id);
        foreach (ulong id in _given.Keys.Where(id => !_residents.ContainsKey(id)).ToList()) _given.Remove(id);
        foreach (string cjid in _customJobs.Where(kv => !survivingTowns.Contains(kv.Value.Town)).Select(kv => kv.Key).ToList())
        {
            _customJobs.Remove(cjid);
            foreach (ulong id in _customJobHolders.Where(kv => kv.Value == cjid).Select(kv => kv.Key).ToList())
                _customJobHolders.Remove(id);
        }

        if (!buildingsImported)
        {
            _rules.Clear();
            _marks.Clear();
            _sells.Clear();
            _shops.Clear();
            _cosmeticPosts.Clear();
            _disposalBoxes.Clear();
            _neverSellBoxes.Clear();
            _dropBoxes.Clear();
            ClearNaturalResourceState();
            _forbiddenBeds.Clear();
            _bedOwners.Clear();
            _gateFollowsMuster.Clear();
        }
        else
        {
            bool hasUnregisteredCity = false;
            foreach (var entry in _cityProperties.Values)
                if (entry.Active && IsCityPropertyHostUnregistered(world, entry.Key)) { hasUnregisteredCity = true; break; }

            if (!hasUnregisteredCity)
            {
                bool SiteExists(string siteId) => FindSiteOrShell(world, siteId) is not null;
                foreach (string s in _rules.Keys.Where(s => !SiteExists(s)).ToList()) _rules.Remove(s);
                foreach (string s in _marks.Keys.Where(s => !SiteExists(s)).ToList()) _marks.Remove(s);
                foreach (string s in _sells.Keys.Where(s => !SiteExists(s)).ToList()) _sells.Remove(s);
                foreach (string s in _shops.Keys.Where(s => !SiteExists(s)).ToList()) _shops.Remove(s);
                foreach (string s in _cosmeticPosts.Where(s => !SiteExists(s)).ToList()) _cosmeticPosts.Remove(s);
                foreach (string s in _disposalBoxes.Where(s => !SiteExists(s)).ToList()) _disposalBoxes.Remove(s);
                foreach (string s in _neverSellBoxes.Where(s => !SiteExists(s)).ToList()) _neverSellBoxes.Remove(s);
                foreach (string s in _dropBoxes.Where(s => !SiteExists(s)).ToList()) _dropBoxes.Remove(s);
                foreach (string s in _forbiddenBeds.Where(s => !SiteExists(s)).ToList()) _forbiddenBeds.Remove(s);
                foreach (string s in _bedOwners.Keys.Where(s => !SiteExists(s)).ToList()) _bedOwners.Remove(s);
                foreach (string s in _gateFollowsMuster.Where(s => !SiteExists(s)).ToList()) _gateFollowsMuster.Remove(s);
            }
            foreach (var owners in _bedOwners.Values)
                owners.RemoveAll(id => !_residents.ContainsKey(id));
            foreach (string s in _bedOwners.Where(kv => kv.Value.Count == 0).Select(kv => kv.Key).ToList())
                _bedOwners.Remove(s);
        }

        // Re-check town Steward / Captain after resident pruning.
        foreach (var state in _towns.Values)
        {
            if (state.Steward != 0 && !_residents.ContainsKey(state.Steward)) state.Steward = 0;
            if (state.Captain != 0 && !_residents.ContainsKey(state.Captain)) state.Captain = 0;
        }

        InvalidateWorldIndex();
        _dirty = true;
        Log($"save import reconciled: {survivingTowns.Count} town(s), {keptResidents} resident(s) retained ({droppedResidents} gone, {releasedOrphans} released without town)");
    }

    void ReleaseImportedOrphanResident(World world, ulong id, Resident res)
    {
        var c = world.LastingIds.Find(new LastingId(id));
        if (c.IsNone || !world.Characters.TryResolveNext(c, out int slot) || !world.Characters.Next[slot].Alive) return;
        if (world.Characters.Cold(slot) is not { } cold || !IsHumanFaction(world, cold.Faction)) return;

        cold.Orders &= ~CharacterOrders.Passive;
        if (res.FromPlayer && _player is not null && _ai is not null)
        {
            int maxSquad = MpBridge.MaxSquadSize(world, _data);
            var target = MpBridge.LedSquads(world, cold.Faction)
                .FirstOrDefault(s => !s.Dead && !s.Independent && s.Faction == cold.Faction && s.Members.Count < maxSquad);
            if (target is not null && MoveTo(world, c, target)) return;
        }
        DismissMember(world, c, cold.Faction);
    }

    void ReleaseImportedOrphanAnimal(World world, ulong id)
    {
        var c = world.LastingIds.Find(new LastingId(id));
        if (c.IsNone || !world.Characters.TryResolveNext(c, out int slot) || !world.Characters.Next[slot].Alive) return;
        if (world.Characters.Cold(slot) is not { } cold || !IsHumanFaction(world, cold.Faction)) return;
        DismissMember(world, c, cold.Faction);
    }

    void ReturnRoadMemberHome(World world, PlayerTown town, ulong id, CharacterId c, CharacterCold cold, Resident res)
    {
        Squad? target = null;
        if (IsRobot(cold))
            target = IsGuardOrCustomGuard(id) ? RobotGuardSquad(world, town, res.Town) : RobotHomeSquad(world, town, res.Town);
        else if (IsGuardOrCustomGuard(id))
            target = Guardhouses(world, town).FirstOrDefault() is { } gh ? GuardSquad(world, town, gh.Site) : null;
        if (target is null && !string.IsNullOrEmpty(res.Home))
            target = Homes(world, town).FirstOrDefault(h => h.Site.Id == res.Home) is { } hm ? HomeSquad(world, town, hm) : null;
        if (target is null)
            target = Homes(world, town).FirstOrDefault() is { } anyHome ? HomeSquad(world, town, anyHome) : null;
        if (target is not null && target.Id != cold.SquadId)
            MoveTo(world, c, target);
    }

    /// <summary>
    /// Heals saves whose resident table was previously lost (for example, a save already imported before Fiefdom supported save import):
    /// adopts living human-faction members standing in autonomous Fiefdom town squads (<c>home:</c>, <c>guards:</c>, <c>shop:</c>,
    /// <c>robots:</c>, <c>robot-guards:</c>) back into <see cref="_residents"/> when their Fiefdom town is live.
    /// </summary>
    void AdoptOrphanedTownSquadResidents(World world)
    {
        var table = world.Characters;
        int adopted = 0;
        foreach (var sq in world.Squads.All)
        {
            if (sq.Dead || !sq.Independent || !IsHumanFaction(world, sq.Faction)) continue;
            if (!sq.ModTags.TryGetValue(ModId, out string? tag) || string.IsNullOrEmpty(tag)) continue;

            string? townKey = null;
            string homeSiteId = "";
            bool isGuardSquad = false;

            if (tag.StartsWith(HomeTag, StringComparison.Ordinal))
            {
                homeSiteId = tag[HomeTag.Length..];
                if (FindSiteOrShell(world, homeSiteId) is { } site && FindTownByNumber(world, TownOf(world, site)) is { } pt
                    && IsFiefdom(world, pt) && pt.Owner == sq.Faction)
                    townKey = KeyOf(pt);
            }
            else if (tag.StartsWith(GuardTag, StringComparison.Ordinal))
            {
                homeSiteId = tag[GuardTag.Length..];
                isGuardSquad = true;
                if (FindSiteOrShell(world, homeSiteId) is { } site && FindTownByNumber(world, TownOf(world, site)) is { } pt
                    && IsFiefdom(world, pt) && pt.Owner == sq.Faction)
                    townKey = KeyOf(pt);
            }
            else if (tag.StartsWith(ShopTag, StringComparison.Ordinal))
            {
                string counterId = tag[ShopTag.Length..];
                if (FindSiteOrShell(world, counterId) is { } site && FindTownByNumber(world, TownOf(world, site)) is { } pt
                    && IsFiefdom(world, pt) && pt.Owner == sq.Faction)
                    townKey = KeyOf(pt);
            }
            else if (ParseRobotSquadTown(tag, out bool isRobotGuard) is { } robotTownKey)
            {
                if (FindTown(world, robotTownKey) is { } pt && pt.Owner == sq.Faction)
                {
                    townKey = robotTownKey;
                    isGuardSquad = isRobotGuard;
                }
            }

            if (townKey is null) continue;
            foreach (var cid in sq.Members)
            {
                if (!table.TryResolveNext(cid, out int slot) || !table.Next[slot].Alive) continue;
                if (table.Cold(slot) is not { DiedTick: < 0 } cold || cold.Faction != sq.Faction || SquadRegistry.IsAnimal(cold)) continue;
                ulong lid = world.LastingIds.GetOrGive(cid).Value;
                if (_residents.ContainsKey(lid)) continue;

                bool robot = IsRobot(cold);
                _residents[lid] = new Resident(townKey, robot ? "" : homeSiteId, world.GameHours, cold.Name);
                if (isGuardSquad && !_patrolGuards.ContainsKey(lid) && !_gateGuards.ContainsKey(lid))
                    _patrolGuards[lid] = townKey;
                adopted++;
            }
        }

        if (adopted > 0)
        {
            _dirty = true;
            Log($"adopted {adopted} orphaned townsperson(s) back into active Fiefdom town(s)");
        }
    }
}
