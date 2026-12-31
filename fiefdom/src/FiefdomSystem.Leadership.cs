using System.IO;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Construction;

namespace Fiefdom;

public sealed partial class FiefdomSystem
{
    /// <summary>
    /// Built-in Work-tab line key prefix for Town Stewards (followed by the town key).
    /// </summary>
    public const string StewardLine = "stewards|";

    /// <summary>
    /// Built-in Work-tab line key prefix for Guard Captains (followed by the town key).
    /// </summary>
    public const string CaptainLine = "captains|";

    const int DefaultStewardPlaces = 1;
    const int MaxStewardPlaces = 4;
    const int DefaultCaptainPlaces = 1;
    const int MaxCaptainPlaces = 4;

    readonly record struct StewardAssignment(string Town, Shift Shift);
    readonly record struct CaptainAssignment(string Town, Shift Shift);

    /// <summary>
    /// Built-in Town Stewards, by lasting id (saved from format 52; older saves migrate <see cref="TownState.Steward"/> here on load).
    /// </summary>
    readonly SortedDictionary<ulong, StewardAssignment> _stewards = [];

    /// <summary>
    /// Built-in Guard Captains, by lasting id (saved from format 52; older saves migrate resident <see cref="TownState.Captain"/> here on load).
    /// </summary>
    readonly SortedDictionary<ulong, CaptainAssignment> _captains = [];

    int EffectiveStewardPlaces(string key) =>
        PlacesLimit(key, StewardLine + key) is { } lim ? Math.Clamp(lim, 0, MaxStewardPlaces) : DefaultStewardPlaces;

    int EffectiveCaptainPlaces(string key) =>
        PlacesLimit(key, CaptainLine + key) is { } lim ? Math.Clamp(lim, 0, MaxCaptainPlaces) : DefaultCaptainPlaces;

    int StewardsOnShift(string key, Shift shift, ulong except = 0)
    {
        int count = 0;
        foreach (var (id, s) in _stewards)
            if (id != except && s.Town == key && Overlap(shift, s.Shift)) count++;
        return count;
    }

    int CaptainsOnShift(string key, Shift shift, ulong except = 0)
    {
        int count = 0;
        foreach (var (id, c) in _captains)
            if (id != except && c.Town == key && Overlap(shift, c.Shift)) count++;
        return count;
    }

    Shift? FreeStewardShift(string key, ulong except = 0)
    {
        int places = EffectiveStewardPlaces(key);
        if (places <= 0) return null;
        var hours = HoursOf(key, StewardLine + key, Hours.Day);
        return hours switch
        {
            Hours.Day => StewardsOnShift(key, Shift.Day, except) < places ? Shift.Day : null,
            Hours.Night => StewardsOnShift(key, Shift.Night, except) < places ? Shift.Night : null,
            Hours.TwoShifts => StewardsOnShift(key, Shift.Day, except) < places ? Shift.Day
                : StewardsOnShift(key, Shift.Night, except) < places ? Shift.Night : null,
            _ => StewardsOnShift(key, Shift.Always, except) < places ? Shift.Always : null,
        };
    }

    Shift? FreeCaptainShift(string key, ulong except = 0)
    {
        int places = EffectiveCaptainPlaces(key);
        if (places <= 0) return null;
        var hours = HoursOf(key, CaptainLine + key);
        return hours switch
        {
            Hours.Day => CaptainsOnShift(key, Shift.Day, except) < places ? Shift.Day : null,
            Hours.Night => CaptainsOnShift(key, Shift.Night, except) < places ? Shift.Night : null,
            Hours.TwoShifts => CaptainsOnShift(key, Shift.Day, except) < places ? Shift.Day
                : CaptainsOnShift(key, Shift.Night, except) < places ? Shift.Night : null,
            _ => CaptainsOnShift(key, Shift.Always, except) < places ? Shift.Always : null,
        };
    }

    /// <summary>
    /// Whether <paramref name="id"/> holds the built-in Guard Captain role (or legacy <see cref="TownState.Captain"/>).
    /// </summary>
    bool IsCaptain(ulong id)
    {
        if (id == 0) return false;
        if (_captains.ContainsKey(id)) return true;
        foreach (var state in _towns.Values)
            if (state.Captain == id) return true;
        return false;
    }

    /// <summary>
    /// Whether <paramref name="id"/> holds either a built-in Steward role or a Custom Job carrying <see cref="CustomDutyKind.StewardDuties"/>.
    /// </summary>
    bool IsAnySteward(ulong id) => IsSteward(id) || HasCustomDuty(id, CustomDutyKind.StewardDuties);

    /// <summary>
    /// Whether <paramref name="id"/> holds either a built-in Guard Captain role or a Custom Job carrying <see cref="CustomDutyKind.GuardCaptain"/>.
    /// </summary>
    bool IsAnyCaptain(ulong id) => IsCaptain(id) || HasCustomDuty(id, CustomDutyKind.GuardCaptain);

    /// <summary>
    /// How many residents in <paramref name="townKey"/> cover Steward duties through a Custom Job (displayed as <c>(+N)</c> next to the baseline
    /// Stewards work line count).
    /// </summary>
    int CountCustomStewards(string townKey)
    {
        int n = 0;
        foreach (var (rid, cjid) in _customJobHolders)
        {
            if (!_residents.TryGetValue(rid, out var r) || r.Town != townKey) continue;
            if (_customJobs.TryGetValue(cjid, out var def) && def.Duties.Any(d => d.Kind == CustomDutyKind.StewardDuties))
                n++;
        }
        return n;
    }

    /// <summary>
    /// How many residents in <paramref name="townKey"/> cover Guard Captain duties through a Custom Job (displayed as <c>(+N)</c> next to the
    /// baseline Guard Captains work line count).
    /// </summary>
    int CountCustomCaptains(string townKey)
    {
        int n = 0;
        foreach (var (rid, cjid) in _customJobHolders)
        {
            if (!_residents.TryGetValue(rid, out var r) || r.Town != townKey) continue;
            if (_customJobs.TryGetValue(cjid, out var def) && def.Duties.Any(d => d.Kind == CustomDutyKind.GuardCaptain))
                n++;
        }
        return n;
    }

    /// <summary>
    /// Applies built-in Steward and Guard Captain Work-tab commands (<see cref="AddWorker"/>, <see cref="RemoveWorker"/>,
    /// <see cref="ClearPost"/>, <see cref="SetShift"/>); false when the command belongs elsewhere.
    /// </summary>
    bool ApplyLeadership(World world, SettlerCommand command)
    {
        switch (command)
        {
            case AddWorker add when add.Line.StartsWith(StewardLine, StringComparison.Ordinal):
            {
                if (FindTownByNumber(world, add.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return true;
                ulong id = add.Character.IsNone ? FirstEligibleIdle(world, key, add.Line) : ResidentLasting(world, add.Character);
                if (id == 0 || !_residents.TryGetValue(id, out var res) || res.Town != key
                    || _stewards.ContainsKey(id)
                    || (add.Character.IsNone && (IsGuard(id) || _captains.ContainsKey(id)))
                    || !EligibleForLine(world, key, add.Line, id)
                    || !PersonAllowed(world, id))
                    return true;
                if (FreeStewardShift(key, id) is not { } shift) return true;
                if (RefusesJobForLowWage(world, key, id, isGuard: false, isMerchant: false, automatic: false, out string? why))
                {
                    if (why is not null) PostFactionMessage(world, town.Owner, why);
                    return true;
                }
                if (!EnsureOffGuardDuty(world, town, id)) return true;
                ClearOtherRoles(world, id);
                _stewards[id] = new StewardAssignment(key, shift);
                _stewardDuty.Remove(id);
                TownOf(key).Tell(world.GameHours, $"{res.Name} is now a town steward ({Names.Of(shift)})");
                Log($"{town.Name}: {res.Name} is a steward ({Names.Of(shift)})");
                _dirty = true;
                return true;
            }
            case RemoveWorker remove when remove.Line.StartsWith(StewardLine, StringComparison.Ordinal):
            {
                if (FindTownByNumber(world, remove.Town) is not { } rt || KeyOf(rt) is not { } rkey) return true;
                ulong last = _stewards.Where(s => s.Value.Town == rkey).Select(s => s.Key).DefaultIfEmpty(0UL).Last();
                if (last != 0) StopSteward(world, last);
                return true;
            }
            case AddWorker add when add.Line.StartsWith(CaptainLine, StringComparison.Ordinal):
            {
                if (FindTownByNumber(world, add.Town) is not { } town || !IsFiefdom(world, town) || IsCityProperty(town) || KeyOf(town) is not { } key) return true;
                ulong id = add.Character.IsNone ? FirstEligibleIdle(world, key, add.Line) : ResidentLasting(world, add.Character);
                if (id == 0 || !_residents.TryGetValue(id, out var res) || res.Town != key
                    || _captains.ContainsKey(id)
                    || !EligibleForLine(world, key, add.Line, id)
                    || !PersonAllowed(world, id))
                    return true;
                if (FreeCaptainShift(key, id) is not { } shift) return true;
                if (RefusesJobForLowWage(world, key, id, isGuard: true, isMerchant: false, automatic: false, out string? why))
                {
                    if (why is not null) PostFactionMessage(world, town.Owner, why);
                    return true;
                }
                if (IsGuard(id)) Release(world, town, id, tell: false);
                ClearOtherRoles(world, id);
                _captains[id] = new CaptainAssignment(key, shift);
                MoveCustomWorkerToGuardSquad(world, town, id);
                TownOf(key).Tell(world.GameHours, $"{res.Name} is now a guard captain ({Names.Of(shift)})");
                Log($"{town.Name}: {res.Name} is a guard captain ({Names.Of(shift)})");
                _dirty = true;
                return true;
            }
            case RemoveWorker remove when remove.Line.StartsWith(CaptainLine, StringComparison.Ordinal):
            {
                if (FindTownByNumber(world, remove.Town) is not { } rt || KeyOf(rt) is not { } rkey) return true;
                ulong last = _captains.Where(c => c.Value.Town == rkey).Select(c => c.Key).DefaultIfEmpty(0UL).Last();
                if (last != 0) StopCaptain(world, last);
                return true;
            }
            case ClearPost clear when ResidentLasting(world, clear.Character, clear.LastingId) is var cid and not 0 && (_stewards.ContainsKey(cid) || _captains.ContainsKey(cid)):
                if (_stewards.ContainsKey(cid)) StopSteward(world, cid);
                if (_captains.ContainsKey(cid)) StopCaptain(world, cid);
                return true;
            case SetShift set when ResidentLasting(world, set.Character) is var sid and not 0 && (_stewards.ContainsKey(sid) || _captains.ContainsKey(sid)):
                if (_stewards.ContainsKey(sid)) ApplyStewardShift(world, sid, set.Shift);
                else if (_captains.ContainsKey(sid)) ApplyCaptainShift(world, sid, set.Shift);
                return true;
        }
        return false;
    }

    void ApplyStewardShift(World world, ulong id, Shift targetShift)
    {
        if (!_stewards.TryGetValue(id, out var cur) || cur.Shift == targetShift) return;
        var hours = HoursOf(cur.Town, StewardLine + cur.Town, Hours.Day);
        bool validTarget = hours switch
        {
            Hours.Day => targetShift == Shift.Day,
            Hours.Night => targetShift == Shift.Night,
            Hours.TwoShifts => targetShift is Shift.Day or Shift.Night,
            _ => targetShift == Shift.Always,
        };
        if (!validTarget) return;
        int places = EffectiveStewardPlaces(cur.Town);
        if (places <= 0) return;

        if (StewardsOnShift(cur.Town, targetShift, id) < places)
        {
            _stewards[id] = cur with { Shift = targetShift };
            _dirty = true;
            return;
        }
        if (cur.Shift is Shift.Day or Shift.Night && targetShift is Shift.Day or Shift.Night && hours == Hours.TwoShifts)
        {
            foreach (var (otherId, other) in _stewards)
            {
                if (otherId == id || other.Town != cur.Town || other.Shift != targetShift) continue;
                _stewards[id] = cur with { Shift = targetShift };
                _stewards[otherId] = other with { Shift = cur.Shift };
                _dirty = true;
                return;
            }
        }
    }

    void ApplyCaptainShift(World world, ulong id, Shift targetShift)
    {
        if (!_captains.TryGetValue(id, out var cur) || cur.Shift == targetShift) return;
        var hours = HoursOf(cur.Town, CaptainLine + cur.Town);
        bool validTarget = hours switch
        {
            Hours.Day => targetShift == Shift.Day,
            Hours.Night => targetShift == Shift.Night,
            Hours.TwoShifts => targetShift is Shift.Day or Shift.Night,
            _ => targetShift == Shift.Always,
        };
        if (!validTarget) return;
        int places = EffectiveCaptainPlaces(cur.Town);
        if (places <= 0) return;

        if (CaptainsOnShift(cur.Town, targetShift, id) < places)
        {
            _captains[id] = cur with { Shift = targetShift };
            _dirty = true;
            return;
        }
        if (cur.Shift is Shift.Day or Shift.Night && targetShift is Shift.Day or Shift.Night && hours == Hours.TwoShifts)
        {
            foreach (var (otherId, other) in _captains)
            {
                if (otherId == id || other.Town != cur.Town || other.Shift != targetShift) continue;
                _captains[id] = cur with { Shift = targetShift };
                _captains[otherId] = other with { Shift = cur.Shift };
                _dirty = true;
                return;
            }
        }
    }

    void RebalanceStewardHours(World world, string key, Hours hours)
    {
        var cur = _stewards.Where(s => s.Value.Town == key).Select(s => s.Key).ToList();
        if (cur.Count == 0) return;
        foreach (ulong id in cur) _stewards.Remove(id);
        int places = EffectiveStewardPlaces(key);
        var state = TownOf(key);
        foreach (ulong id in cur)
        {
            Shift? next = hours switch
            {
                Hours.Day => StewardsOnShift(key, Shift.Day) < places ? Shift.Day : null,
                Hours.Night => StewardsOnShift(key, Shift.Night) < places ? Shift.Night : null,
                Hours.TwoShifts => StewardsOnShift(key, Shift.Day) < places ? Shift.Day
                    : StewardsOnShift(key, Shift.Night) < places ? Shift.Night : null,
                _ => StewardsOnShift(key, Shift.Always) < places ? Shift.Always : null,
            };
            if (next is { } s) _stewards[id] = new StewardAssignment(key, s);
            else
            {
                HandInCurrentJobUniform(world, id, StewardTitleKey);
                DropGiven(world, id);
                _stewardDuty.Remove(id);
                var c = world.LastingIds.Find(new LastingId(id));
                if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
                    DropStewardJob(world, slot, cold);
                if (_residents.TryGetValue(id, out var r))
                    state.Tell(world.GameHours, $"{r.Name} is no longer a steward: the new hours have no place for them");
            }
        }
        state.Tell(world.GameHours, $"Stewards now keep {hours switch { Hours.Day => "day hours", Hours.Night => "night hours", Hours.TwoShifts => "two shifts", _ => "day and night" }}");
    }

    void RebalanceCaptainHours(World world, string key, Hours hours)
    {
        var cur = _captains.Where(c => c.Value.Town == key).Select(c => c.Key).ToList();
        if (cur.Count == 0) return;
        foreach (ulong id in cur) _captains.Remove(id);
        int places = EffectiveCaptainPlaces(key);
        var state = TownOf(key);
        foreach (ulong id in cur)
        {
            Shift? next = hours switch
            {
                Hours.Day => CaptainsOnShift(key, Shift.Day) < places ? Shift.Day : null,
                Hours.Night => CaptainsOnShift(key, Shift.Night) < places ? Shift.Night : null,
                Hours.TwoShifts => CaptainsOnShift(key, Shift.Day) < places ? Shift.Day
                    : CaptainsOnShift(key, Shift.Night) < places ? Shift.Night : null,
                _ => CaptainsOnShift(key, Shift.Always) < places ? Shift.Always : null,
            };
            if (next is { } s) _captains[id] = new CaptainAssignment(key, s);
            else
            {
                CleanupRemovedCaptain(world, key, id);
                if (_residents.TryGetValue(id, out var r))
                    state.Tell(world.GameHours, $"{r.Name} is no longer a guard captain: the new hours have no place for them");
            }
        }
        state.Tell(world.GameHours, $"Guard captains now keep {hours switch { Hours.Day => "day hours", Hours.Night => "night hours", Hours.TwoShifts => "two shifts", _ => "day and night" }}");
    }

    int TrimStewardsToPlaces(World world, string key, List<string> lost)
    {
        var cur = _stewards.Where(s => s.Value.Town == key).Select(s => s.Key).ToList();
        if (cur.Count == 0) return 0;
        var hours = HoursOf(key, StewardLine + key, Hours.Day);
        int places = EffectiveStewardPlaces(key);
        foreach (ulong id in cur) _stewards.Remove(id);
        foreach (ulong id in cur)
        {
            Shift? next = hours switch
            {
                Hours.Day => StewardsOnShift(key, Shift.Day) < places ? Shift.Day : null,
                Hours.Night => StewardsOnShift(key, Shift.Night) < places ? Shift.Night : null,
                Hours.TwoShifts => StewardsOnShift(key, Shift.Day) < places ? Shift.Day
                    : StewardsOnShift(key, Shift.Night) < places ? Shift.Night : null,
                _ => StewardsOnShift(key, Shift.Always) < places ? Shift.Always : null,
            };
            if (next is { } s) { _stewards[id] = new StewardAssignment(key, s); continue; }
            HandInCurrentJobUniform(world, id, StewardTitleKey);
            DropGiven(world, id);
            _stewardDuty.Remove(id);
            var c = world.LastingIds.Find(new LastingId(id));
            if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
                DropStewardJob(world, slot, cold);
            if (_residents.TryGetValue(id, out var r))
            {
                lost.Add(r.Name);
                TownOf(key).Tell(world.GameHours, $"{r.Name} is no longer a steward: the work takes fewer people");
            }
        }
        return cur.Count;
    }

    int TrimCaptainsToPlaces(World world, string key, List<string> lost)
    {
        var cur = _captains.Where(c => c.Value.Town == key).Select(c => c.Key).ToList();
        if (cur.Count == 0) return 0;
        var hours = HoursOf(key, CaptainLine + key);
        int places = EffectiveCaptainPlaces(key);
        foreach (ulong id in cur) _captains.Remove(id);
        foreach (ulong id in cur)
        {
            Shift? next = hours switch
            {
                Hours.Day => CaptainsOnShift(key, Shift.Day) < places ? Shift.Day : null,
                Hours.Night => CaptainsOnShift(key, Shift.Night) < places ? Shift.Night : null,
                Hours.TwoShifts => CaptainsOnShift(key, Shift.Day) < places ? Shift.Day
                    : CaptainsOnShift(key, Shift.Night) < places ? Shift.Night : null,
                _ => CaptainsOnShift(key, Shift.Always) < places ? Shift.Always : null,
            };
            if (next is { } s) { _captains[id] = new CaptainAssignment(key, s); continue; }
            CleanupRemovedCaptain(world, key, id);
            if (_residents.TryGetValue(id, out var r))
            {
                lost.Add(r.Name);
                TownOf(key).Tell(world.GameHours, $"{r.Name} is no longer a guard captain: the work takes fewer people");
            }
        }
        return cur.Count;
    }

    void CleanupRemovedCaptain(World world, string townKey, ulong id)
    {
        HandInCurrentJobUniform(world, id, CaptainTitleKey);
        ClearGuardTracking(world, id);
        DropGiven(world, id);
        var c = world.LastingIds.Find(new LastingId(id));
        if (!c.IsNone) ReleaseFromMuster(world, c);
        if (_residents.TryGetValue(id, out var res))
        {
            if (!c.IsNone && world.Characters.TryResolveNext(c, out int slot) && world.Characters.Cold(slot) is { } cold)
                HandInGuardUniform(world, cold, res.Home, res.Town);
            if (FindTown(world, res.Town) is { } town)
                MoveCustomWorkerToHomeSquad(world, town, id);
        }
    }

    void StopCaptain(World world, ulong id) => StopCaptainRole(world, id, tell: true);

    void StopCaptainRole(World world, ulong id, bool tell)
    {
        bool removed = _captains.Remove(id, out var cap);
        foreach (var state in _towns.Values)
        {
            if (state.Captain != id) continue;
            state.Captain = 0;
            if (!removed) cap = new CaptainAssignment(state.Key, Shift.Always);
            removed = true;
        }
        if (!removed) return;
        CleanupRemovedCaptain(world, cap.Town, id);
        if (tell && _residents.TryGetValue(id, out var r))
            TownOf(cap.Town).Tell(world.GameHours, $"{r.Name} is no longer a guard captain");
        _dirty = true;
    }

    /// <summary>
    /// Pays built-in Guard Captains at guard shift wages at a day change.
    /// </summary>
    void PayCaptains(World world)
    {
        var table = world.Characters;
        foreach (var (id, cap) in _captains.ToList())
        {
            if (!_residents.TryGetValue(id, out var r) || r.Town != cap.Town) continue;
            var c = world.LastingIds.Find(new LastingId(id));
            if (c.IsNone || !table.TryResolveNext(c, out int slot) || table.Cold(slot) is not { } cold) continue;
            if (!ShouldFiefdomPay(world, id)) continue;
            var state = TownOf(cap.Town);
            int wage = GuardDailyWageOf(state);
            var pay = PayOf(id);
            bool wasUnpaid = pay.Unpaid > 0;
            if (TryPayRoleWage(world, id, cap.Town, wage, pay, world.Squads.Find(cold.SquadId), out _, out bool shouldLeave))
            {
                if (wasUnpaid && pay.Unpaid == 0) state.Tell(world.GameHours, $"guard captain {r.Name} was paid and is back on duty");
                continue;
            }
            if (shouldLeave)
            {
                state.Tell(world.GameHours, pay.Unpaid == 1, $"guard captain {r.Name} left the town: unpaid 1 day running", $"guard captain {r.Name} left the town: unpaid {pay.Unpaid} days running");
                StopCaptainRole(world, id, tell: false);
                _pay.Remove(id);
                Evict(world, c, FiefdomTownEventKind.ResidentLeftUnpaid);
            }
            else if (StoppedUnpaid(id, pay.Unpaid)) state.Tell(world.GameHours, $"guard captain {r.Name} went unpaid and stopped working");
        }
    }

    /// <summary>
    /// Migrates single-slot <see cref="TownState.Steward"/> and resident <see cref="TownState.Captain"/> assignments from older saves into the
    /// built-in Work-tab <see cref="_stewards"/> and <see cref="_captains"/> town roles.
    /// </summary>
    void MigrateLegacyStewardAndCaptain(World world)
    {
        int migratedStewards = 0, migratedCaptains = 0;
        foreach (var (key, state) in _towns)
        {
            if (state.Steward != 0)
            {
                ulong sid = state.Steward;
                if (_residents.TryGetValue(sid, out var sr) && sr.Town == key)
                {
                    if (!_stewards.ContainsKey(sid))
                    {
                        _stewards[sid] = new StewardAssignment(key, Shift.Day);
                        migratedStewards++;
                    }
                    state.Steward = 0;
                }
            }
            if (state.Captain != 0)
            {
                ulong cid = state.Captain;
                if (_residents.TryGetValue(cid, out var cr) && cr.Town == key)
                {
                    if (!_captains.ContainsKey(cid))
                    {
                        // Move resident captain off conflicting roles (such as patrol guard) cleanly into built-in Guard Captain.
                        _patrolGuards.Remove(cid);
                        _gateGuards.Remove(cid);
                        RemoveHolder(cid);
                        _runners.Remove(cid);
                        _farmers.Remove(cid);
                        _jailors.Remove(cid);
                        _traders.Remove(cid);
                        _caravanGuards.Remove(cid);
                        _handlers.Remove(cid);
                        _patrolLeaders.Remove(cid);
                        _roadGuards.Remove(cid);
                        _stewards.Remove(cid);
                        _customJobHolders.Remove(cid);
                        DropGiven(world, cid);
                        _captains[cid] = new CaptainAssignment(key, Shift.Always);
                        if (FindTown(world, key) is { } capTown)
                            MoveCustomWorkerToGuardSquad(world, capTown, cid);
                        migratedCaptains++;
                    }
                    state.Captain = 0;
                }
            }
        }
        if (migratedStewards > 0 || migratedCaptains > 0)
        {
            _dirty = true;
            Log($"migrated {migratedStewards} legacy steward(s) and {migratedCaptains} legacy guard captain(s) to Work-tab town roles");
        }
    }

    void WriteLeadership(BinaryWriter w)
    {
        w.Write(_stewards.Count);
        foreach (var (id, s) in _stewards)
        {
            w.Write(id);
            w.Write(s.Town);
            w.Write((byte)s.Shift);
        }
        w.Write(_captains.Count);
        foreach (var (id, c) in _captains)
        {
            w.Write(id);
            w.Write(c.Town);
            w.Write((byte)c.Shift);
        }
    }

    void ReadLeadership(BinaryReader r)
    {
        _stewards.Clear();
        _captains.Clear();
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            ulong id = r.ReadUInt64();
            string town = r.ReadString();
            var shift = (Shift)r.ReadByte();
            if (id != 0 && !string.IsNullOrEmpty(town)) _stewards[id] = new StewardAssignment(town, shift);
        }
        for (int n = r.ReadInt32(); n > 0; n--)
        {
            ulong id = r.ReadUInt64();
            string town = r.ReadString();
            var shift = (Shift)r.ReadByte();
            if (id != 0 && !string.IsNullOrEmpty(town)) _captains[id] = new CaptainAssignment(town, shift);
        }
    }

    void HashLeadership(ref StateHasher hasher)
    {
        hasher.Add(_stewards.Count + 1481);
        foreach (var (id, s) in _stewards)
        {
            hasher.Add(id);
            hasher.Add(Rng.StableHash(s.Town));
            hasher.Add((int)s.Shift + 1483);
        }
        hasher.Add(_captains.Count + 1487);
        foreach (var (id, c) in _captains)
        {
            hasher.Add(id);
            hasher.Add(Rng.StableHash(c.Town));
            hasher.Add((int)c.Shift + 1489);
        }
    }
}
