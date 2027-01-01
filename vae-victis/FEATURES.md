Maintainer project: Kenshi (`E:\Claude\Kenshi\mod-builder\vae-victis`).

# Vae Victis - World State Overhaul

Current version: 0.1.0 (requires MeitouClient 0.62.0 or newer; code-mod API version 9; save format 4, backward-compatible with formats 1, 2, and 3).

## Verified on official MeitouClient 0.62.0

- Clean Release build against `official/Meitou-0.62.0-win-x64` (`0 Warning(s), 0 Error(s)`) and `modref-check` (`1,073` references, `0` unresolved).
- 19 real-data acceptance and regression tests passing against official MeitouClient 0.62.0 (covering Stack falling to Shek Kingdom, bought-house preservation, Holy Nation sight attitudes, Port South order independence, Heng settling without loops under Reactive World and Universal Wasteland Expansion together, named character protection, external town claims, disabling and re-enabling holds, existing-save adoption across save and reload, animals following squadmates, multi-bucket leader splits, second-takeover captive liberation, regular-settlement-first refuge priority, mod rule numeric overrides, and multiplayer command gating).
- 600-tick single-thread and multi-thread `meitou-tools mod-check` determinism pass on `Vanilla729Plain` and `GreatAdventure140Plain`.
- Live headless verification on official MeitouClient 0.62.0 covering single-player Fishing Village slave-camp takeover, chained Stack double takeover (Holy Nation to Shek Kingdom to Kral's Chosen), mid-game existing-save adoption, three-process Cooperative and Free Clans multiplayer Stack takeovers, Reactive World plus Universal Wasteland Expansion combined live takeover, and live Settings screen visual check with zero errors.
