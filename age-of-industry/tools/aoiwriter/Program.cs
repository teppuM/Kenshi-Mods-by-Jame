using Meitou.Content;
using Meitou.Data;
using Meitou.Data.Fcs;
using System.Numerics;

// Age of Industry's record writer: writes out\AgeOfIndustry\AgeOfIndustry.mod, the mod's own records only. Run after changing one:
//   aoiwriter [path]
// Record numbers are permanent (saves name buildings and finished research by them): add new ones at the end, never renumber.
// Nothing here touches a base-game record, and no research here says which item it unlocks: src\Unlocks.cs adds that at load, item by
// item, for whatever no other mod makes craftable already.
const string FileName = "AgeOfIndustry.mod";
string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
string path = args.Length > 0 ? args[0] : Path.Combine(root, "out/AgeOfIndustry/AgeOfIndustry.mod");
string descriptionFile = Path.Combine(root, "workshop/workshop-description.txt");

const string Book = "16855-nodes_otto1.mod", IronPlates = "42159-gamedata.base", BuildingMaterial = "580-gamedata.base";
const string Fabrics = "584-gamedata.base";
const string RumStill = "1936-gamedata.base", RumWork = "1937-gamedata.base";
const string ClothingBench = "2929-gamedata.base", ClothingPart = "2930-gamedata.base", ClothingWork = "2931-gamedata.base";
const string CactusRum = "1015-gamedata.base", Hashish = "1230-gamedata.base", Bloodrum = "43316-rebirth.mod";
const string GenericUse = "43871-rebirth.mod", NodeUse = "1183-gamedata.base", FurnitureSheet = "3403-otto.mod";
const string PearlMaterial = "5263-lanterns_otto.mod", LeviathanPearl = "42338-changes_otto.mod";
const string Thinfish = "50517-Newwworld.mod", GrandFish = "50514-Newwworld.mod", DriedFish = "50518-Newwworld.mod";
const string BaseFishingNet = "50527-Newwworld.mod", BaseFishingRodSet = "50566-Newwworld.mod", BaseFishDryingRack = "50520-Newwworld.mod";

var db = GameDatabase.Load(LoadOrder.BaseGame(GameInstall.Locate() ?? throw new InvalidOperationException("no Kenshi install (set KENSHI_PATH)")));
var mod = new FcsFile
{
    FileType = FcsFileType.V17,
    Version = 1,
    Author = "thenamejame",
    Description = File.Exists(descriptionFile) ? File.ReadAllText(descriptionFile).Replace("\r\n", "\n").TrimEnd() : "Age of Industry",
};
mod.Dependencies.AddRange(["gamedata.base", "Newwworld.mod", "Dialogue.mod", "rebirth.mod"]);

// 1 to 3: the artisan's bench: what it does, its part and the building. Its craft list is filled at load.
var benchWork = Copy(1, FcsRecordType.BuildingFunctionality, ClothingWork, "Artisan's Bench");
benchWork.Ints["stat used"] = 3; // labouring: the game has no skill for general crafts
benchWork.Ints["tech level"] = 0;
benchWork.References["animation"] = [new(GenericUse, 0, 0, 0)];
benchWork.References["consumes"] = [new(IronPlates, 5, 100, 0)]; // never drawn: every craft has its own ingredients

var benchPart = Copy(2, FcsRecordType.BuildingPart, ClothingPart, "Artisan's Bench");
benchPart.Filenames["phs or mesh"] = ".\\mods\\AgeOfIndustry\\buildings\\aoi_artisans_bench.mesh"; // model\build_bench.py
benchPart.Filenames["xml collision"] = ".\\mods\\AgeOfIndustry\\buildings\\aoi_artisans_bench_COL.xml";
benchPart.References["material"] = [new(FurnitureSheet, 0, 100, 0)];

var bench = Copy(3, FcsRecordType.Building, ClothingBench, "Artisan's Bench");
bench.Strings["Description"] = "A bench for lanterns, pottery and fine goods. Worked by hand, so it needs no power.";
bench.Strings["building group"] = "";
bench.Ints["power output"] = 0;
bench.Floats["building height"] = 25;
// Where the worker stands: at the half-built lantern, or a step to either side of it when someone is in the way. Unturned faces the bench.
bench.Instances.Add(Stand("usenode001", 4.4f, 9.9f));
bench.Instances.Add(Stand("usenode002", 9.5f, 9.9f));
bench.Instances.Add(Stand("usenode003", -1.0f, 10.2f));
bench.References["functionality"] = [new(benchWork.StringId, 0, 0, 0)];
bench.References["parts"] = [new(benchPart.StringId, 0, 100, 0)];
bench.References["construction"] = [new(BuildingMaterial, 2, 0, 0), new(IronPlates, 3, 0, 0)];

// 4 and 5: the Bloodrum still, built like the Rum Still. The game's own Bloodrum record already names its ingredients (one Cactus Rum, one
// Hashish) and an 8 hour production time, a third of a day, so an average worker makes 3 a day.
var stillWork = Copy(4, FcsRecordType.BuildingFunctionality, RumWork, "Bloodrum");
stillWork.Floats["production mult"] = 3;
stillWork.References["consumes"] = [new(CactusRum, 5, 100, 0), new(Hashish, 5, 100, 0)];
stillWork.References["produces"] = [new(Bloodrum, 5, 0, 0)];
stillWork.References["animation"] = [new(GenericUse, 0, 0, 0)];

var still = Copy(5, FcsRecordType.Building, RumStill, "Bloodrum Still");
still.Strings["Description"] = "A still for steeping cactus rum in hashish until it turns to bloodrum.";
still.Instances.AddRange(db.Find(RumStill)!.Instances.Values.Select(i => new FcsInstance { Id = i.Id, Target = i.Target, Position = i.Position, Rotation = i.Rotation }));
still.References["parts"] = Refs(RumStill, "parts");
still.References["sounds"] = Refs(RumStill, "sounds");
still.References["functionality"] = [new(stillWork.StringId, 0, 0, 0)];
still.References["construction"] = [new(IronPlates, 3, 0, 0)];

// 6 to 10: the research.
Research(6, "Artisan Crafts", "Crafting", 2, 4, 2, [], "Lanterns, bowls and cups: small things every settlement ends up buying from somebody else.");
Research(7, "Luxury Crafts", "Crafting", 3, 8, 4, ["6-" + FileName], "Fine cloth and polished copper, for people with more money than sense.");
Research(8, "Field Rations", "Farming", 3, 6, 4, ["43964-rebirth.mod"], "Foodcubes and dried meat pressed into one pack that feeds a traveler for longer than the two eaten apart.");
Research(9, "Bloodrum Distillation", "Farming", 3, 8, 8, ["1938-gamedata.base", "55235-rebirth.mod"], "Cactus rum steeped in hashish. Rich people buy it so their friends can see the bottle.");
Research(10, "Toolmaking", "Crafting", 3, 4, 2, ["43924-rebirth.mod"], "Our own tool packs, for breaking locks and cutting shackles.");

// 11: the blueprint that teaches both Hack Stopper pieces, priced as the two gear blueprints the game would make for them (6,231 and 3,115).
var hackStopper = Record(11, FcsRecordType.Research, "Hack Stopper Armor");
hackStopper.Bools["blueprint only"] = true;
hackStopper.Ints["level"] = 1;
hackStopper.Ints["time"] = 12;
hackStopper.Ints["money"] = 9300;
hackStopper.Floats["production mult"] = 1;
hackStopper.Floats["repeat mult"] = 1;
hackStopper.Strings["category"] = "Smithing";
hackStopper.Strings["description"] = "How the Reavers make their cage armor, the jacket and the pants both.";
hackStopper.References["blueprint item"] = [new("BLUEPRINT_ITEM_ARMOUR", 0, 0, 0)];

// 12: Small Pearl: raw shoreline shellfish pearl (base price 100 cats = 167 * 0.6) used to craft the four base-game pearl pieces at exact vanilla prices.
var smallPearl = Copy(12, FcsRecordType.Item, LeviathanPearl, "Small Pearl");
smallPearl.Ints["value"] = 167;
smallPearl.Ints["inventory footprint width"] = 1;
smallPearl.Ints["inventory footprint height"] = 1;
smallPearl.Ints["production time"] = 1;
smallPearl.Ints["stackable"] = 1;
smallPearl.Floats["weight kg"] = 0.2f;
smallPearl.Bools["trade item"] = true;
smallPearl.Strings["description"] = "Small, cloudy pearls pried from shoreline shellfish. Worth little on their own, though a careful hand can work several into fine vessels.";
smallPearl.Filenames["mesh"] = ".\\mods\\AgeOfIndustry\\items\\aoi_small_pearl.mesh"; // model\build_small_pearl.py
smallPearl.Filenames["icon"] = ".\\mods\\AgeOfIndustry\\items\\aoi_small_pearl.png";
smallPearl.Filenames["physics file"] = ".\\data\\items\\meshes\\Item_Generic.xml";
smallPearl.References["material"] = [new(PearlMaterial, 0, 0, 0)];

// 13 and 14: Fishing Net (shoreline station catching Thinfish). Reuses base FishingNet001 mesh; water edge enforced by WaterPlacement.
var netWork = Copy(13, FcsRecordType.BuildingFunctionality, RumWork, "Fishing Net");
netWork.Ints["stat used"] = 3; // labouring
netWork.Ints["max operators"] = 1;
netWork.Ints["world resource mining"] = 0;
netWork.Floats["production mult"] = 10; // ~10 Thinfish/day per worker
netWork.References["produces"] = [new(Thinfish, 5, 0, 0)];
netWork.References["animation"] = [new(GenericUse, 0, 0, 0)];

var net = Copy(14, FcsRecordType.Building, BaseFishingNet, "Fishing Net");
net.Strings["Description"] = "A staked shoreline net for catching thinfish. Must be placed at the edge of clean water.";
net.Strings["building category"] = "FARMING";
net.Strings["building group"] = "";
net.Bools["is exterior furniture"] = true;
net.Bools["is interior furniture"] = false;
net.Bools["creates player town"] = false;
net.Bools["match slope"] = true;
net.Ints["power output"] = 0;
net.Ints["max operators"] = 1;
net.Floats["max slope"] = 60;
net.Floats["vertical position tolerance"] = 25;
net.Floats["building height"] = 12;
net.Instances.Add(Stand("usenode001", 0.0f, 32.0f));
net.Instances.Add(Stand("usenode002", -12.0f, 31.0f));
net.Instances.Add(Stand("usenode003", 12.0f, 31.0f));
net.References["parts"] = Refs(BaseFishingNet, "parts");
net.References["functionality"] = [new(netWork.StringId, 0, 0, 0)];
net.References["construction"] = [new(BuildingMaterial, 1, 0, 0), new(Fabrics, 2, 0, 0)];

// 15 and 16: Fishing Rod Stand (shoreline station catching Grand Fish). Reuses base Fishing Rod Set01 mesh and its 3 shore-side use nodes.
var rodWork = Copy(15, FcsRecordType.BuildingFunctionality, RumWork, "Fishing Rod Stand");
rodWork.Ints["stat used"] = 3;
rodWork.Ints["max operators"] = 1;
rodWork.Ints["world resource mining"] = 0;
rodWork.Floats["production mult"] = 8; // ~8 Grand Fish/day per worker
rodWork.References["produces"] = [new(GrandFish, 5, 0, 0)];
rodWork.References["animation"] = [new(GenericUse, 0, 0, 0)];

var rod = Copy(16, FcsRecordType.Building, BaseFishingRodSet, "Fishing Rod Stand");
rod.Strings["Description"] = "A braced line and rod set for landing grand fish. Must be placed at the edge of clean water.";
rod.Strings["building category"] = "FARMING";
rod.Strings["building group"] = "";
rod.Bools["is exterior furniture"] = true;
rod.Bools["is interior furniture"] = false;
rod.Bools["creates player town"] = false;
rod.Bools["match slope"] = true;
rod.Ints["power output"] = 0;
rod.Ints["max operators"] = 1;
rod.Floats["max slope"] = 60;
rod.Floats["vertical position tolerance"] = 25;
rod.Floats["building height"] = 30;
rod.Instances.AddRange(db.Find(BaseFishingRodSet)!.Instances.Values.Select(i => new FcsInstance { Id = i.Id, Target = i.Target, Position = i.Position, Rotation = i.Rotation }));
rod.References["parts"] = Refs(BaseFishingRodSet, "parts");
rod.References["functionality"] = [new(rodWork.StringId, 0, 0, 0)];
rod.References["construction"] = [new(BuildingMaterial, 2, 0, 0), new(Fabrics, 1, 0, 0)];

// 17 and 18: Fish Drying Rack (passive outdoor rack turning Thinfish into Dried Fish without altering Dried Fish's vanilla 360-cat price).
var rackWork = Copy(17, FcsRecordType.BuildingFunctionality, RumWork, "Fish Drying");
rackWork.Ints["stat used"] = 13;
rackWork.Ints["max operators"] = 0; // automatic open-air drying
rackWork.Ints["world resource mining"] = 0;
rackWork.Floats["production mult"] = 6; // 6 Dried Fish/day = 4 game hours each
rackWork.References["consumes"] = [new(Thinfish, 10, 100, 0)];
rackWork.References["produces"] = [new(DriedFish, 10, 0, 0)];
rackWork.References["animation"] = [new(GenericUse, 0, 0, 0)];

var rack = Copy(18, FcsRecordType.Building, BaseFishDryingRack, "Fish Drying Rack");
rack.Strings["Description"] = "A wooden rack for drying and salting thinfish in the open air. Works on its own without power.";
rack.Strings["building category"] = "FARMING";
rack.Strings["building group"] = "";
rack.Bools["is exterior furniture"] = true;
rack.Bools["is interior furniture"] = false;
rack.Bools["creates player town"] = false;
rack.Bools["match slope"] = true;
rack.Ints["power output"] = 0;
rack.Ints["max operators"] = 0;
rack.Floats["max slope"] = 45;
rack.Floats["vertical position tolerance"] = 15;
rack.Floats["building height"] = 27;
rack.Instances.Add(Stand("usenode001", -21.0f, 0.0f));
rack.Instances.Add(Stand("usenode002", 17.0f, 0.0f));
rack.References["parts"] = Refs(BaseFishDryingRack, "parts");
rack.References["functionality"] = [new(rackWork.StringId, 0, 0, 0)];
rack.References["construction"] = [new(BuildingMaterial, 2, 0, 0)];

// 19 to 21: Shellfish Trap (original shoreline trap gathering Small Pearls independently of fish so pearl crafting works beside any fishing mod).
var trapWork = Copy(19, FcsRecordType.BuildingFunctionality, RumWork, "Shellfish Trap");
trapWork.Ints["stat used"] = 3;
trapWork.Ints["max operators"] = 1;
trapWork.Ints["world resource mining"] = 0;
trapWork.Floats["production mult"] = 28; // ~28 Small Pearls/day (~117 cats/hr raw, ~140 cats/hr carved)
trapWork.References["produces"] = [new(smallPearl.StringId, 10, 0, 0)];
trapWork.References["animation"] = [new(GenericUse, 0, 0, 0)];

var trapPart = Copy(20, FcsRecordType.BuildingPart, ClothingPart, "Shellfish Trap");
trapPart.Filenames["phs or mesh"] = ".\\mods\\AgeOfIndustry\\buildings\\aoi_shellfish_trap.mesh"; // model\build_shellfish_trap.py
trapPart.Filenames["xml collision"] = ".\\mods\\AgeOfIndustry\\buildings\\aoi_shellfish_trap_COL.xml";
trapPart.Ints["ground type"] = 0;
trapPart.References["material"] = [new(FurnitureSheet, 0, 100, 0)];

var trap = Copy(21, FcsRecordType.Building, ClothingBench, "Shellfish Trap");
trap.Strings["Description"] = "A slatted shoreline trap for gathering shellfish and small pearls. Must be placed at the edge of clean water.";
trap.Strings["building category"] = "FARMING";
trap.Strings["building group"] = "";
trap.Bools["is exterior furniture"] = true;
trap.Bools["is interior furniture"] = false;
trap.Bools["creates player town"] = false;
trap.Bools["match slope"] = false; // deep buried posts keep it level on sloped shorelines
trap.Ints["power output"] = 0;
trap.Ints["max operators"] = 1;
trap.Floats["max slope"] = 60;
trap.Floats["vertical position tolerance"] = 25;
trap.Floats["building height"] = 16;
// Worker stands at the open sorting table (+Z side, unturned faces -Z into the tray).
trap.Instances.Add(Stand("usenode001", 0.0f, 13.8f));
trap.Instances.Add(Stand("usenode002", -4.2f, 13.8f));
trap.Instances.Add(Stand("usenode003", 4.2f, 13.8f));
trap.References["parts"] = [new(trapPart.StringId, 0, 100, 0)];
trap.References["functionality"] = [new(trapWork.StringId, 0, 0, 0)];
trap.References["construction"] = [new(BuildingMaterial, 2, 0, 0), new(Fabrics, 1, 0, 0)];

// 22 and 23: the 0.2.0 research.
Research(22, "Shoreline Fishing", "Farming", 1, 4, 2, [], "Nets, lines and drying racks for working lakes and coasts without living off caravan dried fish.");
Research(23, "Pearl Craft", "Crafting", 3, 6, 3, ["6-" + FileName], "Shoreline shellfish traps and the slow work of shaping small pearls into cups, vases and urns.");

mod.NextId = 24;
FcsWriter.WriteFile(mod, path);
Console.WriteLine($"wrote {mod.Records.Count} records to {path}");

FcsRecord Record(int n, FcsRecordType type, string name)
{
    var r = new FcsRecord { RecordType = type, Name = name, StringId = $"{n}-{FileName}" };
    mod.Records.Add(r);
    return r;
}

FcsRecord Copy(int n, FcsRecordType type, string from, string name)
{
    var source = db.Find(from) ?? throw new InvalidOperationException($"{from} is not in the game data");
    var r = Record(n, type, name);
    foreach (var (k, v) in source.Bools) r.Bools[k] = v;
    foreach (var (k, v) in source.Ints) r.Ints[k] = v;
    foreach (var (k, v) in source.Floats) r.Floats[k] = v;
    foreach (var (k, v) in source.Vector3S) r.Vector3S[k] = v;
    foreach (var (k, v) in source.Vector4S) r.Vector4S[k] = v;
    foreach (var (k, v) in source.Strings) r.Strings[k] = v;
    foreach (var (k, v) in source.Filenames) r.Filenames[k] = v;
    return r;
}

FcsInstance Stand(string id, float x, float z) => new() { Id = id, Target = NodeUse, Position = new Vector3(x, 0, z), Rotation = Quaternion.Identity };

List<FcsReference> Refs(string from, string list) =>
    [.. db.Find(from)!.GetReferences(list).Select(r => new FcsReference(r.TargetStringId, r.Values.Value0, r.Values.Value1, r.Values.Value2))];

void Research(int n, string name, string category, int level, int hours, int books, string[] needs, string description)
{
    var r = Record(n, FcsRecordType.Research, name);
    r.Ints["level"] = level;
    r.Ints["time"] = hours;
    r.Floats["production mult"] = 1;
    r.Floats["repeat mult"] = 1;
    r.Strings["category"] = category;
    r.Strings["description"] = description;
    r.References["cost"] = [new(Book, books, 0, 0)];
    if (needs.Length > 0) r.References["requirements"] = [.. needs.Select(id => new FcsReference(id, 0, 0, 0))];
}
