using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Combat;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace Execution;

/// <summary>
/// The mod's entry: registers the execution system, the Executing job, the weapon swings and the interface (the right-click menu row, the limb
/// menu and the AI tab's Execute Neutrals option), all through the game's mod hooks; the mod patches nothing.
/// </summary>
public sealed partial class ExecutionMod : IMod
{
    /// <summary>
    /// The execution swing each weapon kind plays (the game's COMBAT_TECHNIQUE records): heavy weapons, hackers, blunt weapons, polearms and
    /// sabres chop down, katanas cut down, bare hands kick; other kinds keep the prison executioners' chop.
    /// </summary>
    static readonly (WeaponCategory Kind, string Technique)[] SwingByKind =
    [
        (WeaponCategory.Heavy, "heavy downcut v2"), (WeaponCategory.Hackers, "heavy downcut v2"), (WeaponCategory.Blunt, "heavy downcut v2"),
        (WeaponCategory.Polearms, "heavy downcut v2"), (WeaponCategory.Sabres, "heavy downcut v2"), (WeaponCategory.Katanas, "Downward combo"),
        (WeaponCategory.Unarmed, "ma kicklow"),
    ];

    /// <summary>
    /// The mod's context, kept for the interface to queue its orders.
    /// </summary>
    internal static ModContext? Context { get; private set; }

    internal static ExecutionSettings Settings { get; } = new();

    /// <summary>
    /// The execution swings of each weapon kind (<see cref="WeaponCategory"/> as a number), preferred first then playable attack fallbacks, read
    /// from the game data.
    /// </summary>
    internal static Dictionary<int, CombatTechnique[]> Swings { get; } = [];

    /// <summary>
    /// Every loaded swing technique by its record string identifier, for multiplayer replicas decoding active swings.
    /// </summary>
    internal static Dictionary<string, CombatTechnique> TechniquesById { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Registers the execution system (after every standard system, so its slow step sees the tick's combat), the Executing job (named in the
    /// jobs panel and saved by the game), the swing the animation plays while chopping, and the interface.
    /// </summary>
    public void Initialize(ModContext context)
    {
        Context = context;
        bool hasCatalog = ExecutionText.Register(context);
        var settings = context.AddSettings(Settings);
        settings.GetType().GetMethod("MakeServerWide", [typeof(string[])])
            ?.Invoke(settings, [new[] { nameof(ExecutionSettings.OneStrikeExecution) }]);
        settings.Changed += SyncSetting;
        context.AddSystem("executions", SystemFactory(context), SystemAnchor.End);
        context.AddJobType(ExecutionSystem.Row, hasCatalog ? ExecutionSystem.JobName : ExecutionText.Tr(ExecutionSystem.JobName));
        LoadSwings(context);
        context.AddCombatMove(Swing);
        context.AddUi(new MaimMenu());
        ExecutionNetwork.Register(context);
    }

    /// <summary>
    /// The execution system's factory for the running game: the chooser registry's (code-mod API 3) from Execution.Chooser.dll beside the mod
    /// when the game has the registry, else the decision system's.
    /// </summary>
    static Func<SystemBuildContext, ITickSystem> SystemFactory(ModContext context)
    {
        if (typeof(DecisionSystem).Assembly.GetType("Meitou.Simulation.Ai.ChooserRegistry") is null) return LegacyFactory();

        var load = AssemblyLoadContext.GetLoadContext(typeof(ExecutionMod).Assembly) ?? AssemblyLoadContext.Default;
        var chooser = load.LoadFromAssemblyPath(Path.Combine(context.Folder, "Execution.Chooser.dll"));
        return chooser.GetType("Execution.ExecutionSystemChooser", throwOnError: true)!.GetMethod("Create")!
            .CreateDelegate<Func<SystemBuildContext, ITickSystem>>();
    }

    /// <summary>
    /// The decision system's factory, apart so that a game with the chooser registry never loads <see cref="ExecutionSystemLegacy"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Func<SystemBuildContext, ITickSystem> LegacyFactory() => ExecutionSystemLegacy.Create;

    /// <summary>
    /// Reads each weapon kind's preferred swing technique and attack fallbacks from the game data; if a character's rig cannot play the preferred
    /// clip (for instance under a combat animation or race mod), <see cref="ExecutionSystem"/> falls through to a playable attack for that weapon
    /// kind or keeps the plain chop.
    /// </summary>
    static void LoadSwings(ModContext context)
    {
        var all = context.Data
            .OfType(FcsRecordType.CombatTechnique)
            .OrderBy(r => r.StringId, StringComparer.Ordinal)
            .Select(CombatTechnique.From)
            .ToArray();
        foreach (var (kind, name) in SwingByKind)
        {
            var want = WeaponCategories.TechniqueKind((int)kind);
            var list = new List<CombatTechnique>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var t in all.Where(t => t.Name == name).OrderBy(t => t.Disabled))
                if (seen.Add(t.StringId)) list.Add(t);
            if (list.Count == 0)
                context.LogError($"no combat technique '{name}': {kind} executions use a fallback swing or the plain chop");
            foreach (var t in all)
            {
                if (t.Disabled || t.IsBlock || t.IsDodge || t.IsStumbleDodge || t.IsProne || t.Animal > 8 || t.Blows <= 0) continue;
                if ((t.Kinds & want) == 0 || !seen.Add(t.StringId)) continue;
                list.Add(t);
            }
            if (list.Count > 0)
            {
                Swings[(int)kind] = [.. list];
                foreach (var t in list) TechniquesById[t.StringId] = t;
            }
        }
    }

    /// <summary>
    /// The combat move the animation plays for <paramref name="id"/>: its execution swing while it chops, else none. Read-only and thread-safe,
    /// from the swings the system's serial step set (<see cref="ExecutionSystem.SwingOf"/>).
    /// </summary>
    static CombatMove? Swing(World world, CharacterId id, long tick) =>
        (ExecutionSystem.Current is { } sys ? sys.SwingOf(id, tick) : ExecutionNetwork.LatestView?.SwingOf(id, tick)) is { } swing
            ? new CombatMove(swing.Technique, swing.Progress)
            : null;
}

partial class ExecutionMod
{
    static readonly System.Reflection.PropertyInfo? s_settingRuled =
        typeof(ModSetting).GetProperty("Ruled", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);

    static ExecutionSystem? s_syncedSystem;

    static bool IsRuled(ModSetting setting) => s_settingRuled is not null && (bool)s_settingRuled.GetValue(setting)!;

    /// <summary>
    /// Automatically copies this machine's settings into a newly loaded local or headless server simulation once on its first frame/publish.
    /// Thread-safe: may be called from the UI overlay in single-player or from the snapshot publisher on a headless server.
    /// </summary>
    internal static void SyncIfNewLocalWorld()
    {
        if (ExecutionSystem.Current is not { } sys) return;
        var prev = Volatile.Read(ref s_syncedSystem);
        if (ReferenceEquals(prev, sys)) return;
        if (!ReferenceEquals(Interlocked.CompareExchange(ref s_syncedSystem, sys, prev), prev)) return;
        if (Context is not { } context) return;
        if (sys.Group != Settings.GroupExecutions)
            context.Enqueue(new SetGroupExecutions(Settings.GroupExecutions) { Tick = context.Tick });
        if (sys.OneStrike != Settings.OneStrikeExecution)
            context.Enqueue(new SetOneStrikeExecution(Settings.OneStrikeExecution) { Tick = context.Tick });
    }

    /// <summary>
    /// Queues the changed setting for the simulation (interface or server settings thread). Does nothing when no local world or replicated view is
    /// active. For server-wide settings ruled by a modern server (<c>ModSetting.Ruled</c>), the engine forwards host/admin changes to the server and
    /// raises <c>Changed</c> there, so clients do not send redundant commands; on older multiplayer builds without <c>MakeServerWide</c>, the server's
    /// <c>AllowHostOrAdmin</c> gate enforces host/admin-only control.
    /// </summary>
    internal static void SyncSetting(ModSetting setting)
    {
        if (Context is not { } context) return;
        if (ExecutionSystem.Current is null && ExecutionNetwork.LatestView is null) return;

        if (setting.Key == nameof(ExecutionSettings.GroupExecutions))
            context.Enqueue(new SetGroupExecutions(Settings.GroupExecutions) { Tick = context.Tick });
        else if (setting.Key == nameof(ExecutionSettings.OneStrikeExecution) && !IsRuled(setting))
            context.Enqueue(new SetOneStrikeExecution(Settings.OneStrikeExecution) { Tick = context.Tick });
    }

    /// <summary>
    /// Queues the Group executions setting when the simulation's copy differs (called when opening the Violence menu).
    /// </summary>
    internal static void SyncGroupSetting()
    {
        if (Context is not { } context) return;
        if (ExecutionSystem.Current is null && ExecutionNetwork.LatestView is null) return;
        bool groupOn = Settings.GroupExecutions;
        bool? currentGroup = ExecutionNetwork.LatestView is { } view ? view.Group : ExecutionSystem.Current?.Group;
        if (currentGroup is null || currentGroup.Value != groupOn)
            context.Enqueue(new SetGroupExecutions(groupOn) { Tick = context.Tick });
    }
}

sealed class ExecutionSettings
{
    volatile bool _groupExecutions;
    volatile bool _oneStrikeExecution;

    [Setting("Group executions", Hint = "An Execute order sends all eligible selected squadmates. The Executing job helps with an execution only when it has no unclaimed target in range.")]
    public bool GroupExecutions
    {
        get => _groupExecutions;
        set => _groupExecutions = value;
    }

    [Setting("One-Strike Execution", Hint = "Executions kill in a single strike instead of taking multiple blows. Makes it much easier to execute someone by accident. In multiplayer, only the host or an admin can change this for the server.")]
    public bool OneStrikeExecution
    {
        get => _oneStrikeExecution;
        set => _oneStrikeExecution = value;
    }
}
