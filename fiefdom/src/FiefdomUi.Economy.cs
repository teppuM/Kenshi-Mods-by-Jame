using System.Globalization;
using Meitou.Data.Ui;
using Meitou.Game.Ui;

namespace Fiefdom;

sealed partial class FiefdomUi
{
    #region Tab 5: Economy & Stock

    static void BuildEconomyTab(UiNode parent, float w, float h, Keys keys, TownCounts? counts, TownView town)
    {
        counts ??= new TownCounts(0, 0, 0, 0, 0);
        const float colGap = 10f;
        float leftW = MathF.Floor((w - colGap) * 0.46f);
        float rightW = w - colGap - leftW;
        float rightX = leftW + colGap;

        bool canManage = FiefdomSystem.LocalViewer.CanManage(town);

        // Left column (scrollable): Buying Budget & Income Share + Daily Budget + Wages & Inn Pricing
        float lCardW = leftW - 14f;
        float lKvW = lCardW - 12f;

        // Card 1: Buying Budget & Income Share
        var bbNotes = WrapText("Caravan traders and local porters spend only from this budget to buy Desired items and unload them into Drop storage.", CharsFor(lKvW - 8f, 0.82f)).ToList();
        float buyCardH = 28f + 4 * 28f + Math.Max(1, bbNotes.Count) * 16f + 8f;
        string buyHeaderRight = town.BuyingBudgetCap > 0
            ? FiefdomText.T($"{HexGold}{FiefdomView.FormatNum(town.BuyingBudget)} / {FiefdomView.FormatNum(town.BuyingBudgetCap)}c")
            : FiefdomText.T($"{HexGold}{FiefdomView.FormatNum(town.BuyingBudget)} cats");
        var buyCard = MakeCard(keys, "ec-buy-budget", "BUYING BUDGET & INCOME SHARE", buyHeaderRight, 0f, 0f, lCardW, buyCardH);
        float bby = 28f;

        // Row 1: Manual transfer amount + Deposit + Withdraw
        var xferRow = new UiNode(keys.Node("ec-bb-xfer")) { Placement = P(lKvW, 26f, 6f, bby), Style = keys.RowEven };
        xferRow.Children.Add(new UiNode(keys.Node("ec-bb-xfer-lbl"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-228f, 1f), 22f, 6f, 2f), Style = keys.Text, Text = "Transfer cats",
            Tooltip = "Move cats manually between your faction wallet and this town's buying budget.",
        });
        xferRow.Children.Add(new UiNode(keys.Node("ec-bb-xfer-box"), UiNodeKind.TextBox)
        {
            Placement = P(72f, 22f, Right: 148f, Top: 2f), Style = keys.Input,
            Text = NumDraft("budget-xfer", "1000"), MaxLength = 8, Enabled = canManage,
            Tooltip = "Amount of cats to deposit or withdraw.",
            Action = keys.TextAction, Argument = "num:budget-xfer",
        });
        xferRow.Children.Add(new UiNode(keys.Node("ec-bb-dep"), UiNodeKind.Button)
        {
            Placement = P(66f, 22f, Right: 78f, Top: 2f), Style = keys.SmallChosen,
            Text = "Deposit", Enabled = canManage, Action = keys.Do, Argument = "budget-deposit",
        });
        xferRow.Children.Add(new UiNode(keys.Node("ec-bb-wdr"), UiNodeKind.Button)
        {
            Placement = P(72f, 22f, Right: 2f, Top: 2f), Style = keys.Small,
            Text = "Withdraw", Enabled = canManage && town.BuyingBudget > 0, Action = keys.Do, Argument = "budget-withdraw",
        });
        buyCard.Children.Add(xferRow);
        bby += 28f;

        // Row 2: Automatic Budget Cap (free-write numeric)
        var capRow = new UiNode(keys.Node("ec-bb-cap")) { Placement = P(lKvW, 26f, 6f, bby), Style = keys.RowOdd };
        capRow.Children.Add(new UiNode(keys.Node("ec-bb-cap-lbl"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-126f, 1f), 22f, 6f, 2f), Style = keys.Text, Text = "Auto budget cap (cats)",
            Tooltip = "Automatic income share stops filling the buying budget once it reaches this cap.",
        });
        capRow.Children.Add(new UiNode(keys.Node("ec-bb-cap-box"), UiNodeKind.TextBox)
        {
            Placement = P(114f, 22f, Right: 4f, Top: 2f), Style = keys.Input,
            Text = NumDraft("budget-cap", town.BuyingBudgetCap.ToString(CultureInfo.InvariantCulture)),
            Tooltip = "Type maximum cats for automatic budget saving (0 to 10,000,000).",
            Enabled = canManage, Action = keys.TextAction, Argument = "num:budget-cap", MaxLength = 8,
        });
        buyCard.Children.Add(capRow);
        bby += 28f;

        // Row 3: Budget share % (free-write whole number 0..100)
        var shareRow = new UiNode(keys.Node("ec-bb-share")) { Placement = P(lKvW, 26f, 6f, bby), Style = keys.RowEven };
        shareRow.Children.Add(new UiNode(keys.Node("ec-bb-share-lbl"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-126f, 1f), 22f, 6f, 2f), Style = keys.Text, Text = "Budget share (%)",
            Tooltip = "Whole percentage (0 to 100) of Fiefdom income (caravans, merchant cuts, inn rent) set aside into the buying budget until the cap is reached.",
        });
        shareRow.Children.Add(new UiNode(keys.Node("ec-bb-share-box"), UiNodeKind.TextBox)
        {
            Placement = P(64f, 22f, Right: 4f, Top: 2f), Style = keys.Input,
            Text = NumDraft("budget-share", town.BudgetSharePercent.ToString(CultureInfo.InvariantCulture)),
            Tooltip = "Type whole percentage 0 to 100 (rounded to whole cats).",
            Enabled = canManage, Action = keys.TextAction, Argument = "num:budget-share", MaxLength = 3,
        });
        buyCard.Children.Add(shareRow);
        bby += 28f;

        // Row 4: Include normal player-stocked shop counters toggle
        var cntRow = new UiNode(keys.Node("ec-bb-cnt")) { Placement = P(lKvW, 26f, 6f, bby), Style = keys.RowOdd };
        cntRow.Children.Add(new UiNode(keys.Node("ec-bb-cnt-lbl"), UiNodeKind.Label)
        {
            Placement = P(new UiLength(-80f, 1f), 22f, 6f, 2f), Style = keys.Text,
            Text = FitText("Include player shop counters", lKvW - 86f, 0.88f),
            Tooltip = "When On, normal player-stocked shop counter sales also set aside the same Budget share into this budget.",
        });
        cntRow.Children.Add(new UiNode(keys.Node("ec-bb-cnt-btn"), UiNodeKind.Button)
        {
            Placement = P(66f, 22f, Right: 4f, Top: 2f),
            Style = town.BudgetShareIncludesShopCounters ? keys.SmallChosen : keys.Small,
            Text = town.BudgetShareIncludesShopCounters ? "On" : "Off",
            Enabled = canManage, Action = keys.Do, Argument = "budget-shop-counters",
        });
        buyCard.Children.Add(cntRow);
        bby += 28f;

        for (int bi = 0; bi < bbNotes.Count; bi++)
        {
            buyCard.Children.Add(new UiNode(keys.Node($"ec-bb-note-{bi}"), UiNodeKind.Label)
            {
                Placement = P(lKvW - 4f, 16f, 8f, bby + bi * 16f), Style = keys.Note,
                Text = Esc(bbNotes[bi]),
            });
        }

        // Card 2: Daily Budget Estimate
        var b = town.Budget;
        bool hasLastDay = town.LastPaid > 0 || town.LastUnpaid > 0;
        float budgetCardH = 28f + (hasLastDay ? 10 : 9) * 25f + 12f + 6f;
        string netSign = b.NetPerDay >= 0 ? "+" : "";
        string netStr = FiefdomText.T($"{(b.NetPerDay >= 0 ? HexGood : HexBad)}{netSign}{FiefdomView.FormatNum(b.NetPerDay)} cats/day");
        var budget = MakeCard(keys, "ec-budget", "DAILY BUDGET (ESTIMATE)", netStr, 0f, 0f, lCardW, budgetCardH);
        float by = 28f;
        by = AddKvRow(budget, keys, "ec-b-w", by, 0, "Worker wages", FiefdomText.T($"{HexBad}-{FiefdomView.FormatNum(b.WorkerWagesPerDay)} cats"), lKvW);
        by = AddKvRow(budget, keys, "ec-b-g", by, 1, "Guard wages", FiefdomText.T($"{HexBad}-{FiefdomView.FormatNum(b.GuardWagesPerDay)} cats"), lKvW);
        by = AddKvRow(budget, keys, "ec-b-r", by, 2, "Town role wages", FiefdomText.T($"{HexBad}-{FiefdomView.FormatNum(b.RoleWagesPerDay)} cats"), lKvW);
        by = AddKvRow(budget, keys, "ec-b-wt", by, 3, FiefdomText.T($"{HexBright}Total projected wages"), FiefdomText.T($"{HexBad}-{FiefdomView.FormatNum(b.TotalWagesPerDay)} cats/day"), lKvW);
        by += 6f;
        by = AddKvRow(budget, keys, "ec-b-mc", by, 4, "Merchant cuts (yesterday)", FiefdomText.T($"{HexGood}+{FiefdomView.FormatNum(b.YesterdayMerchantCut)} cats"), lKvW);
        by = AddKvRow(budget, keys, "ec-b-ds", by, 5, "Direct sales & inn (yesterday)", FiefdomText.T($"{HexGood}+{FiefdomView.FormatNum(b.YesterdayDirectSales)} cats"), lKvW);
        by = AddKvRow(budget, keys, "ec-b-tr", by, 6, "Caravan profit (yesterday)", FiefdomText.T($"{HexGood}+{FiefdomView.FormatNum(b.YesterdayTraderProfit)} cats"), lKvW);
        by = AddKvRow(budget, keys, "ec-b-tt", by, 7, FiefdomText.T($"{HexBright}Yesterday's total takings"), FiefdomText.T($"{HexGood}+{FiefdomView.FormatNum(b.YesterdayTakings)} cats"), lKvW);
        by += 6f;
        by = AddKvRow(budget, keys, "ec-b-td", by, 8, "Today's takings so far", FiefdomText.T($"{HexGold}+{FiefdomView.FormatNum(b.TodayTakings)} cats"), lKvW);
        if (hasLastDay)
        {
            string unpaidPart = town.LastUnpaid > 0 ? FiefdomText.T($", {HexBad}{town.LastUnpaid} unpaid") : "";
            AddKvRow(budget, keys, "ec-b-last", by, 9, "Last day change", FiefdomText.T($"{HexInk}{FiefdomView.FormatNum(town.LastPaid)} cats paid{unpaidPart}"), lKvW);
        }

        // Card 3: Wages & Inn Pricing
        float econCardH = town.IsCityProperty ? 28f + 2 * 40f + 8f : 28f + 3 * 40f + 8f;
        var econ = town.Economy;
        bool anyOverride = town.IsCityProperty
            ? econ.WorkerWageOverride.HasValue || econ.InnPriceOverride.HasValue
            : econ.WorkerWageOverride.HasValue || econ.GuardWageOverride.HasValue || econ.InnPriceOverride.HasValue;
        var econCard = MakeCard(keys, "ec-econ",
            "WAGES & INN PRICING",
            anyOverride ? "Custom rates" : "Global defaults",
            0f, 0f, lCardW, econCardH);
        float ey = 28f;
        int econRowIdx = 0;
        ey = AddEconomyRow(econCard, keys, "ec-e-worker", ey, econRowIdx++, lKvW, canManage,
            "Worker wage", FiefdomText.T($"{econ.EffectiveWorkerWage}c/shift"), econ.WorkerWageOverride.HasValue,
            FiefdomText.T(econ.WorkerWageStatus), econ.WorkerWageTone, "worker",
            town.IsCityProperty
                ? "Per-property shift wage for workstations, town roles, and custom jobs inside your owned buildings."
                : "Per-town shift wage for workstations, town roles, and non-guard custom jobs. Higher pay attracts skilled workers and raises pull; stingy pay risks quitting.");
        if (!town.IsCityProperty)
        {
            ey = AddEconomyRow(econCard, keys, "ec-e-guard", ey, econRowIdx++, lKvW, canManage,
                "Guard wage",
                econ.EffectivePatrolWage != econ.EffectiveGuardWage
                    ? FiefdomText.T($"{econ.EffectiveGuardWage}c/day (road: {econ.EffectivePatrolWage}c)")
                    : FiefdomText.T($"{econ.EffectiveGuardWage}c/day"),
                econ.GuardWageOverride.HasValue,
                FiefdomText.T(econ.GuardWageStatus), econ.GuardWageTone, "guard",
                "Per-town daily wage for town guards, gate guards, guard custom jobs, and road patrols. Higher pay attracts tougher recruits and raises pull; low pay causes resignations.");
        }
        AddEconomyRow(econCard, keys, "ec-e-inn", ey, econRowIdx, lKvW, canManage,
            "Inn bed price", econ.EffectiveInnPrice <= 0 ? "Free" : FiefdomText.T($"{econ.EffectiveInnPrice}c/night"), econ.InnPriceOverride.HasValue,
            FiefdomText.T(econ.InnPriceStatus), econ.InnPriceTone, "inn",
            town.IsCityProperty
                ? "Nightly bed price for local guests staying in your public guest inn buildings. Fair ceiling rises as you open stocked shops."
                : "Nightly bed price for visiting guests. Fair ceiling rises as your town opens stocked shops; overpriced rooms turn frugal visitors away and hurt draw.");

        var leftScroll = new UiNode(keys.Node("ec-left-scroll"), UiNodeKind.ScrollView)
        {
            Placement = P(leftW, h, 0f, 0f), Flow = UiFlow.Column, Gap = Px(8f), ScrollBar = true, ScrollStep = Px(28f),
        };
        leftScroll.Children.Add(buyCard);
        leftScroll.Children.Add(budget);
        leftScroll.Children.Add(econCard);
        parent.Children.Add(leftScroll);

        // Right column top: Batch Storage Controls card
        int privateBoxes = Math.Max(0, counts.Boxes - counts.TownStock - town.DropBoxCount);
        float batchInnerW = rightW - 16f;
        var noteLines = WrapText("Townspeople use Town stock boxes only. Drop storage boxes accept player dumps and caravan deliveries for porters to sort out automatically.", CharsFor(batchInnerW - 24f, 0.85f)).ToList();
        float extraNoteH = Math.Max(0, noteLines.Count - 2) * 16f;
        float batchCardH = 122f + extraNoteH;
        string boxSummary = town.DropBoxCount > 0
            ? FiefdomText.T($"{HexGood}{counts.TownStock} stock{HexDim}, {HexGold}{town.DropBoxCount} drop{HexDim}, {privateBoxes} private")
            : FiefdomText.T($"{HexGood}{counts.TownStock} town stock{HexDim}, {HexGold}{privateBoxes} private");
        var batchCard = MakeCard(keys, "ec-batch", "STORAGE & BATCH CONTROLS", boxSummary, rightX, 0f, rightW, batchCardH);
        for (int ni = 0; ni < noteLines.Count; ni++)
        {
            batchCard.Children.Add(new UiNode(keys.Node(ni == 0 ? "ec-batch-note" : $"ec-batch-note-{ni}"), UiNodeKind.Label)
            {
                Placement = P(batchInnerW, 17f, 8f, 28f + ni * 16f), Style = keys.Note,
                Text = Esc(noteLines[ni]),
            });
        }

        float halfBtnW = MathF.Floor((batchInnerW - 6f) * 0.5f);
        batchCard.Children.Add(new UiNode(keys.Node("ec-batch-all-stock"), UiNodeKind.Button)
        {
            Placement = P(halfBtnW, 24f, 8f, 62f + extraNoteH),
            Style = privateBoxes > 0 ? keys.SmallChosen : keys.Small,
            Text = FitText("Mark all town boxes...", halfBtnW - 10f, SmallButtonScale),
            Tooltip = "Mark every private non-armory storage box in this town as Town stock (Drop storage and Disposal boxes stay untouched).",
            Enabled = canManage && privateBoxes > 0,
            Action = keys.Do,
            Argument = "ask-batch-stock",
        });
        batchCard.Children.Add(new UiNode(keys.Node("ec-batch-bld-dd"), UiNodeKind.Button)
        {
            Placement = P(halfBtnW, 24f, 8f + halfBtnW + 6f, 62f + extraNoteH),
            Style = keys.Small,
            Text = FitText(FiefdomText.T($"By building ({town.BuildingBoxes.Count}) v"), halfBtnW - 10f, SmallButtonScale),
            Tooltip = "Choose a building to toggle all boxes inside between Town stock and As marked.",
            Enabled = canManage && town.BuildingBoxes.Count > 0,
            Action = keys.Do,
            Argument = "dd:batch-building",
        });

        string bldHint = town.BuildingBoxes.Count == 0
            ? "No indoor storage boxes found in buildings yet."
            : FiefdomText.Plural("{1} building holds storage boxes (pick By building to toggle one).",
                "{1} buildings hold storage boxes (pick By building to toggle one).", town.BuildingBoxes.Count, town.BuildingBoxes.Count);
        batchCard.Children.Add(new UiNode(keys.Node("ec-batch-hint"), UiNodeKind.Label)
        {
            Placement = P(batchInnerW, 20f, 8f, 92f + extraNoteH), Style = keys.Note,
            Text = FitText(bldHint, batchInnerW, 0.85f),
        });
        parent.Children.Add(batchCard);

        // Right column bottom: Stock, Reserves & Desired Goods card (searchable, direct numeric editing)
        float stockY = batchCardH + 8f;
        float stockH = Math.Max(140f, h - stockY);
        int desiredCount = town.DesiredGoods.Count;
        string stockHdrRight = desiredCount > 0
            ? FiefdomText.T($"{town.StockReserves.Count} tracked · {HexGold}{desiredCount} desired")
            : FiefdomText.T($"{town.StockReserves.Count} tracked");
        var stockCard = MakeCard(keys, "ec-stock", "STOCK, RESERVES & DESIRED GOODS", stockHdrRight, rightX, stockY, rightW, stockH);

        // Search bar + "+ Add desired" + "Category floors" buttons inside Stock card
        const float catBtnW = 104f;
        const float addDesBtnW = 110f;
        float clearW = s_stockSearch.Length > 0 ? 22f : 0f;
        stockCard.Children.Add(new UiNode(keys.Node("ec-stock-search-lbl"), UiNodeKind.Label)
        {
            Placement = P(48f, 22f, 8f, 28f), Style = keys.Note, Text = "Search:",
        });
        stockCard.Children.Add(new UiNode(keys.Node("ec-stock-search"), UiNodeKind.TextBox)
        {
            Placement = P(Math.Max(70f, rightW - 74f - clearW - catBtnW - addDesBtnW - 8f), 22f, 58f, 28f), Style = keys.Input, Text = s_stockSearch,
            Action = keys.TextAction, Argument = "search:stock", MaxLength = 40,
        });
        if (s_stockSearch.Length > 0)
        {
            stockCard.Children.Add(new UiNode(keys.Node("ec-stock-search-clr"), UiNodeKind.Button)
            {
                Placement = P(20f, 22f, Right: catBtnW + addDesBtnW + 16f, Top: 28f), Style = keys.Small, Text = "X",
                Action = keys.Do, Argument = "clear-search:stock",
            });
        }
        stockCard.Children.Add(new UiNode(keys.Node("ec-stock-add-desired"), UiNodeKind.Button)
        {
            Placement = P(addDesBtnW, 22f, Right: catBtnW + 12f, Top: 28f), Style = desiredCount > 0 ? keys.SmallChosen : keys.Small,
            Text = FitText("+ Add desired v", addDesBtnW - 8f, SmallButtonScale),
            Tooltip = "Pick any item from the game to mark as Desired for caravan and local-porter buy orders (even if current stock is 0).",
            Enabled = canManage, Action = keys.Do, Argument = "dd:add-desired",
        });
        int activeCatFloors = town.CategoryReserveFloors.Count;
        stockCard.Children.Add(new UiNode(keys.Node("ec-stock-cat-floors"), UiNodeKind.Button)
        {
            Placement = P(catBtnW, 22f, Right: 8f, Top: 28f), Style = activeCatFloors > 0 ? keys.SmallChosen : keys.Small,
            Text = FitText(activeCatFloors > 0 ? FiefdomText.T($"Floors ({activeCatFloors}) v") : "Cat. floors v", catBtnW - 8f, SmallButtonScale),
            Tooltip = "Edit minimum Town Stock reserve floors by pool or goods category",
            Enabled = canManage, Action = keys.Do, Argument = "dd:reserve-cat",
        });

        // Column header: ITEM | STOCK | SURPLUS | FLOOR (editable) | DESIRED (editable) | CAP (editable)
        var shead = new UiNode(keys.Node("ec-stock-head")) { Placement = P(rightW - 12f, 20f, 6f, 54f), Style = keys.HeaderBar, Pickable = false };
        shead.Children.Add(new UiNode(keys.Node("ec-sh-1"), UiNodeKind.Label) { Placement = P(new UiLength(-312f, 1f), 18f, 6f, 1f), Style = keys.CardTitle, Text = "ITEM / POOL" });
        shead.Children.Add(new UiNode(keys.Node("ec-sh-2"), UiNodeKind.Label) { Placement = P(44f, 18f, Right: 258f, Top: 1f), Style = keys.RightText, Text = FiefdomText.T($"{HexDim}STOCK") });
        shead.Children.Add(new UiNode(keys.Node("ec-sh-4"), UiNodeKind.Label) { Placement = P(48f, 18f, Right: 204f, Top: 1f), Style = keys.RightText, Text = FiefdomText.T($"{HexDim}SURPLUS") });
        shead.Children.Add(new UiNode(keys.Node("ec-sh-5"), UiNodeKind.Label) { Placement = P(58f, 18f, Right: 138f, Top: 1f), Style = keys.CenterText, Text = FiefdomText.T($"{HexDim}FLOOR") });
        shead.Children.Add(new UiNode(keys.Node("ec-sh-6"), UiNodeKind.Label) { Placement = P(58f, 18f, Right: 72f, Top: 1f), Style = keys.CenterText, Text = FiefdomText.T($"{HexGold}DESIRED") });
        shead.Children.Add(new UiNode(keys.Node("ec-sh-7"), UiNodeKind.Label) { Placement = P(60f, 18f, Right: 4f, Top: 1f), Style = keys.CenterText, Text = FiefdomText.T($"{HexGood}CAP") });
        stockCard.Children.Add(shead);

        var stockScroll = new UiNode(keys.Node("ec-stock-scroll"), UiNodeKind.ScrollView)
        {
            Placement = P(rightW - 12f, Math.Max(40f, stockH - 82f), 6f, 76f), Flow = UiFlow.Column, Gap = Px(1f), ScrollBar = true, ScrollStep = Px(24f),
        };
        string sq = s_stockSearch.Trim();
        int shown = 0;
        float itemColW = Math.Max(64f, rightW - 334f);
        for (int i = 0; i < town.StockReserves.Count; i++)
        {
            var sr = town.StockReserves[i];
            if (sq.Length > 0 && !sr.Label.Contains(sq, StringComparison.OrdinalIgnoreCase)
                && !sr.Category.Contains(sq, StringComparison.OrdinalIgnoreCase))
                continue;
            var row = new UiNode(keys.Node($"ec-sr-{i}"))
            {
                Placement = P(UiLength.Fill, 24f), Style = shown % 2 == 0 ? keys.RowEven : keys.RowOdd,
            };
            string lblFull = $"{sr.Label} · {sr.Category}";
            string fitLbl = FitText(lblFull, itemColW, 0.85f);
            int dot = fitLbl.IndexOf(" · ", StringComparison.Ordinal);
            string styledLbl = dot >= 0
                ? $"{HexBright}{Esc(fitLbl[..dot])} {HexDim}{Esc(fitLbl[(dot + 1)..])}"
                : $"{HexBright}{Esc(fitLbl)}";
            bool isCappedNow = sr.ProductionCap > 0 && sr.TotalInStock >= sr.ProductionCap;
            string heldTip = FiefdomText.T($"Auto reserve: {sr.AutoReserve} | Custom floor: {(sr.CustomFloor > 0 ? sr.CustomFloor.ToString() : "Auto")} | Never-sell boxes: {sr.NeverSellHeld} | Desired target: {(sr.DesiredTarget > 0 ? sr.DesiredTarget.ToString() : "Off")} | Production cap: {(sr.ProductionCap > 0 ? sr.ProductionCap.ToString() + (isCappedNow ? " (paused)" : "") : "Unlimited")}");
            row.Children.Add(new UiNode(keys.Node($"ec-sr-l-{i}"), UiNodeKind.Label)
            {
                Placement = P(new UiLength(-312f, 1f), 22f, 6f, 1f), Style = keys.Text,
                Text = styledLbl, Tooltip = lblFull + "\n" + heldTip,
            });
            int targetReserve = Math.Max(Math.Max(sr.AutoReserve, sr.CustomFloor), sr.DesiredTarget);
            string stockHex = sr.TotalInStock == 0 && targetReserve > 0 ? HexBad : isCappedNow ? HexGood : sr.TotalInStock < targetReserve ? HexGold : HexInk;
            row.Children.Add(new UiNode(keys.Node($"ec-sr-t-{i}"), UiNodeKind.Label)
            {
                Placement = P(44f, 22f, Right: 258f, Top: 1f), Style = keys.RightText,
                Text = $"{stockHex}{FiefdomView.FormatNum(sr.TotalInStock)}", Tooltip = heldTip,
            });
            row.Children.Add(new UiNode(keys.Node($"ec-sr-s-{i}"), UiNodeKind.Label)
            {
                Placement = P(48f, 22f, Right: 204f, Top: 1f), Style = keys.RightText,
                Text = $"{(sr.Surplus > 0 ? HexGood : HexDim)}{FiefdomView.FormatNum(sr.Surplus)}",
            });
            string floorKey = $"floor:{(sr.IsCategory ? "c" : "i")}:{sr.Key}";
            row.Children.Add(new UiNode(keys.Node($"ec-sr-f-{i}"), UiNodeKind.TextBox)
            {
                Placement = P(58f, 20f, Right: 138f, Top: 2f), Style = keys.Input,
                Text = NumDraft(floorKey, sr.CustomFloor.ToString(CultureInfo.InvariantCulture)),
                Tooltip = FiefdomText.T($"Type minimum reserve floor for {sr.Label} (0 = automatic)."),
                Enabled = canManage && sr.Key.Length > 0,
                Action = keys.TextAction, Argument = $"num:{floorKey}", MaxLength = 5,
            });
            bool isCollectiveFoodRow = sr.IsCategory && sr.Key == "food";
            if ((!sr.IsCategory && sr.Key.Length > 0) || isCollectiveFoodRow)
            {
                string desiredRec = isCollectiveFoodRow ? FiefdomSystem.DesiredAnyFoodKey : sr.Key;
                string desKey = $"desired:{desiredRec}";
                string desTip = isCollectiveFoodRow
                    ? FiefdomText.T("Type collective Desired food target (0 = off). Caravans and local porters buy any regular edible food (best nutrition per cat first) until total town food reaches this count.")
                    : FiefdomText.T($"Type Desired stock target for {sr.Label} (0 = off). Caravans and local porters buy up to this count using the Buying budget.");
                row.Children.Add(new UiNode(keys.Node($"ec-sr-d-{i}"), UiNodeKind.TextBox)
                {
                    Placement = P(58f, 20f, Right: 72f, Top: 2f), Style = keys.Input,
                    Text = NumDraft(desKey, sr.DesiredTarget.ToString(CultureInfo.InvariantCulture)),
                    Tooltip = desTip,
                    Enabled = canManage,
                    Action = keys.TextAction, Argument = $"num:{desKey}", MaxLength = 5,
                });
            }
            else
            {
                row.Children.Add(new UiNode(keys.Node($"ec-sr-d-{i}"), UiNodeKind.Label)
                {
                    Placement = P(58f, 20f, Right: 72f, Top: 2f), Style = keys.CenterText,
                    Text = $"{HexDim}--",
                });
            }
            if (!sr.IsCategory && sr.Key.Length > 0)
            {
                string capKey = $"cap:{sr.Key}";
                row.Children.Add(new UiNode(keys.Node($"ec-sr-c-{i}"), UiNodeKind.TextBox)
                {
                    Placement = P(60f, 20f, Right: 4f, Top: 2f), Style = keys.Input,
                    Text = NumDraft(capKey, sr.ProductionCap.ToString(CultureInfo.InvariantCulture)),
                    Tooltip = FiefdomText.T($"Type maximum Town Stock production cap for {sr.Label} (0 = unlimited). Once Town Stock reaches this count, machines and porters pause making or emptying {sr.Label} until stock drops below the cap."),
                    Enabled = canManage,
                    Action = keys.TextAction, Argument = $"num:{capKey}", MaxLength = 5,
                });
            }
            else
            {
                row.Children.Add(new UiNode(keys.Node($"ec-sr-c-{i}"), UiNodeKind.Label)
                {
                    Placement = P(60f, 20f, Right: 4f, Top: 2f), Style = keys.CenterText,
                    Text = $"{HexDim}--",
                });
            }
            stockScroll.Children.Add(row);
            shown++;
        }
        if (shown == 0)
        {
            stockScroll.Children.Add(new UiNode(keys.Node("ec-sr-empty"), UiNodeKind.Label)
            {
                Placement = P(UiLength.Fill, 24f), Style = keys.Note,
                Text = town.StockReserves.Count == 0 ? "  No town-stock reserves tracked yet. Use + Add desired to add a buy order." : "  No stock pools match your search.",
            });
        }
        stockCard.Children.Add(stockScroll);
        parent.Children.Add(stockCard);
    }

    #endregion
}
