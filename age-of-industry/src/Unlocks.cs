using Meitou.Data;
using Meitou.Data.Fcs;
using Meitou.Modding;

namespace AgeOfIndustry;

/// <summary>
/// Makes each item of the mod craftable, unless some other mod already does. Runs in the late data pass, so it reads the game data as every
/// data mod and every code mod's first pass left it, whatever their place in the load order. A research of ours left with nothing to unlock
/// is taken out.
/// </summary>
static class Unlocks
{
    const string ModFile = "-AgeOfIndustry.mod";

    // Our own records (tools\aoiwriter writes them).
    const string BenchWork = "1" + ModFile, Bench = "3" + ModFile, Still = "5" + ModFile;
    const string ArtisanCrafts = "6" + ModFile, LuxuryCrafts = "7" + ModFile, FieldRations = "8" + ModFile;
    const string BloodrumDistillation = "9" + ModFile, Toolmaking = "10" + ModFile, HackStopperBlueprint = "11" + ModFile;
    const string SmallPearl = "12" + ModFile;
    const string FishingNet = "14" + ModFile, FishingRodStand = "16" + ModFile, FishDryingRack = "18" + ModFile, ShellfishTrap = "21" + ModFile;
    const string ShorelineFishing = "22" + ModFile, PearlCraft = "23" + ModFile;

    // The game's benches, buildings and research.
    const string CookingStove = "43954-rebirth.mod", RoboticsBench = "42165-gamedata.base", LeatherBench = "2219-gamedata.base";
    const string BasicWeaponSmithing = "52323-rebirth.mod", DefaultStart = "5359-gamedata.base";
    const string FishBed = "97588-Newwworld.mod", CampBed = "16845-nodes_otto1.mod";

    // Materials.
    const string IronPlates = "42159-gamedata.base", Copper = "42158-gamedata.base", Fabrics = "584-gamedata.base";
    const string RawStone = "1515-gamedata.base", Water = "1914-gamedata.base";

    const string Bloodrum = "43316-rebirth.mod", IronStick = "2064-gamedata.base", SleevelessDustcoat = "62178-rebirth.mod";
    const string Thinfish = "50517-Newwworld.mod", GrandFish = "50514-Newwworld.mod", DriedFish = "50518-Newwworld.mod";
    static readonly string[] HackStopper = ["64906-Newwworld.mod", "64907-Newwworld.mod"];

    // Where the armour blueprints come from: the two shop lists that sell the sleeved Dustcoat's, and the Reavers' leader.
    const string RareBlueprints = "56149-rebirth.mod", AshlanderStuff = "56185-rebirth.mod";
    const string ReaverHeadquarters = "95757-__december17.mod", Valamon = "95756-__december17.mod";

    /// <summary>The weight of the Hack Stopper blueprint in the rare blueprints list, whose other entries weigh 100: a small chance.</summary>
    const int HackStopperShopWeight = 20;

    /// <summary>Reasonable Thinfish construction cost when Age of Industry unlocks the base-game Fish Bed (down from vanilla's 20).</summary>
    const int FishBedThinfishCost = 5;

    /// <summary>
    /// An item made at a crafting bench: the bench's work record, the research of ours that unlocks it, and the ingredients (hundredths of an
    /// item each) it gets when it has none. The game prices an item with ingredients at their price plus 20 percent, so each recipe is sized to
    /// leave the item's price where it was.
    /// </summary>
    sealed record Craft(string Item, string Work, string Research, (string Id, int Hundredths)[] Ingredients, int Hours = 0);

    static readonly Craft[] Crafts =
    [
        new("43404-changes_otto.mod", RoboticsBench, Toolmaking, [(IronPlates, 150)]), // Tools: 240, now 243
        new("5348-gamedata.base", BenchWork, ArtisanCrafts, []), // Lantern: the game's own recipe, 1 Fabrics
        new("42316-changes_otto.mod", BenchWork, ArtisanCrafts, [(RawStone, 300), (Water, 170)]), // Ceramic Bowl: 180, now 180
        new("42319-changes_otto.mod", BenchWork, ArtisanCrafts, [(RawStone, 14)], Hours: 1), // Cup: 6, now 6
        new("585-gamedata.base", BenchWork, LuxuryCrafts, [(Fabrics, 100), (Copper, 75)]), // Luxury Goods: 240, now 237
        new("42337-changes_otto.mod", CookingStove, FieldRations, []), // Ration Pack: the game's own recipe, 1 Foodcube and 1 Dried Meat
        new("42330-changes_otto.mod", BenchWork, PearlCraft, [(SmallPearl, 200)]), // Pearl Cup: 240, now 240
        new("43391-changes_otto.mod", BenchWork, PearlCraft, [(SmallPearl, 250)]), // Pearl Sword Holder: 300, now 300
        new("42332-changes_otto.mod", BenchWork, PearlCraft, [(SmallPearl, 375)]), // Pearl Vase: 450, now 450
        new("42331-changes_otto.mod", BenchWork, PearlCraft, [(SmallPearl, 500)]), // Pearl Urn: 600, now 600
    ];

    /// <summary>
    /// Each record of ours, the field naming the heading it is listed under in the build menu or the research page, and a record of the game's
    /// listed under the same one.
    /// </summary>
    static readonly (string Ours, string Field, string Theirs)[] Headings =
    [
        (Bench, "building category", "2929-gamedata.base"), // Clothing Bench (CRAFTING)
        (Still, "building category", "1936-gamedata.base"), // Rum Still (FOOD)
        (FishingNet, "building category", "1921-gamedata.base"), // Well (FARMING)
        (FishingRodStand, "building category", "1921-gamedata.base"),
        (FishDryingRack, "building category", "1921-gamedata.base"),
        (ShellfishTrap, "building category", "1921-gamedata.base"),
        (ArtisanCrafts, "category", "2025-gamedata.base"), // Fabric Manufacture
        (LuxuryCrafts, "category", "2025-gamedata.base"),
        (Toolmaking, "category", "2025-gamedata.base"),
        (PearlCraft, "category", "2025-gamedata.base"),
        (FieldRations, "category", "1938-gamedata.base"), // Rum Brewing
        (BloodrumDistillation, "category", "1938-gamedata.base"),
        (ShorelineFishing, "category", "1938-gamedata.base"),
        (HackStopperBlueprint, "category", "2933-gamedata.base"), // Simple Clothing Types
    ];

    /// <summary>
    /// Queues every change. See the class summary.
    /// </summary>
    public static void Apply(ModDataContext context)
    {
        var data = context.Data;
        var made = new Makeable(data);
        var left = new List<string>();
        var added = new List<string>();
        var kept = new HashSet<string>(StringComparer.Ordinal);

        foreach (var craft in Crafts)
        {
            if (data.Find(craft.Item) is not { } item || data.Find(craft.Work) is null) continue;
            if (made.Item(craft.Item) is { } by)
            {
                left.Add($"{item.BaseName.Trim()} ({by})");
                continue;
            }

            context.Edit(craft.Work).References["item crafts"] = [new FcsReference(craft.Item, 5, 0, 0)];
            context.Edit(craft.Research).References["enable item"] = [new FcsReference(craft.Item, 0, 0, 0)];
            if (craft.Ingredients.Length > 0 && item.ReferenceCount("ingredients") == 0)
            {
                var edit = context.Edit(craft.Item);
                edit.References["ingredients"] = [.. craft.Ingredients.Select(i => new FcsReference(i.Id, i.Hundredths, 0, 0))];
                if (craft.Hours > 0) edit.Ints["production time"] = craft.Hours;
            }

            kept.Add(craft.Research);
            if (craft.Work == BenchWork) kept.Add(ArtisanCrafts); // the research that gives the bench itself
            added.Add(item.BaseName.Trim());
        }

        if (kept.Contains(ArtisanCrafts))
            context.Edit(ArtisanCrafts).References["enable buildings"] = [new FcsReference(Bench, 0, 0, 0)];

        if (kept.Contains(PearlCraft) && data.Find(ShellfishTrap) is not null)
            context.Edit(PearlCraft).References["enable buildings"] = [new FcsReference(ShellfishTrap, 0, 0, 0)];

        if (made.Item(Bloodrum) is { } distiller) left.Add($"Bloodrum ({distiller})");
        else if (data.Find(Bloodrum) is not null)
        {
            context.Edit(BloodrumDistillation).References["enable buildings"] = [new FcsReference(Still, 0, 0, 0)];
            kept.Add(BloodrumDistillation);
            added.Add("Bloodrum");
        }

        UnlockFishing(context, made, left, added, kept);

        if (made.Weapon(IronStick) is { } smith) left.Add($"Iron Stick ({smith})");
        else if (data.Find(IronStick) is not null && data.Find(BasicWeaponSmithing) is not null)
        {
            context.Edit(BasicWeaponSmithing).References["enable weapon type"] = [new FcsReference(IronStick, 0, 0, 0)];
            added.Add("Iron Stick");
        }

        if (made.Armour(SleevelessDustcoat) is { } tailor) left.Add($"Sleeveless Dustcoat ({tailor})");
        else if (data.Find(SleevelessDustcoat) is not null)
        {
            OnBench(context, SleevelessDustcoat);
            // The weights the sleeved Dustcoat's blueprint has in the same two lists.
            Stock(context, RareBlueprints, "armour blueprints", SleevelessDustcoat, 100);
            Stock(context, AshlanderStuff, "armour blueprints", SleevelessDustcoat, 50);
            added.Add("Sleeveless Dustcoat");
        }

        if (UnlockHackStopper(context, made, left, added)) kept.Add(HackStopperBlueprint);

        foreach (var research in (string[])[ArtisanCrafts, LuxuryCrafts, FieldRations, BloodrumDistillation, Toolmaking, HackStopperBlueprint, ShorelineFishing, PearlCraft])
        {
            if (!kept.Contains(research) && data.Find(research) is not null) context.Remove(research);
        }

        foreach (var (ours, field, theirs) in Headings)
        {
            // Taken from the game's record, which is in the player's language by now: under the English word ours would get a heading of its own.
            if (data.Find(ours) is not { } record || data.Find(theirs) is not { } model) continue;
            if (record.Type is FcsRecordType.Research && !kept.Contains(ours)) continue;
            string heading = model.GetString(field, "");
            if (heading.Length > 0 && heading != record.GetString(field, "")) context.Edit(ours).Strings[field] = heading;
        }

        context.Log($"craftable now: {(added.Count > 0 ? string.Join(", ", added) : "nothing")}");
        if (left.Count > 0) context.Log($"left to other mods: {string.Join(", ", left)}");
    }

    /// <summary>
    /// Unlocks shoreline fishing buildings item-by-item (Thinfish, Grand Fish, Dried Fish) plus the base-game Fish Bed,
    /// stepping aside cleanly for any piece already provided by another mod.
    /// </summary>
    static void UnlockFishing(ModDataContext context, Makeable made, List<string> left, List<string> added, HashSet<string> kept)
    {
        var data = context.Data;
        var fishingBuildings = new List<FcsReference>();

        if (made.Item(Thinfish) is { } thinBy) left.Add($"Thinfish ({thinBy})");
        else if (data.Find(Thinfish) is not null && data.Find(FishingNet) is not null)
        {
            fishingBuildings.Add(new FcsReference(FishingNet, 0, 0, 0));
            added.Add("Thinfish");
        }

        if (made.Item(GrandFish) is { } grandBy) left.Add($"Grand Fish ({grandBy})");
        else if (data.Find(GrandFish) is not null && data.Find(FishingRodStand) is not null)
        {
            fishingBuildings.Add(new FcsReference(FishingRodStand, 0, 0, 0));
            added.Add("Grand Fish");
        }

        if (made.Item(DriedFish) is { } driedBy) left.Add($"Dried Fish ({driedBy})");
        else if (data.Find(DriedFish) is not null && data.Find(FishDryingRack) is not null)
        {
            fishingBuildings.Add(new FcsReference(FishDryingRack, 0, 0, 0));
            added.Add("Dried Fish");
        }

        if (made.Building(FishBed) is { } bedBy) left.Add($"Fish Bed ({bedBy})");
        else if (data.Find(FishBed) is { } fishBed)
        {
            fishingBuildings.Add(new FcsReference(FishBed, 0, 0, 0));
            var edit = context.Edit(FishBed);
            edit.References["construction"] = [new FcsReference(Thinfish, FishBedThinfishCost, 0, 0)];
            if (data.Find(CampBed) is { } campBed)
            {
                string cat = campBed.GetString("building category", "");
                if (cat.Length > 0 && cat != fishBed.GetString("building category", ""))
                    edit.Strings["building category"] = cat;
            }
            added.Add("Fish Bed");
        }

        if (fishingBuildings.Count == 0) return;
        context.Edit(ShorelineFishing).References["enable buildings"] = fishingBuildings;
        kept.Add(ShorelineFishing);
    }

    /// <summary>
    /// One blueprint for the Hack Stopper pieces no other mod teaches: carried by the Reavers' leader (Valamon, or whoever a mod put at the
    /// head of his squad) and now and then sold where rare blueprints are. False when other mods teach every piece.
    /// </summary>
    static bool UnlockHackStopper(ModDataContext context, Makeable made, List<string> left, List<string> added)
    {
        var data = context.Data;
        var pieces = new List<FcsReference>();
        foreach (var piece in HackStopper)
        {
            if (data.Find(piece) is not { } record) continue;
            if (made.Armour(piece) is { } by)
            {
                left.Add($"{record.BaseName.Trim()} ({by})");
                continue;
            }

            OnBench(context, piece);
            pieces.Add(new FcsReference(piece, 0, 0, 0));
            added.Add(record.BaseName.Trim());
        }

        if (pieces.Count == 0) return false;
        context.Edit(HackStopperBlueprint).References["enable armour"] = pieces;
        Stock(context, RareBlueprints, "blueprints", HackStopperBlueprint, HackStopperShopWeight);

        var leaders = data.Find(ReaverHeadquarters)?.GetReferences("leader").Select(r => r.TargetStringId)
            .Where(id => data.Find(id) is { Type: FcsRecordType.Character }).ToList() ?? [];
        if (leaders.Count == 0) context.Log("the Reavers have no leader in this game data; the Hack Stopper blueprint is only sold");
        else
        {
            var leader = leaders.Contains(Valamon) ? Valamon : leaders[0];
            context.Edit(leader).References["blueprints"] = [new FcsReference(HackStopperBlueprint, 1, 0, 0)];
            if (leader != Valamon) context.Log($"the Hack Stopper blueprint goes to {data.Find(leader)!.BaseName.Trim()}, who leads the Reavers here");
        }

        return true;
    }

    /// <summary>
    /// Puts an armour on the leather bench when no bench of any mod makes it (the game's own already does).
    /// </summary>
    static void OnBench(ModDataContext context, string armour)
    {
        bool listed = context.Data.OfType(FcsRecordType.BuildingFunctionality).Any(f => Lists(f, "armour crafts", armour));
        if (!listed && context.Data.Find(LeatherBench) is not null)
            context.Edit(LeatherBench).References["armour crafts"] = [new FcsReference(armour, 0, 0, 0)];
    }

    static void Stock(ModDataContext context, string vendorList, string list, string entry, int weight)
    {
        if (context.Data.Find(vendorList) is null) return;
        context.Edit(vendorList).References[list] = [new FcsReference(entry, weight, 0, 0)];
    }

    static bool Lists(GameRecord record, string list, string id) => record.GetReferences(list).Any(r => r.TargetStringId == id);

    /// <summary>
    /// What a player can already make, by the merged data without our own records: each answer names the research, building or shop list that
    /// gives it, or is null.
    /// </summary>
    sealed class Makeable
    {
        readonly List<GameRecord> _research;
        readonly List<GameRecord> _work;
        readonly List<GameRecord> _vendorLists;
        readonly Dictionary<string, string> _produced = new(StringComparer.Ordinal);
        readonly Dictionary<string, string> _buildings = new(StringComparer.Ordinal);

        public Makeable(GameDatabase data)
        {
            _research = [.. data.OfType(FcsRecordType.Research).Where(r => Foreign(r) && ObtainableResearch(r))];
            _work = [.. data.OfType(FcsRecordType.BuildingFunctionality).Where(Foreign)];
            _vendorLists = [.. data.OfType(FcsRecordType.VendorList)];

            // Everything the production buildings an obtainable research gives, or their upgrades, turn out.
            var open = new Stack<(string BuildingId, string ResearchName)>();
            foreach (var r in _research)
            {
                string rName = r.BaseName.Trim();
                foreach (var b in r.GetReferences("enable buildings"))
                    open.Push((b.TargetStringId, rName));
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (open.TryPop(out var entry))
            {
                if (!seen.Add(entry.BuildingId) || data.Find(entry.BuildingId) is not { } building) continue;
                _buildings.TryAdd(entry.BuildingId, entry.ResearchName);
                string bName = building.BaseName.Trim();
                foreach (var next in building.GetReferences("upgrades to"))
                    open.Push((next.TargetStringId, entry.ResearchName));
                foreach (var work in building.GetReferences("functionality"))
                {
                    if (data.Find(work.TargetStringId) is not { } does) continue;
                    foreach (var output in does.GetReferences("produces"))
                        _produced.TryAdd(output.TargetStringId, bName.Length > 0 ? bName : entry.ResearchName);
                }
            }
        }

        public string? Item(string id)
        {
            if (_produced.TryGetValue(id, out var by)) return by;
            return _work.Any(w => Lists(w, "item crafts", id)) ? Enabled("enable item", id) : null;
        }

        public string? Building(string id) => _buildings.TryGetValue(id, out var by) ? by : null;

        public string? Weapon(string id) => Enabled("enable weapon type", id);

        public string? Armour(string id) =>
            Enabled("enable armour", id) ?? _vendorLists.FirstOrDefault(v => v.GetReferences("armour blueprints")
                .Any(r => r.TargetStringId == id && r.Values.Value0 >= 0))?.BaseName.Trim();

        string? Enabled(string list, string id) => _research.FirstOrDefault(r => Lists(r, list, id))?.BaseName.Trim();

        /// <summary>
        /// Excludes hidden start-only research records (prefixed with '_', matching MeitouClient's tech-tree filter)
        /// such as faction-start-only unlocks that ordinary players cannot research, while keeping _Default Start.
        /// </summary>
        static bool ObtainableResearch(GameRecord r) =>
            r.StringId == DefaultStart || !r.BaseName.StartsWith('_');

        static bool Foreign(GameRecord record) => !record.StringId.EndsWith(ModFile, StringComparison.Ordinal);
    }
}
