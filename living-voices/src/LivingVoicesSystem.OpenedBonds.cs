using System.Linq;
using Meitou.Simulation;
using Meitou.Simulation.Factions;

namespace LivingVoices;

/// <summary>
/// Unnamed NPCs another mod opened for bonds (<see cref="LivingVoicesApi.AllowBonds"/>). They pass the bond gate like a named
/// individual, but <see cref="IsNamedIndividual"/> stays false for them: they still never introduce themselves, and nobody
/// speaks of them by a generic title such as "Bar Thug".
/// </summary>
public sealed partial class LivingVoicesSystem
{
    /// <summary>The most unnamed characters that can be open for bonds at once in one world.</summary>
    internal const int MaxOpenedForBonds = 256;
    const int OpenedPruneEvery = DecayEvery * 10;

    // Sorted, so the save, the hash and every walk over it have the same order on every machine.
    readonly SortedSet<ulong> _openedForBonds = [];

    internal int OpenedForBondsCount => _openedForBonds.Count;

    /// <summary>A named individual, or an unnamed one another mod opened for bonds. Animals are the caller's to exclude.</summary>
    internal bool CanHoldBonds(CharacterCold cold) =>
        IsNamedIndividual(cold)
        || (_openedForBonds.Count > 0 && !cold.LastingId.IsNone && _openedForBonds.Contains(cold.LastingId.Value));

    /// <summary>Whether the bonds of someone in a conversation count there: a named speaker or an opened unnamed one.</summary>
    bool BondsCount(ulong lid, bool named) => named || _openedForBonds.Contains(lid);

    /// <summary>Opened for bonds and still not a named individual, so no line may speak of them by name.</summary>
    bool IsOpenedUnnamed(ulong lid, CharacterCold? cold) =>
        _openedForBonds.Contains(lid) && (cold is null || !IsNamedIndividual(cold));

    internal bool AllowBonds(World world, ulong lastingId)
    {
        if (lastingId == 0) return false;
        if (LoadedCold(world, lastingId) is not { } cold || SquadRegistry.IsAnimal(cold) || string.IsNullOrWhiteSpace(cold.Name)) return false;
        if (IsNamedIndividual(cold) || _openedForBonds.Contains(lastingId)) return true;
        if (cold.Medical is { Dead: true }) return false;
        if (_openedForBonds.Count >= MaxOpenedForBonds)
        {
            PruneOpenedForBonds(world);
            if (_openedForBonds.Count >= MaxOpenedForBonds) return false;
        }
        _openedForBonds.Add(lastingId);
        RememberCharacterIdentity(world, lastingId, cold);
        _dirty = true;
        return true;
    }

    internal bool DisallowBonds(World world, ulong lastingId)
    {
        if (!_openedForBonds.Contains(lastingId)) return false;
        // Someone who became a named individual since (recruited, say) keeps their bonds: only the slot goes.
        if (LoadedCold(world, lastingId) is { } cold && IsNamedIndividual(cold)) _openedForBonds.Remove(lastingId);
        else CloseForBonds(lastingId);
        _dirty = true;
        return true;
    }

    static CharacterCold? LoadedCold(World world, ulong lid)
    {
        var cid = world.LastingIds.Find(new LastingId(lid));
        return !cid.IsNone && world.Characters.TryResolveNext(cid, out int slot) ? world.Characters.Cold(slot) : null;
    }

    /// <summary>Frees the slot and drops their bonds both ways, as the load would for any unnamed character.</summary>
    void CloseForBonds(ulong lid)
    {
        _openedForBonds.Remove(lid);
        _knownNames.Remove(lid);
        if (!_kinship.HasAnyKinOrPartnerLink(lid))
            _kinship.MarkRevived(lid);
        if (_bonds.Count == 0) return;
        var drop = new List<(ulong, ulong)>();
        foreach (var key in _bonds.Keys)
            if (key.Observer == lid || key.Target == lid) drop.Add(key);
        for (int i = 0; i < drop.Count; i++) _bonds.Remove(drop[i]);
    }

    /// <summary>
    /// Frees the slots nobody needs any more: of those who became named individuals (their bonds stay), and of the dead and the
    /// gone for good once no living character holds a bond toward them.
    /// </summary>
    internal void PruneOpenedForBonds(World world)
    {
        if (_openedForBonds.Count == 0) return;
        var kept = world.LastingIds.KeptIds();
        bool Living(ulong lid) =>
            !_kinship.IsDeceased(lid)
            && kept.Contains(new LastingId(lid))
            && LoadedCold(world, lid) is not { Medical: { Dead: true } };

        var held = new HashSet<ulong>();
        foreach (var (obs, tgt) in _bonds.Keys)
            if (_openedForBonds.Contains(tgt) && !held.Contains(tgt) && Living(obs)) held.Add(tgt);

        int freed = 0;
        foreach (ulong lid in _openedForBonds.ToArray())
        {
            if (LoadedCold(world, lid) is { } cold && IsNamedIndividual(cold)) _openedForBonds.Remove(lid);
            else if (!held.Contains(lid) && !Living(lid)) CloseForBonds(lid);
            else continue;
            freed++;
        }
        if (freed == 0) return;
        _dirty = true;
        Log($"Freed {freed} opened character slot(s); {_openedForBonds.Count} of {MaxOpenedForBonds} in use.");
    }
}
