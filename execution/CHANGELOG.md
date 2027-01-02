# Changelog

## 0.10.1

- Fixed execution weapon swing animations getting stuck playing in an endless loop after an execution finished in both single-player and multiplayer.
- Fixed stale cached swing views from a previous world or disconnected executioner remaining active across loads or despawns.

## 0.10.0

- Added an optional **One-Strike Execution** setting under Settings -> Mods -> Execution (off by default), with a warning that turning it on makes it much easier to execute someone by accident.
- When turned on, manual executions, Execute all orders, and the Executing job kill a downed target on the first landed strike while keeping normal sounds, blood, damage numbers, crime rules, and unique character death tracking intact. Limb maiming orders never instant-kill, and characters who are only playing dead still get up before any swing lands.
- In multiplayer, One-Strike Execution is a single server-wide rule controlled only by the host or a server administrator (locked as Overridden by host for other players on current builds), so every player and clan plays under the same setting.
- Added Russian, French, Spanish, and Simplified Chinese translations for the new setting and description.
- Existing saves load cleanly with One-Strike Execution turned off.

## 0.9.2

- Added Simplified Chinese translations across menus, jobs, and settings.

## 0.9.1

- Added Execute all to the Violence menu and Russian, French, and Spanish translations.

## 0.9.0

- Added multiplayer support alongside existing single-player compatibility.
