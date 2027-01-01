using System.Numerics;
using Meitou.Content;
using Meitou.Data;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Data.Save;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Population;
using Meitou.Simulation.Saving;
using SimWorld = Meitou.Simulation.World;

namespace VaeVictis.Tests;

/// <summary>
/// Full acceptance suite for Vae Victis - World State Overhaul covering every criterion in section 9 of the design
/// against real Kenshi data, Reactive World, Universal Wasteland Expansion, saves, and deterministic host/client worlds.
/// </summary>
public class VaeVictisAcceptanceTests
{
    const string KenshiRoot = "E:/SteamLibrary/steamapps/common/Kenshi";
    const string ReactiveWorldMod = "E:/Claude/Kenshi/mod-builder/vae-victis/test/fixtures/Reactive World.mod";
    const string Uwemod = "E:/SteamLibrary/steamapps/workshop/content/233860/2142406806/Universal Wasteland Expansion.mod";

    sealed class MutableWorldStates : IWorldStates
    {
        readonly HashSet<string> _trueStates = new(StringComparer.Ordinal);
        public void Set(string id, bool value)
        {
            if (value) _trueStates.Add(id);
            else _trueStates.Remove(id);
        }

        public bool IsTrue(string worldStateId) => _trueStates.Contains(worldStateId);
    }

    static (GameDatabase Db, WorldLevelData Level) LoadKenshi(bool includeInteriors = false, params (string Name, string Path)[] extraMods)
    {
        var install = GameInstall.Open(KenshiRoot);
        var order = LoadOrder.BaseGame(install);
        foreach (var (name, path) in extraMods)
        {
            Assert.True(File.Exists(path), $"Missing mod file: {path}");
            order.Entries.Add(new LoadOrderEntry(name, path));
        }

        var db = GameDatabase.Load(order);
        var level = WorldLevelData.Load(install, order, includeInteriors: includeInteriors);
        return (db, level);
    }

    static PopulationData BuildRealPopulation(GameDatabase db, WorldLevelData level, IWorldStates? states = null, bool contents = false)
    {
        var placements = level.Towns().ToList();
        var layouts = contents ? new BuildingLayouts(db, level.Interiors) : null;
        var buildings = TownBuildings.Build(db, level, layouts, (_, _) => 0f, contents: contents);
        var made = PopulationData.Create(db, placements, buildings: buildings);
        if (states is null) return made;

        return new PopulationData
        {
            Db = made.Db,
            Sites = made.Sites,
            Factions = made.Factions,
            PlayerFaction = made.PlayerFaction,
            Relations = made.Relations,
            SiteFactions = made.SiteFactions,
            States = states,
        };
    }

    static (SimWorld World, PopulationSystem Pop, VaeVictisSystem Vv, List<string> Logs) CreateWorld(
        PopulationData data, VaeVictisSettings? settings = null, ulong seed = 42, bool noTakeovers = false)
    {
        var walk = new OpenGroundWalkability((_, _) => 0f);
        var logs = new List<string>();
        var cfg = settings ?? new VaeVictisSettings();
        var scanner = DialogueHatredScanner.Build(data);
        var vv = new VaeVictisSystem(data, cfg, scanner, logs.Add);
        var pop = new PopulationSystem(data, new PopulationSettings { CheckEveryTicks = 1, UnloadGraceSeconds = 1, TownUnloadGraceSeconds = 1 });
        var move = new MovementSystem(new PathService(walk, synchronous: true));
        var world = new SimWorld(
            new WorldSettings
            {
                Seed = seed,
                PublishSnapshots = false,
                Server = noTakeovers ? new ServerScaling { NoTakeovers = true } : null,
            },
            walk,
            [pop, move, vv]);
        world.Player.Faction = data.PlayerFaction;
        vv.Ready(world, loaded: false);
        return (world, pop, vv, logs);
    }

    static void Focus(SimWorld world, Vector3 at, int ticks)
    {
        world.Commands.Enqueue(new FocusCommand(at) { Tick = world.Tick });
        world.RunTicks(ticks);
    }

    static string FindStateId(GameDatabase db, string nameFragment) =>
        db.OfType(FcsRecordType.WorldEventState)
            .First(r => r.Name.Contains(nameFragment, StringComparison.OrdinalIgnoreCase))
            .StringId;

    static TownSite FindTown(PopulationData data, string exactName) =>
        data.Sites.First(s => string.Equals(s.Town.Name, exactName, StringComparison.OrdinalIgnoreCase));

    static string FindRaceId(GameDatabase db, string exactName) =>
        db.OfType(FcsRecordType.Race)
            .First(r => string.Equals(r.Name, exactName, StringComparison.OrdinalIgnoreCase))
            .StringId;

    static string FindFactionId(GameDatabase db, string exactName) =>
        db.OfType(FcsRecordType.Faction)
            .First(r => string.Equals(r.Name, exactName, StringComparison.OrdinalIgnoreCase))
            .StringId;

    static void SeedAllAlive(GameDatabase db, MutableWorldStates ws)
    {
        foreach (var rec in db.OfType(FcsRecordType.WorldEventState))
        {
            var npcs = rec.GetReferences("NPC is");
            if (npcs.Count > 0 && npcs.All(r => r.Values.Value0 == 1)
                && rec.GetReferences("player ally").Count == 0 && rec.GetReferences("player enemy").Count == 0)
                ws.Set(rec.StringId, true);
        }
    }

    // Criterion 1 + 3 + 7 + 8: Stack falls to Shek Kingdom with real Kenshi data,
    // player-owned house stays untouched, save/load between changeover & first visit preserves aftermath,
    // and two worlds with the same seed produce the exact same state hash.
    [Fact]
    public void C1_C3_C7_C8_Stack_falls_to_Shek_preserves_residents_player_house_save_and_determinism()
    {
        var (db, level) = LoadKenshi();
        var states1 = new MutableWorldStates();
        SeedAllAlive(db, states1);
        var data1 = BuildRealPopulation(db, level, states1);
        var stack = FindTown(data1, "Stack");
        var away = new Vector3(-250000, 0, -250000);

        // Find the Shek override version of Stack and its required world states.
        string shekFacId = FindFactionId(db, "Shek Kingdom");
        var shekStack = stack.Record.OverrideTown
            .Select(l => db.Find(l.Id))
            .Where(r => r is { Type: FcsRecordType.Town })
            .Select(r => TownData.From(r!))
            .First(td => td.Faction == shekFacId);
        Assert.NotEmpty(shekStack.WorldState);

        var (world1, pop1, vv1, _) = CreateWorld(data1, seed: 777);
        using var _ = world1;

        // Visit Stack so its real Holy Nation residents spawn and fixtures register.
        Focus(world1, stack.Position, 10);
        Assert.Equal(SiteStatus.Loaded, pop1.StatusOf(stack.Index));

        // Player takes over one real standing house in Stack (Criterion 3).
        var boughtHouse = stack.Buildings.First(b => b.CanHouse && !b.Destroyed && world1.Fixtures.OfBuilding(b.Key).Any(f => f.Kind == FixtureKind.Door));
        Assert.True(world1.Fixtures.TakeOverBuilding(world1, boughtHouse.Key));
        var otherHouse = stack.Buildings.First(b => b.Key != boughtHouse.Key && b.CanHouse && !b.Destroyed && world1.Fixtures.OfBuilding(b.Key).Any(f => f.Kind == FixtureKind.Door));

        // Leave Stack so it unloads cleanly with Stored squads.
        Focus(world1, away, 220);
        Assert.Equal(SiteStatus.Unloaded, pop1.StatusOf(stack.Index));
        var beforePlatoons = world1.Platoons.All
            .Where(p => p.Origin == stack.Index && p.Pinned && !p.Guest && !p.Dead)
            .ToList();
        Assert.NotEmpty(beforePlatoons);

        // Flip every world state required for Shek Kingdom Stack (e.g. High Inquisitor Seta dead/imprisoned, Esata alive).
        foreach (var req in shekStack.WorldState)
            states1.Set(req.Id, req.V0 != 0);

        // Run ticks until Vae Victis executes Stack's takeover off-screen.
        world1.RunTicks(120);
        Assert.Equal(shekStack.Id, stack.Replacement?.Id);
        var report = Assert.Single(vv1.History, r => r.SiteIndex == stack.Index);
        Assert.NotEmpty(report.Entries);

        // Criterion 1: Every former resident is explicitly accounted for (stay, refuge, capture, enslave, kill, or wander).
        Assert.All(report.Entries, e => Assert.NotEqual(ResidentFate.Default, e.Fate));
        int shekIdx = data1.FactionIndex(shekFacId);
        Assert.Equal(shekIdx, data1.FactionOfSite(stack.Index));

        // Deferred PopulateEmptyHomes must be queued for first visit (since town is unloaded during takeover).
        Assert.Contains(vv1.Pending, p => p.SiteIndex == stack.Index && p.Kind == PendingAftermathKind.PopulateEmptyHomes);

        // Criterion 3: Player-owned house kept player ownership; non-player house transferred to Shek Kingdom!
        Assert.Equal(data1.PlayerFaction, world1.Fixtures.OwnerOf(boughtHouse.Key));
        Assert.Equal(shekIdx, world1.Fixtures.OwnerOf(otherHouse.Key));

        // Criterion 7: Save Vae Victis state between changeover and first visit, reload into a fresh world, and verify pending aftermath survives.
        using var ms = new MemoryStream();
        vv1.Write(ms);
        ms.Position = 0;

        string root = Path.Combine(Path.GetTempPath(), "vv-c7-" + Guid.NewGuid().ToString("N"));
        try
        {
            string dir = Path.Combine(root, "save");
            var opts = new SaveCaptureOptions
            {
                Placements = level.Towns().ToList(),
                Levels = level,
            };
            var save = SaveCapture.Capture(world1, data1, new SaveClock(1, 14, 0), null, opts, SaveCapture.PrepareBase(data1, null, opts));
            save.Write(dir);

            var statesReload = new MutableWorldStates();
            SeedAllAlive(db, statesReload);
            foreach (var req in shekStack.WorldState) statesReload.Set(req.Id, req.V0 != 0);
            var dataReload = BuildRealPopulation(db, level, statesReload);
            var (worldReload, popReload, vvReload, _) = CreateWorld(dataReload, seed: 777);
            using var __ = worldReload;
            SaveLoader.Load(worldReload, SaveGame.Load(dir), dataReload, new SaveLoadOptions { ApplyRelations = false });
            vvReload.Read(ms);
            vvReload.Ready(worldReload, loaded: true);

            Assert.Equal(vv1.Pending.Count, vvReload.Pending.Count);
            Assert.Equal(shekStack.Id, dataReload.Sites[stack.Index].Replacement?.Id);

            // First visit after reload: Stack loads under Shek Kingdom, player house stays player-owned, pending aftermath (including
            // PopulateEmptyHomes) executes cleanly and spawns new Shek residents in empty homes!
            Focus(worldReload, stack.Position, 180);
            Assert.Equal(SiteStatus.Loaded, popReload.StatusOf(stack.Index));
            Assert.Equal(dataReload.PlayerFaction, worldReload.Fixtures.OwnerOf(boughtHouse.Key));
            Assert.DoesNotContain(vvReload.Pending, p => p.SiteIndex == stack.Index);
            Assert.Contains(worldReload.Squads.All, s => s.Town == stack.Index && s.Faction == shekIdx && !s.Dead && s.Members.Count > 0);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }

        // Criterion 8: Determinism check: second fresh world with same seed and identical inputs produces the EXACT same state hash.
        var states2 = new MutableWorldStates();
        SeedAllAlive(db, states2);
        var data2 = BuildRealPopulation(db, level, states2);
        var (world2, pop2, vv2, _) = CreateWorld(data2, seed: 777);
        using var ___ = world2;
        Focus(world2, stack.Position, 10);
        Assert.True(world2.Fixtures.TakeOverBuilding(world2, boughtHouse.Key));
        Focus(world2, away, 220);
        foreach (var req in shekStack.WorldState) states2.Set(req.Id, req.V0 != 0);
        world2.RunTicks(120);

        Assert.Equal(world1.StateHash(), world2.StateHash());
        Assert.Equal(vv1.History.Count, vv2.History.Count);
    }

    // Criterion 2: Holy Nation dialogue hatred scanner & takeover:
    // unnamed Skeletons killed, Shek & Hivers captured/enslaved (sent to Rebirth), Greenlanders accepted.
    [Fact]
    public void C2_Holy_Nation_takeover_kills_unnamed_Skeletons_and_captures_Shek_and_Hivers()
    {
        var (db, level) = LoadKenshi();
        var data = BuildRealPopulation(db, level);
        var scanner = DialogueHatredScanner.Build(data);

        string hnId = FindFactionId(db, "The Holy Nation");
        string skeletonId = FindRaceId(db, "Skeleton");
        string shekId = FindRaceId(db, "Shek");
        string hivePrinceId = FindRaceId(db, "Hive Prince");
        string greenlanderId = FindRaceId(db, "Greenlander");

        Assert.True(scanner.Profiles.TryGetValue(hnId, out var hn));
        Assert.False(hn!.AntiSlavery);
        Assert.True(hn.KillsOnSight(skeletonId, hasRoboticLimbs: false), "Holy Nation must kill Skeletons on sight");
        Assert.True(hn.KillsOnSight(greenlanderId, hasRoboticLimbs: true), "Holy Nation must kill robotic limbs on sight");
        Assert.True(hn.CapturesOnSight(shekId, hasRoboticLimbs: false), "Holy Nation must capture Shek on sight");
        Assert.True(hn.CapturesOnSight(hivePrinceId, hasRoboticLimbs: false), "Holy Nation must capture Hivers on sight");
        Assert.True(hn.AcceptsResident(greenlanderId, hasRoboticLimbs: false), "Holy Nation must accept Greenlanders");

        // Run FatePlanner for a Holy Nation takeover of Squin with mixed Skeleton, Shek, Hiver, and Greenlander residents.
        var squin = FindTown(data, "Squin");
        int shekFac = data.FactionIndex(FindFactionId(db, "Shek Kingdom"));
        int hnFac = data.FactionIndex(hnId);
        var (world, _, _, _) = CreateWorld(data, seed: 101);
        using var _ = world;

        var planner = new FatePlanner(scanner);
        var residents = new List<UnloadedMemberInfo>
        {
            new(1, 0, "Unnamed Skeleton", "skel-1", skeletonId, "Skeleton", IsNamed: false, HasRoboticLimbs: false, IsEnemyFighter: false, shekFac),
            new(1, 1, "Named Skeleton", "skel-u", skeletonId, "Skeleton", IsNamed: true, HasRoboticLimbs: false, IsEnemyFighter: false, shekFac),
            new(1, 2, "Shek Shopkeep", "shek-1", shekId, "Shek", IsNamed: false, HasRoboticLimbs: false, IsEnemyFighter: false, shekFac),
            new(1, 3, "Hiver Drifter", "hive-1", hivePrinceId, "Hive Prince", IsNamed: false, HasRoboticLimbs: false, IsEnemyFighter: false, shekFac),
            new(1, 4, "Greenlander Citizen", "green-1", greenlanderId, "Greenlander", IsNamed: false, HasRoboticLimbs: false, IsEnemyFighter: false, shekFac),
            new(1, 5, "Cyborg Greenlander", "green-2", greenlanderId, "Greenlander", IsNamed: false, HasRoboticLimbs: true, IsEnemyFighter: false, shekFac),
        };

        var decisions = planner.PlanTakeover(world, data, squin, squin.Record, shekFac, hnFac, residents, new VaeVictisSettings());
        var byName = decisions.ToDictionary(d => d.Member.Name);

        Assert.Equal(ResidentFate.Kill, byName["Unnamed Skeleton"].Fate);
        Assert.Equal(ResidentFate.Kill, byName["Cyborg Greenlander"].Fate);
        Assert.NotEqual(ResidentFate.Kill, byName["Named Skeleton"].Fate);  // Named people are never killed by default rules!
        Assert.True(byName["Shek Shopkeep"].Fate is ResidentFate.Enslave or ResidentFate.Capture);
        Assert.True(byName["Hiver Drifter"].Fate is ResidentFate.Enslave or ResidentFate.Capture);
        Assert.Equal(ResidentFate.Stay, byName["Greenlander Citizen"].Fate);

        // Verify slave camp destination for Holy Nation captives is a real Holy Nation slave camp (Holy Mines or Rebirth).
        if (byName["Shek Shopkeep"].Fate == ResidentFate.Enslave)
        {
            var destSite = data.Sites[byName["Shek Shopkeep"].DestinationSite];
            Assert.Equal(hnFac, data.FactionOfSite(destSite.Index));
            Assert.True(destSite.Town.Type == TownType.SlaveCamp
                || destSite.Town.Name.Contains("Rebirth", StringComparison.OrdinalIgnoreCase)
                || destSite.Town.Name.Contains("Mine", StringComparison.OrdinalIgnoreCase),
                $"Unexpected slave camp destination: {destSite.Town.Name} ({destSite.Town.Type})");
        }
    }

    // Criterion 4: Port South ends the same way whether visited in between or not.
    [Fact]
    public void C4_Port_South_ends_the_same_way_whether_visited_in_between_or_not()
    {
        var (db, level) = LoadKenshi();

        // Real base-game Port South world states: find every WORLD_EVENT_STATE watching Wada, Tengu, or Longen.
        static void SetLeaderDown(GameDatabase db, MutableWorldStates ws, string leaderFragment)
        {
            foreach (var rec in db.OfType(FcsRecordType.WorldEventState))
            {
                var npcs = rec.GetReferences("NPC is");
                if (npcs.Count == 0) continue;
                bool touches = npcs.Any(r => (db.Find(r.TargetStringId)?.Name ?? "").Contains(leaderFragment, StringComparison.OrdinalIgnoreCase));
                if (!touches) continue;
                // State with Val0 == 1 means "leader is OK" -> false when down; Val0 == 0 or 2 means dead/imprisoned -> true when down.
                if (npcs.Count == 1 && rec.GetReferences("player ally").Count == 0 && rec.GetReferences("player enemy").Count == 0)
                    ws.Set(rec.StringId, npcs[0].Values.Value0 != 1);
            }
        }

        // Initialize all "NPC is OK" (Val0 == 1) states to true (everyone starts alive).
        static void SeedEveryoneAlive(GameDatabase db, MutableWorldStates ws)
        {
            foreach (var rec in db.OfType(FcsRecordType.WorldEventState))
            {
                var npcs = rec.GetReferences("NPC is");
                if (npcs.Count > 0 && npcs.All(r => r.Values.Value0 == 1)
                    && rec.GetReferences("player ally").Count == 0 && rec.GetReferences("player enemy").Count == 0)
                    ws.Set(rec.StringId, true);
            }
        }

        // Path A: Wada goes down first, Port South is evaluated (intermediate visit), then Tengu & Longen go down.
        var statesA = new MutableWorldStates();
        SeedEveryoneAlive(db, statesA);
        var dataA = BuildRealPopulation(db, level, statesA);
        var portA = FindTown(dataA, "Port South");
        var (worldA, _, _, _) = CreateWorld(dataA, seed: 55);
        using var _ = worldA;
        var chooserA = new VersionChooser();

        // Step 1: only Wada down -> intermediate version applies.
        SetLeaderDown(db, statesA, "Wada");
        var mid = chooserA.ChooseVersion(worldA, dataA, statesA, portA, resolveTiesAndLoops: true);
        if (mid is not null)
        {
            string fromA = portA.Replacement?.Id ?? portA.Record.Id;
            dataA.SetReplacement(portA.Index, mid);
            chooserA.NoteSwitched(db, portA, statesA, fromA, mid.Id);
        }

        // Step 2: Tengu and Longen go down -> final version settles.
        SetLeaderDown(db, statesA, "Tengu");
        SetLeaderDown(db, statesA, "Longen");
        for (int step = 0; step < 5; step++)
        {
            var next = chooserA.ChooseVersion(worldA, dataA, statesA, portA, resolveTiesAndLoops: true);
            if (next is null) break;
            string fromA = portA.Replacement?.Id ?? portA.Record.Id;
            dataA.SetReplacement(portA.Index, next);
            chooserA.NoteSwitched(db, portA, statesA, fromA, next.Id);
        }

        // Path B: Wada, Tengu, and Longen all go down before Port South is ever checked.
        var statesB = new MutableWorldStates();
        SeedEveryoneAlive(db, statesB);
        SetLeaderDown(db, statesB, "Wada");
        SetLeaderDown(db, statesB, "Tengu");
        SetLeaderDown(db, statesB, "Longen");
        var dataB = BuildRealPopulation(db, level, statesB);
        var portB = FindTown(dataB, "Port South");
        var (worldB, _, _, _) = CreateWorld(dataB, seed: 55);
        using var __ = worldB;
        var chooserB = new VersionChooser();

        for (int step = 0; step < 5; step++)
        {
            var next = chooserB.ChooseVersion(worldB, dataB, statesB, portB, resolveTiesAndLoops: true);
            if (next is null) break;
            string fromB = portB.Replacement?.Id ?? portB.Record.Id;
            dataB.SetReplacement(portB.Index, next);
            chooserB.NoteSwitched(db, portB, statesB, fromB, next.Id);
        }

        Assert.NotNull(portA.Replacement);
        Assert.Equal(portB.Replacement?.Id, portA.Replacement?.Id);
    }

    // Criterion 5 & 9: Heng settles on one version (no loop!) with Reactive World + Universal Wasteland Expansion together, no patch.
    [Fact]
    public void C5_C9_ReactiveWorld_and_UWE_together_no_patch_Heng_settles_without_looping()
    {
        var (db, level) = LoadKenshi(false,
            ("Reactive World.mod", ReactiveWorldMod),
            ("Universal Wasteland Expansion.mod", Uwemod));

        var states = new MutableWorldStates();
        var data = BuildRealPopulation(db, level, states);
        var scanner = DialogueHatredScanner.Build(data);

        // Verify scanner handles the combined mods cleanly and picks up UWE/RW factions & races.
        Assert.True(scanner.Profiles.Count > 150, $"Expected >150 combined factions, got {scanner.Profiles.Count}");
        int withHatred = scanner.Profiles.Values.Count(p => p.KillRaces.Count > 0 || p.CaptureRaces.Count > 0 || p.RobotLimbsAttitude != SightAttitude.None);
        Assert.True(withHatred >= 10, $"Expected >=10 factions with dialogue hatred, got {withHatred}");

        var heng = FindTown(data, "Heng");
        var (world, _, _, _) = CreateWorld(data, seed: 99);
        using var _ = world;

        // Turn on every world state in UWE that triggers Heng's known malnourished <-> half-destroyed loop
        // (Slave Masters Grande & Ruben, Slave Mistress Ren, Longen down; Emperor Tengu alive).
        foreach (var ws in db.OfType(FcsRecordType.WorldEventState))
        {
            var npcs = ws.GetReferences("NPC is");
            if (npcs.Count == 0) continue;
            bool allMatch = true;
            bool touchesTarget = false;
            foreach (var r in npcs)
            {
                string npcName = db.Find(r.TargetStringId)?.Name ?? "";
                bool isDown = npcName.Contains("Grande", StringComparison.OrdinalIgnoreCase)
                    || npcName.Contains("Ruben", StringComparison.OrdinalIgnoreCase)
                    || npcName.Contains("Ren", StringComparison.OrdinalIgnoreCase)
                    || npcName.Contains("Longen", StringComparison.OrdinalIgnoreCase);
                bool isTengu = npcName.Contains("Tengu", StringComparison.OrdinalIgnoreCase);

                if (isDown)
                {
                    touchesTarget = true;
                    if (r.Values.Value0 == 1) allMatch = false;   // requires alive
                }
                else if (isTengu)
                {
                    if (r.Values.Value0 != 1) allMatch = false;   // Tengu is alive
                }
                else
                {
                    if (r.Values.Value0 != 1) allMatch = false;   // other NPCs alive
                }
            }

            if (touchesTarget && allMatch && ws.GetReferences("player ally").Count == 0 && ws.GetReferences("player enemy").Count == 0)
                states.Set(ws.StringId, true);
        }

        // Run VersionChooser repeatedly: Heng MUST settle cleanly without oscillating!
        var chooser = new VersionChooser();
        var visited = new List<string>();
        for (int iter = 0; iter < 20; iter++)
        {
            var chosen = chooser.ChooseVersion(world, data, states, heng, resolveTiesAndLoops: true);
            if (chosen is null) break;

            string from = heng.Replacement?.Id ?? heng.Record.Id;
            visited.Add(chosen.Id);
            data.SetReplacement(heng.Index, chosen);
            chooser.NoteSwitched(db, heng, states, from, chosen.Id);
        }

        Assert.NotEmpty(visited);
        Assert.Equal(visited.Count, visited.Distinct(StringComparer.Ordinal).Count());
        Assert.Null(chooser.ChooseVersion(world, data, states, heng, resolveTiesAndLoops: true));
    }

    // Criterion 6: No named person disappears without a recorded fate even when cages & refuges are full.
    [Fact]
    public void C6_Named_person_never_killed_or_dropped_when_cages_and_refuges_are_full()
    {
        var (db, level) = LoadKenshi();
        var data = BuildRealPopulation(db, level);
        var scanner = DialogueHatredScanner.Build(data);
        var planner = new FatePlanner(scanner);
        var (world, _, _, _) = CreateWorld(data, seed: 303);
        using var _ = world;

        // Use Dust King Tower itself (Dust Bandits' only town, so they have no refuge town or ally!) and flood cages with 20 named people.
        var town = FindTown(data, "Dust King Tower");
        int antiSlaveryNewOwner = data.FactionIndex(FindFactionId(db, "Anti-Slavers"));
        int isolatedFaction = data.FactionIndex(FindFactionId(db, "Dust Bandits"));
        string skelId = FindRaceId(db, "Skeleton");

        // Create 20 named people in a town whose new owner rejects them and whose own faction has no refuge town, exceeding any cage cap.
        var members = new List<UnloadedMemberInfo>();
        for (int i = 0; i < 20; i++)
            members.Add(new UnloadedMemberInfo(1, i, $"Named Hero {i}", $"hero-{i}", skelId, "Skeleton", IsNamed: true, HasRoboticLimbs: false, IsEnemyFighter: true, isolatedFaction));

        var decisions = planner.PlanTakeover(world, data, town, town.Record, isolatedFaction, antiSlaveryNewOwner, members, new VaeVictisSettings());
        Assert.Equal(20, decisions.Count);
        Assert.All(decisions, d =>
        {
            Assert.NotEqual(ResidentFate.Default, d.Fate);
            Assert.NotEqual(ResidentFate.Kill, d.Fate);
        });
        Assert.Contains(decisions, d => d.Fate == ResidentFate.Wander);
    }

    // Bonus: --no-takeovers respected, plus API precedence (person > version > town > faction, later load order wins).
    [Fact]
    public void NoTakeovers_and_API_rule_precedence_work_as_designed()
    {
        var (db, level) = LoadKenshi();
        var data = BuildRealPopulation(db, level);
        var (worldNoTakeover, popNoTakeover, vvNoTakeover, _) = CreateWorld(data, seed: 11, noTakeovers: true);
        using var _ = worldNoTakeover;

        Assert.Empty(vvNoTakeover.HeldSites);
        Assert.All(data.Sites, s => Assert.False(popNoTakeover.IsTownHeld(s.Index)));

        // Verify JSON/code rule specificity & load order (including versions beating towns across layers, and ClearFileLayers preserving code rules).
        VaeVictisApi.ClearFileLayers();
        VaeVictisApi.ClearCodeRegistrations();
        VaeVictisApi.RegisterRules("mod_early", new ModRuleFile
        {
            Factions = new() { ["fac-new"] = new FactionRule { Kill = ["Skeleton"] } },
            Towns = new() { ["town-1"] = new TownRule { Capture = ["Skeleton"], MaxCorpses = 10 } },
            Versions = new() { ["ver-1"] = new TownRule { Refuge = ["Skeleton"], RefugeTown = "refuge-a", MaxCorpses = 3, LeaveAlone = true } },
            People = new() { ["char-boss"] = new PersonRule { Fate = "stay" } },
        }, loadOrder: 10);

        VaeVictisApi.RegisterRules("mod_late", new ModRuleFile
        {
            Towns = new() { ["town-1"] = new TownRule { MaxCorpses = 20, LeaveAlone = false } },
            People = new() { ["char-boss"] = new PersonRule { Fate = "wander" } },
        }, loadOrder: 20);

        var ctxBoss = new FateQueryContext(0, "town-1", "ver-1", "fac-old", "fac-new", "Boss", "char-boss", "skel-id", true, false, false);
        var ctxGeneric = new FateQueryContext(0, "town-1", "ver-1", "fac-old", "fac-new", "Bob", "char-bob", "skel-id", false, false, false);
        var ctxOtherVer = new FateQueryContext(0, "town-1", "ver-other", "fac-old", "fac-new", "Bob", "char-bob", "skel-id", false, false, false);
        var ctxOtherTown = new FateQueryContext(0, "town-other", "ver-other", "fac-old", "fac-new", "Bob", "char-bob", "skel-id", false, false, false);

        try
        {
            // ClearFileLayers must NOT wipe code-registered rules.
            VaeVictisApi.ClearFileLayers();
            // Earlier mod's version-specific LeaveAlone/MaxCorpses beats later mod's less-specific town-level rule.
            Assert.True(VaeVictisApi.ShouldLeaveTownAlone("town-1", "inst-1", "ver-1"));
            Assert.Equal(3, VaeVictisApi.ResolveMaxCorpses("town-1", "inst-1", "ver-1"));
            Assert.Equal(20, VaeVictisApi.ResolveMaxCorpses("town-1", "inst-1", "ver-other"));
            Assert.Equal("refuge-a", VaeVictisApi.ResolvePreferredRefugeTown("town-1", "inst-1", "ver-1", "fac-new"));

            // Person rule from later mod wins over earlier mod's person rule & version/town/faction rules.
            Assert.Equal(ResidentFate.Wander, VaeVictisApi.ResolveFateOverride(ctxBoss, "Skeleton", "inst-1")!.Fate);
            // Version rule beats town & faction rules.
            var verRes = VaeVictisApi.ResolveFateOverride(ctxGeneric, "Skeleton", "inst-1")!;
            Assert.Equal(ResidentFate.Refuge, verRes.Fate);
            Assert.Equal("refuge-a", verRes.RefugeTownId);
            // Town rule beats faction rule.
            Assert.Equal(ResidentFate.Capture, VaeVictisApi.ResolveFateOverride(ctxOtherVer, "Skeleton", "inst-1")!.Fate);
            // Faction rule applies when no more specific rule matches.
            Assert.Equal(ResidentFate.Kill, VaeVictisApi.ResolveFateOverride(ctxOtherTown, "Skeleton", "inst-other")!.Fate);

            // UnregisterAll drops only that mod's registrations.
            VaeVictisApi.UnregisterAll("mod_late");
            Assert.Equal(ResidentFate.Stay, VaeVictisApi.ResolveFateOverride(ctxBoss, "Skeleton", "inst-1")!.Fate);
        }
        finally
        {
            VaeVictisApi.ClearFileLayers();
            VaeVictisApi.ClearCodeRegistrations();
        }
    }

    // Regression: Turning a town into a Slave Camp (e.g. Fishing Village: Deadcat -> Slave Traders) must NOT recruit
    // unallied villagers into the slaver faction via Question 4; they flee to a refuge or get enslaved instead.
    [Fact]
    public void SlaveCamp_takeover_displaces_unallied_residents_instead_of_recruiting_as_slavers()
    {
        var (db, level) = LoadKenshi();
        var data = BuildRealPopulation(db, level);
        var scanner = DialogueHatredScanner.Build(data);
        var planner = new FatePlanner(scanner);
        var (world, _, _, _) = CreateWorld(data, seed: 404);
        using var _ = world;

        var fishingVillage = FindTown(data, "Fishing Village");
        string slaversId = FindFactionId(db, "Slave Traders");
        string deadcatId = FindFactionId(db, "Deadcat");
        var slaverOverride = fishingVillage.Record.OverrideTown
            .Select(l => db.Find(l.Id))
            .Where(r => r is { Type: FcsRecordType.Town })
            .Select(r => TownData.From(r!))
            .First(td => td.Faction == slaversId && td.Type == TownType.SlaveCamp);

        int oldFac = data.FactionIndex(deadcatId);
        int newFac = data.FactionIndex(slaversId);
        string greenId = FindRaceId(db, "Greenlander");
        var residents = new List<UnloadedMemberInfo>
        {
            new(1, 0, "Deadcat Fisherman", "dc-1", greenId, "Greenlander", IsNamed: false, HasRoboticLimbs: false, IsEnemyFighter: false, oldFac),
            new(1, 1, "Hobbs", "dc-hobbs", greenId, "Greenlander", IsNamed: true, HasRoboticLimbs: false, IsEnemyFighter: false, oldFac),
            new(1, 2, "Slaver Ally", "sl-1", greenId, "Greenlander", IsNamed: false, HasRoboticLimbs: false, IsEnemyFighter: false, newFac),
        };

        var decisions = planner.PlanTakeover(world, data, fishingVillage, slaverOverride, oldFac, newFac, residents, new VaeVictisSettings());
        var byName = decisions.ToDictionary(d => d.Member.Name);

        Assert.NotEqual(ResidentFate.Stay, byName["Deadcat Fisherman"].Fate);
        Assert.NotEqual(ResidentFate.Stay, byName["Hobbs"].Fate);
        Assert.Equal(ResidentFate.Stay, byName["Slaver Ally"].Fate);
    }

    // Regression: Real-game TownUnloadGraceSeconds=0 flips SiteStatus to Unloaded while resident platoons stay
    // PlatoonState.Loaded during OutOfZoneSeconds. Vae Victis must wait until all resident platoons finish unloading
    // rather than treating the visited town as unvisited and wiping its residents.
    [Fact]
    public void Revisited_town_waits_for_pinned_platoons_to_unload_before_changeover()
    {
        var (db, level) = LoadKenshi();
        var states = new MutableWorldStates();
        SeedAllAlive(db, states);
        var data = BuildRealPopulation(db, level, states);
        var stack = FindTown(data, "Stack");
        string shekFacId = FindFactionId(db, "Shek Kingdom");
        var shekStack = stack.Record.OverrideTown
            .Select(l => db.Find(l.Id))
            .Where(r => r is { Type: FcsRecordType.Town })
            .Select(r => TownData.From(r!))
            .First(td => td.Faction == shekFacId);

        var walk = new OpenGroundWalkability((_, _) => 0f);
        var scanner = DialogueHatredScanner.Build(data);
        var vv = new VaeVictisSystem(data, new VaeVictisSettings(), scanner, _ => { });
        // Match real game settings: TownUnloadGraceSeconds = 0 while UnloadGraceSeconds = 10.
        var pop = new PopulationSystem(data, new PopulationSettings { CheckEveryTicks = 1, UnloadGraceSeconds = 10, TownUnloadGraceSeconds = 0 });
        var move = new MovementSystem(new PathService(walk, synchronous: true));
        var world = new SimWorld(new WorldSettings { Seed = 888, PublishSnapshots = false }, walk, [pop, move, vv]);
        using var _ = world;
        world.Player.Faction = data.PlayerFaction;
        vv.Ready(world, loaded: false);

        Focus(world, stack.Position, 10);
        Assert.Equal(SiteStatus.Loaded, pop.StatusOf(stack.Index));

        // Leave Stack and advance just until its zones lapse and SiteStatus flips to Unloaded (4-6s)
        // while non-town-bound pinned resident platoons remain PlatoonState.Loaded for OutOfZoneSeconds (4s).
        var away = new Vector3(-250000, 0, -250000);
        Focus(world, away, 1);
        for (int i = 0; i < 600 && pop.StatusOf(stack.Index) != SiteStatus.Unloaded; i++)
            world.RunTicks(1);
        Assert.Equal(SiteStatus.Unloaded, pop.StatusOf(stack.Index));

        // Flip world states immediately on the tick SiteStatus turns Unloaded; while any pinned resident platoon
        // is still Loaded, Vae Victis must hold off rather than switching with missing residents.
        bool hadLoadedPlatoon = world.Platoons.All.Any(p => p.Origin == stack.Index && p.Pinned && !p.Guest && !p.Dead && p.State == PlatoonState.Loaded);
        foreach (var req in shekStack.WorldState)
            states.Set(req.Id, req.V0 != 0);

        if (hadLoadedPlatoon)
        {
            world.RunTicks(30);
            Assert.Null(stack.Replacement);
        }

        // Once all resident platoons finish unloading (OutOfZoneSeconds = 4s), Vae Victis executes cleanly with all residents accounted for!
        world.RunTicks(400);
        Assert.Equal(shekStack.Id, stack.Replacement?.Id);
        var report = Assert.Single(vv.History, r => r.SiteIndex == stack.Index);
        Assert.NotEmpty(report.Entries);
    }

    // Regression: Excess PlaceDead bodies past MaxCorpsesOnVisit must be removed strictly in SlowWorld (never inside
    // ITownLifecycleObserver.TownLoaded during Schedule, where Characters.Remove throws InvalidOperationException).
    [Fact]
    public void Excess_PlaceDead_bodies_remove_cleanly_in_SlowWorld_on_town_revisit()
    {
        var (db, level) = LoadKenshi();
        var states = new MutableWorldStates();
        SeedAllAlive(db, states);
        var data = BuildRealPopulation(db, level, states);
        var stack = FindTown(data, "Stack");
        string shekFacId = FindFactionId(db, "Shek Kingdom");
        var shekStack = stack.Record.OverrideTown
            .Select(l => db.Find(l.Id))
            .Where(r => r is { Type: FcsRecordType.Town })
            .Select(r => TownData.From(r!))
            .First(td => td.Faction == shekFacId);

        // Low MaxCorpsesOnVisit = 2 guarantees a loaded PlaceDead platoon exceeds MaxBodies and calls Characters.Remove!
        var cfg = new VaeVictisSettings { MaxCorpsesOnVisit = 2 };
        var (world, pop, vv, _) = CreateWorld(data, settings: cfg, seed: 515);
        using var _ = world;

        Focus(world, stack.Position, 10);
        Focus(world, new Vector3(-250000, 0, -250000), 220);
        Assert.Equal(SiteStatus.Unloaded, pop.StatusOf(stack.Index));

        foreach (var req in shekStack.WorldState)
            states.Set(req.Id, req.V0 != 0);

        world.RunTicks(120);
        Assert.Equal(shekStack.Id, stack.Replacement?.Id);
        Assert.Contains(vv.Pending, p => p.SiteIndex == stack.Index && p.Kind == PendingAftermathKind.PlaceDead);

        // Revisit Stack: must drain all PlaceDead + PopulateEmptyHomes cleanly without throwing!
        Focus(world, stack.Position, 120);
        Assert.Equal(SiteStatus.Loaded, pop.StatusOf(stack.Index));
        Assert.DoesNotContain(vv.Pending, p => p.SiteIndex == stack.Index);
    }

    // Regression: A town claimed by another code mod via 0.62.0 ClaimTown (even for an NPC faction, without HoldTown)
    // must be left alone by Vae Victis and have Vae Victis's own hold released cleanly.
    [Fact]
    public void Another_mods_TownClaim_is_left_alone_and_hold_released()
    {
        var (db, level) = LoadKenshi();
        var states = new MutableWorldStates();
        SeedAllAlive(db, states);
        var data = BuildRealPopulation(db, level, states);
        var stack = FindTown(data, "Stack");
        string shekFacId = FindFactionId(db, "Shek Kingdom");
        string ucFacId = FindFactionId(db, "United Cities");
        var shekStack = stack.Record.OverrideTown
            .Select(l => db.Find(l.Id))
            .Where(r => r is { Type: FcsRecordType.Town })
            .Select(r => TownData.From(r!))
            .First(td => td.Faction == shekFacId);

        var (world, pop, vv, _) = CreateWorld(data, seed: 601);
        using var _ = world;

        Assert.Contains(stack.Index, vv.HeldSites);
        Assert.Equal(VaeVictisMod.ModId, pop.TownHoldOwner(stack.Index));

        // Another mod claims Stack for United Cities without calling HoldTown.
        Assert.True(pop.ClaimTown(world, stack.Index, "other_conquest_mod", new TownClaim { Faction = ucFacId }, keepResidents: true));
        Assert.Equal("other_conquest_mod", pop.TownClaimOwner(stack.Index));

        // Flip Stack's Shek takeover world states and run ticks: Vae Victis must release its hold and NOT run a takeover on Stack!
        // (The engine's own override system may update the underlying version, while keeping the other mod's United Cities claim intact.)
        foreach (var req in shekStack.WorldState) states.Set(req.Id, req.V0 != 0);
        world.RunTicks(120);

        Assert.DoesNotContain(stack.Index, vv.HeldSites);
        Assert.Null(pop.TownHoldOwner(stack.Index));
        Assert.DoesNotContain(vv.History, r => r.SiteIndex == stack.Index);
        Assert.Equal(data.FactionIndex(ucFacId), data.FactionOfSite(stack.Index));
    }

    // Regression: Toggling settings.Enabled off and back on must release all holds and then re-acquire them cleanly.
    [Fact]
    public void Toggling_Enabled_off_and_on_reacquires_town_holds()
    {
        var (db, level) = LoadKenshi();
        var data = BuildRealPopulation(db, level);
        var cfg = new VaeVictisSettings { Enabled = true };
        var (world, pop, vv, _) = CreateWorld(data, settings: cfg, seed: 602);
        using var _ = world;

        int initialHeld = vv.HeldSites.Count;
        Assert.True(initialHeld > 10);

        cfg.Enabled = false;
        world.RunTicks(2);
        Assert.Empty(vv.HeldSites);
        Assert.All(data.Sites, s => Assert.Null(pop.TownHoldOwner(s.Index)));

        cfg.Enabled = true;
        world.RunTicks(2);
        Assert.Equal(initialHeld, vv.HeldSites.Count);
    }

    // Regression: Starting a world with settings.Enabled == false and enabling it later mid-game must acquire holds cleanly.
    [Fact]
    public void Starting_disabled_then_enabling_mid_game_acquires_town_holds()
    {
        var (db, level) = LoadKenshi();
        var data = BuildRealPopulation(db, level);
        var cfg = new VaeVictisSettings { Enabled = false };
        var (world, _, vv, _) = CreateWorld(data, settings: cfg, seed: 607);
        using var _ = world;

        Assert.Empty(vv.HeldSites);
        cfg.Enabled = true;
        world.RunTicks(2);
        Assert.True(vv.HeldSites.Count > 10);
    }

    // Regression: 3-bucket StoredSquad split where bucket 1 splits out the squad leader (causing EnsureStoredLeader to promote a remaining
    // member with Leader=true) must still match and split bucket 2 accurately by CharacterCold identity without losing any member.
    [Fact]
    public void Three_bucket_stored_split_preserves_promoted_leader_by_cold_identity()
    {
        var (db, level) = LoadKenshi(includeInteriors: true);
        var states = new MutableWorldStates();
        SeedAllAlive(db, states);
        var data = BuildRealPopulation(db, level, states, contents: true);
        var stack = FindTown(data, "Stack");
        string shekFacId = FindFactionId(db, "Shek Kingdom");
        var shekStack = stack.Record.OverrideTown
            .Select(l => db.Find(l.Id))
            .Where(r => r is { Type: FcsRecordType.Town })
            .Select(r => TownData.From(r!))
            .First(td => td.Faction == shekFacId);

        var (world, pop, vv, _) = CreateWorld(data, seed: 608);
        using var _ = world;

        Focus(world, stack.Position, 10);
        Focus(world, new Vector3(-250000, 0, -250000), 220);
        Assert.Equal(SiteStatus.Unloaded, pop.StatusOf(stack.Index));

        // Pick a real unloaded Stored platoon in Stack with at least 4 members so we can split it into 3 buckets:
        // bucket 0 (primary): Stay (2 members), bucket 1 (splits out old leader): Kill, bucket 2 (gets promoted member): Capture!
        var multi = world.Platoons.All
            .Where(p => p.Origin == stack.Index && p.Pinned && !p.Guest && !p.Captive && !p.Dead && p.State == PlatoonState.Unloaded
                && p.Stored is { Members.Count: >= 4 })
            .OrderBy(p => p.Id)
            .First();
        var members = multi.Stored!.Members;
        int leaderIdx = Enumerable.Range(0, members.Count).FirstOrDefault(i => members[i].Leader, 0);
        // Find the first non-leader member (the one EnsureStoredLeader will promote!) and assign it to bucket 2 (Capture).
        int promotedIdx = Enumerable.Range(0, members.Count).First(i => i != leaderIdx);
        string leaderName = members[leaderIdx].Cold.Name;
        string promotedName = members[promotedIdx].Cold.Name;
        int totalBefore = members.Count;

        VaeVictisApi.ClearCodeRegistrations();
        VaeVictisApi.RegisterFateResolver("test_3split", ctx =>
        {
            if (ctx.CharacterName == leaderName) return new FateOverride(ResidentFate.Kill);
            if (ctx.CharacterName == promotedName) return new FateOverride(ResidentFate.Capture);
            return new FateOverride(ResidentFate.Stay);
        });
        try
        {
            Assert.True(vv.ExecuteChangeover(world, pop, states, stack, shekStack));
            // Primary platoon (Stay) must NOT still contain the promoted member that was supposed to split into Capture!
            Assert.DoesNotContain(multi.Stored!.Members, m => m.Cold.Name == promotedName);
            Assert.DoesNotContain(multi.Stored!.Members, m => m.Cold.Name == leaderName);
            Assert.True(multi.Stored!.Members.Count <= totalBefore - 2);
        }
        finally
        {
            VaeVictisApi.ClearCodeRegistrations();
        }
    }

    // Regression: FindRefuges ranks regular friendly towns/farms/bases strictly ahead of slave mines and prisons
    // (so Stack refugees head to Holy Farm, Bad Teeth, Blister Hill, and Holy Military Base before Holy Mines or Rebirth).
    [Fact]
    public void Refuges_prefer_regular_settlements_ahead_of_slave_camps_and_prisons()
    {
        var (db, level) = LoadKenshi();
        var data = BuildRealPopulation(db, level);
        var (world, pop, _, _) = CreateWorld(data, seed: 609);
        using var _ = world;

        var stack = FindTown(data, "Stack");
        int hnFac = data.FactionIndex(FindFactionId(db, "The Holy Nation"));
        var refuges = FatePlanner.FindRefuges(world, pop, data, stack, hnFac);

        Assert.NotEmpty(refuges);
        int firstSlaveCampIdx = refuges.FindIndex(r =>
            r.Town.Type is TownType.SlaveCamp or TownType.Prison
            || r.Town.Name.Contains("Slave", StringComparison.OrdinalIgnoreCase)
            || r.Town.Name.Contains("Mine", StringComparison.OrdinalIgnoreCase)
            || r.Town.Name.Contains("Rebirth", StringComparison.OrdinalIgnoreCase));
        int lastRegularIdx = refuges.FindLastIndex(r =>
            r.Town.Type is not (TownType.SlaveCamp or TownType.Prison)
            && !r.Town.Name.Contains("Slave", StringComparison.OrdinalIgnoreCase)
            && !r.Town.Name.Contains("Mine", StringComparison.OrdinalIgnoreCase)
            && !r.Town.Name.Contains("Rebirth", StringComparison.OrdinalIgnoreCase));

        Assert.True(lastRegularIdx >= 0, "Expected regular Holy Nation refuge settlements");
        if (firstSlaveCampIdx >= 0)
            Assert.True(lastRegularIdx < firstSlaveCampIdx,
                $"Expected all regular settlements before slave camps/prisons, got lastRegular={lastRegularIdx} ({refuges[lastRegularIdx].Town.Name}) vs firstCamp={firstSlaveCampIdx} ({refuges[firstSlaveCampIdx].Town.Name})");
    }

    // Regression: Mods can override fighterCasualtyPercent, corpseWindowDays, and maxRefugeSquads via vae-victis.json / VaeVictisApi
    // with version > town > faction precedence and clamping, driving real FatePlanner casualty outcomes.
    [Fact]
    public void Mod_rules_override_casualty_percent_corpse_window_and_refuge_cap()
    {
        var (db, level) = LoadKenshi();
        var data = BuildRealPopulation(db, level);
        var scanner = DialogueHatredScanner.Build(data);
        var planner = new FatePlanner(scanner);
        var (world, _, _, _) = CreateWorld(data, seed: 610);
        using var _ = world;

        var stack = FindTown(data, "Stack");
        string hnId = FindFactionId(db, "The Holy Nation");
        string shekId = FindFactionId(db, "Shek Kingdom");
        string greenId = FindRaceId(db, "Greenlander");
        int hnFac = data.FactionIndex(hnId);
        int shekFac = data.FactionIndex(shekId);

        VaeVictisApi.ClearFileLayers();
        VaeVictisApi.ClearCodeRegistrations();
        VaeVictisApi.RegisterRules("mod_tune", new ModRuleFile
        {
            Factions = new() { [shekId] = new FactionRule { FighterCasualtyPercent = 100, CorpseWindowDays = 7, MaxRefugeSquads = 4 } },
            Towns = new() { [stack.Record.Id] = new TownRule { FighterCasualtyPercent = 0, CorpseWindowDays = 5 } },
            Versions = new() { ["ver-bloody"] = new TownRule { FighterCasualtyPercent = 150, CorpseWindowDays = 10, MaxRefugeSquads = 2 } },
        });

        try
        {
            // Version > Town > Faction precedence and clamping (150 -> 100).
            Assert.Equal(100, VaeVictisApi.ResolveFighterCasualtyPercent(stack.Record.Id, stack.InstanceId, "ver-bloody", shekId));
            Assert.Equal(0, VaeVictisApi.ResolveFighterCasualtyPercent(stack.Record.Id, stack.InstanceId, "ver-other", shekId));
            Assert.Equal(100, VaeVictisApi.ResolveFighterCasualtyPercent("other-town", "other-inst", "ver-other", shekId));
            Assert.Equal(10, VaeVictisApi.ResolveCorpseWindowDays(stack.Record.Id, stack.InstanceId, "ver-bloody", shekId));
            Assert.Equal(5, VaeVictisApi.ResolveCorpseWindowDays(stack.Record.Id, stack.InstanceId, "ver-other", shekId));
            Assert.Equal(2, VaeVictisApi.ResolveMaxRefugeSquads(stack.Record.Id, stack.InstanceId, "ver-bloody", shekId));
            Assert.Equal(4, VaeVictisApi.ResolveMaxRefugeSquads(stack.Record.Id, stack.InstanceId, "ver-other", shekId));

            // With town override fighterCasualtyPercent = 0, zero enemy fighters are killed even when settings default is 35%.
            var fighters = Enumerable.Range(0, 12)
                .Select(i => new UnloadedMemberInfo(1, i, $"Paladin {i}", $"pal-{i}", greenId, "Greenlander", false, false, true, hnFac))
                .ToList();
            var decisions = planner.PlanTakeover(world, data, stack, stack.Record, hnFac, shekFac, fighters, new VaeVictisSettings { FighterCasualtyPercent = 35 });
            Assert.DoesNotContain(decisions, d => d.Fate == ResidentFate.Kill);
        }
        finally
        {
            VaeVictisApi.ClearFileLayers();
            VaeVictisApi.ClearCodeRegistrations();
        }
    }

    // Regression: Mid-game existing-save adoption marks already-changed towns Settled and persists Settled across save/reload
    // so reloading does not trigger a spurious switch while world states remain unchanged.
    [Fact]
    public void Settled_existing_town_stays_settled_across_save_and_reload()
    {
        var (db, level) = LoadKenshi();
        var states = new MutableWorldStates();
        SeedAllAlive(db, states);
        var data = BuildRealPopulation(db, level, states);
        var stack = FindTown(data, "Stack");
        string shekFacId = FindFactionId(db, "Shek Kingdom");
        var shekStack = stack.Record.OverrideTown
            .Select(l => db.Find(l.Id))
            .Where(r => r is { Type: FcsRecordType.Town })
            .Select(r => TownData.From(r!))
            .First(td => td.Faction == shekFacId);

        // Pretend Stack already switched before Vae Victis was installed, AND flip another qualifying condition too.
        data.SetReplacement(stack.Index, shekStack);
        foreach (var req in shekStack.WorldState) states.Set(req.Id, req.V0 != 0);

        var (world1, _, vv1, _) = CreateWorld(data, seed: 603);
        using var _ = world1;
        vv1.Ready(world1, loaded: true); // adopts existing save

        using var ms = new MemoryStream();
        vv1.Write(ms);
        ms.Position = 0;

        // Reload into a fresh world with identical world states: Stack must stay settled!
        var data2 = BuildRealPopulation(db, level, states);
        data2.SetReplacement(stack.Index, shekStack);
        var (world2, _, vv2, _) = CreateWorld(data2, seed: 603);
        using var __ = world2;
        vv2.Read(ms);
        vv2.Ready(world2, loaded: true);
        world2.RunTicks(120);

        Assert.Equal(shekStack.Id, data2.Sites[stack.Index].Replacement?.Id);
        Assert.DoesNotContain(vv2.History, r => r.SiteIndex == stack.Index);
    }

    // Regression: Animals inside a town resident platoon follow their humanoid squadmates instead of failing humanoid race checks.
    [Fact]
    public void Animals_in_resident_platoon_follow_squadmates_instead_of_being_displaced()
    {
        var (db, level) = LoadKenshi();
        var data = BuildRealPopulation(db, level);
        var scanner = DialogueHatredScanner.Build(data);
        var planner = new FatePlanner(scanner);
        var (world, _, _, _) = CreateWorld(data, seed: 604);
        using var _ = world;

        var squin = FindTown(data, "Squin");
        string hnId = FindFactionId(db, "The Holy Nation");
        string shekId = FindFactionId(db, "Shek Kingdom");
        string greenId = FindRaceId(db, "Greenlander");
        string animalRaceId = Assert.Single(scanner.AnimalRaces.Take(1));

        int shekFac = data.FactionIndex(shekId);
        int hnFac = data.FactionIndex(hnId);

        var residents = new List<UnloadedMemberInfo>
        {
            new(10, 0, "Greenlander Shopkeep", "shop-1", greenId, "Greenlander", IsNamed: false, HasRoboticLimbs: false, IsEnemyFighter: false, shekFac, IsAnimal: false),
            new(10, 1, "Pack Bull", "bull-1", animalRaceId, "Pack Bull", IsNamed: false, HasRoboticLimbs: false, IsEnemyFighter: false, shekFac, IsAnimal: true),
        };

        var decisions = planner.PlanTakeover(world, data, squin, squin.Record, shekFac, hnFac, residents, new VaeVictisSettings());
        var byName = decisions.ToDictionary(d => d.Member.Name);

        Assert.Equal(ResidentFate.Stay, byName["Greenlander Shopkeep"].Fate);
        Assert.Equal(ResidentFate.Stay, byName["Pack Bull"].Fate);
    }

    // Regression: Multiplayer command gate blocks non-admin remote seats from running mutating `check` on a server,
    // while allowing host/admin and read-only inspection verbs.
    [Fact]
    public void Command_gate_blocks_remote_non_admin_check_on_server()
    {
        var (db, level) = LoadKenshi();
        var data = BuildRealPopulation(db, level);
        var walk = new OpenGroundWalkability((_, _) => 0f);
        var world = new SimWorld(
            new WorldSettings { Seed = 605, PublishSnapshots = false, Server = new ServerScaling() },
            walk,
            []);
        using var _ = world;

        // Seat 0 (host) is allowed check; read-only verbs allowed; unknown verbs rejected.
        Assert.True(VaeVictisMod.AllowCommand(world, new VaeVictisCommand("check", []) { Tick = 1, Seat = 0 }));
        Assert.True(VaeVictisMod.AllowCommand(world, new VaeVictisCommand("status", []) { Tick = 1, Seat = 0 }));
        Assert.False(VaeVictisMod.AllowCommand(world, new VaeVictisCommand("bogus", []) { Tick = 1, Seat = 0 }));

        // A non-existent or non-admin remote seat (Seat 1 without SeesClockVoters) is blocked from `check`.
        Assert.False(VaeVictisMod.AllowCommand(world, new VaeVictisCommand("check", []) { Tick = 1, Seat = 1 }));
        Assert.True(VaeVictisMod.AllowCommand(world, new VaeVictisCommand("status", []) { Tick = 1, Seat = 1 }));
    }

    // Regression: If a town changes hands a second time before first visit and the captives' own faction retakes it,
    // pending Cage aftermath for that faction's captives is cleared so their own side does not imprison them on visit.
    [Fact]
    public void Second_takeover_by_captives_own_faction_before_visit_frees_pending_captives()
    {
        var (db, level) = LoadKenshi(includeInteriors: true);
        var states = new MutableWorldStates();
        SeedAllAlive(db, states);
        var data = BuildRealPopulation(db, level, states, contents: true);
        var stack = FindTown(data, "Stack");
        string shekFacId = FindFactionId(db, "Shek Kingdom");
        var shekStack = stack.Record.OverrideTown
            .Select(l => db.Find(l.Id))
            .Where(r => r is { Type: FcsRecordType.Town })
            .Select(r => TownData.From(r!))
            .First(td => td.Faction == shekFacId);

        var (world, pop, vv, _) = CreateWorld(data, seed: 606);
        using var _ = world;

        // Visit Stack with real Police Station interiors loaded so real cages are registered, then leave so it unloads.
        Focus(world, stack.Position, 10);
        Focus(world, new Vector3(-250000, 0, -250000), 220);
        Assert.Equal(SiteStatus.Unloaded, pop.StatusOf(stack.Index));

        // Force all Holy Nation residents to be caged via API rule during Takeover 1 (Holy Nation -> Shek Kingdom).
        VaeVictisApi.ClearCodeRegistrations();
        VaeVictisApi.RegisterRules("test_cage", new ModRuleFile
        {
            Towns = new() { [stack.Record.Id] = new TownRule { Capture = ["*"] } },
        });
        try
        {
            Assert.True(vv.ExecuteChangeover(world, pop, states, stack, shekStack));
            int hnFac = data.FactionIndex(FindFactionId(db, "The Holy Nation"));
            var hnCagedBefore = vv.Pending
                .Where(p => p.SiteIndex == stack.Index && p.Kind == PendingAftermathKind.Cage
                    && world.Platoons.FindByTag(VaeVictisMod.ModId, p.PlatoonTag)?.Faction == hnFac)
                .ToList();
            Assert.NotEmpty(hnCagedBefore);

            // Before first visit, Holy Nation retakes Stack (switching back to base Stack record):
            // Holy Nation's own pending captives must be freed (removed from _pending and untagged) rather than caged by their own faction!
            Assert.True(vv.ExecuteChangeover(world, pop, states, stack, stack.Record));
            Assert.DoesNotContain(vv.Pending, p =>
                p.SiteIndex == stack.Index && p.Kind == PendingAftermathKind.Cage
                && world.Platoons.FindByTag(VaeVictisMod.ModId, p.PlatoonTag)?.Faction == hnFac);
        }
        finally
        {
            VaeVictisApi.ClearCodeRegistrations();
        }
    }
}
