using Meitou.Data.Gameplay.Construction;
using Meitou.Modding;

namespace UnifiedFoodStorage;

/// <summary>
/// MeitouClient code mod entry point for Unified Food Storage. Runs in <see cref="EditLateData"/> so every
/// loaded data mod and every other code mod's data-phase additions are included before containers are built.
/// </summary>
public sealed class UnifiedFoodStorageMod : IMod, IModDataPhase
{
    volatile FoodStorageUnifier.PlanResult? _lastPlan;

    /// <summary>
    /// First data pass is intentionally empty so other code mods can finish adding their food items and food stores first.
    /// </summary>
    public void EditData(ModDataContext context)
    {
    }

    /// <summary>
    /// Late data pass: dynamically unifies all general food stores and animal feeders across every loaded mod.
    /// </summary>
    public void EditLateData(ModDataContext context)
    {
        var plan = FoodStorageUnifier.Apply(context);
        _lastPlan = plan;
        context.Log(
            $"unified {plan.UnifiedFoods.Count} food item(s) across {plan.FoodStoreIds.Count} food store(s) " +
            $"and {plan.AnimalFeederIds.Count} animal feeder(s) (added {plan.TotalAddedEntries} limit entries)");
    }

    /// <summary>
    /// Registers a read-only inspection console command for verifying unified storage allowlists in game.
    /// </summary>
    public void Initialize(ModContext context)
    {
        var db = context.Data;
        context.AddConsoleCommand("unifiedfood", "unifiedfood", "Show food storage containers unified by Unified Food Storage", _ =>
        {
            if (_lastPlan is not { } plan)
                return "Unified Food Storage: data phase did not run.";

            string Format(IReadOnlyList<string> ids) => string.Join(", ", ids.Select(id =>
            {
                var rec = db.Find(id);
                int count = rec is not null ? MachineData.Limits(db, rec).Count : 0;
                return $"{id}({rec?.BaseName ?? "?"}={count})";
            }));

            return $"UnifiedFoodStorage: foods={plan.UnifiedFoods.Count}, added={plan.TotalAddedEntries}; " +
                $"stores=[{Format(plan.FoodStoreIds)}]; feeders=[{Format(plan.AnimalFeederIds)}]";
        });
    }
}
