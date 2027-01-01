# Vae Victis - Modder API

Vae Victis lets any data mod or code mod customize how town takeovers work without needing a dedicated compatibility patch.

Rules resolve strictly from most specific to least specific:
1. Person rules (`people`)
2. Town version rules (`versions`)
3. Town rules (`towns`)
4. Faction rules (`factions`)
5. The built-in data-driven defaults

When two mods provide equally specific rules, the mod later in load order (or registered with a higher priority in C#) wins.

---

## Option 1: Text File (`vae-victis.json`)

Place a file named `vae-victis.json` in your mod's root folder (right beside your `.mod` file). Vae Victis automatically discovers and loads it in `mods.cfg` load order.

```json
{
  "factions": {
    "1083-gamedata.base": {
      "kill": ["Skeleton", "(robot limbs)"],
      "capture": ["Shek", "Hive Prince", "Hive Worker Drone", "Hive Soldier Drone"],
      "keep": ["Greenlander", "Scorchlander"]
    }
  },
  "towns": {
    "my-town-id": {
      "leaveAlone": true
    },
    "my-other-town-id": {
      "maxCorpses": 6,
      "corpseWindowDays": 5,
      "fighterCasualtyPercent": 50,
      "maxRefugeSquads": 10,
      "refugeTown": "my-refuge-town-id",
      "refuge": ["fighters"],
      "keep": ["civilians"]
    }
  },
  "versions": {
    "my-override-town-id": {
      "maxCorpses": 0,
      "enslave": ["*"]
    }
  },
  "people": {
    "my-unique-character-id": {
      "fate": "refuge",
      "town": "my-refuge-town-id"
    },
    "Exact Character Name": {
      "fate": "kill"
    }
  }
}
```

### Supported keys

- `factions`: keyed by the conquering faction's FCS string ID. Supports `keep`, `refuge`, `capture`, `enslave`, `kill` (lists of race string IDs, race display names, `"(robot limbs)"`, `"fighters"`, `"civilians"`, or `"*"`), plus optional `refugeTown`, `fighterCasualtyPercent` (`0..100`), `corpseWindowDays` (`0..365`), and `maxRefugeSquads` (`1..100`).
- `towns`: keyed by a town's level instance ID or base `TOWN` record string ID. Supports `leaveAlone` (bool), `chooseVersion` (target `TOWN` string ID), `maxCorpses` (int), `fighterCasualtyPercent` (`0..100`), `corpseWindowDays` (`0..365`), `maxRefugeSquads` (`1..100`), `refugeTown`, and the same group lists (`keep`, `refuge`, `capture`, `enslave`, `kill`).
- `versions`: keyed by a replacement `TOWN` record string ID. Supports the same fields as `towns`.
- `people`: keyed by a `CHARACTER` record string ID or exact character name. Supports `fate` (`"stay"`, `"refuge"`, `"capture"`, `"enslave"`, `"kill"`, `"wander"`) and optional `town` (destination refuge town ID, instance ID, or name). A person rule can explicitly assign `"kill"` even for a named character.

Any numeric tuning field left omitted falls back to the player's (or server's) Settings slider value.

---

## Option 2: C# API (`VaeVictis.VaeVictisApi`)

Declare an optional or required dependency on `"vae_victis"` in your `meitou.json` and call the static methods on `VaeVictis.VaeVictisApi`:

- `VaeVictisApi.RegisterRules(string sourceId, ModRuleFile rules, int loadOrder = 10000)`
- `VaeVictisApi.RegisterVersionChooser(string sourceId, Func<VersionChoiceContext, string?> choose, int priority = 0)`
- `VaeVictisApi.RegisterFateResolver(string sourceId, Func<FateQueryContext, FateOverride?> decide, int priority = 0)`
- `VaeVictisApi.OnChangeoverStarting(string sourceId, Action<int, string?> listener)` (or anonymous overload)
- `VaeVictisApi.OnChangeoverFinished(string sourceId, Action<ChangeoverReport> listener)` (or anonymous overload)
- `VaeVictisApi.UnregisterAll(string sourceId)`

`ChangeoverReport` includes the town's site index, name, instance ID, previous and target version IDs, previous and new faction names, and the full `IReadOnlyList<FateEntry>` listing every former resident and where they went.
