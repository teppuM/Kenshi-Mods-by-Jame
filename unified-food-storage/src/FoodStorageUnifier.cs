using Meitou.Data;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay.Construction;
using Meitou.Modding;

namespace UnifiedFoodStorage;

/// <summary>
/// Dynamically computes and applies unified <c>limit inventory</c> additions across general food stores and animal feeders
/// during MeitouClient's late data phase (<see cref="IModDataPhase.EditLateData"/>).
/// </summary>
public static class FoodStorageUnifier
{
    /// <summary>
    /// Base-game Food Store building record id.
    /// </summary>
    public const string VanillaFoodStoreId = "882-gamedata.base";

    /// <summary>
    /// Base-game Animal Feeder building record id.
    /// </summary>
    public const string VanillaAnimalFeederId = "64596-rebirth.mod";

    /// <summary>
    /// Kenshi <c>item function</c> codes for regular edible food (3) and raw/restricted animal food (15).
    /// </summary>
    public const int FoodFunction = 3;
    public const int RestrictedFoodFunction = 15;

    /// <summary>
    /// Minimum number of regular food items a modded resource storage must already list to be classified as a general
    /// food store (leaving single-item crop barrels and 2-to-4-item specialty containers untouched).
    /// </summary>
    public const int MinGeneralFoodStoreItems = 5;

    /// <summary>
    /// Planned additions for one storage building.
    /// </summary>
    public readonly record struct ContainerAddition(
        string BuildingId,
        bool IsAnimalFeeder,
        int ExistingCount,
        IReadOnlyList<string> MissingFoods);

    /// <summary>
    /// Full deterministic unification plan computed from a merged <see cref="GameDatabase"/>.
    /// </summary>
    public sealed record PlanResult(
        IReadOnlyList<string> UnifiedFoods,
        IReadOnlyList<string> FoodStoreIds,
        IReadOnlyList<string> AnimalFeederIds,
        IReadOnlyList<ContainerAddition> Additions)
    {
        public int TotalAddedEntries => Additions.Sum(a => a.MissingFoods.Count);
    }

    /// <summary>
    /// Returns true when <paramref name="record"/> is a living regular edible food item:
    /// <c>FcsRecordType.Item</c>, not removed, <c>item function == 3</c>, and finite nutrition (<c>charges</c>) strictly above 1
    /// (matching Kenshi's own item constructor rule where food with 1 or less nutrition is treated as non-food).
    /// </summary>
    public static bool IsRegularFood(GameRecord record)
    {
        if (record.Type != FcsRecordType.Item) return false;
        if (string.IsNullOrEmpty(record.StringId)) return false;
        if (record.GetBool(FcsRecord.RemovedKey)) return false;
        if (record.GetInt("item function") != FoodFunction) return false;
        float nutrition = record.GetFloat("charges", 1f);
        return float.IsFinite(nutrition) && nutrition > 1f;
    }

    /// <summary>
    /// Returns true when <paramref name="record"/> is a living restricted/raw animal food item (<c>item function == 15</c>)
    /// with finite positive nutrition (defaulting missing <c>charges</c> to 1 to match Kenshi's item constructor).
    /// </summary>
    public static bool IsRestrictedFood(GameRecord record)
    {
        if (record.Type != FcsRecordType.Item) return false;
        if (string.IsNullOrEmpty(record.StringId)) return false;
        if (record.GetBool(FcsRecord.RemovedKey)) return false;
        if (record.GetInt("item function") != RestrictedFoodFunction) return false;
        float nutrition = record.GetFloat("charges", 1f);
        return float.IsFinite(nutrition) && nutrition > 0f;
    }

    /// <summary>
    /// Inspects <paramref name="db"/> using only language-independent record ids, types, functions, nutrition values, and
    /// storage allowlists to produce a deterministic unification plan.
    /// </summary>
    public static PlanResult Plan(GameDatabase db)
    {
        ArgumentNullException.ThrowIfNull(db);

        var regularFoods = new HashSet<string>(StringComparer.Ordinal);
        var restrictedFoods = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in db.OfType(FcsRecordType.Item))
        {
            if (IsRegularFood(item)) regularFoods.Add(item.StringId);
            else if (IsRestrictedFood(item)) restrictedFoods.Add(item.StringId);
        }

        if (regularFoods.Count == 0)
            return new PlanResult([], [], [], []);

        var singleBarrelItems = new HashSet<string>(StringComparer.Ordinal);
        var foodStores = new List<(string Id, HashSet<string> Limits)>();
        var animalFeeders = new List<(string Id, HashSet<string> Limits)>();
        var alreadyInGeneralStore = new HashSet<string>(StringComparer.Ordinal);

        foreach (var building in db.OfType(FcsRecordType.Building))
        {
            if (string.IsNullOrEmpty(building.StringId)) continue;
            if (building.GetBool(FcsRecord.RemovedKey)) continue;
            if (!building.GetBool("has inventory")) continue;
            if (building.GetInt("itemtype limit", (int)FcsRecordType.Item) != (int)FcsRecordType.Item) continue;

            var limits = MachineData.Limits(db, building);
            if (limits.Count == 0) continue;

            var limitSet = new HashSet<string>(limits.Count, StringComparer.Ordinal);
            int foodCount = 0;
            int restrictedCount = 0;
            for (int i = 0; i < limits.Count; i++)
            {
                string target = limits[i].TargetStringId;
                if (string.IsNullOrEmpty(target)) continue;
                // Filter missing or removed targets explicitly so MeitouClient 0.27.0..0.61.0 behave identically.
                if (db.Find(target) is not { } targetRec || targetRec.GetBool(FcsRecord.RemovedKey)) continue;
                if (!limitSet.Add(target)) continue;
                if (regularFoods.Contains(target)) foodCount++;
                else if (restrictedFoods.Contains(target)) restrictedCount++;
            }

            if (limitSet.Count == 0) continue;

            string id = building.StringId;
            bool isVanillaFoodStore = id == VanillaFoodStoreId && foodCount >= 1;
            bool isVanillaAnimalFeeder = id == VanillaAnimalFeederId && (foodCount >= 1 || restrictedCount >= 1);

            if (limitSet.Count == 1 && !isVanillaFoodStore && !isVanillaAnimalFeeder)
            {
                foreach (string only in limitSet) singleBarrelItems.Add(only);
                continue;
            }

            if (isVanillaAnimalFeeder
                || (!isVanillaFoodStore
                    && foodCount >= MinGeneralFoodStoreItems
                    && restrictedCount >= 1
                    && (foodCount + restrictedCount) * 2 >= limitSet.Count))
            {
                animalFeeders.Add((id, limitSet));
                continue;
            }

            if (isVanillaFoodStore
                || (foodCount >= MinGeneralFoodStoreItems
                    && restrictedCount == 0
                    && foodCount * 2 >= limitSet.Count))
            {
                foodStores.Add((id, limitSet));
                foreach (string itemId in limitSet)
                    if (regularFoods.Contains(itemId))
                        alreadyInGeneralStore.Add(itemId);
            }
        }

        if (foodStores.Count == 0 && animalFeeders.Count == 0)
            return new PlanResult([], [], [], []);

        // Include every regular edible food item except those that belong exclusively to a dedicated single-item barrel
        // (such as Bread, edible raw crops like Cactus/Greenfruit/Devilfruit, or mis-tagged non-meal items) and are not
        // already accepted by any general food store.
        var unifiedFoods = new List<string>(regularFoods.Count);
        foreach (string itemId in regularFoods)
        {
            if (singleBarrelItems.Contains(itemId) && !alreadyInGeneralStore.Contains(itemId))
                continue;
            unifiedFoods.Add(itemId);
        }
        unifiedFoods.Sort(StringComparer.Ordinal);

        foodStores.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
        animalFeeders.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));

        var additions = new List<ContainerAddition>();
        void Collect(List<(string Id, HashSet<string> Limits)> targets, bool isAnimalFeeder)
        {
            for (int i = 0; i < targets.Count; i++)
            {
                var (id, limitSet) = targets[i];
                var missing = new List<string>();
                for (int j = 0; j < unifiedFoods.Count; j++)
                {
                    string foodId = unifiedFoods[j];
                    if (!limitSet.Contains(foodId))
                        missing.Add(foodId);
                }

                if (missing.Count > 0)
                    additions.Add(new ContainerAddition(id, isAnimalFeeder, limitSet.Count, missing));
            }
        }

        Collect(foodStores, isAnimalFeeder: false);
        Collect(animalFeeders, isAnimalFeeder: true);

        return new PlanResult(
            unifiedFoods,
            [.. foodStores.Select(t => t.Id)],
            [.. animalFeeders.Select(t => t.Id)],
            additions);
    }

    /// <summary>
    /// Plans and queues the <c>limit inventory</c> additions onto <paramref name="context"/> during the data phase.
    /// </summary>
    public static PlanResult Apply(ModDataContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var plan = Plan(context.Data);
        for (int i = 0; i < plan.Additions.Count; i++)
        {
            var add = plan.Additions[i];
            var edit = context.Edit(add.BuildingId);
            var refs = new List<FcsReference>(add.MissingFoods.Count);
            for (int j = 0; j < add.MissingFoods.Count; j++)
                refs.Add(new FcsReference(add.MissingFoods[j], 0, 0, 0));
            edit.References["limit inventory"] = refs;
        }

        return plan;
    }
}
