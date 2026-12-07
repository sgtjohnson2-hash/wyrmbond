# Wyrmbond

An add-on for **Fantasy Creatures Reborn** (Vintage Story 1.22.x). It adds tameable, rideable dragons, dragon lairs, ork warband tactics and bargaining with the blue dragons.

**It contains none of Fantasy Creatures' files.** Fantasy Creatures has no license, so its models, textures and JSON can't be copied or redistributed. Wyrmbond ships only its own code. When the game loads, it adds its own behaviors to Fantasy Creatures' entity types, which are matched by code globs in the config. Fantasy Creatures Reborn must be installed. Without it, Wyrmbond logs a warning and does nothing.

Status: **0.1.0, compiles and unit tests pass, not yet tested in a live game.**

## What it does

### Taming (our own logic)
1. Fight a wild red, ruby, black or scorched dragon until it's down to 30% health. It **yields** for one in-game hour and stops attacking.
2. Right-click it holding raw meat or fish. Each feeding takes one item and adds 12 trust. Only feedings at least 30 in-game minutes apart count. It takes 9 feedings to bond.
3. If you hit it again, it can turn on you. Unfinished trust fades by 15 a day.
4. Once **bonded**, it belongs to the player who gave the final feeding. It won't attack its owner, players who haven't hurt it, or its owner's other dragons.
5. **Loyalty** drops by 5 a day. Feeding it as the owner restores 20. If loyalty hits 0, it goes wild again.

No free items and no stat changes. A beaten dragon can still die if you keep hitting it.

### Riding without a seat point
The Fantasy Creatures dragon models have no attachment point for a rider, and we can't edit them. Instead, the rider is placed **in code** at an offset from the dragon's feet that turns with the dragon. The dragon flies using the game's own flight physics, the same system creative flight uses.

| Key | Action |
|---|---|
| Right-click, empty hand | Mount (owner only, by default) |
| W / S | Forward / back |
| A / D | Turn |
| Space | Take off / climb |
| Ctrl (sprint) | Descend / land |
| Shift (sneak) | Dismount |

Flying uses **wing stamina**: 120 seconds from full, regenerating on the ground. A tired dragon can't take off. If stamina runs out mid-flight, it glides down.

If you sit too high or low, adjust the offset in game while riding or looking at your dragon:
`/wyrmbond seat <up> <forward> [side]`, for example `/wyrmbond seat 2.6 0.4`. The setting is saved per dragon. Set the default in the config (SeatUp / SeatForward / SeatSide).

Sneak + right-click with an empty hand cycles your bonded dragon between **follow**, **stay** and **roam**. When following, it also attacks whoever is hurting you, using its own attack AI.

### Lairs
When a wild hostile dragon lands and no other lair is within 400 blocks, it claims a lair (up to 6 in the world). A lair dragon **stops despawning**, keeps to its territory and walks home after a chase that takes it more than 40 blocks away. Lairs are saved with the world. Killing or taming the dragon clears its lair. Lairs hold no hoard and create no loot.

### Ork warbands
Orks and goblins within 24 blocks of each other form a warband led by the toughest ork. The warband:
- **stays together**: stragglers walk back to the leader.
- **answers the call**: if one member is fighting, idle comrades within 28 blocks attack the same foe.
- **sends orks first**: goblins hold back until an ork is within 8 blocks of the foe.
- **routs**: if the band loses half the members it started the fight with, or its leader, the survivors flee for 30 seconds.

All of this only moves and retargets. It never changes health, damage, items or spawns.

### Blue dragons bargain
- Right-click a blue (Sapphire) dragon holding **tribute** (gems, gold or silver ingots, native gold, temporal gears). It takes one item and you gain favor.
- **Sneak + right-click with an empty hand** spends favor:
  - 4 favor: a **rumor**. It tells you the distance and direction to the nearest lair and the nearest warband.
  - 30 favor: a **wing-oath**. It follows you for 24 in-game hours and fights whoever attacks you, using its own AI.
- A plain right-click is left to Fantasy Creatures' own dialogue.

### Spawn, stat and loot tuning
`ModConfig/wyrmbond.json` → `Tuning` has groups for dragons, orks, goblins, skeletons, treants and slimes. Each group can turn spawning off or scale spawn chance, max quantity, health or drop quantity. **Every multiplier defaults to 1.0, so nothing changes unless you edit it.**

## Commands
- `/wyrmbond scan` (admin): lists every Fantasy Creatures entity code loaded and what Wyrmbond added to each. **Run this first on the server.** Our default code globs come from Fantasy Creatures 0.7.2's files. If 0.8.3 renamed anything, fix the globs in the config.
- `/wyrmbond lairs` (admin), `/wyrmbond bands` (admin)
- `/wyrmbond dragons`: lists your loaded bonded dragons.
- `/wyrmbond seat <up> <forward> [side]`

## For other mods (holyorder)
Watched attributes on dragons:
- `wyrmbondTamed` (bool)
- `wyrmbondOwnerUid` (string, player UID)
- `wyrmbondLair` (tree with x, y, z), set while the dragon guards a lair

## Known risks to check in game
- **Riding**: the seat offsets are guesses until someone sits on a dragon. Use `/wyrmbond seat` to tune them.
- **Feeding**: right-clicking with meat might start eating the meat instead of feeding the dragon. If it does, tell us and we'll switch to dropping food near the dragon.
- **Fantasy Creatures dragon flight**: Fantasy Creatures fakes flight by swapping the walking dragon for a separate flying entity. Bonded, lair and mid-taming dragons have that swap and their despawn timer turned off, so they stay the same entity.
- **Rider animation**: defaults to `sitflooridle`. If the player stands upright on the dragon, change `RiderAnimation` in the config.

## Build
```
export VINTAGE_STORY=/path/to/vintagestory   # folder with VintagestoryAPI.dll
dotnet build src/Wyrmbond.Mod -c Release     # -> dist/wyrmbond_0.1.0.zip
dotnet test tests/Wyrmbond.Tests
```
