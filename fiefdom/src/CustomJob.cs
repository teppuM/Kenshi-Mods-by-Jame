using System.IO;
using Meitou.Simulation;
using Meitou.Simulation.Construction;

namespace Fiefdom;

/// <summary>
/// One duty kind that can be placed in a custom job's ordered priority list.
/// </summary>
public enum CustomDutyKind : byte
{
    FirstAid = 1,
    Robotics = 2,
    Rescue = 3,
    Engineer = 4,
    DeliverMeals = 5,
    TidyItems = 6,
    Jailor = 7,
    CorpseDisposal = 8,
    TownPatrol = 9,
    GuardCaptain = 10,
    BeastHandler = 11,
    StewardDuties = 12,
    OperateMachine = 13,
    ManTurret = 14,
    GuardGate = 15,
    StandPost = 16,
    HaulStorage = 17,
    ModOffer = 18,
    HaulAllStorage = 19,
    FillWorkstations = 20,
    TownResearch = 21,
    TownMining = 22,
    TownFarming = 23,
    Rest = 24,
    Butcher = 25,
    Incinerate = 26,
    Bodyguard = 27,
    Spar = 28,
    CombatInstructor = 29,
    GuardTrainee = 30,
    Gladiator = 31,
}

/// <summary>
/// Lethality tier for Fiefdom gladiator arena bouts. Saved; never renumber.
/// </summary>
public enum ArenaLethality : byte
{
    /// <summary>Blows held back before limb loss or death; ends at knockout; medics patch up and jailors return downed slaves to cages.</summary>
    SafeKnockout = 0,

    /// <summary>Full unheld damage with real limb-loss and bleeding risk, ending at first knockout.</summary>
    BrutalKnockout = 1,

    /// <summary>Full unheld damage where knockout does not end the bout; the winner finishes the downed loser and corpse haulers clean up.</summary>
    ToTheDeath = 2,
}

/// <summary>
/// Outcome when a gladiator slave reaches the town's optional arena win target for freedom. Saved; never renumber.
/// </summary>
public enum ArenaFreedomReward : byte
{
    /// <summary>Slavery cleared, shackles removed, and safe exit amnesty granted out the gate.</summary>
    SetFree = 0,

    /// <summary>Slavery cleared and the gladiator joins the town as a free resident (or directly into an open guard post if space exists).</summary>
    RecruitIntoTown = 1,
}

/// <summary>
/// How hard autonomous town sparring bouts run. Saved; never renumber.
/// </summary>
public enum SparIntensity : byte
{
    /// <summary>Low-damage practice drill stopping around 55% health or after a short round so fighters stay combat-ready with minimal bed time.</summary>
    LightDrill = 0,

    /// <summary>Full safe spar up to knockout or the near-injury stop floor (never losing limbs or dying), for heavier toughness training.</summary>
    FullSpar = 1,
}

/// <summary>
/// Ring radius size around an optional designated sparring spot. Saved; never renumber.
/// </summary>
public enum SparRingSize : byte
{
    Small = 0,
    Medium = 1,
    Large = 2,
}

/// <summary>
/// Which open guard line a Guard Trainee automatically graduates into once reaching the configured combat skill threshold. Saved; never renumber.
/// </summary>
public enum GraduationTarget : byte
{
    Either = 0,
    PatrolGuard = 1,
    GateGuard = 2,
}

/// <summary>
/// One entry in a custom job's ordered priority list. Town-wide duties leave <see cref="Site"/> empty; building duties name the target site ID;
/// character-targeted duties (<see cref="CustomDutyKind.Bodyguard"/>) store the protected character's stable lasting ID.
/// </summary>
public sealed record CustomDuty(CustomDutyKind Kind, string Site = "", int Offer = 0)
{
    /// <summary>
    /// Whether this duty references a specific building site in town.
    /// </summary>
    public bool NeedsSite => Kind is CustomDutyKind.OperateMachine or CustomDutyKind.ManTurret or CustomDutyKind.GuardGate
        or CustomDutyKind.StandPost or CustomDutyKind.HaulStorage or CustomDutyKind.ModOffer;

    /// <summary>
    /// Whether this duty targets a specific character (stored by stable lasting ID in <see cref="Site"/>).
    /// </summary>
    public bool NeedsCharacter => Kind == CustomDutyKind.Bodyguard;

    /// <summary>
    /// Whether this duty is a native Kenshi perma-job synced onto the character's job list while on shift.
    /// </summary>
    public bool IsNativePermaJob => Kind is CustomDutyKind.FirstAid or CustomDutyKind.Robotics or CustomDutyKind.Rescue
        or CustomDutyKind.Engineer or CustomDutyKind.OperateMachine or CustomDutyKind.ManTurret
        or CustomDutyKind.HaulStorage or CustomDutyKind.ModOffer
        or CustomDutyKind.HaulAllStorage or CustomDutyKind.FillWorkstations
        or CustomDutyKind.TownResearch or CustomDutyKind.TownMining or CustomDutyKind.TownFarming
        or CustomDutyKind.Rest or CustomDutyKind.Bodyguard;

    /// <summary>
    /// Whether this duty makes a custom job Guard-class (barracks housing, guard wage, kit carrying, muster participation).
    /// </summary>
    public bool IsGuardDuty => Kind is CustomDutyKind.TownPatrol or CustomDutyKind.GuardGate or CustomDutyKind.GuardCaptain;

    /// <summary>
    /// Short display label for a town-wide duty kind.
    /// </summary>
    public static string TownWideLabel(CustomDutyKind kind) => kind switch
    {
        CustomDutyKind.FirstAid => "First Aid (medic)",
        CustomDutyKind.Robotics => "Robotics (repair)",
        CustomDutyKind.Rescue => "Rescue allies",
        CustomDutyKind.Engineer => "Engineer (build & repair)",
        CustomDutyKind.DeliverMeals => "Deliver meals",
        CustomDutyKind.TidyItems => "Tidy loose items",
        CustomDutyKind.Jailor => "Jailor (cage, feed & recruit)",
        CustomDutyKind.CorpseDisposal => "Corpse disposal",
        CustomDutyKind.TownPatrol => "Town guard patrol",
        CustomDutyKind.GuardCaptain => "Guard Captain (muster)",
        CustomDutyKind.BeastHandler => "Beast handler",
        CustomDutyKind.StewardDuties => "Steward duties",
        CustomDutyKind.HaulAllStorage => "Haul to storage (all)",
        CustomDutyKind.FillWorkstations => "Fill & empty machines (all)",
        CustomDutyKind.TownResearch => "Research (all benches)",
        CustomDutyKind.TownMining => "Mine resources (best yield)",
        CustomDutyKind.TownFarming => "Farm crops (all farms)",
        CustomDutyKind.Rest => "Rest (sit on chair)",
        CustomDutyKind.Butcher => "Butcher (loot animals)",
        CustomDutyKind.Incinerate => "Incinerate unwanted items",
        CustomDutyKind.Spar => "Sparring partner",
        CustomDutyKind.CombatInstructor => "Combat Instructor",
        CustomDutyKind.GuardTrainee => "Guard Trainee",
        CustomDutyKind.Gladiator => "Gladiator",
        _ => kind.ToString(),
    };

    /// <summary>
    /// Plain-English mouseover tooltip for every Fiefdom-defined custom duty (empty for stock per-machine <see cref="CustomDutyKind.OperateMachine"/>).
    /// Highlights paired duties and optional or required spots.
    /// </summary>
    public static string DutyTooltip(CustomDutyKind kind) => kind switch
    {
        CustomDutyKind.FirstAid => "Bandages injured townspeople, guards, and allies using first aid kits.",
        CustomDutyKind.Robotics => "Repairs damaged skeletons and robotic limbs using skeleton repair kits.",
        CustomDutyKind.Rescue => "Carries downed allies to open beds or repair beds in town.",
        CustomDutyKind.Engineer => "Constructs planned buildings and repairs damaged walls, gates, and structures.",
        CustomDutyKind.DeliverMeals => "Carries spare meals from Town Stock to hungry residents, guards, and caged prisoners.",
        CustomDutyKind.TidyItems => "Picks up loose items on the ground in town and stores them in Town Stock boxes.",
        CustomDutyKind.Jailor => "Carries downed hostiles to cages, feeds captives, and handles enslaving or recruiting per Policies.",
        CustomDutyKind.CorpseDisposal => "Carries dead bodies out of town or burns them in an item furnace.",
        CustomDutyKind.TownPatrol => "Patrols between town buildings and gates and answers guard captain muster calls.",
        CustomDutyKind.GuardCaptain => "Calls town guards to rally behind threatened gates when hostiles approach.",
        CustomDutyKind.BeastHandler => "Feeds, tends, heals, and coaches town animals up to the Beast handler training cap.",
        CustomDutyKind.StewardDuties => "Interviews arriving settlers, fills open posts, and sentences caged prisoners.",
        CustomDutyKind.HaulAllStorage => "Hauls finished items and loose goods into matching Town Stock storage boxes.",
        CustomDutyKind.FillWorkstations => "Empties automatic machine outputs and keeps town workstations stocked with raw materials.",
        CustomDutyKind.TownResearch => "Works at any open research bench in town to advance queued technologies.",
        CustomDutyKind.TownMining => "Mines the highest-yield iron, copper, or stone deposit available to the town.",
        CustomDutyKind.TownFarming => "Tends, waters, and harvests all farm plots and hydroponics belonging to the town.",
        CustomDutyKind.Rest => "Sits on a free chair or bench when higher-priority duties have no active work.",
        CustomDutyKind.Butcher => "Loots meat, skins, and pelts from downed or dead wild and hostile animals.",
        CustomDutyKind.Incinerate => "Burns loose raid clutter and items placed in Disposal boxes inside a town item furnace.",
        CustomDutyKind.Bodyguard => "Follows and protects one specific person, packing road meals and staying exempt from town musters.",
        CustomDutyKind.GuardGate => "Holds a flanking post just inside the chosen wall gate (honors that gate's muster call setting).",
        CustomDutyKind.StandPost => "Stands or sits on duty at the chosen decorative seat, table, or lamp post.",
        CustomDutyKind.ManTurret => "Mans the chosen mounted turret and defends town approaches.",
        CustomDutyKind.HaulStorage => "Fills, empties, or hauls items for the chosen specific machine or storage container.",
        CustomDutyKind.ModOffer => "Runs the chosen modded furniture or building job offer.",
        CustomDutyKind.Spar => "Pairs with: any other ready Sparring partner in town for safe combat training. Optional spot: choose a Sparring spot on this job for a ring, or leave unset for free brawling in town.",
        CustomDutyKind.CombatInstructor => "Pairs with: Guard Trainee. Drills ready trainees first (teaching fast via stronger-opponent combat), then falls through to lower duties like Town guard patrol when no trainee is ready. Optional spot: choose a Sparring spot on this job.",
        CustomDutyKind.GuardTrainee => "Pairs with: Combat Instructor (or another ready Guard Trainee when no instructor is free). Trains combat skills, falls through to lower duties while resting, and can auto-graduate into open Patrol or Gate Guard posts. Optional spot: choose a Sparring spot on this job.",
        CustomDutyKind.Gladiator => "Pairs with: opted-in slave gladiators or other free townsperson gladiators inside the town's Arena ring. Uses the town's Arena lethality rule (Safe knockout, Brutal knockout, or To the death) from the Law & Defense tab.",
        _ => "",
    };

    /// <summary>
    /// All town-wide duty kinds in display order for the duty picker.
    /// </summary>
    public static readonly CustomDutyKind[] AllTownWide =
    [
        CustomDutyKind.FirstAid,
        CustomDutyKind.Robotics,
        CustomDutyKind.Rescue,
        CustomDutyKind.Engineer,
        CustomDutyKind.FillWorkstations,
        CustomDutyKind.HaulAllStorage,
        CustomDutyKind.TownResearch,
        CustomDutyKind.TownMining,
        CustomDutyKind.TownFarming,
        CustomDutyKind.DeliverMeals,
        CustomDutyKind.TidyItems,
        CustomDutyKind.Butcher,
        CustomDutyKind.Incinerate,
        CustomDutyKind.Jailor,
        CustomDutyKind.CorpseDisposal,
        CustomDutyKind.TownPatrol,
        CustomDutyKind.GuardCaptain,
        CustomDutyKind.BeastHandler,
        CustomDutyKind.StewardDuties,
        CustomDutyKind.Spar,
        CustomDutyKind.CombatInstructor,
        CustomDutyKind.GuardTrainee,
        CustomDutyKind.Gladiator,
        CustomDutyKind.Rest,
    ];
}

/// <summary>
/// A player-defined custom job belonging to one Fiefdom town (save format 32).
/// </summary>
public sealed class CustomJobDef
{
    public string Id { get; init; } = "";
    public string Town { get; init; } = "";
    public string Name { get; set; } = "Custom job";
    /// <summary>0 = unlimited, otherwise max assigned workers.</summary>
    public int Capacity { get; set; }
    /// <summary>Explicit Guard-class toggle (also true automatically when any guard duty is included).</summary>
    public bool GuardClass { get; set; }
    /// <summary>Whether the Steward may auto-staff idle residents into this custom job (default false).</summary>
    public bool StewardFills { get; set; }
    /// <summary>Sparring intensity when this job holds a sparring duty (saved in format 51; default LightDrill).</summary>
    public SparIntensity SparMode { get; set; } = SparIntensity.LightDrill;
    /// <summary>Optional building, training dummy, torch, campfire, rug, or cosmetic post ID anchoring a sparring ring (empty = free brawling in town).</summary>
    public string SparRingSite { get; set; } = "";
    /// <summary>Radius size of the optional sparring ring around <see cref="SparRingSite"/>.</summary>
    public SparRingSize SparRingSize { get; set; } = SparRingSize.Medium;
    /// <summary>Average Melee Attack / Melee Defense threshold at which a Guard Trainee auto-graduates into an open guard post (0 = Off).</summary>
    public int GraduateSkill { get; set; }
    /// <summary>Which open guard line a qualifying Guard Trainee graduates into.</summary>
    public GraduationTarget GraduateTarget { get; set; } = GraduationTarget.Either;
    public List<CustomDuty> Duties { get; } = [];

    /// <summary>
    /// Whether this custom job uses Guard-class housing, wages, kit-carrying, and muster rules.
    /// </summary>
    public bool EffectiveGuardClass => GuardClass || Duties.Any(static d => d.IsGuardDuty);

    /// <summary>Whether this custom job includes any practice sparring duty.</summary>
    public bool HasSparDuty => Duties.Any(static d => d.Kind is CustomDutyKind.Spar or CustomDutyKind.CombatInstructor or CustomDutyKind.GuardTrainee);

    /// <summary>Whether this custom job includes the free-townsperson <see cref="CustomDutyKind.Gladiator"/> arena duty.</summary>
    public bool HasGladiatorDuty => Duties.Any(static d => d.Kind == CustomDutyKind.Gladiator);

    /// <summary>Whether this custom job includes any sparring or gladiator arena duty.</summary>
    public bool HasAnyBoutDuty => HasSparDuty || HasGladiatorDuty;

    /// <summary>Whether this custom job includes the <see cref="CustomDutyKind.GuardTrainee"/> duty.</summary>
    public bool HasTraineeDuty => Duties.Any(static d => d.Kind == CustomDutyKind.GuardTrainee);

    public void Write(BinaryWriter w)
    {
        w.Write(Id);
        w.Write(Town);
        w.Write(Name);
        w.Write(Capacity);
        w.Write(GuardClass);
        w.Write(StewardFills);
        w.Write(Duties.Count);
        foreach (var d in Duties)
        {
            w.Write((byte)d.Kind);
            w.Write(d.Site);
            w.Write(d.Offer);
        }
    }

    public static CustomJobDef Read(BinaryReader r)
    {
        var def = new CustomJobDef
        {
            Id = r.ReadString(),
            Town = r.ReadString(),
            Name = r.ReadString(),
            Capacity = r.ReadInt32(),
            GuardClass = r.ReadBoolean(),
            StewardFills = r.ReadBoolean(),
        };
        for (int n = r.ReadInt32(); n > 0; n--)
            def.Duties.Add(new CustomDuty((CustomDutyKind)r.ReadByte(), r.ReadString(), r.ReadInt32()));
        return def;
    }

    public void Hash(ref StateHasher hasher)
    {
        hasher.Add(Rng.StableHash(Id) + 1200);
        hasher.Add(Rng.StableHash(Town));
        hasher.Add(Rng.StableHash(Name));
        hasher.Add(Capacity);
        hasher.Add(GuardClass);
        hasher.Add(StewardFills);
        hasher.Add((int)SparMode + 1210);
        hasher.Add(Rng.StableHash(SparRingSite));
        hasher.Add((int)SparRingSize + 1220);
        hasher.Add(GraduateSkill + 1230);
        hasher.Add((int)GraduateTarget + 1240);
        hasher.Add(Duties.Count);
        foreach (var d in Duties)
        {
            hasher.Add((int)d.Kind);
            hasher.Add(Rng.StableHash(d.Site));
            hasher.Add(d.Offer);
        }
    }
}

/// <summary>
/// One duty in a custom job, formatted for the Work tab inspector.
/// </summary>
public sealed record CustomDutyView(CustomDutyKind Kind, string Site, int Offer, string Label);

/// <summary>
/// One selectable building-specific duty in town for the custom job editor's add-duty picker.
/// </summary>
public sealed record CustomDutyOption(CustomDutyKind Kind, string Site, int Offer, string Label);

/// <summary>
/// One copyable baseline job (built-in Fiefdom job, town workstation, or another town's custom job) for creating a new custom job.
/// </summary>
public sealed record CustomJobBaseline(string Key, string Label);

/// <summary>
/// One selectable building or placed object in town that can anchor a sparring ring.
/// </summary>
public sealed record SparRingOption(string SiteId, string Label);

/// <summary>
/// Snapshot of one custom job for the Work tab inspector and editor.
/// </summary>
public sealed record CustomJobView(
    string Id,
    string Name,
    int Capacity,
    bool GuardClass,
    bool EffectiveGuardClass,
    bool StewardFills,
    long DailyWageEstimate,
    IReadOnlyList<CustomDutyView> Duties,
    SparIntensity SparMode = SparIntensity.LightDrill,
    string SparRingSite = "",
    string SparRingLabel = "",
    SparRingSize SparRingSize = SparRingSize.Medium,
    int GraduateSkill = 0,
    GraduationTarget GraduateTarget = GraduationTarget.Either);

/// <summary>Creates a new custom job in <paramref name="Town"/>, optionally copying duties from <paramref name="BaselineKey"/>.</summary>
public sealed record CreateCustomJob(int Town, string Name, string BaselineKey = "") : SimCommand, IPausedCommand;

/// <summary>Renames an existing custom job.</summary>
public sealed record RenameCustomJob(string JobId, string Name) : SimCommand, IPausedCommand;

/// <summary>Cycles or sets a custom job's headcount capacity (0 = unlimited).</summary>
public sealed record SetCustomJobCapacity(string JobId, int Capacity) : SimCommand, IPausedCommand;

/// <summary>Toggles a custom job's explicit Guard-class flag, moving active workers cleanly between home and guard squads.</summary>
public sealed record SetCustomJobGuardClass(string JobId, bool GuardClass) : SimCommand, IPausedCommand;

/// <summary>Toggles whether the Steward may auto-staff idle residents into this custom job.</summary>
public sealed record SetCustomJobStewardFills(string JobId, bool StewardFills) : SimCommand, IPausedCommand;

/// <summary>Sets a custom job's sparring intensity, optional ring spot site ID (empty for free brawling), and ring radius size.</summary>
public sealed record SetCustomJobSparOptions(string JobId, SparIntensity Mode, string RingSite, SparRingSize RingSize) : SimCommand, IPausedCommand;

/// <summary>Sets a custom job's Guard Trainee auto-graduation combat skill threshold (0 = Off) and target guard line.</summary>
public sealed record SetCustomJobGraduation(string JobId, int Skill, GraduationTarget Target) : SimCommand, IPausedCommand;

/// <summary>Adds a duty to a custom job's priority list.</summary>
public sealed record AddCustomJobDuty(string JobId, CustomDutyKind Kind, string Site = "", int Offer = 0) : SimCommand, IPausedCommand;

/// <summary>Removes the duty at <paramref name="Index"/> from a custom job.</summary>
public sealed record RemoveCustomJobDuty(string JobId, int Index) : SimCommand, IPausedCommand;

/// <summary>Moves the duty at <paramref name="Index"/> up (<paramref name="Delta"/> = -1) or down (+1) in priority.</summary>
public sealed record MoveCustomJobDuty(string JobId, int Index, int Delta) : SimCommand, IPausedCommand;

/// <summary>Deletes a custom job, returning all its workers to idle and handing in their uniforms.</summary>
public sealed record DeleteCustomJob(string JobId) : SimCommand, IPausedCommand;

/// <summary>Assigns an idle or chosen town resident to a custom job.</summary>
public sealed record AddCustomJobWorker(int Town, string JobId, CharacterId Character) : SimCommand, IPausedCommand;

/// <summary>Removes a resident from their custom job (or the last assigned worker when <paramref name="Character"/> is none).</summary>
public sealed record RemoveCustomJobWorker(int Town, string JobId, CharacterId Character) : SimCommand, IPausedCommand;
