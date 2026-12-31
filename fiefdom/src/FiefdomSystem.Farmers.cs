using System.IO;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.Gameplay.Construction;
using Meitou.Simulation;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Production;

namespace Fiefdom;

public sealed partial class FiefdomSystem
{
    /// <summary>
    /// The town farmers' work line key prefix (followed by the town key).
    /// </summary>
    public const string FarmerLine = "farmers|";

    /// <summary>
    /// Well-known display title and uniform key for the built-in Farmers town role.
    /// </summary>
    public const string FarmerTitleKey = "farmer";

    /// <summary>
    /// One town farmer's assignment: their town key and active shift (saved from format 49).
    /// </summary>
    readonly record struct FarmerAssignment(string Town, Shift Shift);

    /// <summary>
    /// Town farmers, by lasting id (saved from format 49).
    /// </summary>
    readonly SortedDictionary<ulong, FarmerAssignment> _farmers = [];

    /// <summary>
    /// Whether <paramref name="m"/> is a complete farm plot (outdoor crop farm or indoor hydroponic plot).
    /// </summary>
    internal static bool IsFarmMachine(MachineData data) =>
        data.Farm is not null && data.Operable && !data.IsAutomatic && !data.Unattended && !data.IsFurnace;

    /// <summary>
    /// All complete, standing farm plots belonging to <paramref name="townNumber"/> (player-owned outdoor/indoor farms plus materialized public
    /// host-city farms in active City Properties when <c>PublicTownJobs</c> is enabled), sorted deterministically by site id.
    /// </summary>
    List<(BuildSite Site, Machine Machine)> TownFarmSites(World world, int townNumber)
    {
        var list = new List<(BuildSite Site, Machine Machine)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (m, site) in GetWorldIndex(world).ForTown(townNumber).CompleteMachines)
        {
            if (IsFarmMachine(m.Data) && seen.Add(site.Id))
                list.Add((site, m));
        }

        var townObj = FindTownByNumber(world, townNumber);
        if (townObj is not null && IsCityProperty(townObj)
            && EnsureCityPropertyRuntime(world).PublicMachinesByTown.TryGetValue(townNumber, out var pubSites))
        {
            foreach (var pubSite in pubSites)
            {
                if (seen.Contains(pubSite.Id)) continue;
                if (world.Machines.Find(pubSite.Id) is { } pm && IsFarmMachine(pm.Data) && seen.Add(pubSite.Id))
                    list.Add((pubSite, pm));
            }
        }

        list.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Site.Id, b.Site.Id));
        return list;
    }

    /// <summary>
    /// Total farmer places per shift for <paramref name="townNumber"/>: sum of <see cref="MachineData.MaxOperators"/> across all complete farms
    /// in town (0 when the town has no farms).
    /// </summary>
    int FarmerPlaces(World world, int townNumber)
    {
        int total = 0;
        foreach (var (_, m) in TownFarmSites(world, townNumber))
            total += Math.Max(1, m.Data.MaxOperators);
        return total;
    }

    int EffectiveFarmerPlaces(World world, int townNumber, string key)
    {
        int all = FarmerPlaces(world, townNumber);
        return PlacesLimit(key, FarmerLine + key) is { } lim ? Math.Min(all, lim) : all;
    }

    int FarmersOnShift(string key, Shift shift, ulong except = 0)
    {
        int count = 0;
        foreach (var (id, f) in _farmers)
            if (id != except && f.Town == key && Overlap(shift, f.Shift)) count++;
        return count;
    }

    Shift? FreeFarmerShift(World world, int townNumber, string key, ulong except = 0)
    {
        int places = EffectiveFarmerPlaces(world, townNumber, key);
        if (places <= 0) return null;
        var hours = HoursOf(key, FarmerLine + key);
        return hours switch
        {
            Hours.Day => FarmersOnShift(key, Shift.Day, except) < places ? Shift.Day : null,
            Hours.Night => FarmersOnShift(key, Shift.Night, except) < places ? Shift.Night : null,
            Hours.TwoShifts => FarmersOnShift(key, Shift.Day, except) < places ? Shift.Day
                : FarmersOnShift(key, Shift.Night, except) < places ? Shift.Night : null,
            _ => FarmersOnShift(key, Shift.Always, except) < places ? Shift.Always : null,
        };
    }

    /// <summary>
    /// Applies a Farmers town-role command; false when the command is not for Farmers.
    /// </summary>
    bool ApplyFarmers(World world, SettlerCommand command)
    {
        switch (command)
        {
            case AddWorker add when add.Line.StartsWith(FarmerLine, StringComparison.Ordinal):
            {
                if (FindTownByNumber(world, add.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return true;
                ulong id = add.Character.IsNone ? FirstEligibleIdle(world, key, add.Line) : ResidentLasting(world, add.Character);
                if (id == 0 || !_residents.TryGetValue(id, out var res) || res.Town != key
                    || _farmers.ContainsKey(id)
                    || (add.Character.IsNone && IsGuard(id))
                    || !EligibleForLine(world, key, add.Line, id))
                    return true;
                if (FreeFarmerShift(world, town.Number, key, id) is not { } shift) return true;
                if (RefusesJobForLowWage(world, key, id, isGuard: false, isMerchant: false, automatic: false, out string? why))
                {
                    if (why is not null) PostFactionMessage(world, town.Owner, why);
                    return true;
                }
                if (!EnsureOffGuardDuty(world, town, id)) return true;
                ClearOtherRoles(world, id);
                _farmers[id] = new FarmerAssignment(key, shift);
                TownOf(key).Tell(world.GameHours, $"{res.Name} is now a town farmer ({Names.Of(shift)})");
                Log($"{town.Name}: {res.Name} is a farmer ({Names.Of(shift)})");
                _dirty = true;
                return true;
            }
            case RemoveWorker remove when remove.Line.StartsWith(FarmerLine, StringComparison.Ordinal):
            {
                if (FindTownByNumber(world, remove.Town) is not { } rt || KeyOf(rt) is not { } rkey) return true;
                ulong last = _farmers.Where(f => f.Value.Town == rkey).Select(f => f.Key).DefaultIfEmpty(0UL).Last();
                if (last != 0) StopFarmer(world, last);
                return true;
            }
            case ClearPost clear when ResidentLasting(world, clear.Character, clear.LastingId) is var cid and not 0 && _farmers.ContainsKey(cid):
                StopFarmer(world, cid);
                return true;
            case SetShift set when ResidentLasting(world, set.Character) is var sid and not 0 && _farmers.ContainsKey(sid):
                ApplyFarmerShift(world, sid, set.Shift);
                return true;
        }
        return false;
    }

    void ApplyFarmerShift(World world, ulong id, Shift targetShift)
    {
        if (!_farmers.TryGetValue(id, out var cur) || cur.Shift == targetShift) return;
        if (FindTown(world, cur.Town) is not { } town) return;
        var hours = HoursOf(cur.Town, FarmerLine + cur.Town);
        bool validTarget = hours switch
        {
            Hours.Day => targetShift == Shift.Day,
            Hours.Night => targetShift == Shift.Night,
            Hours.TwoShifts => targetShift is Shift.Day or Shift.Night,
            _ => targetShift == Shift.Always,
        };
        if (!validTarget) return;
        int places = EffectiveFarmerPlaces(world, town.Number, cur.Town);
        if (places <= 0) return;

        if (FarmersOnShift(cur.Town, targetShift, id) < places)
        {
            _farmers[id] = cur with { Shift = targetShift };
            _dirty = true;
            return;
        }
        if (cur.Shift is Shift.Day or Shift.Night && targetShift is Shift.Day or Shift.Night
            && hours == Hours.TwoShifts)
        {
            foreach (var (otherId, other) in _farmers)
            {
                if (otherId == id || other.Town != cur.Town || other.Shift != targetShift) continue;
                _farmers[id] = cur with { Shift = targetShift };
                _farmers[otherId] = other with { Shift = cur.Shift };
                _dirty = true;
                return;
            }
        }
    }

    void RebalanceFarmerHours(World world, PlayerTown town, string key, Hours hours)
    {
        var cur = _farmers.Where(f => f.Value.Town == key).Select(f => f.Key).ToList();
        if (cur.Count == 0) return;
        foreach (ulong id in cur) _farmers.Remove(id);
        int places = EffectiveFarmerPlaces(world, town.Number, key);
        var state = TownOf(key);
        foreach (ulong id in cur)
        {
            Shift? next = hours switch
            {
                Hours.Day => FarmersOnShift(key, Shift.Day) < places ? Shift.Day : null,
                Hours.Night => FarmersOnShift(key, Shift.Night) < places ? Shift.Night : null,
                Hours.TwoShifts => FarmersOnShift(key, Shift.Day) < places ? Shift.Day
                    : FarmersOnShift(key, Shift.Night) < places ? Shift.Night : null,
                _ => FarmersOnShift(key, Shift.Always) < places ? Shift.Always : null,
            };
            if (next is { } s)
            {
                _farmers[id] = new FarmerAssignment(key, s);
            }
            else
            {
                HandInCurrentJobUniform(world, id, FarmerTitleKey);
                DropGiven(world, id);
                if (_residents.TryGetValue(id, out var r))
                    state.Tell(world.GameHours, $"{r.Name} is no longer a farmer: the new hours have no place for them");
            }
        }
        state.Tell(world.GameHours, $"Farmers now keep {hours switch { Hours.Day => "day hours", Hours.Night => "night hours", Hours.TwoShifts => "two shifts", _ => "day and night" }}");
    }

    int TrimFarmersToPlaces(World world, PlayerTown town, string key, List<string> lost)
    {
        var cur = _farmers.Where(f => f.Value.Town == key).Select(f => f.Key).ToList();
        if (cur.Count == 0) return 0;
        var hours = HoursOf(key, FarmerLine + key);
        int places = EffectiveFarmerPlaces(world, town.Number, key);
        foreach (ulong id in cur) _farmers.Remove(id);
        foreach (ulong id in cur)
        {
            Shift? next = hours switch
            {
                Hours.Day => FarmersOnShift(key, Shift.Day) < places ? Shift.Day : null,
                Hours.Night => FarmersOnShift(key, Shift.Night) < places ? Shift.Night : null,
                Hours.TwoShifts => FarmersOnShift(key, Shift.Day) < places ? Shift.Day
                    : FarmersOnShift(key, Shift.Night) < places ? Shift.Night : null,
                _ => FarmersOnShift(key, Shift.Always) < places ? Shift.Always : null,
            };
            if (next is { } s)
            {
                _farmers[id] = new FarmerAssignment(key, s);
                continue;
            }
            HandInCurrentJobUniform(world, id, FarmerTitleKey);
            DropGiven(world, id);
            if (_residents.TryGetValue(id, out var fr))
            {
                lost.Add(fr.Name);
                TownOf(key).Tell(world.GameHours, $"{fr.Name} is no longer a farmer: the work takes fewer people");
            }
        }
        return cur.Count;
    }

    /// <summary>
    /// Removes a resident from the Farmers town role and drops their farming jobs.
    /// </summary>
    void StopFarmer(World world, ulong id, bool tell = true)
    {
        if (!_farmers.Remove(id, out var info)) return;
        var c = world.LastingIds.Find(new LastingId(id));
        if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
            HandInJobUniform(world, cold, info.Town, FarmerTitleKey);
        DropGiven(world, id);
        if (tell && _residents.TryGetValue(id, out var r))
            TownOf(info.Town).Tell(world.GameHours, $"{r.Name} is no longer a town farmer");
        _dirty = true;
    }

    /// <summary>
    /// Serial step for built-in <see cref="TownRole.Farmer"/> holders: keeps rotated town farm jobs, water-fill jobs, and matching crop-storage
    /// haul jobs synced while on shift, drops them off shift or while hungry/unpaid/mustered, and wakes farmers when a shift begins.
    /// </summary>
    void StepFarmers(World world)
    {
        if (_production is null || _farmers.Count == 0) return;

        var table = world.Characters;
        double now = world.GameHours;
        var live = new Dictionary<string, PlayerTown>(StringComparer.Ordinal);
        foreach (var (town, state) in LiveTowns(world)) live[state.Key] = town;

        var (farmsByTown, farmersByTown) = PlanTownFarming(world, table, now);
        IReadOnlySet<LastingId>? kept = null;

        foreach (var (id, info) in _farmers.ToList())
        {
            if (!_residents.TryGetValue(id, out var res) || res.Town != info.Town)
            {
                StopFarmer(world, id, tell: false);
                continue;
            }
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone)
            {
                kept ??= world.LastingIds.KeptIds();
                if (kept.Contains(new LastingId(id))) continue;
                StopFarmer(world, id, tell: false);
                continue;
            }
            if (!table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { Medical.Dead: false } cold || !IsHumanMember(world, cold))
            {
                StopFarmer(world, id, tell: false);
                continue;
            }
            if (!live.TryGetValue(info.Town, out var town))
            {
                DropGiven(world, id);
                continue;
            }
            if (IsResidentAwayCaptured(world, id, info.Town))
            {
                _wanted.Clear();
                KeepJobs(world, id, c, cold);
                continue;
            }

            var pay = PayOf(id);
            bool hungry = TooHungry(cold, pay, res.Name);
            bool musteredSelf = _musterActive.ContainsKey(c) || HasRow(cold, MusterRow) || IsInPrisonerConvoy(id);
            bool on = !musteredSelf && !hungry && !StoppedUnpaid(id, pay.Unpaid)
                && OnShiftFor(world, id, info.Shift, now, !hungry);

            bool hadAny = _given.TryGetValue(id, out var prevGiven) && prevGiven.Count > 0;
            _wanted.Clear();
            _rowRanks.Clear();
            if (on)
            {
                AppendTownFarming(world, town, id, farmsByTown, farmersByTown, appendCropStorage: true);
                OrderMachineFillsBeforeStorage(world);
            }
            KeepJobs(world, id, c, cold, keepOrder: true);
            bool hasAny = _given.TryGetValue(id, out var nowGiven) && nowGiven.Count > 0;
            if (on && hasAny)
                pay.Worked |= ShiftWorkedBit(info.Shift, now);
            if (on && !_npcMealWalks.ContainsKey(id)
                && ((!hadAny && hasAny) || (!InCivilianBedHours(world) && cold.OrderQueue.Front is { Row: TaskType.UseBed })))
            {
                WakeForDuty(world, c, slot, cold, id);
            }
        }
    }

    /// <summary>
    /// At a day change: pays every town farmer per shift worked (same shift rate as other town workers), docking fines and evicting after
    /// consecutive unpaid days.
    /// </summary>
    void PayFarmers(World world)
    {
        var table = world.Characters;
        foreach (var (id, info) in _farmers.ToList())
        {
            if (IsResidentAwayCaptured(world, id, info.Town)) continue;
            var pay = PayOf(id);
            int shifts = (pay.Worked & 1) + (pay.Worked >> 1 & 1);
            pay.Worked = 0;
            if (!ShouldFiefdomPay(world, id))
            {
                pay.Unpaid = 0;
                continue;
            }

            long shiftWage = WorkerShiftWageOf(info.Town);
            long wage = TownWage(id, shiftWage, world, info.Town);
            if (wage <= 0)
            {
                pay.Unpaid = 0;
                continue;
            }

            long owed = wage * (shifts > 0 ? shifts : pay.Unpaid > 0 ? 1 : 0);
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { } cold || !IsHumanMember(world, cold)) continue;
            string name = _residents.TryGetValue(id, out var r) ? r.Name : cold.Name;

            if (owed > 0 && TrySpendTownMoney(world, info.Town, owed))
            {
                long takeHome = DockFineFromWage(world, id, owed);
                if (world.Squads.Find(cold.SquadId) is { OwnPurse: true } home) home.Money += takeHome;
                if (pay.Unpaid > 0) TownOf(info.Town).Tell(world.GameHours, $"{name} was paid and works as a farmer again");
                pay.Unpaid = 0;
                if (FiefdomApi.HasTownEventListeners)
                    EmitTownEvent(world, FiefdomTownEventKind.WagesPaid, info.Town, FindTown(world, info.Town)?.Name ?? info.Town, actorLastingId: id, amount: owed);
                var bill = _lastBill.GetValueOrDefault(info.Town);
                _lastBill[info.Town] = (bill.Paid + owed, bill.Unpaid);
            }
            else if (owed > 0 || pay.Unpaid > 0)
            {
                pay.Unpaid++;
                var bill = _lastBill.GetValueOrDefault(info.Town);
                _lastBill[info.Town] = (bill.Paid, bill.Unpaid + 1);
                int leaveDays = UnpaidLeaveDays(id, world, info.Town);
                if (pay.Unpaid >= leaveDays && CanLeaveOrEvict(world, id))
                {
                    TownOf(info.Town).Tell(world.GameHours, pay.Unpaid == 1, $"{name} left the town: unpaid 1 day running", $"{name} left the town: unpaid {pay.Unpaid} days running");
                    StopFarmer(world, id, tell: false);
                    _pay.Remove(id);
                    Evict(world, c, FiefdomTownEventKind.ResidentLeftUnpaid);
                }
                else if (StoppedUnpaid(id, pay.Unpaid))
                {
                    TownOf(info.Town).Tell(world.GameHours, $"{name} went unpaid and stopped farming");
                }
            }
        }
    }

    /// <summary>
    /// Migrates pre-format-49 individual farm-post holders in <see cref="_holders"/> cleanly into the consolidated <see cref="_farmers"/> town role
    /// without losing shifts or posting false lost-post news.
    /// </summary>
    internal int MigrateLegacyFarmPostHolders(World world)
    {
        int moved = 0;
        foreach (var (id, holder) in _holders.ToList())
        {
            if (holder.Offer != 0 || holder.CustomKind is not null || holder.Site.Length == 0) continue;
            if (world.Machines.Find(holder.Site) is not { Data.Farm: not null }) continue;
            RemoveHolder(id);
            _farmers[id] = new FarmerAssignment(holder.Town, holder.Shift);
            moved++;
        }
        if (moved > 0)
        {
            _dirty = true;
            Log($"migrated {moved} legacy farm-post worker(s) to the Farmers town role");
        }
        return moved;
    }

    void WriteFarmers(BinaryWriter w)
    {
        w.Write(_farmers.Count);
        foreach (var (id, info) in _farmers)
        {
            w.Write(id);
            w.Write(info.Town);
            w.Write((byte)info.Shift);
        }
    }

    void ReadFarmers(BinaryReader r)
    {
        _farmers.Clear();
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            ulong id = r.ReadUInt64();
            string town = r.ReadString();
            var shift = (Shift)r.ReadByte();
            _farmers[id] = new FarmerAssignment(town, shift);
        }
    }

    void HashFarmers(ref StateHasher hasher)
    {
        hasher.Add(_farmers.Count + 1440);
        foreach (var (id, info) in _farmers)
        {
            hasher.Add(id);
            hasher.Add(Rng.StableHash(info.Town) + 1441);
            hasher.Add((int)info.Shift + 1443);
        }
    }
}
