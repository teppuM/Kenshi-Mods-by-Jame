using Meitou.Data;
using Meitou.Data.Characters;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Data.Gameplay.Combat;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Population;

namespace Fiefdom;

public sealed partial class FiefdomSystem
{
    /// <summary>
    /// Minimum Martial Arts skill required before a guard counts as a Martial Arts specialist and skips automatic weapon arming.
    /// </summary>
    internal const float MartialArtsSpecialistMinSkill = 20f;

    /// <summary>
    /// Minimum Crossbows skill required before a guard will pick a crossbow over melee weapons (when Crossbows is also their highest weapon skill).
    /// </summary>
    internal const float CrossbowSpecialistMinSkill = 15f;

    /// <summary>
    /// Ordered combat armor slots considered by automatic guard armor equipping (vital protection first; backpacks and belts excluded).
    /// </summary>
    internal static readonly string[] GuardArmourSlots = ["armour", "head", "legs", "shirt", "boots"];

    /// <summary>
    /// Vanilla melee weapon skills scanned when identifying a guard's strongest weapon category and checking Martial Arts specialization.
    /// </summary>
    static readonly StatsEnumerated[] MeleeWeaponSkills =
    [
        StatsEnumerated.Katanas,
        StatsEnumerated.Sabres,
        StatsEnumerated.Hackers,
        StatsEnumerated.HeavyWeapons,
        StatsEnumerated.Blunt,
        StatsEnumerated.Polearms,
    ];

    /// <summary>
    /// Cached combat record database (weapons, manufacturers, weapon models, armours, crossbows, constants) keyed to <see cref="_data"/>.<c>Db</c>.
    /// </summary>
    GameDatabase? _cachedCombatSourceDb;
    CombatDatabase? _cachedCombatDb;
    StatsEnumerated[]? _cachedModWeaponSkills;

    CombatDatabase GetCombatDb()
    {
        if (ReferenceEquals(_cachedCombatSourceDb, _data.Db) && _cachedCombatDb is not null)
            return _cachedCombatDb;
        _cachedCombatDb = CombatDatabase.From(_data.Db);
        _cachedCombatSourceDb = _data.Db;
        _cachedModWeaponSkills = null;
        return _cachedCombatDb;
    }

    StatsEnumerated[] GetModWeaponSkills(CombatDatabase combat)
    {
        if (_cachedModWeaponSkills is not null) return _cachedModWeaponSkills;
        var found = new HashSet<StatsEnumerated>();
        foreach (var w in combat.Weapons)
        {
            if (string.IsNullOrEmpty(w.ModSkill)) continue;
            var stat = WeaponInstance.SkillOf(w);
            if (stat is not (StatsEnumerated.None or StatsEnumerated.MartialArts or StatsEnumerated.Crossbows or StatsEnumerated.Turrets)
                && Array.IndexOf(MeleeWeaponSkills, stat) < 0)
                found.Add(stat);
        }
        _cachedModWeaponSkills = found.Count == 0 ? [] : [.. found];
        return _cachedModWeaponSkills;
    }

    /// <summary>
    /// Any ready weapon (melee weapon or crossbow) carried on the back or hip, preferring the primary <c>back</c> slot first.
    /// </summary>
    internal static ItemInstance? GuardReadyWeapon(Inventory inv)
    {
        var items = inv.Items;
        for (int i = 0; i < items.Count; i++)
            if (items[i].Section == "back" && IsWeaponItem(items[i])) return items[i];
        for (int i = 0; i < items.Count; i++)
            if (items[i].Section == "hip" && IsWeaponItem(items[i])) return items[i];
        return null;
    }

    static bool HasIncinerateBack(Inventory inv)
    {
        var items = inv.Items;
        for (int i = 0; i < items.Count; i++)
            if (items[i].TagOf(ModId) == IncinerateBackTag) return true;
        return false;
    }

    /// <summary>
    /// Whether <paramref name="item"/> is an equippable melee weapon or crossbow.
    /// </summary>
    internal static bool IsWeaponItem(ItemInstance item) =>
        item.ItemFunction == 5 || item.Type is FcsRecordType.Weapon or FcsRecordType.Crossbow;

    /// <summary>
    /// Whether <paramref name="cold"/> is a dedicated Martial Arts specialist: Martial Arts is at least <see cref="MartialArtsSpecialistMinSkill"/>
    /// and strictly higher than every melee weapon skill, Crossbows, and any registered custom weapon skill.
    /// </summary>
    internal static bool IsMartialArtsSpecialist(CharacterCold cold, IReadOnlyList<StatsEnumerated>? extraWeaponSkills = null)
    {
        if (cold.Stats is not { } stats) return false;
        float ma = stats.Stored(StatsEnumerated.MartialArts);
        if (ma < MartialArtsSpecialistMinSkill) return false;
        float bestWeapon = BestWeaponSkillValue(stats, extraWeaponSkills);
        return ma > bestWeapon;
    }

    /// <summary>
    /// Highest non-unarmed weapon skill on <paramref name="stats"/> (vanilla melee categories, Crossbows, and any custom weapon mod skills).
    /// </summary>
    internal static float BestWeaponSkillValue(CharacterStats stats, IReadOnlyList<StatsEnumerated>? extraWeaponSkills = null)
    {
        float best = stats.Stored(StatsEnumerated.Crossbows);
        for (int i = 0; i < MeleeWeaponSkills.Length; i++)
        {
            float v = stats.Stored(MeleeWeaponSkills[i]);
            if (v > best) best = v;
        }
        if (extraWeaponSkills is not null)
        {
            for (int i = 0; i < extraWeaponSkills.Count; i++)
            {
                float v = stats.Stored(extraWeaponSkills[i]);
                if (v > best) best = v;
            }
        }
        return best;
    }

    /// <summary>
    /// Highest melee weapon skill on <paramref name="stats"/> (vanilla melee categories plus any custom melee weapon mod skills).
    /// </summary>
    internal static float BestMeleeSkillValue(CharacterStats stats, IReadOnlyList<StatsEnumerated>? extraWeaponSkills = null)
    {
        float best = 0f;
        for (int i = 0; i < MeleeWeaponSkills.Length; i++)
        {
            float v = stats.Stored(MeleeWeaponSkills[i]);
            if (v > best) best = v;
        }
        if (extraWeaponSkills is not null)
        {
            for (int i = 0; i < extraWeaponSkills.Count; i++)
            {
                float v = stats.Stored(extraWeaponSkills[i]);
                if (v > best) best = v;
            }
        }
        return best;
    }

    /// <summary>
    /// Whether <paramref name="cold"/> is an organic Martial Arts specialist who benefits from fist-protection armor (non-robot race and at least one
    /// non-prosthetic arm; robots and double-prosthetic arms do not take punch self-damage).
    /// </summary>
    internal static bool NeedsFistProtection(CharacterCold cold, IReadOnlyList<StatsEnumerated>? extraWeaponSkills = null)
    {
        if (!IsMartialArtsSpecialist(cold, extraWeaponSkills)) return false;
        if (cold.Race is { IsRobot: true }) return false;
        if (cold.Medical is { } med
            && med.LimbPart(0) is { Limb: LimbState.Replaced }
            && med.LimbPart(1) is { Limb: LimbState.Replaced })
            return false;
        return true;
    }

    /// <summary>
    /// Combined worn fist injury multiplier across <paramref name="inv"/>'s equipped armor, optionally excluding <paramref name="excludeSlot"/>.
    /// </summary>
    internal static float CurrentFistInjuryMult(Inventory inv, CombatDatabase combat, string? excludeSlot = null)
    {
        float mult = 1f;
        foreach (var item in inv.Items)
        {
            if (item.Type != FcsRecordType.Armour || !InventoryCommands.IsEquipmentSection(item.Section)) continue;
            if (excludeSlot is not null && item.Section == excludeSlot) continue;
            if (combat.Armour(item.Record) is { } ad)
                mult *= Math.Clamp(ad.FistInjuryMult, 0f, 1f);
        }
        return mult;
    }

    /// <summary>
    /// Whether upgrading <paramref name="current"/> to <paramref name="candidate"/> in <paramref name="slotName"/> would strip an organic Martial
    /// Arts specialist's fist protection (preventing Pass 2 armor upgrades from undoing Pass 1 fist-protection equipping in a churn loop).
    /// </summary>
    internal static bool WouldDegradeRequiredFistProtection(CharacterCold cold, Inventory inv, string slotName, ItemInstance current,
        ItemInstance candidate, CombatDatabase combat, IReadOnlyList<StatsEnumerated>? extraWeaponSkills)
    {
        if (!NeedsFistProtection(cold, extraWeaponSkills)) return false;
        float curFist = Math.Clamp(combat.Armour(current.Record)?.FistInjuryMult ?? 1f, 0f, 1f);
        float candFist = Math.Clamp(combat.Armour(candidate.Record)?.FistInjuryMult ?? 1f, 0f, 1f);
        if (candFist <= curFist + 0.01f) return false;
        float otherMult = CurrentFistInjuryMult(inv, combat, excludeSlot: slotName);
        if (otherMult <= 0.25f) return false;
        return otherMult * candFist > 0.25f || (curFist < 1f && candFist > curFist + 0.01f);
    }

    /// <summary>
    /// Whether <paramref name="item"/> fits upright into at least one open weapon section (<c>back</c> or <c>hip</c>) on <paramref name="cold"/>.
    /// </summary>
    static bool FitsWeaponSection(CharacterCold cold, ItemInstance item)
    {
        if (item.AttachSlot != (int)AttachSlot.Weapon) return false;
        if (!item.WearableBy(cold.Race?.StringId, false)) return false;
        var (w, h) = UprightItemSize(item);
        if (w <= 0 || h <= 0) return false;
        var back = InventoryCommands.SectionSize("back");
        if (w <= back.Width && h <= back.Height && !InventoryCommands.SectionClosedFor(cold, "back", item)) return true;
        var hip = InventoryCommands.SectionSize("hip");
        return w <= hip.Width && h <= hip.Height && !InventoryCommands.SectionClosedFor(cold, "hip", item);
    }

    /// <summary>
    /// Scores melee weapon or crossbow <paramref name="item"/> for guard <paramref name="cold"/> using Kenshi's combat damage, weapon skill affinity,
    /// and Strength-vs-combat-weight swing speed math. Returns a negative value when the weapon is unsuitable or unusable.
    /// </summary>
    internal static float ScoreWeaponForGuard(CharacterCold cold, ItemInstance item, CombatDatabase combat, GameDatabase db,
        IReadOnlyList<StatsEnumerated>? extraWeaponSkills, bool hasMatchingCrossbowAmmo)
    {
        if (cold.Stats is not { } stats) return -1f;
        if (item.LockedOn || item.Death || item.Contents is not null || item.Quantity <= 0) return -1f;
        if (!FitsWeaponSection(cold, item)) return -1f;

        if (item.Type == FcsRecordType.Crossbow)
        {
            float xbowSkill = stats.Stored(StatsEnumerated.Crossbows);
            float bestMelee = BestMeleeSkillValue(stats, extraWeaponSkills);
            if (xbowSkill < CrossbowSpecialistMinSkill || xbowSkill <= bestMelee || !hasMatchingCrossbowAmmo)
                return -1f;
            if (combat.Crossbow(item.Record) is not { } xd) return -1f;
            float q = Math.Clamp(item.Level * 0.01f, 0f, 1f);
            float dmgMin = WeaponStats.Lerp(q, xd.PierceDamageMin0, xd.PierceDamageMin1);
            float dmgMax = WeaponStats.Lerp(q, xd.PierceDamageMax0, xd.PierceDamageMax1);
            float avgDmg = MathF.Max(1f, 0.5f * (dmgMin + dmgMax));
            float reload = MathF.Max(0.8f, WeaponStats.Lerp(q, xd.ReloadTimeMin0, xd.ReloadTimeMin1));
            float dps = avgDmg / reload;
            float skillFactor = 1f + Math.Clamp(xbowSkill, 0f, 100f) * 0.015f;
            return dps * skillFactor * 2.5f + item.Level * 0.15f;
        }

        if (item.Type != FcsRecordType.Weapon) return -1f;
        if (combat.Weapon(item.Record) is not { } wd || wd.IsUnarmed) return -1f;

        var maker = (!string.IsNullOrEmpty(item.CompanyId) ? combat.Manufacturer(item.CompanyId) : null) ?? WeaponManufacturer.Neutral;
        var mat = (!string.IsNullOrEmpty(item.MaterialId) ? combat.WeaponMaterial(item.MaterialId) : null) ?? WeaponMaterial.None;
        float quality = Math.Clamp(item.Level * 0.01f, 0f, 1f);
        var ws = WeaponStats.Compute(quality, wd, maker, mat, combat.Constants);

        float strength = MathF.Max(1f, stats.Stored(StatsEnumerated.Strength));
        float dex = MathF.Max(1f, stats.Stored(StatsEnumerated.Dexterity));
        var weaponSkillStat = WeaponInstance.SkillOf(wd);
        float skill = weaponSkillStat != StatsEnumerated.None ? MathF.Max(0f, stats.Stored(weaponSkillStat)) : 0f;
        float bestMeleeSkill = BestMeleeSkillValue(stats, extraWeaponSkills);

        float cut = MathF.Max(0f, DamageFormulas.Cut(skill, dex, ws, combat.Constants));
        float blunt = MathF.Max(0f, DamageFormulas.Blunt(skill, strength, ws, combat.Constants));
        float rawDamage = cut + blunt;
        if (rawDamage <= 0.01f) rawDamage = MathF.Max(1f, (ws.CutMultiplier + ws.BluntMultiplier) * 20f);

        // Exact combat weight rule (max(weightKg * weightMod, 40 * bluntMult)): penalize heavy weapons that exceed the guard's Strength.
        float combatWeight = MathF.Max(wd.WeightKg * maker.WeightMod, 40f * ws.BluntMultiplier);
        const float diffMax = 1f;
        const float diff1x = 20f;
        const float minStrengthXpMult = 0.1f;
        float rawRatio = minStrengthXpMult + Math.Clamp((combatWeight - strength) / diff1x, 0f, diffMax);
        float speedLoss = Math.Clamp(rawRatio / diffMax, 0f, 1f);
        float swingSpeed = 0.5f + 0.5f * (1f - speedLoss);

        // Additional steep usability penalty if weapon combat weight substantially exceeds the guard's Strength (prevents weak guards grabbing giant Heavy weapons).
        float overweightPenalty = 1f;
        if (combatWeight > strength * 1.10f)
        {
            float deficit = (combatWeight - strength) / MathF.Max(10f, combatWeight);
            overweightPenalty = Math.Clamp(1f - deficit * 0.85f, 0.15f, 1f);
        }

        // Skill affinity: strongly reward matching the guard's best trained weapon skill while still letting much higher grade usable weapons win.
        float skillAffinity = 1f;
        if (bestMeleeSkill >= 10f)
        {
            float rel = Math.Clamp((skill + 5f) / (bestMeleeSkill + 5f), 0.25f, 1.0f);
            skillAffinity = 0.55f + 0.65f * rel; // ranges ~0.71 for untrained category up to 1.20 for their best category
        }
        else
        {
            skillAffinity = 1f + skill * 0.01f;
        }

        float modBonus = 1f
            + Math.Clamp(ws.AttackMod + ws.DefenceMod * 0.75f, -15f, 15f) * 0.015f
            + Math.Clamp(wd.ArmourPenetration, -0.4f, 0.5f) * 0.20f;
        float reachBonus = 1f + Math.Clamp(wd.Length, 0, 35) * 0.003f;

        float score = rawDamage * swingSpeed * overweightPenalty * skillAffinity * modBonus * reachBonus;
        // Tiny deterministic tie-breaker favoring higher quality grade and higher value.
        score += item.Level * 0.04f;
        return score;
    }

    /// <summary>
    /// Scores armor piece <paramref name="item"/> for guard <paramref name="cold"/>, factoring in slot coverage, cut/blunt/pierce defense,
    /// cut resistance efficiency, combat modifiers, Strength vs heavy armor weight, Martial Arts fist protection / dodge needs, and local harmful weather.
    /// Returns a negative value if the guard cannot legally wear the item.
    /// </summary>
    internal static float ScoreArmourForGuard(CharacterCold cold, ItemInstance item, CombatDatabase combat, string? ownFactionRecordId,
        IReadOnlySet<WeatherAffecting>? townHarms, IReadOnlyList<StatsEnumerated>? extraWeaponSkills)
    {
        if (item.Type != FcsRecordType.Armour || item.ItemFunction != 6) return -1f;
        if (item.LockedOn || LockSystem.IsShackles(item) || item.Death || item.Contents is not null || item.Quantity <= 0) return -1f;
        string section = item.EquipmentSection;
        if (Array.IndexOf(GuardArmourSlots, section) < 0) return -1f;
        // Skip foreign faction uniform/disguise armor so guards do not trigger Uniform Theft or disguise reactions.
        if (item.Uniform.Length > 0 && !string.Equals(item.Uniform, ownFactionRecordId, StringComparison.Ordinal))
            return -1f;
        if (InventoryCommands.SectionClosedFor(cold, section, item)) return -1f;
        if (!item.WearableBy(cold.Race?.StringId, false)) return -1f;
        if (combat.Armour(item.Record) is not { } ad) return -1f;

        bool graded = ArmourPiece.Graded(ad, item.Level);
        float quality = ArmourPiece.QualityOf(ad, item.Level);
        var piece = ArmourPiece.Create(ad, quality, graded);

        // Weighted coverage score (chest/head/stomach weigh slightly more than limbs; fallback 0.5 when a record lists no parts).
        float covSum = 0f;
        if (ad.Coverage.Count > 0)
        {
            for (int i = 0; i < ad.Coverage.Count; i++)
            {
                var c = ad.Coverage[i];
                float partW = c.PartStringId == ArmourData.ChestPartId ? 1.35f : 1.0f;
                covSum += Math.Clamp(c.Percent, 0, 100) * 0.01f * partW;
            }
        }
        else
        {
            covSum = 0.45f;
        }

        // Protection quality: effective cut mitigation (accounting for cut-into-stun), blunt defense, and pierce defense.
        float cutEff = 1f - Math.Clamp(piece.CutIntoStun, 0f, 1f) * 0.5f;
        float defRating = piece.CutDefence * 100f * cutEff
            + piece.BluntDefence * 85f
            + Math.Clamp(piece.PierceDefence, 0f, 120f) * 0.35f;
        float score = defRating * MathF.Max(0.25f, covSum);

        // Combat stat modifiers.
        score += ad.CombatAttackBonus * 2.5f + ad.CombatDefenceBonus * 2.5f + ad.CombatSkillBonus * 2.5f;
        score += (piece.CombatSpeed - 1f) * 45f;
        score += (ad.DexterityMult - 1f) * 35f;
        score += (ad.DamageOutputMult > 0f && ad.DamageOutputMult != 1f ? (ad.DamageOutputMult - 1f) * 50f : 0f);
        score += (piece.Athletics - 1f) * 20f;

        // Weight vs Strength: avoid crushing low-Strength guards with 25-40 kg heavy plate when lighter armor is available.
        float weight = ad.WeightAt(item.Level) ?? ad.WeightKg;
        float strength = cold.Stats is { } st ? MathF.Max(1f, st.Stored(StatsEnumerated.Strength)) : 20f;
        if (weight > 0f && strength < 30f && ad.Class == ArmourClass.Heavy)
        {
            float penalty = Math.Clamp((30f - strength) / 30f, 0f, 1f) * Math.Clamp(weight * 0.9f, 0f, 35f);
            score -= penalty;
        }

        // Martial Arts specialist preferences: prioritize fist protection (for organic hands), unarmed bonuses, and dodge mobility.
        bool isMa = IsMartialArtsSpecialist(cold, extraWeaponSkills);
        if (isMa)
        {
            if (NeedsFistProtection(cold, extraWeaponSkills) && ad.FistInjuryMult < 1f)
                score += (1f - Math.Clamp(ad.FistInjuryMult, 0f, 1f)) * 140f;
            score += ad.UnarmedBonus * 6f;
            score += (ad.DodgeMult - 1f) * 65f;
            if (ad.Class == ArmourClass.Heavy) score -= 45f;
        }

        // Crossbow specialist preferences: avoid vision/ranged penalties and lightly favor ranged bonuses.
        if (cold.Stats is { } xst && xst.Stored(StatsEnumerated.Crossbows) >= CrossbowSpecialistMinSkill
            && xst.Stored(StatsEnumerated.Crossbows) > BestMeleeSkillValue(xst, extraWeaponSkills))
        {
            score += ad.PerceptionBonus * 3.5f + (ad.RangedSkillMult - 1f) * 55f;
        }

        // Modest weather-protection tie-breaker when the town's region has harmful weather and the guard's race is not immune.
        if (townHarms is { Count: > 0 } && ad.WeatherProtectionAmount > 0f && ad.WeatherProtection.Count > 0)
        {
            int matched = 0;
            foreach (var h in townHarms)
            {
                if (cold.Race is { } race && race.ImmuneTo(h)) continue;
                if (ad.Protects(h)) matched++;
            }
            if (matched > 0)
                score += matched * Math.Clamp(ad.WeatherProtectionAmount, 0f, 1f) * 18f;
        }

        // Ensure any valid, wearable armor piece beats an empty slot (always > 0 even for light cloth with small combat penalties).
        score = MathF.Max(1f, score + item.Level * 0.08f);
        return score;
    }

    /// <summary>
    /// Whether <paramref name="candidate"/> is a worthwhile weapon upgrade over <paramref name="current"/> (with hysteresis to prevent churn).
    /// </summary>
    internal static bool IsWeaponUpgrade(ItemInstance current, float currentScore, ItemInstance candidate, float candidateScore)
    {
        if (candidateScore <= 0f) return false;
        if (currentScore <= 0f) return true;
        if (string.Equals(current.Record, candidate.Record, StringComparison.Ordinal) && candidate.GearLevel > current.GearLevel)
            return candidateScore > currentScore;
        return candidateScore >= currentScore * 1.10f && candidateScore >= currentScore + 0.75f;
    }

    /// <summary>
    /// Whether <paramref name="candidate"/> is a worthwhile armor upgrade over <paramref name="current"/> (with hysteresis to prevent churn).
    /// </summary>
    internal static bool IsArmourUpgrade(ItemInstance current, float currentScore, ItemInstance candidate, float candidateScore)
    {
        if (candidateScore <= 0f) return false;
        if (currentScore <= 0f) return true;
        if (string.Equals(current.Record, candidate.Record, StringComparison.Ordinal) && candidate.GearLevel > current.GearLevel)
            return candidateScore > currentScore;
        return candidateScore >= currentScore * 1.12f && candidateScore >= currentScore + 1.5f;
    }

    /// <summary>
    /// Effective active uniform entries for guard <paramref name="id"/> in <paramref name="state"/> (matching <see cref="StepGuardArmory"/> and
    /// <see cref="StepJobUniforms"/> precedence: custom job uniform, Guard Captain uniform, gate guard uniform, town guard uniform).
    /// </summary>
    IReadOnlyList<string> ActiveGuardUniformEntries(TownState state, ulong id)
    {
        if (_customJobHolders.TryGetValue(id, out var cjId)
            && state.JobUniforms.TryGetValue(CustomJobLine + cjId, out var cjU) && cjU.Count > 0)
            return cjU;
        if (_captains.ContainsKey(id)
            && state.JobUniforms.TryGetValue(CaptainTitleKey, out var capU) && capU.Count > 0)
            return capU;
        if (IsGateGuard(id)
            && state.JobUniforms.TryGetValue(GateGuardUniformKey, out var gateU) && gateU.Count > 0)
            return gateU;
        return state.Uniform;
    }

    /// <summary>Parses the "slot|record" uniform entries once per list per guard-gear step instead of once per guard and slot.</summary>
    sealed class UniformEntryCache
    {
        static readonly (string Slot, string Record)[] NoEntries = [];
        readonly Dictionary<IReadOnlyList<string>, List<(string Slot, string Record)>> _parsed = new(ReferenceEqualityComparer.Instance);

        internal IReadOnlyList<(string Slot, string Record)> Get(IReadOnlyList<string>? entries)
        {
            if (entries is null || entries.Count == 0) return NoEntries;
            if (_parsed.TryGetValue(entries, out var cached)) return cached;
            var list = new List<(string Slot, string Record)>(entries.Count);
            for (int i = 0; i < entries.Count; i++)
            {
                string entry = entries[i];
                int bar = entry.IndexOf('|');
                if (bar > 0) list.Add((entry[..bar], entry[(bar + 1)..]));
            }
            _parsed[entries] = list;
            return list;
        }
    }

    /// <summary>One storage box the guard gear step may draw from, with its relevant items cached until its stock changes.</summary>
    sealed class GuardGearSource(string id, Inventory stock, string label)
    {
        internal readonly string Id = id;
        internal readonly Inventory Stock = stock;
        internal readonly string Label = label;
        internal readonly List<ItemInstance> Weapons = [];
        internal readonly List<ItemInstance>[] ArmourBySlot = [[], [], [], [], []];
        internal readonly List<ItemInstance> Armour = [];
        bool _dirty = true;

        internal void MarkDirty() => _dirty = true;

        internal GuardGearSource Ensure()
        {
            if (!_dirty) return this;
            _dirty = false;
            Weapons.Clear();
            Armour.Clear();
            for (int i = 0; i < ArmourBySlot.Length; i++) ArmourBySlot[i].Clear();
            var items = Stock.Items;
            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                if (IsWeaponItem(it)) Weapons.Add(it);
                if (it.Type == FcsRecordType.Armour)
                {
                    Armour.Add(it);
                    int slot = Array.IndexOf(GuardArmourSlots, it.EquipmentSection);
                    if (slot >= 0) ArmourBySlot[slot].Add(it);
                }
            }
            return this;
        }
    }

    /// <summary>
    /// Whether guard <paramref name="inv"/> is already wearing their active uniform piece in <paramref name="slotName"/> (so auto-gear leaves it alone).
    /// When a uniform specifies a piece for <paramref name="slotName"/> that the guard does NOT currently wear (because it was out of stock when
    /// <see cref="StepGuardArmory"/> just ran), returns false so auto-gear may equip a temporary fallback until the uniform piece arrives.
    /// </summary>
    static bool WearingActiveUniformInSlot(Inventory inv, IReadOnlyList<(string Slot, string Record)> activeUniform, string slotName)
    {
        for (int i = 0; i < activeUniform.Count; i++)
        {
            var (slot, record) = activeUniform[i];
            if (slot == slotName && UniformPieceOn(inv, slot, record) is not null)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Counts how many living members of <paramref name="town"/> currently lack each exact uniform record (guards, workers, slaves) so automatic
    /// guard gear equipping never takes the last copy reserved for an active uniform.
    /// </summary>
    Dictionary<string, int> CollectUniformDeficits(World world, PlayerTown town, TownState state, UniformEntryCache uniformEntries)
    {
        var deficits = new Dictionary<string, int>(StringComparer.Ordinal);
        bool anyUniform = state.Uniform.Count > 0 || state.JobUniforms.Count > 0;
        if (!anyUniform) return deficits;

        var table = world.Characters;
        void AddMissing(CharacterCold cold, ulong id, IReadOnlyList<(string Slot, string Record)> entries)
        {
            if (entries.Count == 0 || cold.Inventory is not { } inv) return;
            for (int i = 0; i < entries.Count; i++)
            {
                var (slotName, record) = entries[i];
                if (UniformPieceOn(inv, slotName, record) is not null) continue;
                if (!CanWear(cold, id, slotName, record)) continue;
                deficits[record] = deficits.GetValueOrDefault(record) + 1;
            }
        }

        var seen = new HashSet<ulong>();
        foreach (var squad in AllGuardSquads(world, town))
        {
            foreach (var member in squad.Members)
            {
                if (!table.TryResolveNext(member, out int slot) || !table.Next[slot].Alive) continue;
                if (table.Cold(slot) is not { LastingId.IsNone: false, Medical.Dead: false } cold || cold.Faction != town.Owner) continue;
                ulong id = cold.LastingId.Value;
                if (!IsGuardOrCustomGuard(id) || !seen.Add(id)) continue;
                AddMissing(cold, id, uniformEntries.Get(ActiveGuardUniformEntries(state, id)));
            }
        }

        if (state.JobUniforms.Count > 0)
        {
            foreach (var (id, resident) in _residents)
            {
                if (resident.Town != state.Key || IsGuard(id) || !seen.Add(id)) continue;
                if (JobUniformKeyOf(world, id) is not { } jobKey) continue;
                if (!state.JobUniforms.TryGetValue(jobKey, out var entries) || entries.Count == 0) continue;
                var c = world.LastingIds.Find(new LastingId(id));
                if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
                if (table.Cold(slot) is not { Medical.Dead: false } cold || cold.Faction != town.Owner) continue;
                AddMissing(cold, id, uniformEntries.Get(entries));
            }
            if (state.JobUniforms.TryGetValue(SlaveUniformKey, out var slaveEntries) && slaveEntries.Count > 0)
            {
                var parsedSlaves = uniformEntries.Get(slaveEntries);
                foreach (var (sid, rec) in _slaves)
                {
                    if (rec.Town != state.Key || rec.Gladiator) continue;
                    var c = world.LastingIds.Find(new LastingId(sid));
                    if (c.IsNone || !table.TryResolveNext(c, out int slot) || !table.Next[slot].Alive) continue;
                    if (table.Cold(slot) is not { Medical.Dead: false } cold || cold.SlaveState != 1 || cold.SlaveOwner != town.Owner) continue;
                    AddMissing(cold, sid, parsedSlaves);
                }
            }
        }

        return deficits;
    }

    readonly Dictionary<string, HashSet<string>?> _crossbowAmmoCache = new(StringComparer.Ordinal);

    /// <summary>
    /// Collects all usable ammo record ids for crossbow record <paramref name="crossbowRecord"/> from the game database.
    /// </summary>
    HashSet<string>? CrossbowAmmoRecordsOf(string crossbowRecord)
    {
        if (_crossbowAmmoCache.TryGetValue(crossbowRecord, out var cached)) return cached;
        HashSet<string>? set = null;
        if (_data.Db.Find(crossbowRecord) is { Type: FcsRecordType.Crossbow } rec)
        {
            foreach (var r in rec.GetReferences("ammo"))
                if (!string.IsNullOrEmpty(r.TargetStringId)) (set ??= new(StringComparer.Ordinal)).Add(r.TargetStringId);
            foreach (var r in rec.GetReferences("meitou ammo"))
                if (!string.IsNullOrEmpty(r.TargetStringId)) (set ??= new(StringComparer.Ordinal)).Add(r.TargetStringId);
        }
        _crossbowAmmoCache[crossbowRecord] = set;
        return set;
    }

    bool HasMatchingCrossbowAmmo(Inventory guardInv, string crossbowRecord, IReadOnlyList<GuardGearSource> sources)
    {
        var ammo = CrossbowAmmoRecordsOf(crossbowRecord);
        if (ammo is null || ammo.Count == 0) return false;
        if (CountBoltCharges(guardInv, ammo) > 0f) return true;
        for (int i = 0; i < sources.Count; i++)
        {
            var items = sources[i].Stock.Items;
            for (int k = 0; k < items.Count; k++)
            {
                var it = items[k];
                if (it.Quantity > 0 && it.Charges > 0f && ammo.Contains(it.Record))
                    return true;
            }
        }
        return false;
    }

    void TopUpCrossbowBoltsFromSources(Inventory guardInv, string crossbowRecord, IReadOnlyList<GuardGearSource> sources)
    {
        var ammo = CrossbowAmmoRecordsOf(crossbowRecord);
        if (ammo is null || ammo.Count == 0) return;
        if (CountBoltCharges(guardInv, ammo) >= 20f) return;
        int movedQuivers = 0;
        for (int i = 0; i < sources.Count && movedQuivers < 2; i++)
        {
            var stock = sources[i].Stock;
            for (int k = stock.Items.Count - 1; k >= 0 && movedQuivers < 2; k--)
            {
                var it = stock.Items[k];
                if (it.Quantity <= 0 || it.Charges <= 0f || !ammo.Contains(it.Record)) continue;
                int moved = ItemMoves.Move(stock, it, 1, guardInv, null);
                if (moved > 0)
                {
                    movedQuivers++;
                    sources[i].MarkDirty();
                }
            }
        }
    }

    /// <summary>
    /// Every ten seconds (right after <see cref="StepGuardArmory"/> and <see cref="StepJobUniforms"/>), in outpost towns where
    /// <see cref="TownState.GuardWeapons"/> or <see cref="TownState.GuardArmour"/> is enabled: arms disarmed guards first, gives organic Martial Arts
    /// specialists fist protection when available, fills bare armor slots, and (when set to Upgrade) upgrades guards' non-uniform weapons and armor
    /// from guardhouse armories, Never-sell Town Stock, and regular Town Stock.
    /// </summary>
    void StepGuardGear(World world)
    {
        if (world.Tick % 300 != 0) return;
        var table = world.Characters;
        CombatDatabase? combat = null;
        StatsEnumerated[]? modWeaponSkills = null;
        var uniformEntries = new UniformEntryCache();

        foreach (var (town, state) in LiveTowns(world))
        {
            if (IsCityProperty(town)) continue;
            if (state.GuardWeapons == GuardGearPolicy.Off && state.GuardArmour == GuardGearPolicy.Off) continue;

            combat ??= GetCombatDb();
            modWeaponSkills ??= GetModWeaponSkills(combat);

            // Build ordered storage pool: guardhouse armories, Never-sell Town Stock, regular Town Stock (never Disposal or Keep for me).
            var townArmories = new List<GuardGearSource>();
            var armoryByHouse = new Dictionary<string, List<GuardGearSource>>(StringComparer.Ordinal);
            var armoryIds = new HashSet<string>(StringComparer.Ordinal);
            var sourceById = new Dictionary<string, GuardGearSource>(StringComparer.Ordinal);
            foreach (var house in Guardhouses(world, town))
            {
                var houseList = new List<GuardGearSource>();
                foreach (var (aid, astock) in ArmoriesOf(world, house.Site))
                {
                    if (!armoryIds.Add(aid)) continue;
                    var entry = new GuardGearSource(aid, astock, $"the {house.Site.Name} armory");
                    sourceById[aid] = entry;
                    houseList.Add(entry);
                    townArmories.Add(entry);
                }
                armoryByHouse[house.Site.Id] = houseList;
            }

            var neverSellStock = new List<GuardGearSource>();
            var regularStock = new List<GuardGearSource>();
            foreach (var (site, stock) in TownStock(world, town.Number))
            {
                if (armoryIds.Contains(site.Id) || IsDisposalBox(site.Id)) continue;
                var entry = new GuardGearSource(site.Id, stock, $"town stock {site.Id}");
                sourceById[site.Id] = entry;
                if (IsNeverSellBox(site.Id)) neverSellStock.Add(entry);
                else regularStock.Add(entry);
            }
            neverSellStock.Sort((a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
            regularStock.Sort((a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));

            var allSources = new List<GuardGearSource>(townArmories.Count + neverSellStock.Count + regularStock.Count);
            allSources.AddRange(townArmories);
            allSources.AddRange(neverSellStock);
            allSources.AddRange(regularStock);
            if (allSources.Count == 0) continue;

            // Collect eligible awake, in-town, non-fighting guards in deterministic LastingId order.
            var guards = new List<(ulong Id, CharacterCold Cold, Inventory Inv, string HomeId, IReadOnlyList<(string Slot, string Record)> ActiveUniform)>();
            var seenGuard = new HashSet<ulong>();
            foreach (var squad in AllGuardSquads(world, town))
            {
                string homeId = squad.ModTags.TryGetValue(ModId, out string? tag) && ParseGuardSite(tag) is { } parsedGuardSite
                    ? parsedGuardSite : "";
                foreach (var member in squad.Members)
                {
                    if (!table.TryResolveNext(member, out int slot) || !table.Next[slot].Alive) continue;
                    if (table.Cold(slot) is not { LastingId.IsNone: false, Medical.Dead: false, Inventory: { } inv } cold || cold.Faction != town.Owner) continue;
                    if (SquadRegistry.IsAnimal(cold)) continue;
                    ulong id = cold.LastingId.Value;
                    if (!seenGuard.Add(id)) continue;
                    if (!IsGuardOrCustomGuard(id)) continue;
                    if (cold.InCombat || cold.Medical.Incapacitated || cold.InSomething != HeldState.None
                        || table.Next[slot].Task == (byte)CharacterTask.Sleep
                        || IsResidentAwayCaptured(world, id, state.Key)
                        || IsInActiveSparById(id)) continue;
                    if (!InTown(world, table.Next[slot].Position, town)) continue;
                    guards.Add((id, cold, inv, homeId, uniformEntries.Get(ActiveGuardUniformEntries(state, id))));
                }
            }
            if (guards.Count == 0) continue;
            guards.Sort((a, b) => a.Id.CompareTo(b.Id));

            // Count stock totals and active uniform deficits so auto-gear never steals a sleeping townsperson's last uniform piece.
            var uniformDeficits = CollectUniformDeficits(world, town, state, uniformEntries);
            var availableByRecord = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var source in allSources)
                foreach (var it in source.Stock.Items)
                    if (it.Quantity > 0)
                        availableByRecord[it.Record] = availableByRecord.GetValueOrDefault(it.Record) + it.Quantity;

            bool MayTakeFromPool(ItemInstance candidate)
            {
                if (!uniformDeficits.TryGetValue(candidate.Record, out int needed) || needed <= 0) return true;
                return availableByRecord.GetValueOrDefault(candidate.Record) > needed;
            }

            void RecordPoolTaken(string record)
            {
                if (availableByRecord.TryGetValue(record, out int c) && c > 0)
                    availableByRecord[record] = c - 1;
            }

            var sourcesByHome = new Dictionary<string, List<GuardGearSource>>(StringComparer.Ordinal);
            List<GuardGearSource> SourcesForGuard(string homeId)
            {
                if (homeId.Length == 0 || !armoryByHouse.TryGetValue(homeId, out var ownArmories) || ownArmories.Count == 0)
                    return allSources;
                if (sourcesByHome.TryGetValue(homeId, out var cached)) return cached;
                var list = new List<GuardGearSource>(allSources.Count);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var a in ownArmories) if (seen.Add(a.Id)) list.Add(a);
                foreach (var s in allSources) if (seen.Add(s.Id)) list.Add(s);
                sourcesByHome[homeId] = list;
                return list;
            }

            string? ownFactionRecordId = (uint)town.Owner < (uint)_data.Factions.Count ? _data.Factions[town.Owner].Id : null;
            var townHarms = RegionOf(town)?.Harms;
            bool touched = false;

            // --- PASS 1: EMPTY SLOTS FIRST (disarmed guards get weapons before anyone upgrades; organic MA gets fist protection; bare armor slots fill) ---

            if (state.GuardWeapons != GuardGearPolicy.Off)
            {
                foreach (var (id, cold, inv, homeId, activeUniform) in guards)
                {
                    if (HasIncinerateBack(inv)) continue;
                    if (IsMartialArtsSpecialist(cold, modWeaponSkills))
                    {
                        if (NeedsFistProtection(cold, modWeaponSkills) && CurrentFistInjuryMult(inv, combat) > 0.25f)
                        {
                            bool allowReplace = state.GuardWeapons == GuardGearPolicy.Upgrade || state.GuardArmour == GuardGearPolicy.Upgrade;
                            if (TryEquipFistProtection(world, town, cold, inv, activeUniform, SourcesForGuard(homeId), armoryIds, townArmories, sourceById,
                                combat, ownFactionRecordId, townHarms, modWeaponSkills, allowReplace, MayTakeFromPool, RecordPoolTaken))
                                touched = true;
                        }
                        continue;
                    }
                    if (WearingActiveUniformInSlot(inv, activeUniform, WeaponSlot)) continue;
                    if (GuardReadyWeapon(inv) is not null) continue;
                    if (TryEquipBestWeapon(world, town, cold, inv, current: null, SourcesForGuard(homeId), armoryIds, townArmories, sourceById,
                        combat, modWeaponSkills, MayTakeFromPool, RecordPoolTaken))
                        touched = true;
                }
            }

            if (state.GuardArmour != GuardGearPolicy.Off)
            {
                // Fill vital armor slots across all guards round-robin by slot so no single guard takes all armor while others are bare.
                for (int si = 0; si < GuardArmourSlots.Length; si++)
                {
                    string slotName = GuardArmourSlots[si];
                    foreach (var (id, cold, inv, homeId, activeUniform) in guards)
                    {
                        if (WearingActiveUniformInSlot(inv, activeUniform, slotName)) continue;
                        if (inv.Items.Any(i => i.Section == slotName)) continue;
                        if (TryEquipBestArmourInSlot(world, town, cold, inv, slotName, current: null, SourcesForGuard(homeId), armoryIds, townArmories, sourceById,
                            combat, ownFactionRecordId, townHarms, modWeaponSkills, MayTakeFromPool, RecordPoolTaken))
                            touched = true;
                    }
                }
            }

            // --- PASS 2: UPGRADES (only after all disarmed / bare guards have been supplied) ---

            if (state.GuardWeapons == GuardGearPolicy.Upgrade)
            {
                foreach (var (id, cold, inv, homeId, activeUniform) in guards)
                {
                    if (HasIncinerateBack(inv)) continue;
                    if (IsMartialArtsSpecialist(cold, modWeaponSkills)) continue;
                    if (WearingActiveUniformInSlot(inv, activeUniform, WeaponSlot)) continue;
                    if (GuardReadyWeapon(inv) is not { } current) continue;
                    if (TryEquipBestWeapon(world, town, cold, inv, current, SourcesForGuard(homeId), armoryIds, townArmories, sourceById,
                        combat, modWeaponSkills, MayTakeFromPool, RecordPoolTaken))
                        touched = true;
                }
            }

            if (state.GuardArmour == GuardGearPolicy.Upgrade)
            {
                for (int si = 0; si < GuardArmourSlots.Length; si++)
                {
                    string slotName = GuardArmourSlots[si];
                    foreach (var (id, cold, inv, homeId, activeUniform) in guards)
                    {
                        if (WearingActiveUniformInSlot(inv, activeUniform, slotName)) continue;
                        var current = inv.Items.Find(i => i.Section == slotName);
                        if (current is null) continue;
                        if (current.LockedOn || LockSystem.IsShackles(current)) continue;
                        if (TryEquipBestArmourInSlot(world, town, cold, inv, slotName, current, SourcesForGuard(homeId), armoryIds, townArmories, sourceById,
                            combat, ownFactionRecordId, townHarms, modWeaponSkills, MayTakeFromPool, RecordPoolTaken))
                            touched = true;
                    }
                }
            }

            if (touched) world.Machines.Touch();
        }
    }

    bool TryEquipBestWeapon(World world, PlayerTown town, CharacterCold cold, Inventory inv, ItemInstance? current,
        List<GuardGearSource> sources, HashSet<string> armoryIds,
        List<GuardGearSource> townArmories, Dictionary<string, GuardGearSource> sourceById, CombatDatabase combat,
        IReadOnlyList<StatsEnumerated> modWeaponSkills, Func<ItemInstance, bool> mayTake, Action<string> onTaken)
    {
        float currentScore = -1f;
        ItemInstance? compareCurrent = current;
        if (current is not null)
        {
            // Compare against the guard's strongest currently equipped ready weapon (back or hip) so a guard carrying a strong primary and a weak
            // sidearm never downgrades. Score an already-equipped crossbow with ammo assumed available so a crossbowman temporarily out of bolts
            // keeps their crossbow long enough for bolt resupply/shopping to refill them.
            foreach (var worn in inv.Items)
            {
                if (worn.Section is not ("back" or "hip") || !IsWeaponItem(worn)) continue;
                float ws = ScoreWeaponForGuard(cold, worn, combat, _data.Db, modWeaponSkills, hasMatchingCrossbowAmmo: true);
                if (ws > currentScore)
                {
                    currentScore = ws;
                    compareCurrent = worn;
                }
            }
        }

        ItemInstance? bestItem = null;
        GuardGearSource? bestSource = null;
        string bestLabel = "";
        float bestScore = -1f;

        for (int s = 0; s < sources.Count; s++)
        {
            var source = sources[s].Ensure();
            var candidates = source.Weapons;
            for (int k = 0; k < candidates.Count; k++)
            {
                var cand = candidates[k];
                if (cand.Quantity <= 0 || !mayTake(cand)) continue;
                bool hasAmmo = cand.Type != FcsRecordType.Crossbow || HasMatchingCrossbowAmmo(inv, cand.Record, sources);
                float score = ScoreWeaponForGuard(cold, cand, combat, _data.Db, modWeaponSkills, hasAmmo);
                if (score <= 0f) continue;
                if (bestItem is null || IsBetterCandidate(cand, score, bestItem, bestScore))
                {
                    bestItem = cand;
                    bestSource = source;
                    bestLabel = source.Label;
                    bestScore = score;
                }
            }
        }

        if (bestItem is null || bestSource is null) return false;
        if (compareCurrent is not null && !IsWeaponUpgrade(compareCurrent, currentScore, bestItem, bestScore)) return false;

        string pieceName = bestItem.Name;
        string pieceRecord = bestItem.Record;
        bool isCrossbow = bestItem.Type == FcsRecordType.Crossbow;
        if (!TryEquipGuardPieceReplacingSlot(world, town, cold, inv, WeaponSlot, bestItem, bestSource, armoryIds, townArmories, sourceById, out string movedSummary))
            return false;
        bestSource.MarkDirty();

        onTaken(pieceRecord);
        if (isCrossbow) TopUpCrossbowBoltsFromSources(inv, pieceRecord, sources);
        RefreshCharacterEquipment(cold);
        Log(current is null
            ? $"{cold.Name}: armed with {pieceName} from {bestLabel}"
            : $"{cold.Name}: upgraded weapon to {pieceName} from {bestLabel}{movedSummary}");
        return true;
    }

    bool TryEquipBestArmourInSlot(World world, PlayerTown town, CharacterCold cold, Inventory inv, string slotName, ItemInstance? current,
        List<GuardGearSource> sources, HashSet<string> armoryIds,
        List<GuardGearSource> townArmories, Dictionary<string, GuardGearSource> sourceById, CombatDatabase combat, string? ownFactionRecordId,
        IReadOnlySet<WeatherAffecting>? townHarms, IReadOnlyList<StatsEnumerated> modWeaponSkills,
        Func<ItemInstance, bool> mayTake, Action<string> onTaken)
    {
        float currentScore = current is not null
            ? ScoreArmourForGuard(cold, current, combat, ownFactionRecordId, townHarms, modWeaponSkills)
            : -1f;

        ItemInstance? bestItem = null;
        GuardGearSource? bestSource = null;
        string bestLabel = "";
        float bestScore = -1f;
        int slotIndex = Array.IndexOf(GuardArmourSlots, slotName);
        if (slotIndex < 0) return false;

        for (int s = 0; s < sources.Count; s++)
        {
            var source = sources[s].Ensure();
            var candidates = source.ArmourBySlot[slotIndex];
            for (int k = 0; k < candidates.Count; k++)
            {
                var cand = candidates[k];
                if (cand.Quantity <= 0 || !mayTake(cand)) continue;
                if (current is not null && WouldDegradeRequiredFistProtection(cold, inv, slotName, current, cand, combat, modWeaponSkills))
                    continue;
                float score = ScoreArmourForGuard(cold, cand, combat, ownFactionRecordId, townHarms, modWeaponSkills);
                if (score <= 0f) continue;
                if (bestItem is null || IsBetterCandidate(cand, score, bestItem, bestScore))
                {
                    bestItem = cand;
                    bestSource = source;
                    bestLabel = source.Label;
                    bestScore = score;
                }
            }
        }

        if (bestItem is null || bestSource is null) return false;
        if (current is not null && !IsArmourUpgrade(current, currentScore, bestItem, bestScore)) return false;

        string pieceName = bestItem.Name;
        string pieceRecord = bestItem.Record;
        if (!TryEquipGuardPieceReplacingSlot(world, town, cold, inv, slotName, bestItem, bestSource, armoryIds, townArmories, sourceById, out string movedSummary))
            return false;
        bestSource.MarkDirty();

        onTaken(pieceRecord);
        RefreshCharacterEquipment(cold);
        Log(current is null
            ? $"{cold.Name}: equipped {pieceName} ({slotName}) from {bestLabel}"
            : $"{cold.Name}: upgraded {slotName} to {pieceName} from {bestLabel}{movedSummary}");
        return true;
    }

    /// <summary>
    /// Equips fist-protection armor (<see cref="ArmourData.FistInjuryMult"/> &lt; 1) on an organic Martial Arts specialist when no active uniform
    /// already covers that armor slot.
    /// </summary>
    bool TryEquipFistProtection(World world, PlayerTown town, CharacterCold cold, Inventory inv, IReadOnlyList<(string Slot, string Record)> activeUniform,
        List<GuardGearSource> sources, HashSet<string> armoryIds,
        List<GuardGearSource> townArmories, Dictionary<string, GuardGearSource> sourceById, CombatDatabase combat, string? ownFactionRecordId,
        IReadOnlySet<WeatherAffecting>? townHarms, IReadOnlyList<StatsEnumerated> modWeaponSkills, bool allowReplace,
        Func<ItemInstance, bool> mayTake, Action<string> onTaken)
    {
        ItemInstance? bestItem = null;
        GuardGearSource? bestSource = null;
        string bestLabel = "";
        string bestSlot = "";
        float bestScore = -1f;

        for (int s = 0; s < sources.Count; s++)
        {
            var source = sources[s].Ensure();
            var candidates = source.Armour;
            for (int k = 0; k < candidates.Count; k++)
            {
                var cand = candidates[k];
                if (cand.Quantity <= 0 || !mayTake(cand)) continue;
                if (combat.Armour(cand.Record) is not { FistInjuryMult: < 1f } ad) continue;
                string slotName = cand.EquipmentSection;
                if (Array.IndexOf(GuardArmourSlots, slotName) < 0) continue;
                if (WearingActiveUniformInSlot(inv, activeUniform, slotName)) continue;

                ItemInstance? existing = null;
                for (int ei = 0; ei < inv.Items.Count; ei++)
                    if (inv.Items[ei].Section == slotName) { existing = inv.Items[ei]; break; }
                if (existing is not null)
                {
                    if (!allowReplace || existing.LockedOn || LockSystem.IsShackles(existing)) continue;
                    // Never swap away from a piece that already gives equal or better fist protection.
                    float existingFist = combat.Armour(existing.Record)?.FistInjuryMult ?? 1f;
                    if (existingFist <= ad.FistInjuryMult + 0.01f) continue;
                }

                float score = ScoreArmourForGuard(cold, cand, combat, ownFactionRecordId, townHarms, modWeaponSkills);
                if (score <= 0f) continue;
                if (bestItem is null || IsBetterCandidate(cand, score, bestItem, bestScore))
                {
                    bestItem = cand;
                    bestSource = source;
                    bestLabel = source.Label;
                    bestSlot = slotName;
                    bestScore = score;
                }
            }
        }

        if (bestItem is null || bestSource is null || bestSlot.Length == 0) return false;

        string pieceName = bestItem.Name;
        string pieceRecord = bestItem.Record;
        if (!TryEquipGuardPieceReplacingSlot(world, town, cold, inv, bestSlot, bestItem, bestSource, armoryIds, townArmories, sourceById, out string movedSummary))
            return false;
        bestSource.MarkDirty();

        onTaken(pieceRecord);
        RefreshCharacterEquipment(cold);
        Log($"{cold.Name}: equipped fist protection {pieceName} ({bestSlot}) from {bestLabel}{movedSummary}");
        return true;
    }

    static bool IsBetterCandidate(ItemInstance cand, float candScore, ItemInstance best, float bestScore)
    {
        const float eps = 0.01f;
        if (candScore > bestScore + eps) return true;
        if (bestScore > candScore + eps) return false;
        if (cand.GearLevel != best.GearLevel) return cand.GearLevel > best.GearLevel;
        return StringComparer.Ordinal.Compare(cand.Record, best.Record) < 0;
    }

    /// <summary>
    /// Equips <paramref name="piece"/> from <paramref name="source"/> into <paramref name="slotName"/> on guard <paramref name="cold"/>, stashing
    /// any conflicting worn piece into non-armory Town Stock first, then an armory box if no non-armory Town Stock fits, else the guard's pack.
    /// Removes <paramref name="piece"/> from <paramref name="source"/> before stashing so a full weapon/armor cabinet can reuse the vacated cells.
    /// Rolls back cleanly to exact original coordinates on failure.
    /// </summary>
    bool TryEquipGuardPieceReplacingSlot(World world, PlayerTown town, CharacterCold cold, Inventory inv, string slotName, ItemInstance piece,
        GuardGearSource source, HashSet<string> armoryIds, List<GuardGearSource> townArmories, IReadOnlyDictionary<string, GuardGearSource> sourceById,
        out string movedSummary)
    {
        movedSummary = "";
        List<ItemInstance> conflicts;
        if (slotName == WeaponSlot)
        {
            // When upgrading a primary back weapon, preserve any existing hip sidearm; otherwise replace the lone hip weapon.
            var backWeapons = inv.Items.Where(i => i.Section == "back" && IsWeaponItem(i)).ToList();
            conflicts = backWeapons.Count > 0
                ? backWeapons
                : inv.Items.Where(i => i.Section == "hip" && IsWeaponItem(i)).ToList();
        }
        else
        {
            conflicts = inv.Items.Where(i => i.Section == slotName).ToList();
        }
        if (conflicts.Any(i => i.LockedOn || LockSystem.IsShackles(i))) return false;

        string srcSection = piece.Section ?? Carried;
        int srcX = piece.X, srcY = piece.Y;
        var one = piece.Quantity == 1 ? piece : piece.WithQuantity(1);
        var stock = source.Stock;
        if (one == piece) stock.Remove(piece);
        else piece.Quantity -= 1;

        var moved = new List<(ItemInstance Item, Inventory? Box, string Section, int X, int Y, string Where)>(conflicts.Count);
        void RollbackAll()
        {
            if (one == piece)
            {
                piece.Section = srcSection;
                piece.X = srcX;
                piece.Y = srcY;
                stock.Items.Add(piece);
            }
            else
            {
                piece.Quantity += 1;
            }
            source.MarkDirty();
            for (int r = moved.Count - 1; r >= 0; r--)
            {
                var m = moved[r];
                if (m.Box is not null) m.Box.Remove(m.Item);
                else inv.Remove(m.Item);
                m.Item.Section = m.Section;
                m.Item.X = m.X;
                m.Item.Y = m.Y;
                inv.Items.Add(m.Item);
            }
        }

        foreach (var old in conflicts)
        {
            string oldSection = old.Section ?? "";
            int oldX = old.X, oldY = old.Y;
            Inventory? destBox = null;
            string? where = null;

            // 1. Prefer non-armory Town Stock (matching container filter & room).
            if (FindTidyBox(world, town.Number, old, allowGeneralOverflow: true) is { } boxId && !armoryIds.Contains(boxId)
                && world.Machines.Find(boxId)?.Storage is { } box
                && box.FindCell(Carried, old.Width, old.Height, out int bx, out int by))
            {
                inv.Remove(old);
                old.Section = Carried;
                old.X = bx;
                old.Y = by;
                box.Items.Add(old);
                if (sourceById.TryGetValue(boxId, out var boxSource)) boxSource.MarkDirty();
                destBox = box;
                where = $"town stock {boxId}";
            }
            // 2. Fallback to a guardhouse armory box when a town only keeps weapon/armor storage inside barracks.
            if (where is null)
            {
                foreach (var armory in townArmories)
                {
                    if (world.Machines.Find(armory.Id) is not { Closed: false } am || !BoxAcceptsWorkerItem(am, old)) continue;
                    if (!armory.Stock.FindCell(Carried, old.Width, old.Height, out int ax, out int ay)) continue;
                    inv.Remove(old);
                    old.Section = Carried;
                    old.X = ax;
                    old.Y = ay;
                    armory.Stock.Items.Add(old);
                    armory.MarkDirty();
                    destBox = armory.Stock;
                    where = armory.Label;
                    break;
                }
            }
            // 3. Final fallback: guard's own pack.
            if (where is null && inv.FindCell(Carried, old.Width, old.Height, out int px, out int py))
            {
                inv.Remove(old);
                old.Section = Carried;
                old.X = px;
                old.Y = py;
                inv.Items.Add(old);
                where = "their pack";
            }

            if (where is null)
            {
                RollbackAll();
                return false;
            }
            moved.Add((old, destBox, oldSection, oldX, oldY, where));
        }

        if (!InventoryCommands.TryEquip(inv, one, cold))
        {
            RollbackAll();
            return false;
        }

        if (moved.Count > 0)
        {
            if (moved.Any(m => m.Box is not null)) world.Machines.Touch();
            movedSummary = "; " + string.Join(", ", moved.Select(m => $"own {m.Item.Name} to {m.Where}"));
        }
        return true;
    }
}
