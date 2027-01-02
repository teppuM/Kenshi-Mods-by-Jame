using System.Numerics;
using Meitou.Data.Fcs;
using Meitou.Simulation;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Items;
using Meitou.Simulation.Trading;

namespace Fiefdom;

/// <summary>
/// Transfers cats between the owning faction's wallet and a Fiefdom town's Buying budget (positive = deposit into budget, negative = withdraw).
/// </summary>
public sealed record TransferTownBudget(int Town, long Delta) : SimCommand, IPausedCommand;

/// <summary>
/// Configures a Fiefdom town's automatic Buying budget cap, income budget-share percentage (0..100), and whether normal player-stocked shop
/// counter sales also contribute that share.
/// </summary>
public sealed record SetTownBudgetPolicy(int Town, long Cap, int SharePercent, bool IncludeShopCounters) : SimCommand, IPausedCommand;

/// <summary>
/// Marks an item record as Desired in a Fiefdom town with a target stock quantity (0 removes the buy order).
/// </summary>
public sealed record SetDesiredGood(int Town, string ItemRecord, int Target) : SimCommand, IPausedCommand;

/// <summary>
/// Sets an optional per-item maximum Town Stock production cap in a Fiefdom town (0 removes the cap).
/// Once Town Stock reaches or exceeds the cap, machines and porters pause making or emptying that item until stock drops below the cap.
/// </summary>
public sealed record SetProductionCap(int Town, string ItemRecord, int Cap) : SimCommand, IPausedCommand;

/// <summary>
/// One buyable item from the merged game database selectable in the Economy &amp; Stock "+ Add desired item" picker.
/// </summary>
public sealed record BuyableItemOption(string Record, string Name, string Category);

public sealed partial class FiefdomSystem
{
    #region Town buying budget, income budget share, and desired buy orders

    public const long MaxBuyingBudgetCap = 10_000_000;

    /// <summary>
    /// Sentinel key in <see cref="TownState.DesiredGoods"/> for a collective food buy order (buy any regular edible food until total town
    /// food stock reaches the configured target). Never collides with real Kenshi record ids and requires no save or wire format bump.
    /// </summary>
    public const string DesiredAnyFoodKey = "cat:food";

    /// <summary>
    /// Display order of item categories in the "+ Add desired item" buy-order picker and accordion groups.
    /// </summary>
    internal static int BuyableCategorySortOrder(string category) => category switch
    {
        "Food" => 0,
        "Medicine" => 1,
        "Drinks & Drugs" => 2,
        "Weapons" => 3,
        "Armor" => 4,
        "Bags" => 5,
        "Robotics" => 6,
        _ => 7,
    };

    /// <summary>
    /// Returns true when <paramref name="item"/> is a live regular edible food item eligible for a collective food buy order
    /// (<see cref="DesiredAnyFoodKey"/>). Excludes raw/restricted animal food, locked items, and nested containers.
    /// </summary>
    internal static bool MatchesCollectiveFood(ItemInstance item) =>
        item.IsFood && item.Quantity > 0 && item.Charges > 0f && !item.LockedOn && item.Contents is null;

    readonly Dictionary<string, bool> _regularFoodRecordCache = new(StringComparer.Ordinal);

    bool IsRegularFoodRecord(string record)
    {
        if (_data is null) return false;
        if (_regularFoodRecordCache.TryGetValue(record, out bool isFood)) return isFood;
        isFood = _data.Db.Find(record) is { } rec && ItemInfo.From(rec).IsFood;
        _regularFoodRecordCache[record] = isFood;
        return isFood;
    }

    readonly Dictionary<string, Dictionary<string, int>> _desiredDeficitCache = new(StringComparer.Ordinal);
    long _desiredDeficitTick = -1;
    long _desiredDeficitMachines = -1;
    long _desiredDeficitCarryRev = -1;
    long _desiredDeficitEpoch = -1;
    long _buyCacheEpoch;
    long _carryRevision;

    /// <summary>Drops cached Desired-item deficits (and local-buy shop match caches keyed by them) after a state change.</summary>
    void InvalidateDesiredDeficitCache()
    {
        _buyCacheEpoch++;
        _desiredDeficitCache.Clear();
        _desiredDeficitTick = -1;
        _desiredDeficitMachines = -1;
        _desiredDeficitCarryRev = -1;
    }

    /// <summary>Drops all cached Desired-item deficits and local-buy shop planning data.</summary>
    void InvalidateBuyCaches()
    {
        InvalidateDesiredDeficitCache();
        InvalidateLocalBuyShopCache();
    }

    /// <summary>
    /// Cached sorted list of buyable item records from the merged game database for the UI's "+ Add desired item" picker.
    /// </summary>
    List<BuyableItemOption>? _cachedBuyableItems;

    /// <summary>
    /// Computes how many whole cats from <paramref name="amount"/> go into the town's Buying budget given whole-number percentage
    /// <paramref name="sharePercent"/> (0..100), current <paramref name="currentBudget"/>, and <paramref name="cap"/>. Rounds to the nearest
    /// whole cat and never exceeds either <paramref name="amount"/> or remaining cap headroom.
    /// </summary>
    internal static long ComputeBudgetShare(long amount, int sharePercent, long currentBudget, long cap)
    {
        if (amount <= 0 || sharePercent <= 0 || cap <= currentBudget) return 0;
        int pct = Math.Clamp(sharePercent, 0, 100);
        long raw = (long)Math.Round(amount * (pct / 100.0), MidpointRounding.AwayFromZero);
        long room = Math.Max(0, cap - currentBudget);
        return Math.Clamp(raw, 0, Math.Min(amount, room));
    }

    /// <summary>
    /// Credits Fiefdom income <paramref name="amount"/> earned by <paramref name="town"/>: routes the town's configured Budget share (up to
    /// <see cref="TownState.BuyingBudgetCap"/>) into <see cref="TownState.BuyingBudget"/> and adds the remainder to the owning faction's wallet.
    /// Returns the number of cats set aside into the Buying budget.
    /// </summary>
    internal long CreditTownIncome(World world, PlayerTown town, TownState state, long amount)
    {
        if (amount <= 0) return 0;
        long share = ComputeBudgetShare(amount, state.BudgetSharePercent, state.BuyingBudget, state.BuyingBudgetCap);
        if (share > 0)
        {
            state.BuyingBudget += share;
            _dirty = true;
        }
        long toPlayer = amount - share;
        if (toPlayer > 0) AddTownMoney(world, town, toPlayer);
        return share;
    }

    /// <summary>
    /// Credits Fiefdom income <paramref name="amount"/> earned by <paramref name="townKey"/>, routing the town's Budget share into
    /// <see cref="TownState.BuyingBudget"/> and the remainder to the owning faction's wallet.
    /// </summary>
    internal long CreditTownIncome(World world, string townKey, long amount)
    {
        if (amount <= 0) return 0;
        var state = TownOf(townKey);
        long share = ComputeBudgetShare(amount, state.BudgetSharePercent, state.BuyingBudget, state.BuyingBudgetCap);
        if (share > 0)
        {
            state.BuyingBudget += share;
            _dirty = true;
        }
        long toPlayer = amount - share;
        if (toPlayer > 0) AddTownMoney(world, townKey, toPlayer);
        return share;
    }

    /// <summary>
    /// Applies the town's optional Budget share to a normal player-stocked shop counter sale whose gross proceeds already landed in the player's
    /// wallet (only active when <see cref="TownState.BudgetShareIncludesShopCounters"/> is enabled).
    /// </summary>
    internal long ApplyShopCounterBudgetShare(World world, string townKey, long salePrice)
    {
        if (salePrice <= 0) return 0;
        var state = TownOf(townKey);
        if (!state.BudgetShareIncludesShopCounters || state.BudgetSharePercent <= 0) return 0;
        long share = ComputeBudgetShare(salePrice, state.BudgetSharePercent, state.BuyingBudget, state.BuyingBudgetCap);
        if (share <= 0) return 0;
        if (!TrySpendTownMoney(world, townKey, share)) return 0;
        state.BuyingBudget += share;
        _dirty = true;
        return share;
    }

    bool ApplyBudgetCommand(World world, SimCommand command)
    {
        switch (command)
        {
            case TransferTownBudget transfer:
                ApplyTransferTownBudget(world, transfer);
                return true;
            case SetTownBudgetPolicy policy:
                ApplySetTownBudgetPolicy(world, policy);
                return true;
            case SetDesiredGood desired:
                ApplySetDesiredGood(world, desired);
                return true;
            case SetProductionCap cap:
                ApplySetProductionCap(world, cap);
                return true;
            default:
                return false;
        }
    }

    void ApplyTransferTownBudget(World world, TransferTownBudget cmd)
    {
        if (cmd.Delta == 0) return;
        if (FindTownByNumber(world, cmd.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return;
        var state = TownOf(key);
        if (cmd.Delta > 0)
        {
            long have = TownMoney(world, key);
            long move = Math.Min(cmd.Delta, Math.Max(0, have));
            if (move <= 0 || !TrySpendTownMoney(world, key, move)) return;
            state.BuyingBudget += move;
            state.Tell(world.GameHours, $"{ActorPrefix(world, cmd)}deposited {FiefdomView.FormatNum(move)} cats into the buying budget");
            Log($"{town.Name}: deposited {move}c into buying budget (now {state.BuyingBudget}c)");
        }
        else
        {
            long want = cmd.Delta == long.MinValue ? state.BuyingBudget : -cmd.Delta;
            long move = Math.Min(want, Math.Max(0, state.BuyingBudget));
            if (move <= 0) return;
            state.BuyingBudget -= move;
            AddTownMoney(world, town, move);
            state.Tell(world.GameHours, $"{ActorPrefix(world, cmd)}withdrew {FiefdomView.FormatNum(move)} cats from the buying budget");
            Log($"{town.Name}: withdrew {move}c from buying budget (now {state.BuyingBudget}c)");
        }
        _dirty = true;
    }

    void ApplySetTownBudgetPolicy(World world, SetTownBudgetPolicy cmd)
    {
        if (FindTownByNumber(world, cmd.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return;
        var state = TownOf(key);
        long cap = Math.Clamp(cmd.Cap, 0, MaxBuyingBudgetCap);
        int pct = Math.Clamp(cmd.SharePercent, 0, 100);
        bool inc = cmd.IncludeShopCounters;
        if (state.BuyingBudgetCap == cap && state.BudgetSharePercent == pct && state.BudgetShareIncludesShopCounters == inc)
            return;
        state.BuyingBudgetCap = cap;
        state.BudgetSharePercent = pct;
        state.BudgetShareIncludesShopCounters = inc;
        state.Tell(world.GameHours, pct > 0
            ? $"{ActorPrefix(world, cmd)}buying budget set to {pct}% of town income up to {FiefdomView.FormatNum(cap)} cats{(inc ? " (including shop counters)" : "")}"
            : $"{ActorPrefix(world, cmd)}automatic budget share turned off (cap {FiefdomView.FormatNum(cap)} cats)");
        Log($"{town.Name}: budget policy cap={cap}, share={pct}%, includeCounters={inc}");
        _dirty = true;
    }

    void ApplySetDesiredGood(World world, SetDesiredGood cmd)
    {
        if (string.IsNullOrEmpty(cmd.ItemRecord)) return;
        if (FindTownByNumber(world, cmd.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return;
        var state = TownOf(key);
        int clamped = Math.Clamp(cmd.Target, 0, 99999);
        int prev = state.DesiredGoods.GetValueOrDefault(cmd.ItemRecord);
        if (prev == clamped) return;
        if (clamped <= 0) state.DesiredGoods.Remove(cmd.ItemRecord);
        else state.DesiredGoods[cmd.ItemRecord] = clamped;
        string name = DisplayItemName(cmd.ItemRecord);
        state.Tell(world.GameHours, clamped <= 0
            ? $"{ActorPrefix(world, cmd)}removed {name} from desired goods"
            : $"{ActorPrefix(world, cmd)}marked {name} as desired (target {clamped})");
        Log($"{town.Name}: desired good {cmd.ItemRecord} ({name}) = {clamped}");
        InvalidateBuyCaches();
        _dirty = true;
    }

    void ApplySetProductionCap(World world, SetProductionCap cmd)
    {
        if (string.IsNullOrEmpty(cmd.ItemRecord) || cmd.ItemRecord == DesiredAnyFoodKey) return;
        if (FindTownByNumber(world, cmd.Town) is not { } town || !IsFiefdom(world, town) || KeyOf(town) is not { } key) return;
        var state = TownOf(key);
        int clamped = Math.Clamp(cmd.Cap, 0, 99999);
        int prev = state.ProductionCaps.GetValueOrDefault(cmd.ItemRecord);
        if (prev == clamped) return;
        if (clamped <= 0) state.ProductionCaps.Remove(cmd.ItemRecord);
        else state.ProductionCaps[cmd.ItemRecord] = clamped;
        string name = DisplayItemName(cmd.ItemRecord);
        state.Tell(world.GameHours, clamped <= 0
            ? $"{ActorPrefix(world, cmd)}removed the production cap on {name}"
            : $"{ActorPrefix(world, cmd)}capped {name} production at {clamped} in town stock");
        Log($"{town.Name}: production cap {cmd.ItemRecord} ({name}) = {clamped}");
        _holdsDirty = true;
        RefreshProductionHolds(world, force: true);
        _dirty = true;
    }

    /// <summary>
    /// Builds (once per system) a sorted catalog of buyable item records from the merged game database so players can mark any item as Desired
    /// even when the town currently holds zero in stock.
    /// </summary>
    internal IReadOnlyList<BuyableItemOption> BuyableItemOptions()
    {
        if (_cachedBuyableItems is not null) return _cachedBuyableItems;
        var list = new List<BuyableItemOption>();
        if (_data?.Db is null) return list;
        FcsRecordType[] types =
        [
            FcsRecordType.Item,
            FcsRecordType.Weapon,
            FcsRecordType.Armour,
            FcsRecordType.Crossbow,
            FcsRecordType.Container,
            FcsRecordType.LimbReplacement,
            FcsRecordType.MapItem,
            FcsRecordType.NestItem,
        ];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in types)
        {
            foreach (var rec in _data.Db.OfType(t))
            {
                if (string.IsNullOrWhiteSpace(rec.Name) || !seen.Add(rec.StringId)) continue;
                int val = rec.GetInt("value");
                if (val <= 0) continue;
                if (rec.GetInt("item function") == SeveredLimbFunction) continue;
                string bn = rec.BaseName is { Length: > 0 } ? rec.BaseName : rec.Name;
                if (bn.Contains("Severed ", StringComparison.OrdinalIgnoreCase)
                    || bn.Contains("Shackle", StringComparison.OrdinalIgnoreCase)
                    || bn.Contains("Foul ", StringComparison.OrdinalIgnoreCase))
                    continue;
                var kind = KindOfRecord(rec);
                list.Add(new BuyableItemOption(rec.StringId, rec.Name, GoodsCategoryLabel(kind)));
            }
        }
        list.Sort(static (a, b) =>
        {
            int cat = BuyableCategorySortOrder(a.Category).CompareTo(BuyableCategorySortOrder(b.Category));
            if (cat != 0) return cat;
            int c = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
            return c != 0 ? c : StringComparer.Ordinal.Compare(a.Record, b.Record);
        });
        _cachedBuyableItems = list;
        return list;
    }

    static string GoodsCategoryLabel(Goods kind) => kind switch
    {
        Goods.Food => "Food",
        Goods.Medicine => "Medicine",
        Goods.Drugs => "Drinks & Drugs",
        Goods.Weapons => "Weapons",
        Goods.Armour => "Armor",
        Goods.Bags => "Bags",
        Goods.Robotics => "Robotics",
        _ => "Materials & Goods",
    };

    /// <summary>
    /// Counts how many units of each Desired item record (and <see cref="DesiredAnyFoodKey"/> for collective food) <paramref name="town"/>
    /// still needs (subtracting current Town Stock, Drop Storage, and incoming purchased cargo already in transit on this town's caravans and
    /// porters). The returned dictionary is a shared per-tick cache: callers must not mutate it (copy it before changing entries).
    /// </summary>
    internal IReadOnlyDictionary<string, int> ComputeDesiredDeficits(World world, PlayerTown town, TownState state)
    {
        long machineVersion = world.Machines.Version;
        if (_desiredDeficitEpoch != _buyCacheEpoch || _desiredDeficitTick != world.Tick
            || _desiredDeficitMachines != machineVersion || _desiredDeficitCarryRev != _carryRevision)
        {
            _desiredDeficitCache.Clear();
            _desiredDeficitTick = world.Tick;
            _desiredDeficitMachines = machineVersion;
            _desiredDeficitCarryRev = _carryRevision;
            _desiredDeficitEpoch = _buyCacheEpoch;
        }
        if (_desiredDeficitCache.TryGetValue(state.Key, out var cached)) return cached;
        var computed = ComputeDesiredDeficitsCore(world, town, state);
        _desiredDeficitCache[state.Key] = computed;
        return computed;
    }

    Dictionary<string, int> ComputeDesiredDeficitsCore(World world, PlayerTown town, TownState state)
    {
        var deficits = new Dictionary<string, int>(StringComparer.Ordinal);
        if (state.DesiredGoods.Count == 0) return deficits;

        bool trackAnyFood = state.DesiredGoods.TryGetValue(DesiredAnyFoodKey, out int anyFoodTarget) && anyFoodTarget > 0;
        int anyFoodHave = 0;

        var have = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (m, site) in GetWorldIndex(world).ForTown(town.Number).CompleteMachines)
        {
            if (!m.Data.IsStorage || m.Closed || m.Storage is not { } stock) continue;
            if ((!IsTownStock(world, site) && !IsDropBox(site.Id)) || IsArmory(site) || IsDisposalBox(site.Id)) continue;
            foreach (var it in stock.Items)
            {
                if (it.Quantity <= 0) continue;
                if (trackAnyFood && MatchesCollectiveFood(it)) anyFoodHave += it.Quantity;
                if (state.DesiredGoods.ContainsKey(it.Record))
                    have[it.Record] = have.GetValueOrDefault(it.Record) + it.Quantity;
            }
        }
        foreach (var (traderId, trip) in _traderTrips)
        {
            if (trip.Town != state.Key || !trip.CarryingReturnCargo) continue;
            foreach (string rec in trip.Manifest)
            {
                if (trackAnyFood && IsRegularFoodRecord(rec)) anyFoodHave++;
                if (state.DesiredGoods.ContainsKey(rec))
                    have[rec] = have.GetValueOrDefault(rec) + 1;
            }
            if (CaravanLedBy(traderId) is { } cv)
            {
                foreach (ulong aid in cv.Animals)
                {
                    if (!_animals.TryGetValue(aid, out var animal) || animal.Role != AnimalRole.Pack) continue;
                    if (!_packManifests.TryGetValue(aid, out var pm)) continue;
                    foreach (string rec in pm)
                    {
                        if (trackAnyFood && IsRegularFoodRecord(rec)) anyFoodHave++;
                        if (state.DesiredGoods.ContainsKey(rec))
                            have[rec] = have.GetValueOrDefault(rec) + 1;
                    }
                }
            }
        }
        foreach (var (rid, goods) in _carrying)
        {
            if (!_residents.TryGetValue(rid, out var r) || r.Town != state.Key) continue;
            foreach (var (rec, qty) in goods)
            {
                if (qty <= 0) continue;
                if (trackAnyFood && IsRegularFoodRecord(rec)) anyFoodHave += qty;
                if (state.DesiredGoods.ContainsKey(rec))
                    have[rec] = have.GetValueOrDefault(rec) + qty;
            }
        }

        foreach (var (rec, target) in state.DesiredGoods)
        {
            if (target <= 0) continue;
            int need = rec == DesiredAnyFoodKey
                ? target - anyFoodHave
                : target - have.GetValueOrDefault(rec);
            if (need > 0) deficits[rec] = need;
        }
        return deficits;
    }

    internal bool HasPendingBuyOrders(World world, PlayerTown town, TownState state) =>
        state.BuyingBudget > 0 && state.DesiredGoods.Count > 0 && ComputeDesiredDeficits(world, town, state).Count > 0;

    /// <summary>
    /// Checks whether <paramref name="shopSquad"/> currently stocks at least one item matching <paramref name="deficits"/> (including
    /// <see cref="DesiredAnyFoodKey"/>) that fits within <paramref name="budget"/> and <paramref name="buyerInv"/>.
    /// </summary>
    readonly List<Inventory> _npcShopGridsScratch = [];

    bool ShopHasAffordableDesiredItem(World world, Squad shopSquad, IReadOnlyDictionary<string, int> deficits, long budget, int buyerFaction,
        Inventory? buyerInv = null, int townNumberForUnloadCheck = 0)
    {
        if (budget <= 0 || deficits.Count == 0 || shopSquad.Shop is not { } shop) return false;
        var grids = _npcShopGridsScratch;
        grids.Clear();
        CollectNpcShopInventories(world, shop, grids);
        return ShopHasAffordableDesiredItem(world, shop, grids, deficits, budget, buyerFaction, buyerInv, townNumberForUnloadCheck);
    }

    bool ShopHasAffordableDesiredItem(World world, Shop shop, IReadOnlyList<Inventory> grids, IReadOnlyDictionary<string, int> deficits, long budget,
        int buyerFaction, Inventory? buyerInv = null, int townNumberForUnloadCheck = 0)
    {
        if (budget <= 0 || deficits.Count == 0 || grids.Count == 0) return false;
        bool wantAnyFood = deficits.TryGetValue(DesiredAnyFoodKey, out int anyFoodNeed) && anyFoodNeed > 0;
        var market = TraderMarket(world);
        for (int gi = 0; gi < grids.Count; gi++)
        {
            var items = grids[gi].Items;
            for (int ii = 0; ii < items.Count; ii++)
            {
                var it = items[ii];
                if (it.Quantity <= 0 || it.LockedOn || it.Contents is not null) continue;
                bool wanted = (deficits.TryGetValue(it.Record, out int need) && need > 0)
                    || (wantAnyFood && MatchesCollectiveFood(it));
                if (!wanted) continue;
                long unitPrice = ShopBuyUnitPrice(market, shop.Terms, it, buyerFaction);
                if (unitPrice <= 0 || unitPrice > budget) continue;
                var sample = it.Quantity == 1 ? it : it.WithQuantity(1);
                if (buyerInv is not null && !HasRoomForItem(buyerInv, sample)) continue;
                if (townNumberForUnloadCheck != 0 && FindPurchaseUnloadBox(world, townNumberForUnloadCheck, sample) is null) continue;
                return true;
            }
        }
        return false;
    }

    long ShopBuyUnitPrice(Market market, Trader terms, ItemInstance item, int buyerFaction)
    {
        long p = market.UnitPrice(item, sell: false, terms, buyerFaction);
        if (p <= 0) p = PriceOf(item);
        return Math.Max(1, p);
    }

    /// <summary>
    /// Executes desired-good purchases from <paramref name="shopSquad"/> using ONLY <see cref="TownState.BuyingBudget"/>, moving bought items into
    /// <paramref name="buyerInv"/> (and optional <paramref name="packBags"/> for caravan pack animals). Buys specific item orders first, then
    /// fulfills any remaining collective food order (<see cref="DesiredAnyFoodKey"/>) preferring highest nutrition per cat.
    /// </summary>
    (int UnitsBought, long CatsSpent) ExecuteShopPurchases(
        World world,
        PlayerTown town,
        TownState state,
        Squad shopSquad,
        string shopName,
        string destTownName,
        int caravanNumber,
        string buyerName,
        ulong buyerId,
        Inventory buyerInv,
        List<(ulong AnimalId, Inventory Bag)>? packBags,
        Dictionary<string, int> deficits,
        bool trackInCarrying,
        List<string>? boughtManifest,
        int townNumberForUnloadCheck = 0,
        bool allowSpecific = true,
        bool allowCollective = true)
    {
        if (state.BuyingBudget <= 0 || deficits.Count == 0 || shopSquad.Shop is not { } shop) return (0, 0);
        var grids = new List<Inventory>(4);
        CollectNpcShopInventories(world, shop, grids);
        if (grids.Count == 0) return (0, 0);

        var market = TraderMarket(world);
        int totalUnits = 0;
        long totalCats = 0;
        var summaryByKey = new Dictionary<(string Record, string Name, byte Grade), (int Qty, long Cats)>();

        void BuyItemFromGrid(Inventory grid, ItemInstance item, int maxWant, long unitPrice)
        {
            if (maxWant <= 0 || unitPrice <= 0 || unitPrice > state.BuyingBudget || item.Quantity <= 0 || !grid.Items.Contains(item)) return;
            if (townNumberForUnloadCheck != 0)
            {
                var sample = item.Quantity == 1 ? item : item.WithQuantity(1);
                if (FindPurchaseUnloadBox(world, townNumberForUnloadCheck, sample) is null) return;
            }
            int maxAffordable = (int)Math.Min(maxWant, Math.Min(item.Quantity, state.BuyingBudget / unitPrice));
            if (maxAffordable <= 0) return;

            string rec = item.Record;
            string itemName = item.Name;
            byte grade = GearGradeBucket(item);
            bool isFood = item.IsFood;

            int boughtHere = 0;
            int movedToBuyer = MoveIntoCarrier(grid, item, maxAffordable, buyerInv);
            if (movedToBuyer > 0)
            {
                boughtHere += movedToBuyer;
                if (trackInCarrying) Carry(buyerId, rec, movedToBuyer);
                if (boughtManifest is not null)
                    for (int k = 0; k < movedToBuyer; k++) boughtManifest.Add(rec);
            }

            // Overflow into nearby caravan pack animal backpacks when the trader's own inventory is full.
            if (boughtHere < maxAffordable && packBags is { Count: > 0 } && item.Quantity > 0 && grid.Items.Contains(item))
            {
                for (int pi = 0; pi < packBags.Count && boughtHere < maxAffordable && item.Quantity > 0 && grid.Items.Contains(item); pi++)
                {
                    var (animalId, bag) = packBags[pi];
                    int rem = maxAffordable - boughtHere;
                    int movedToAnimal = ItemMoves.Move(grid, item, rem, bag, "backpack_content");
                    if (movedToAnimal > 0)
                    {
                        boughtHere += movedToAnimal;
                        if (!_packManifests.TryGetValue(animalId, out var pm)) _packManifests[animalId] = pm = [];
                        for (int k = 0; k < movedToAnimal; k++) pm.Add(rec);
                    }
                }
            }

            if (boughtHere <= 0) return;
            long cost = unitPrice * boughtHere;
            state.BuyingBudget = Math.Max(0, state.BuyingBudget - cost);
            shopSquad.Money += cost;
            totalUnits += boughtHere;
            totalCats += cost;
            if (deficits.TryGetValue(rec, out int prevRecNeed))
                deficits[rec] = Math.Max(0, prevRecNeed - boughtHere);
            if (isFood && deficits.TryGetValue(DesiredAnyFoodKey, out int prevFoodNeed))
                deficits[DesiredAnyFoodKey] = Math.Max(0, prevFoodNeed - boughtHere);
            var skey = (rec, itemName, grade);
            var prev = summaryByKey.GetValueOrDefault(skey);
            summaryByKey[skey] = (prev.Qty + boughtHere, prev.Cats + cost);
        }

        // Pass 1: fulfill specific item buy orders first.
        if (allowSpecific)
        {
            for (int gi = 0; gi < grids.Count && state.BuyingBudget > 0; gi++)
            {
                var grid = grids[gi];
                for (int ii = grid.Items.Count - 1; ii >= 0 && state.BuyingBudget > 0; ii--)
                {
                    var item = grid.Items[ii];
                    if (item.Quantity <= 0 || item.LockedOn || item.Contents is not null) continue;
                    if (!deficits.TryGetValue(item.Record, out int need) || need <= 0) continue;
                    long unitPrice = ShopBuyUnitPrice(market, shop.Terms, item, town.Owner);
                    BuyItemFromGrid(grid, item, need, unitPrice);
                }
            }
        }

        // Pass 2: fulfill collective food buy order (DesiredAnyFoodKey), preferring best remaining nutrition per cat deterministically.
        if (allowCollective && state.BuyingBudget > 0 && deficits.TryGetValue(DesiredAnyFoodKey, out int foodDeficit) && foodDeficit > 0)
        {
            var foodCandidates = new List<(Inventory Grid, ItemInstance Item, long UnitPrice, float NutPerCat, int GridIdx, int ItemIdx)>();
            for (int gi = 0; gi < grids.Count; gi++)
            {
                var grid = grids[gi];
                for (int ii = 0; ii < grid.Items.Count; ii++)
                {
                    var item = grid.Items[ii];
                    if (!MatchesCollectiveFood(item)) continue;
                    long unitPrice = ShopBuyUnitPrice(market, shop.Terms, item, town.Owner);
                    if (unitPrice <= 0 || unitPrice > state.BuyingBudget) continue;
                    float nut = item.Charges > 0f ? item.Charges : (item.MaxCharges > 0f ? item.MaxCharges : 1f);
                    foodCandidates.Add((grid, item, unitPrice, nut / unitPrice, gi, ii));
                }
            }
            foodCandidates.Sort(static (a, b) =>
            {
                int cmp = b.NutPerCat.CompareTo(a.NutPerCat);
                if (cmp != 0) return cmp;
                cmp = a.UnitPrice.CompareTo(b.UnitPrice);
                if (cmp != 0) return cmp;
                cmp = StringComparer.Ordinal.Compare(a.Item.Record, b.Item.Record);
                if (cmp != 0) return cmp;
                cmp = a.GridIdx.CompareTo(b.GridIdx);
                return cmp != 0 ? cmp : a.ItemIdx.CompareTo(b.ItemIdx);
            });
            for (int ci = 0; ci < foodCandidates.Count && state.BuyingBudget > 0; ci++)
            {
                if (!deficits.TryGetValue(DesiredAnyFoodKey, out int curNeed) || curNeed <= 0) break;
                var cand = foodCandidates[ci];
                BuyItemFromGrid(cand.Grid, cand.Item, curNeed, cand.UnitPrice);
            }
        }

        if (totalUnits > 0)
        {
            world.Machines.Touch();
            InvalidateBuyCaches();
            int day = TownState.DayOf(world.GameHours);
            float hour = (float)(world.GameHours - Math.Floor(world.GameHours / 24.0) * 24.0);
            string sName = string.IsNullOrWhiteSpace(shopName) ? "Shop" : shopName;
            var orderedSummary = summaryByKey.OrderBy(static kv => kv.Key.Record, StringComparer.Ordinal)
                .ThenBy(static kv => kv.Key.Name, StringComparer.Ordinal)
                .ThenBy(static kv => kv.Key.Grade);
            foreach (var ((rec, name, grade), (qty, cats)) in orderedSummary)
            {
                state.RecordTraderSale(new TownState.TraderSaleEntry(
                    rec, name, qty, grade, cats, buyerName, caravanNumber, sName, destTownName, day, hour, IsPurchase: true));
            }
            _dirty = true;
        }

        return (totalUnits, totalCats);
    }

    #endregion
}
