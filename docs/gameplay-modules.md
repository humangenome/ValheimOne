# Gameplay modules

ValheimOne has 26 gameplay modules. Each one is a section in `BepInEx/config/valheimone.cfg`, and all of them are off until you set `Enabled = true` in that section.

## What players need

The modules are **Synced**: each player's own game applies them, so they work only for players who have [ValheimOne on their PC](../README.md#install-on-your-pc). The server sends those players its settings when they join, and their own config file doesn't change. Everyone else, console players included, gets normal Valheim.

The raid settings in `[Events]` are the exception. They run on the server and work for every player.

`[Network]`, the higher send limit, isn't a gameplay module. It's on by default, runs on the server only and needs nothing on a player's PC. See [Less lag when you play together](../README.md#less-lag).

## How the numbers work

Most settings are a percentage change. `0` is normal Valheim, `50` is half as much again, `100` is double and `-50` is half. This doubles the loot creatures drop:

```ini
[Drops]

Enabled = true
CreatureLoot = 100
```

Some change a time, so a minus makes things faster: `CookSpeedMultiplier = -50` in `[CookingStation]` cooks in half the time.

Other settings take the real number, such as a carry weight of `450` or a day of `3600` seconds. The comment above each setting in the file says which kind it is.

## The modules

| Section | What it changes |
|---|---|
| `[Player]` | Carry weight, the Megingjord bonus, how far items are picked up from, picking up while encumbered, and rested time per comfort level |
| `[Stamina]` | Stamina regeneration and its delay, and the cost of running, jumping, dodging, swimming, being encumbered, attacking and using tools |
| `[Building]` | Build without support, place overlapping pieces, reach farther and rotate in smaller steps. No-build zones and wards still apply. |
| `[Food]` | How long food lasts. `NoDegradation = true` keeps the full health, stamina and eitr until the food runs out. |
| `[Items]` | Stack size, weight and durability |
| `[Drops]` | Loot from trees, rocks, creatures and plants you pick. Loot chests never change. |
| `[Gathering]` | The amount of each material you get, such as wood, stone and ore, and the chance of drops that aren't guaranteed |
| `[CraftFromChest]` | Crafting and building use materials from nearby chests. `IncludeBuildPlacement = false` leaves building out. |
| `[StationAutomation]` | Smelters, kilns and fires refill themselves from nearby chests |
| `[CookingStation]` | Cooking time, cooking without a fire, and refilling fuel and raw food from nearby chests |
| `[ProductionSpeeds]` | Time, queue size and fuel for smelters, blast furnaces, charcoal kilns, windmills, spinning wheels, eitr refineries and frigid kilns |
| `[FireSource]` | Torches and fires that never run out of fuel |
| `[Beehive]` | Time per honey and how much a hive holds |
| `[Fermenter]` | Fermenting time |
| `[SapCollector]` | Time per sap and how much a collector holds |
| `[ContainerSizes]` | Size of chests (wood, personal, reinforced, black metal and Grausten), wardrobes, carts, karves and longships. A chest with items in it never shrinks below its normal size or loses a slot that's in use. |
| `[StructuralIntegrity]` | No damage from rain and water, and stronger support for each building material |
| `[Wards]` | Ward radius |
| `[Portals]` | Turn portals off, or let ore, eggs and other blocked items through |
| `[Trader]` | Trader prices |
| `[Experience]` | Skill gain, for all skills or one by one |
| `[DeathPenalty]` | Skill loss when you die, or keep your items and leave no tombstone |
| `[MapSharing]` | Players always show on the map, and everyone's explored map is combined |
| `[Tames]` | Taming, growing up and breeding |
| `[Time]` | Length of the day and night |
| `[Events]` | Raids: off, how likely and how far apart. Guardian powers: how long they last and how soon you can use them again (Synced). |

## Drops and Gathering

Loot is rolled in the game of the player standing near the tree, rock, creature or plant. If that player doesn't have ValheimOne, the drop is normal.

## Nearby chests

This covers `[CraftFromChest]`, `[StationAutomation]` and `[CookingStation]`.

- `Range` is how far away a chest can be, up to 50 metres.
- A chest someone has open is skipped.
- Private chests stay private. Chests inside a ward you can't use are skipped too. `IgnoreWardedChests = true` in `[CraftFromChest]` and `[StationAutomation]` turns the ward check off.
- `[StationAutomation]` and `[CookingStation]` need each refill you want turned on, for example `SmelterAutoFuel = true`. They work while a player with ValheimOne is near the station.
- Crafting can pause for a moment when another player last used the chest. With the hammer, click again.
- As in normal Valheim, a recipe takes all of one ingredient at the same quality, so fish with different star levels don't add up.

## Shared exploration

In `[MapSharing]`, set `Enabled = true` and `SharedExploration = true`. The server combines the map each player has explored, saves it, and sends it to every player who has ValheimOne.

## Versions

Keep the server and every PC on the newest release. Any 0.13 version can join a 0.13 server, but older ones miss fixes to food, shared exploration and the chest modules.
