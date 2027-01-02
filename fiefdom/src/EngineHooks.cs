using System.Linq.Expressions;
using System.Numerics;
using System.Reflection;
using Meitou.Game.Ui;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Construction;

namespace Fiefdom;

/// <summary>
/// Engine UI and building bindings: direct MeitouClient 0.27.0+ calls for <see cref="BuildSite.CustomName"/> and
/// <see cref="UiRegistration.AddMapMarkerFilter"/>, plus a load-time expression binding for <c>UiRegistration.AddNameTagOverrides</c> on builds
/// that include PR #2761.
/// </summary>
public static class EngineHooks
{
    static readonly Vector4 SlaveSubtitleColour = new(0.86f, 0.72f, 0.42f, 1f);
    internal static readonly Vector4 MobileMapColour = new(0.12f, 0.92f, 0.98f, 1f);

    /// <summary>
    /// Host-thread map of characters whose interior opening was refused during the current frame to the building id they stand in, paired with
    /// <see cref="s_openedBuildings"/> (buildings opened by another character in the same frame) and a 1-bool <see cref="s_sawNameTags"/> handshake
    /// that works identically across both Vulkan (<c>AddFrame -> Interior -> NameTags</c>) and Metal (<c>Interior -> AddFrame -> NameTags</c>).
    /// </summary>
    static readonly Dictionary<CharacterId, string> s_refusedInteriorBuilding = [];
    static readonly HashSet<string> s_openedBuildings = new(StringComparer.Ordinal);
    static bool s_sawNameTags;

    /// <summary>
    /// Whether the running MeitouClient build supplies <c>UiRegistration.AddInteriorOpenerFilter</c>.
    /// </summary>
    internal static bool SupportsInteriorOpenerFilter { get; private set; }

    /// <summary>
    /// Whether the running MeitouClient build supplies <c>Meitou.Simulation.Production.IProductionHold</c> (0.27.1+).
    /// </summary>
    internal static bool SupportsProductionHold { get; private set; }

    /// <summary>
    /// Compiled zero-reflection delegate for <c>FixtureRegistry.CustomNameOf(string)</c> on 0.28+ builds (null on 0.27.0).
    /// </summary>
    static readonly Func<Meitou.Simulation.Locks.FixtureRegistry, string, string?>? s_fixtureCustomName = BindFixtureCustomName();
    static readonly Func<Meitou.Simulation.Production.ProductionSystem, Meitou.Data.Gameplay.Construction.IResourceNodes?>? s_getResourceNodes = BindGetResourceNodes();
    static readonly Func<Meitou.Simulation.Production.ProductionSystem, string, BuildSite?>? s_resolveNaturalSite = BindResolveNaturalSite();
    static readonly Func<Meitou.Simulation.Production.ProductionSystem, World, string, string>? s_canonicalSiteId = BindCanonicalSiteId();
    static readonly Func<World, long>? s_clockTick = BindClockTick();
    static readonly Func<BuildSite, bool>? s_siteTownBuilt = BindBoolProperty<BuildSite>("TownBuilt");
    static readonly Func<BuildSite, int>? s_siteTownSiteIndex = BindIntProperty<BuildSite>("TownSiteIndex");

    internal static bool IsTownBuiltSite(BuildSite site) => s_siteTownBuilt is not null && s_siteTownBuilt(site);

    internal static int TownSiteIndexOf(BuildSite site) => s_siteTownSiteIndex is not null ? s_siteTownSiteIndex(site) : -1;

    static readonly Func<Meitou.Simulation.Production.CraftState, Meitou.Simulation.Production.CraftJob?>? s_craftNextJob = BindCraftNextJob();
    static readonly Func<CharacterCold, Meitou.Data.Gameplay.Ai.TaskType, string?, string?>? s_jobStuckReason = BindJobStuckReason();

    static Func<Meitou.Simulation.Production.CraftState, Meitou.Simulation.Production.CraftJob?>? BindCraftNextJob()
    {
        try
        {
            var prop = typeof(Meitou.Simulation.Production.CraftState).GetProperty("NextCraft", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (prop?.PropertyType != typeof(Meitou.Simulation.Production.CraftJob) || prop.GetMethod is null) return null;
            return (Func<Meitou.Simulation.Production.CraftState, Meitou.Simulation.Production.CraftJob?>)
                Delegate.CreateDelegate(typeof(Func<Meitou.Simulation.Production.CraftState, Meitou.Simulation.Production.CraftJob?>), prop.GetMethod);
        }
        catch { return null; }
    }

    static Func<CharacterCold, Meitou.Data.Gameplay.Ai.TaskType, string?, string?>? BindJobStuckReason()
    {
        try
        {
            var coldType = typeof(CharacterCold);
            var stuckProp = coldType.GetProperty("StuckJobs", BindingFlags.Public | BindingFlags.Instance);
            if (stuckProp?.GetMethod is null) return null;
            var marksType = stuckProp.PropertyType;
            var jobsProp = coldType.GetProperty("Jobs", BindingFlags.Public | BindingFlags.Instance);
            if (jobsProp?.GetMethod is null) return null;
            var forMethod = marksType.GetMethod("For", BindingFlags.Public | BindingFlags.Instance, [typeof(IReadOnlyList<Meitou.Simulation.Production.PermaJob>)]);
            if (forMethod is null) return null;
            var retType = forMethod.ReturnType;
            if (!retType.IsGenericType) return null;
            var elemType = retType.GetGenericArguments()[0];
            var shownProp = elemType.GetProperty("Shown", BindingFlags.Public | BindingFlags.Instance);
            var textProp = elemType.GetProperty("Text", BindingFlags.Public | BindingFlags.Instance);
            var countProp = typeof(System.Collections.ICollection).IsAssignableFrom(retType)
                ? retType.GetProperty("Count")
                : typeof(IReadOnlyCollection<>).MakeGenericType(elemType).GetProperty("Count");
            var indexerProp = typeof(IReadOnlyList<>).MakeGenericType(elemType).GetProperty("Item");
            if (shownProp?.GetMethod is null || textProp?.GetMethod is null || countProp?.GetMethod is null || indexerProp?.GetMethod is null)
                return null;

            // Compile a zero-reflection expression: find matching job in cold.Jobs, read StuckJobs.For(cold.Jobs)[i], return Text if Shown.
            var pCold = Expression.Parameter(coldType, "cold");
            var pType = Expression.Parameter(typeof(Meitou.Data.Gameplay.Ai.TaskType), "jobType");
            var pSite = Expression.Parameter(typeof(string), "site");

            var vMarks = Expression.Variable(marksType, "marks");
            var vJobs = Expression.Variable(typeof(List<Meitou.Simulation.Production.PermaJob>), "jobs");
            var vCauses = Expression.Variable(retType, "causes");
            var vCount = Expression.Variable(typeof(int), "count");
            var vI = Expression.Variable(typeof(int), "i");
            var vJob = Expression.Variable(typeof(Meitou.Simulation.Production.PermaJob), "job");
            var vCause = Expression.Variable(elemType, "cause");
            var vWantSite = Expression.Variable(typeof(string), "wantSite");
            var vJobSite = Expression.Variable(typeof(string), "jobSite");

            var retLabel = Expression.Label(typeof(string));
            var breakLabel = Expression.Label();
            var eqOrdinal = typeof(string).GetMethod(nameof(string.Equals), [typeof(string), typeof(string), typeof(StringComparison)])!;
            var jobsCount = typeof(List<Meitou.Simulation.Production.PermaJob>).GetProperty("Count")!;
            var jobsItem = typeof(List<Meitou.Simulation.Production.PermaJob>).GetProperty("Item")!;
            var jobTypeProp = typeof(Meitou.Simulation.Production.PermaJob).GetProperty("Type")!;
            var jobSiteProp = typeof(Meitou.Simulation.Production.PermaJob).GetProperty("Site")!;

            var body = Expression.Block(
                [vMarks, vJobs, vCauses, vCount, vI, vJob, vCause, vWantSite, vJobSite],
                Expression.Assign(vMarks, Expression.Property(pCold, stuckProp)),
                Expression.IfThen(Expression.Equal(vMarks, Expression.Constant(null, marksType)),
                    Expression.Return(retLabel, Expression.Constant(null, typeof(string)))),
                Expression.Assign(vJobs, Expression.Property(pCold, jobsProp)),
                Expression.Assign(vCauses, Expression.Call(vMarks, forMethod, vJobs)),
                Expression.Assign(vCount, Expression.Property(vCauses, countProp)),
                Expression.IfThen(Expression.LessThanOrEqual(vCount, Expression.Constant(0)),
                    Expression.Return(retLabel, Expression.Constant(null, typeof(string)))),
                Expression.Assign(vWantSite, Expression.Coalesce(pSite, Expression.Constant(""))),
                Expression.Assign(vI, Expression.Constant(0)),
                Expression.Loop(
                    Expression.Block(
                        Expression.IfThen(
                            Expression.OrElse(
                                Expression.GreaterThanOrEqual(vI, vCount),
                                Expression.GreaterThanOrEqual(vI, Expression.Property(vJobs, jobsCount))),
                            Expression.Break(breakLabel)),
                        Expression.Assign(vJob, Expression.Property(vJobs, jobsItem, vI)),
                        Expression.Assign(vJobSite, Expression.Coalesce(Expression.Property(vJob, jobSiteProp), Expression.Constant(""))),
                        Expression.IfThen(
                            Expression.AndAlso(
                                Expression.Equal(Expression.Property(vJob, jobTypeProp), pType),
                                Expression.Call(eqOrdinal, vJobSite, vWantSite, Expression.Constant(StringComparison.Ordinal))),
                            Expression.Block(
                                Expression.Assign(vCause, Expression.Property(vCauses, indexerProp, vI)),
                                Expression.IfThen(
                                    Expression.Property(vCause, shownProp),
                                    Expression.Return(retLabel, Expression.Property(vCause, textProp))),
                                Expression.Return(retLabel, Expression.Constant(null, typeof(string))))),
                        Expression.PostIncrementAssign(vI)),
                    breakLabel),
                Expression.Label(retLabel, Expression.Constant(null, typeof(string))));

            return Expression.Lambda<Func<CharacterCold, Meitou.Data.Gameplay.Ai.TaskType, string?, string?>>(body, pCold, pType, pSite).Compile();
        }
        catch { return null; }
    }

    /// <summary>
    /// Returns the active runnable <see cref="Meitou.Simulation.Production.CraftJob"/> for <paramref name="craft"/> (<c>NextCraft</c> on 0.62+
    /// where stock-target bills may pause queued entries, falling back to <c>Queue[0]</c> on older builds), or null when no craft can run.
    /// Zero allocations, thread-safe.
    /// </summary>
    internal static Meitou.Simulation.Production.CraftJob? ActiveCraftJob(Meitou.Simulation.Production.CraftState craft) =>
        s_craftNextJob is not null ? s_craftNextJob(craft) : (craft.Queue.Count > 0 ? craft.Queue[0] : null);

    /// <summary>
    /// Whether <paramref name="craft"/> currently has an active runnable queued job (<c>NextCraft != null</c> on 0.62+ where stock-target bills
    /// may pause queued entries, falling back to <c>Queue.Count &gt; 0</c> on older builds). Zero allocations, thread-safe.
    /// </summary>
    internal static bool HasRunnableCraft(Meitou.Simulation.Production.CraftState craft) =>
        ActiveCraftJob(craft) is not null;

    /// <summary>
    /// Returns the engine's recorded <c>JobStuck.Text</c> for the matching job on <paramref name="cold"/> (MeitouClient 0.54+), or null when not
    /// stuck or running on an older build. Zero allocations on non-stuck paths.
    /// </summary>
    internal static string? GetJobStuckReason(CharacterCold cold, Meitou.Data.Gameplay.Ai.TaskType jobType, string? site) =>
        s_jobStuckReason?.Invoke(cold, jobType, site);

    static Func<T, bool>? BindBoolProperty<T>(string name)
    {
        try
        {
            var prop = typeof(T).GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (prop?.PropertyType != typeof(bool) || prop.GetMethod is null) return null;
            return (Func<T, bool>)Delegate.CreateDelegate(typeof(Func<T, bool>), prop.GetMethod);
        }
        catch { return null; }
    }

    static Func<T, int>? BindIntProperty<T>(string name)
    {
        try
        {
            var prop = typeof(T).GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (prop?.PropertyType != typeof(int) || prop.GetMethod is null) return null;
            return (Func<T, int>)Delegate.CreateDelegate(typeof(Func<T, int>), prop.GetMethod);
        }
        catch { return null; }
    }

    /// <summary>
    /// Natural <see cref="Meitou.Simulation.Bodies.ExperienceSource"/> for probing <see cref="Meitou.Simulation.Bodies.IExperienceFilter"/>
    /// cap overrides on a given stat.
    /// </summary>
    internal static Meitou.Simulation.Bodies.ExperienceSource ExperienceSourceFor(Meitou.Data.Gameplay.Bodies.StatsEnumerated stat) => stat switch
    {
        Meitou.Data.Gameplay.Bodies.StatsEnumerated.Toughness => Meitou.Simulation.Bodies.ExperienceSource.Injury,
        Meitou.Data.Gameplay.Bodies.StatsEnumerated.Strength
            or Meitou.Data.Gameplay.Bodies.StatsEnumerated.Dexterity
            or Meitou.Data.Gameplay.Bodies.StatsEnumerated.MeleeAttack
            or Meitou.Data.Gameplay.Bodies.StatsEnumerated.MeleeDefence
            or Meitou.Data.Gameplay.Bodies.StatsEnumerated.Dodge
            or Meitou.Data.Gameplay.Bodies.StatsEnumerated.MartialArts
            or Meitou.Data.Gameplay.Bodies.StatsEnumerated.Katanas
            or Meitou.Data.Gameplay.Bodies.StatsEnumerated.Sabres
            or Meitou.Data.Gameplay.Bodies.StatsEnumerated.Hackers
            or Meitou.Data.Gameplay.Bodies.StatsEnumerated.HeavyWeapons
            or Meitou.Data.Gameplay.Bodies.StatsEnumerated.Blunt
            or Meitou.Data.Gameplay.Bodies.StatsEnumerated.Polearms => Meitou.Simulation.Bodies.ExperienceSource.Combat,
        Meitou.Data.Gameplay.Bodies.StatsEnumerated.Crossbows
            or Meitou.Data.Gameplay.Bodies.StatsEnumerated.Perception
            or Meitou.Data.Gameplay.Bodies.StatsEnumerated.FriendlyFire => Meitou.Simulation.Bodies.ExperienceSource.Ranged,
        Meitou.Data.Gameplay.Bodies.StatsEnumerated.Turrets => Meitou.Simulation.Bodies.ExperienceSource.Turret,
        Meitou.Data.Gameplay.Bodies.StatsEnumerated.Athletics
            or Meitou.Data.Gameplay.Bodies.StatsEnumerated.Swimming => Meitou.Simulation.Bodies.ExperienceSource.Movement,
        Meitou.Data.Gameplay.Bodies.StatsEnumerated.Stealth => Meitou.Simulation.Bodies.ExperienceSource.Stealth,
        Meitou.Data.Gameplay.Bodies.StatsEnumerated.Assassination => Meitou.Simulation.Bodies.ExperienceSource.Assassination,
        Meitou.Data.Gameplay.Bodies.StatsEnumerated.Thieving => Meitou.Simulation.Bodies.ExperienceSource.Thievery,
        Meitou.Data.Gameplay.Bodies.StatsEnumerated.Lockpicking => Meitou.Simulation.Bodies.ExperienceSource.Lockpicking,
        Meitou.Data.Gameplay.Bodies.StatsEnumerated.Engineering => Meitou.Simulation.Bodies.ExperienceSource.Building,
        Meitou.Data.Gameplay.Bodies.StatsEnumerated.Medic
            or Meitou.Data.Gameplay.Bodies.StatsEnumerated.Robotics => Meitou.Simulation.Bodies.ExperienceSource.FirstAid,
        Meitou.Data.Gameplay.Bodies.StatsEnumerated.Science
            or Meitou.Data.Gameplay.Bodies.StatsEnumerated.Farming
            or Meitou.Data.Gameplay.Bodies.StatsEnumerated.Cooking
            or Meitou.Data.Gameplay.Bodies.StatsEnumerated.Labouring
            or Meitou.Data.Gameplay.Bodies.StatsEnumerated.SmithingWeapon
            or Meitou.Data.Gameplay.Bodies.StatsEnumerated.SmithingArmour
            or Meitou.Data.Gameplay.Bodies.StatsEnumerated.SmithingBow => Meitou.Simulation.Bodies.ExperienceSource.Work,
        _ => Meitou.Simulation.Bodies.ExperienceSource.Other,
    };

    /// <summary>
    /// Maximum legitimate level for <paramref name="stat"/> on <paramref name="character"/> in <paramref name="world"/>: 100 by default
    /// (matching Kenshi's 101 experience curve), or the raised cap returned by any loaded third-party <see cref="Meitou.Simulation.Bodies.IExperienceFilter"/>
    /// (including <see cref="float.PositiveInfinity"/> when a mod removes the cap entirely). Only called when a stat already exceeds 100.
    /// </summary>
    internal static float EffectiveSkillCeiling(
        World world,
        CharacterId character,
        Meitou.Data.Gameplay.Bodies.StatsEnumerated stat,
        float currentValue,
        object? skipSystem = null)
    {
        const float defaultCeiling = 100f;
        var source = ExperienceSourceFor(stat);
        float initialCap = source == Meitou.Simulation.Bodies.ExperienceSource.FirstAid
            ? 100f
            : Meitou.Simulation.Bodies.CharacterStats.XpCap;
        float cap = initialCap;
        float amount = 0.01f;
        foreach (var sys in world.Systems)
        {
            if (ReferenceEquals(sys, skipSystem) || sys is not Meitou.Simulation.Bodies.IExperienceFilter filter) continue;
            try
            {
                var gain = new Meitou.Simulation.Bodies.ExperienceGain(world.Tick, character, stat, amount, source)
                {
                    Level = currentValue,
                    Cap = cap,
                };
                var answer = filter.Adjust(world, in gain);
                if (!float.IsFinite(answer.Amount) || answer.Amount < 0f || !(answer.Cap > 0f)) continue;
                amount = answer.Amount > 0f ? answer.Amount : 0.01f;
                cap = answer.Cap;
            }
            catch
            {
                // Ignore a faulting third-party filter and keep the previous cap.
            }
        }
        if (float.IsPositiveInfinity(cap)) return float.PositiveInfinity;
        return cap > initialCap ? cap : defaultCeiling;
    }

    static Func<World, long>? BindClockTick()
    {
        try
        {
            var getter = typeof(World).GetProperty("ClockTick", BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod();
            if (getter is null || getter.ReturnType != typeof(long)) return null;
            return (Func<World, long>)Delegate.CreateDelegate(typeof(Func<World, long>), getter);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Returns <c>World.ClockTick</c> and <see cref="WorldSettings.TickSeconds"/> on MeitouClient builds after 0.58.0 (where engine timestamps
    /// such as <c>DiedTick</c> count in <c>ClockTick</c> steps of the configured tick length), falling back to <see cref="World.Tick"/> and
    /// <see cref="World.TickSeconds"/> on 0.58.0 and earlier.
    /// </summary>
    internal static (long NowTick, double StepSeconds) EngineClock(World world)
    {
        if (s_clockTick is not null)
        {
            double configured = world.Settings.TickSeconds;
            return (s_clockTick(world), configured > 0 ? configured : (1.0 / 30.0));
        }
        double live = world.TickSeconds;
        return (world.Tick, live > 0 ? live : (1.0 / 30.0));
    }

    static Func<Meitou.Simulation.Production.ProductionSystem, Meitou.Data.Gameplay.Construction.IResourceNodes?>? BindGetResourceNodes()
    {
        try
        {
            var field = typeof(Meitou.Simulation.Production.ProductionSystem).GetField(
                "_nodes",
                BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
            if (field is null || !typeof(Meitou.Data.Gameplay.Construction.IResourceNodes).IsAssignableFrom(field.FieldType))
                return null;
            var p = Expression.Parameter(typeof(Meitou.Simulation.Production.ProductionSystem), "prod");
            return Expression.Lambda<Func<Meitou.Simulation.Production.ProductionSystem, Meitou.Data.Gameplay.Construction.IResourceNodes?>>(
                Expression.Convert(Expression.Field(p, field), typeof(Meitou.Data.Gameplay.Construction.IResourceNodes)),
                p).Compile();
        }
        catch
        {
            return null;
        }
    }

    static Func<Meitou.Simulation.Production.ProductionSystem, string, BuildSite?>? BindResolveNaturalSite()
    {
        try
        {
            var method = typeof(Meitou.Simulation.Production.ProductionSystem).GetMethod(
                "Natural",
                BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance,
                null,
                [typeof(string)],
                null);
            if (method is null || method.ReturnType != typeof(BuildSite)) return null;
            return (Func<Meitou.Simulation.Production.ProductionSystem, string, BuildSite?>)Delegate.CreateDelegate(
                typeof(Func<Meitou.Simulation.Production.ProductionSystem, string, BuildSite?>),
                method);
        }
        catch
        {
            return null;
        }
    }

    static Func<Meitou.Simulation.Production.ProductionSystem, World, string, string>? BindCanonicalSiteId()
    {
        try
        {
            var method = typeof(Meitou.Simulation.Production.ProductionSystem).GetMethod(
                "CanonicalSiteId",
                BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance,
                null,
                [typeof(World), typeof(string)],
                null);
            if (method is null || method.ReturnType != typeof(string)) return null;
            return (Func<Meitou.Simulation.Production.ProductionSystem, World, string, string>)Delegate.CreateDelegate(
                typeof(Func<Meitou.Simulation.Production.ProductionSystem, World, string, string>),
                method);
        }
        catch
        {
            return null;
        }
    }

    internal static Meitou.Data.Gameplay.Construction.IResourceNodes? GetResourceNodes(Meitou.Simulation.Production.ProductionSystem? production) =>
        production is not null && s_getResourceNodes is not null ? s_getResourceNodes(production) : null;

    internal static BuildSite? ResolveNaturalSite(Meitou.Simulation.Production.ProductionSystem? production, string siteId) =>
        production is not null && s_resolveNaturalSite is not null ? s_resolveNaturalSite(production, siteId) : null;

    internal static string CanonicalSiteId(Meitou.Simulation.Production.ProductionSystem? production, World world, string siteId)
    {
        if (string.IsNullOrEmpty(siteId)) return siteId;
        if (production is not null && s_canonicalSiteId is not null)
            return s_canonicalSiteId(production, world, siteId);
        if (!Meitou.Simulation.Production.ProductionSystem.IsNatural(siteId)) return siteId;

        const string prefix = "natural:";
        int at = siteId.LastIndexOf('@');
        if (at <= prefix.Length) return siteId;
        var span = siteId.AsSpan(at + 1);
        int c1 = span.IndexOf(',');
        if (c1 <= 0) return siteId;
        var rest = span[(c1 + 1)..];
        int c2 = rest.IndexOf(',');
        if (c2 <= 0) return siteId;
        if (!float.TryParse(span[..c1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float x)
            || !float.TryParse(rest[..c2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _)
            || !float.TryParse(rest[(c2 + 1)..], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float z))
            return siteId;
        var record = siteId.AsSpan(prefix.Length, at - prefix.Length);
        foreach (var site in world.Buildings.All)
        {
            if (site.Complete && !site.Destroyed
                && site.Record.AsSpan().SequenceEqual(record)
                && MathF.Abs(site.Position.X - x) <= 2f
                && MathF.Abs(site.Position.Z - z) <= 2f)
                return site.Id;
        }
        return siteId;
    }

    static readonly Action<CharacterCold, string, float>? s_setSpeedCap = BindSetSpeedCap();
    static readonly Action<CharacterCold, string>? s_removeSpeedCap = BindRemoveSpeedCap();
    static readonly Action<CharacterCold, double>? s_setAccessPassUntil = BindSetAccessPassUntil();

    static Action<CharacterCold, double>? BindSetAccessPassUntil()
    {
        try
        {
            var prop = typeof(CharacterCold).GetProperty("AccessPassUntil", BindingFlags.Public | BindingFlags.Instance);
            if (prop is null || prop.PropertyType != typeof(double) || prop.SetMethod is not { IsPublic: true }) return null;
            var cold = Expression.Parameter(typeof(CharacterCold), "cold");
            var val = Expression.Parameter(typeof(double), "until");
            var assign = Expression.Assign(Expression.Property(cold, prop), val);
            return Expression.Lambda<Action<CharacterCold, double>>(assign, cold, val).Compile();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Sets <c>CharacterCold.AccessPassUntil</c> on MeitouClient builds that expose it (no-op on 0.27.0).
    /// </summary>
    internal static void SetAccessPassUntil(CharacterCold cold, double untilGameHours)
    {
        if (s_setAccessPassUntil is not null)
            s_setAccessPassUntil(cold, untilGameHours);
    }

    static Action<CharacterCold, string, float>? BindSetSpeedCap()
    {
        try
        {
            var capsProp = typeof(CharacterCold).GetProperty("SpeedCaps", BindingFlags.Public | BindingFlags.Instance);
            var setMethod = capsProp?.PropertyType.GetMethod(
                "Set",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                [typeof(string), typeof(float)],
                null);
            if (capsProp is null || setMethod is null) return null;
            var cold = Expression.Parameter(typeof(CharacterCold), "cold");
            var key = Expression.Parameter(typeof(string), "key");
            var speed = Expression.Parameter(typeof(float), "speed");
            var call = Expression.Call(Expression.Property(cold, capsProp), setMethod, key, speed);
            return Expression.Lambda<Action<CharacterCold, string, float>>(call, cold, key, speed).Compile();
        }
        catch
        {
            return null;
        }
    }

    static Action<CharacterCold, string>? BindRemoveSpeedCap()
    {
        try
        {
            var capsProp = typeof(CharacterCold).GetProperty("SpeedCaps", BindingFlags.Public | BindingFlags.Instance);
            var removeMethod = capsProp?.PropertyType.GetMethod(
                "Remove",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                [typeof(string)],
                null);
            if (capsProp is null || removeMethod is null) return null;
            var cold = Expression.Parameter(typeof(CharacterCold), "cold");
            var key = Expression.Parameter(typeof(string), "key");
            var call = Expression.Call(Expression.Property(cold, capsProp), removeMethod, key);
            return Expression.Lambda<Action<CharacterCold, string>>(call, cold, key).Compile();
        }
        catch
        {
            return null;
        }
    }

    static readonly Func<CharacterCold, string, bool>? s_hasSpeedCap = BindHasSpeedCap();

    static Func<CharacterCold, string, bool>? BindHasSpeedCap()
    {
        try
        {
            var capsProp = typeof(CharacterCold).GetProperty("SpeedCapsOrNull", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
            var allProp = capsProp?.PropertyType.GetProperty("All", BindingFlags.Public | BindingFlags.Instance);
            var containsMethod = allProp?.PropertyType.GetMethod(
                "ContainsKey",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                [typeof(string)],
                null);
            if (capsProp is null || allProp is null || containsMethod is null) return null;
            var cold = Expression.Parameter(typeof(CharacterCold), "cold");
            var key = Expression.Parameter(typeof(string), "key");
            var caps = Expression.Property(cold, capsProp);
            var notNull = Expression.NotEqual(caps, Expression.Constant(null, capsProp.PropertyType));
            var hasKey = Expression.Call(Expression.Property(caps, allProp), containsMethod, key);
            return Expression.Lambda<Func<CharacterCold, string, bool>>(Expression.AndAlso(notNull, hasKey), cold, key).Compile();
        }
        catch
        {
            return null;
        }
    }

    internal static bool HasActiveSpeedCap(CharacterCold cold, string key) =>
        s_setSpeedCap is not null
            ? (s_hasSpeedCap?.Invoke(cold, key) ?? false)
            : cold.ModeOverride == Meitou.Simulation.Movement.SpeedMode.Walk;

    /// <summary>
    /// Applies a keyed out-of-combat movement speed cap on 0.28+ builds via <c>CharacterCold.SpeedCaps.Set</c>, falling back to
    /// <see cref="CharacterCold.ModeOverride"/> (<see cref="Meitou.Simulation.Movement.SpeedMode.Walk"/>) on 0.27.0.
    /// </summary>
    internal static void SetSpeedCap(CharacterCold cold, string key, float speed)
    {
        if (!float.IsFinite(speed) || speed <= 0f) return;
        if (s_setSpeedCap is not null)
        {
            s_setSpeedCap(cold, key, speed);
            return;
        }
        if (!cold.InCombat)
            cold.ModeOverride = Meitou.Simulation.Movement.SpeedMode.Walk;
    }

    /// <summary>
    /// Clears a keyed movement speed cap previously set by <see cref="SetSpeedCap"/>.
    /// </summary>
    internal static void RemoveSpeedCap(CharacterCold cold, string key)
    {
        if (s_removeSpeedCap is not null)
        {
            s_removeSpeedCap(cold, key);
            return;
        }
        if (cold.ModeOverride == Meitou.Simulation.Movement.SpeedMode.Walk)
            cold.ModeOverride = null;
    }

    static Func<Meitou.Simulation.Locks.FixtureRegistry, string, string?>? BindFixtureCustomName()
    {
        try
        {
            var method = typeof(Meitou.Simulation.Locks.FixtureRegistry).GetMethod(
                "CustomNameOf",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                [typeof(string)],
                null);
            if (method is null || method.ReturnType != typeof(string)) return null;
            var reg = Expression.Parameter(typeof(Meitou.Simulation.Locks.FixtureRegistry), "fixtures");
            var key = Expression.Parameter(typeof(string), "buildingKey");
            var call = Expression.Call(reg, method, key);
            return Expression.Lambda<Func<Meitou.Simulation.Locks.FixtureRegistry, string, string?>>(call, reg, key).Compile();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Custom player-given name for a level building key via <c>FixtureRegistry.CustomNameOf</c> when available, else null.
    /// </summary>
    internal static string? FixtureCustomName(Meitou.Simulation.Locks.FixtureRegistry fixtures, string buildingKey) =>
        s_fixtureCustomName?.Invoke(fixtures, buildingKey);

    /// <summary>
    /// Clears per-frame interior-refusal tracking once the previous frame's name-tag pass has consumed it.
    /// </summary>
    internal static void BeginFrame()
    {
        if (!s_sawNameTags) return;
        s_sawNameTags = false;
        if (s_refusedInteriorBuilding.Count > 0) s_refusedInteriorBuilding.Clear();
        if (s_openedBuildings.Count > 0) s_openedBuildings.Clear();
    }

    internal static void ResetInteriorTracking()
    {
        s_sawNameTags = false;
        s_refusedInteriorBuilding.Clear();
        s_openedBuildings.Clear();
    }

    /// <summary>
    /// The player-given custom name on <paramref name="site"/>, or null when unnamed.
    /// </summary>
    public static string? CustomSiteName(BuildSite site) => site.CustomName;

    /// <summary>
    /// Display name for <paramref name="site"/>: its player-given <see cref="BuildSite.CustomName"/> when set, else its default <see cref="BuildSite.Name"/>.
    /// </summary>
    public static string SiteDisplayName(BuildSite site) =>
        site.CustomName is { Length: > 0 } custom ? custom : site.Name;

    /// <summary>
    /// Location phrase for a workstation or guardhouse inside <paramref name="outer"/>: <c>"in &lt;CustomName&gt;"</c> when the building has a
    /// custom name, else <c>"in the &lt;Name&gt;"</c>.
    /// </summary>
    public static string InBuildingPhrase(BuildSite outer) =>
        outer.CustomName is { Length: > 0 } custom ? $"in {custom}" : $"in the {outer.Name}";

    /// <summary>
    /// Town-slave inventory access is implemented directly on <see cref="FiefdomSystem"/> (<see cref="Meitou.Simulation.Carrying.IInventoryAccessFilter"/>).
    /// </summary>
    public static void RegisterSlaveInventoryAccess(ModContext context)
    {
        context.Log("town slave inventory access hook active (faction-scoped Inventory row, no theft)");
    }

    static Type? s_productionHoldAdapterType;

    /// <summary>
    /// Registers a runtime-emitted <c>Meitou.Simulation.Production.IProductionHold</c> tick system on MeitouClient 0.27.1+ so per-item production
    /// caps pause machine production and automatic-machine emptying directly in the engine with zero reflection in hot paths.
    /// Gracefully skips on 0.27.0 where Fiefdom falls back to skipping capped automatic machines in Porter hauling.
    /// </summary>
    public static void RegisterProductionHold(ModContext context)
    {
        try
        {
            var adapterType = s_productionHoldAdapterType ??= BuildProductionHoldAdapterType();
            if (adapterType is null)
            {
                SupportsProductionHold = false;
                context.Log("production cap hold hook inactive (pre-0.27.1 build; using porter automatic-machine cap fallback)");
                return;
            }
            context.AddSystem(FiefdomSystem.ModId + ":production-hold",
                _ => (ITickSystem)Activator.CreateInstance(adapterType)!,
                SystemAnchor.End);
            SupportsProductionHold = true;
            context.Log("production cap hold hook active (IProductionHold)");
        }
        catch (Exception ex)
        {
            SupportsProductionHold = false;
            context.Log($"production cap hold hook unavailable ({ex.GetType().Name}: {ex.Message})");
        }
    }

    internal static Type? BuildProductionHoldAdapterType()
    {
        var simAsm = typeof(World).Assembly;
        var holdIface = simAsm.GetType("Meitou.Simulation.Production.IProductionHold");
        var askType = simAsm.GetType("Meitou.Simulation.Production.ProductionHoldAsk");
        if (holdIface is null || askType is null) return null;

        var holdsMethod = holdIface.GetMethod("Holds", BindingFlags.Public | BindingFlags.Instance);
        var siteGetter = askType.GetProperty("Site", BindingFlags.Public | BindingFlags.Instance)?.GetMethod;
        var itemGetter = askType.GetProperty("Item", BindingFlags.Public | BindingFlags.Instance)?.GetMethod;
        var targetMethod = typeof(FiefdomSystem).GetMethod(
            nameof(FiefdomSystem.CheckProductionHold),
            BindingFlags.Public | BindingFlags.Static,
            [typeof(World), typeof(string), typeof(string)]);
        if (holdsMethod is null || siteGetter is null || itemGetter is null || targetMethod is null) return null;

        var ifaceParams = holdsMethod.GetParameters();
        if (ifaceParams.Length != 2) return null;
        var paramTypes = new[] { ifaceParams[0].ParameterType, ifaceParams[1].ParameterType };
        var reqMods = new[] { ifaceParams[0].GetRequiredCustomModifiers(), ifaceParams[1].GetRequiredCustomModifiers() };
        var optMods = new[] { ifaceParams[0].GetOptionalCustomModifiers(), ifaceParams[1].GetOptionalCustomModifiers() };

        var asmName = new AssemblyName("Fiefdom.ProductionHoldAdapter");
        var ab = System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(asmName, System.Reflection.Emit.AssemblyBuilderAccess.Run);
        var mb = ab.DefineDynamicModule("Main");
        var tb = mb.DefineType(
            "Fiefdom.DynamicProductionHoldSystem",
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class,
            typeof(object),
            [typeof(ITickSystem), holdIface]);

        var mbHolds = tb.DefineMethod(
            holdsMethod.Name,
            MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.HideBySig | MethodAttributes.NewSlot,
            CallingConventions.Standard,
            typeof(bool),
            null,
            null,
            paramTypes,
            reqMods,
            optMods);
        mbHolds.DefineParameter(1, ifaceParams[0].Attributes, ifaceParams[0].Name);
        mbHolds.DefineParameter(2, ifaceParams[1].Attributes, ifaceParams[1].Name);

        var il = mbHolds.GetILGenerator();
        // return FiefdomSystem.CheckProductionHold(world, ask.Site, ask.Item);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_1);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_2);
        il.Emit(System.Reflection.Emit.OpCodes.Call, siteGetter);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_2);
        il.Emit(System.Reflection.Emit.OpCodes.Call, itemGetter);
        il.Emit(System.Reflection.Emit.OpCodes.Call, targetMethod);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);

        tb.DefineMethodOverride(mbHolds, holdsMethod);
        return tb.CreateType();
    }

    /// <summary>
    /// Registers the world map marker filter hiding unselected Fiefdom town residents, animals, and town slaves when enabled in settings.
    /// </summary>
    public static void RegisterMapMarkerFilter(UiRegistration registration)
    {
        registration.AddMapMarkerFilter(static ask =>
            FilterMapMarker(ask.Kind == UiMapMarkerKind.Character, ask.Selected, ask.Character, ask.Colour));
        FiefdomSystem.Context?.Log("world map marker filter active (hide town residents setting)");
    }

    /// <summary>
    /// Host-thread map marker filter callback: draws viewer-owned mobile Fiefdom teams (patrols, caravans, pack/guard animals, prisoner convoy
    /// escorts, in-transit captives, and relocating residents) in bright cyan regardless of resident hiding, and hides unselected stationary
    /// Fiefdom residents, animals, and town slaves when the setting is on. Reads only settings and volatile snapshots; never touches
    /// <see cref="World"/>.
    /// </summary>
    public static Vector4? FilterMapMarker(bool isCharacter, bool selected, CharacterId character, Vector4 colour)
    {
        if (isCharacter && !selected)
        {
            var mobile = FiefdomSystem.MapMobileCharacters;
            if (mobile.Count > 0 && mobile.TryGetValue(character, out int owner) && FiefdomSystem.LocalViewer.OwnsFaction(owner))
                return MobileMapColour;
            if (FiefdomSettings.Current.HideSettlersOnMap)
            {
                var hidden = FiefdomSystem.MapHiddenCharacters;
                if (hidden.Count > 0 && hidden.Contains(character)) return null;
            }
        }
        return colour;
    }

    /// <summary>
    /// Localized "Slave" subtitle for managed town slaves' overhead name tags.
    /// </summary>
    public static string SlaveSubtitle() => FiefdomText.T("Slave");

    /// <summary>
    /// Registers the overhead name-tag override when the running MeitouClient supplies <c>UiRegistration.AddNameTagOverrides</c> (0.34.0+):
    /// hides floating names above unselected Fiefdom town residents, animals, and town slaves when <see cref="FiefdomSettings.HideResidentNames"/>
    /// is enabled, and otherwise forces overhead names and a localized "Slave" subtitle on for managed town slaves belonging to the viewer's faction.
    /// Compiled once at load time with zero boxing on the fast path.
    /// </summary>
    public static void RegisterNameTagOverrides(UiRegistration registration)
    {
        try
        {
            var addMethod = typeof(UiRegistration).GetMethod("AddNameTagOverrides", BindingFlags.Public | BindingFlags.Instance);
            if (addMethod is null)
            {
                FiefdomSystem.Context?.Log("overhead name hook inactive (waiting for MeitouClient with AddNameTagOverrides)");
                return;
            }

            var funcType = addMethod.GetParameters()[0].ParameterType;
            var genArgs = funcType.GetGenericArguments();
            if (genArgs.Length != 2) return;
            var ctxType = genArgs[0];
            var retType = genArgs[1];
            var overType = Nullable.GetUnderlyingType(retType);
            if (overType is null) return;

            var charProp = ctxType.GetProperty("Character", BindingFlags.Public | BindingFlags.Instance);
            var ownProp = ctxType.GetProperty("Own", BindingFlags.Public | BindingFlags.Instance);
            var showNamesProp = ctxType.GetProperty("ShowNames", BindingFlags.Public | BindingFlags.Instance);
            var idProp = charProp?.PropertyType.GetProperty("Id", BindingFlags.Public | BindingFlags.Instance);
            var selectedProp = charProp?.PropertyType.GetProperty("Selected", BindingFlags.Public | BindingFlags.Instance);
            var inspectedProp = charProp?.PropertyType.GetProperty("Inspected", BindingFlags.Public | BindingFlags.Instance);
            if (charProp is null || showNamesProp is null || idProp is null) return;

            var visibleProp = overType.GetProperty("Visible", BindingFlags.Public | BindingFlags.Instance);
            var subtitleProp = overType.GetProperty("Subtitle", BindingFlags.Public | BindingFlags.Instance);
            var colourProp = overType.GetProperty("SubtitleColour", BindingFlags.Public | BindingFlags.Instance);
            var nullableCtor = retType.GetConstructor([overType]);

            object hideValue = Activator.CreateInstance(overType)!;
            visibleProp?.SetValue(hideValue, (bool?)false);
            object nullableHide = Activator.CreateInstance(retType, hideValue)!;
            Expression whenHide = Expression.Constant(nullableHide, retType);

            Expression whenSlave;
            if (nullableCtor is not null && visibleProp is { CanWrite: true } && visibleProp.PropertyType == typeof(bool?) && subtitleProp is { CanWrite: true } && subtitleProp.PropertyType == typeof(string) && colourProp is { CanWrite: true } && colourProp.PropertyType == typeof(Vector4?))
            {
                var subtitleCall = Expression.Call(typeof(EngineHooks).GetMethod(nameof(SlaveSubtitle), BindingFlags.Public | BindingFlags.Static)!);
                var init = Expression.MemberInit(
                    Expression.New(overType),
                    Expression.Bind(visibleProp, Expression.Constant((bool?)true, typeof(bool?))),
                    Expression.Bind(subtitleProp, subtitleCall),
                    Expression.Bind(colourProp, Expression.Constant((Vector4?)SlaveSubtitleColour, typeof(Vector4?))));
                whenSlave = Expression.New(nullableCtor, init);
            }
            else
            {
                object overValue = Activator.CreateInstance(overType)!;
                visibleProp?.SetValue(overValue, (bool?)true);
                subtitleProp?.SetValue(overValue, SlaveSubtitle());
                colourProp?.SetValue(overValue, (Vector4?)SlaveSubtitleColour);
                object nullableOver = Activator.CreateInstance(retType, overValue)!;
                whenSlave = Expression.Constant(nullableOver, retType);
            }

            var ctxParam = Expression.Parameter(ctxType, "ctx");
            var charExpr = Expression.Property(ctxParam, charProp);
            var charIdExpr = Expression.Property(charExpr, idProp);
            Expression selectedExpr = selectedProp is not null && selectedProp.PropertyType == typeof(bool)
                ? Expression.Property(charExpr, selectedProp)
                : Expression.Constant(false);
            if (inspectedProp is not null && inspectedProp.PropertyType == typeof(bool))
                selectedExpr = Expression.OrElse(selectedExpr, Expression.Property(charExpr, inspectedProp));
            Expression ownExpr = ownProp is not null && ownProp.PropertyType == typeof(bool)
                ? Expression.Property(ctxParam, ownProp)
                : Expression.Constant(true);
            var showNamesExpr = Expression.Property(ctxParam, showNamesProp);
            var helper = typeof(EngineHooks).GetMethod(nameof(EvaluateNameTag), BindingFlags.Public | BindingFlags.Static)!;
            var modeVar = Expression.Variable(typeof(int), "mode");
            var body = Expression.Block(
                [modeVar],
                Expression.Assign(modeVar, Expression.Call(helper, charIdExpr, selectedExpr, ownExpr, showNamesExpr)),
                Expression.Condition(
                    Expression.Equal(modeVar, Expression.Constant(1)),
                    whenHide,
                    Expression.Condition(
                        Expression.Equal(modeVar, Expression.Constant(2)),
                        whenSlave,
                        Expression.Default(retType))));

            var compiled = Expression.Lambda(funcType, body, ctxParam).Compile();
            addMethod.Invoke(registration, [compiled]);
            FiefdomSystem.Context?.Log("overhead name hook active (AddNameTagOverrides: hide resident names + town slave labels)");
        }
        catch (Exception e)
        {
            FiefdomSystem.Context?.Log($"could not bind overhead name hook: {e.Message}");
        }
    }

    /// <summary>
    /// Registers the building interior-opener filter when the running MeitouClient supplies <c>UiRegistration.AddInteriorOpenerFilter</c>:
    /// keeps unselected, unfollowed Fiefdom town residents, animals, and town slaves from popping building roofs open when
    /// <see cref="FiefdomSettings.HideResidentInteriors"/> is enabled. Compiled once at load time with zero reflection on the hot path.
    /// </summary>
    public static void RegisterInteriorOpenerFilter(UiRegistration registration)
    {
        try
        {
            var addMethod = typeof(UiRegistration).GetMethod("AddInteriorOpenerFilter", BindingFlags.Public | BindingFlags.Instance);
            if (addMethod is null)
            {
                SupportsInteriorOpenerFilter = false;
                FiefdomSystem.Context?.Log("interior opener filter inactive (waiting for MeitouClient with AddInteriorOpenerFilter)");
                return;
            }

            var funcType = addMethod.GetParameters()[0].ParameterType;
            var genArgs = funcType.GetGenericArguments();
            if (genArgs.Length != 2 || genArgs[1] != typeof(bool?)) return;
            var ctxType = genArgs[0];

            var charProp = ctxType.GetProperty("Character", BindingFlags.Public | BindingFlags.Instance);
            var buildingProp = ctxType.GetProperty("Building", BindingFlags.Public | BindingFlags.Instance);
            var ownProp = ctxType.GetProperty("Own", BindingFlags.Public | BindingFlags.Instance);
            var followedProp = ctxType.GetProperty("Followed", BindingFlags.Public | BindingFlags.Instance);
            var opensProp = ctxType.GetProperty("Opens", BindingFlags.Public | BindingFlags.Instance);
            var idProp = charProp?.PropertyType.GetProperty("Id", BindingFlags.Public | BindingFlags.Instance);
            var selectedProp = charProp?.PropertyType.GetProperty("Selected", BindingFlags.Public | BindingFlags.Instance);
            var inspectedProp = charProp?.PropertyType.GetProperty("Inspected", BindingFlags.Public | BindingFlags.Instance);
            if (charProp is null || idProp is null) return;

            var ctxParam = Expression.Parameter(ctxType, "ctx");
            var charExpr = Expression.Property(ctxParam, charProp);
            var charIdExpr = Expression.Property(charExpr, idProp);
            Expression buildingExpr = buildingProp is not null && buildingProp.PropertyType == typeof(string)
                ? Expression.Property(ctxParam, buildingProp)
                : Expression.Constant("");
            Expression focusedExpr = selectedProp is not null && selectedProp.PropertyType == typeof(bool)
                ? Expression.Property(charExpr, selectedProp)
                : Expression.Constant(false);
            if (inspectedProp is not null && inspectedProp.PropertyType == typeof(bool))
                focusedExpr = Expression.OrElse(focusedExpr, Expression.Property(charExpr, inspectedProp));
            Expression ownExpr = ownProp is not null && ownProp.PropertyType == typeof(bool)
                ? Expression.Property(ctxParam, ownProp)
                : Expression.Constant(true);
            Expression followedExpr = followedProp is not null && followedProp.PropertyType == typeof(bool)
                ? Expression.Property(ctxParam, followedProp)
                : Expression.Constant(false);
            Expression opensExpr = opensProp is not null && opensProp.PropertyType == typeof(bool)
                ? Expression.Property(ctxParam, opensProp)
                : Expression.Constant(true);

            var helper = typeof(EngineHooks).GetMethod(nameof(EvaluateInteriorOpener), BindingFlags.Public | BindingFlags.Static)!;
            var body = Expression.Call(helper, charIdExpr, buildingExpr, focusedExpr, ownExpr, followedExpr, opensExpr);
            var compiled = Expression.Lambda(funcType, body, ctxParam).Compile();
            addMethod.Invoke(registration, [compiled]);
            SupportsInteriorOpenerFilter = true;
            FiefdomSystem.Context?.Log("interior opener filter active (AddInteriorOpenerFilter: keep roofs closed for town residents)");
        }
        catch (Exception e)
        {
            SupportsInteriorOpenerFilter = false;
            FiefdomSystem.Context?.Log($"could not bind interior opener filter: {e.Message}");
        }
    }

    /// <summary>
    /// Host-thread interior-opener decision: returns <c>false</c> to stop an unselected, unfollowed Fiefdom resident/animal/slave from opening a
    /// building's roof when <see cref="FiefdomSettings.HideResidentInteriors"/> is on, or <c>null</c> for no opinion. Tracks refused vs opened
    /// buildings so closed-roof name-tag suppression never hides a resident when another character opens that building.
    /// </summary>
    public static bool? EvaluateInteriorOpener(CharacterId character, string building, bool focused, bool own, bool followed, bool opens)
    {
        if (s_sawNameTags)
        {
            s_sawNameTags = false;
            if (s_refusedInteriorBuilding.Count > 0) s_refusedInteriorBuilding.Clear();
            if (s_openedBuildings.Count > 0) s_openedBuildings.Clear();
        }

        if (!FiefdomSettings.Current.HideResidentInteriors || focused || followed || !opens)
        {
            if (opens && !string.IsNullOrEmpty(building)) s_openedBuildings.Add(building);
            return null;
        }

        if (own)
        {
            var hidden = FiefdomSystem.MapHiddenCharacters;
            if (hidden.Count > 0 && hidden.Contains(character))
            {
                if (!string.IsNullOrEmpty(building)) s_refusedInteriorBuilding[character] = building;
                return false;
            }
        }
        var view = FiefdomSystem.View;
        if (view.Slaves.Count > 0 && view.Slaves.TryGetValue(character, out int town)
            && (!view.TownOwners.TryGetValue(town, out int owner) || FiefdomSystem.LocalViewer.OwnsFaction(owner)))
        {
            if (!string.IsNullOrEmpty(building)) s_refusedInteriorBuilding[character] = building;
            return false;
        }
        if (!string.IsNullOrEmpty(building)) s_openedBuildings.Add(building);
        return null;
    }

    /// <summary>
    /// Host-thread name-tag decision: returns 1 to hide an unselected/uninspected Fiefdom resident/animal/slave name tag belonging to the
    /// viewer's own faction when <see cref="FiefdomSettings.HideResidentNames"/> is on (or when their interior opening was refused under a still-closed
    /// roof on this frame), 2 to show a managed town slave's tag with its subtitle, or 0 for default. Zero allocations on the fast path.
    /// </summary>
    public static int EvaluateNameTag(CharacterId character, bool focused, bool own, bool showNames)
    {
        s_sawNameTags = true;
        if (!focused && FiefdomSettings.Current.HideResidentInteriors
            && s_refusedInteriorBuilding.Count > 0
            && s_refusedInteriorBuilding.TryGetValue(character, out string? bld)
            && !s_openedBuildings.Contains(bld))
            return 1;
        if (FiefdomSettings.Current.HideResidentNames && !focused)
        {
            if (own)
            {
                var hidden = FiefdomSystem.MapHiddenCharacters;
                if (hidden.Count > 0 && hidden.Contains(character)) return 1;
            }
            var view = FiefdomSystem.View;
            if (view.Slaves.Count > 0 && view.Slaves.TryGetValue(character, out int town)
                && (!view.TownOwners.TryGetValue(town, out int owner) || FiefdomSystem.LocalViewer.OwnsFaction(owner)))
                return 1;
        }
        return ShouldShowSlaveNameTag(character, showNames) ? 2 : 0;
    }

    /// <summary>
    /// Host-thread name-tag check: true when <paramref name="character"/> is a managed town slave owned by the local viewer's faction and
    /// overhead names are turned on. Reads only the published <see cref="FiefdomView"/>; zero allocations.
    /// </summary>
    public static bool ShouldShowSlaveNameTag(CharacterId character, bool showNames)
    {
        if (!showNames) return false;
        var view = FiefdomSystem.View;
        if (view.Slaves.Count == 0 || !view.Slaves.TryGetValue(character, out int town)) return false;
        if (view.TownOwners.TryGetValue(town, out int owner) && !FiefdomSystem.LocalViewer.OwnsFaction(owner)) return false;
        return true;
    }
}
