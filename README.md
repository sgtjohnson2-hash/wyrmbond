# Wyrmbond

An add-on for **Fantasy Creatures Reborn** (Vintage Story 1.22.x). It adds tameable, rideable dragons, dragon lairs, ork warband tactics and bargaining with the blue dragons.

**It contains none of Fantasy Creatures' files.** Fantasy Creatures has no license, so its models, textures and JSON can't be copied or redistributed. Wyrmbond ships only its own code. When the game loads, it adds its own behaviors to Fantasy Creatures' entity types, which are matched by code globs in the config. Fantasy Creatures Reborn must be installed. Without it, Wyrmbond logs a warning and does nothing.

Status: **0.2.1, compiles and 45 unit tests pass, not yet tested in a live game.**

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

### Ork clans (stage 1 of 3) — `EnableOrkClans`, on by default
Wild Fantasy Creatures orks turn into a faction that grows on its own. **One switch turns all of it off**, for example when McFizz's orc mod arrives.
- **Founding:** a band of 4 or more wild orks with no clan within 250 blocks founds a clan. There's no limit on the number of clans. The clan starts with no items and no food. It settles in the densest ruin it can find within 48 blocks (old cobble, brick or aged blocks), or where it stands if there's none. The founders are orks already in the world. No orks are spawned to start a clan.
- **Real work, bare hands:**
  - Orks fell natural logs (8 s each) and carry them home.
  - They raise a **war totem**, a **ring palisade** with two gates, **log huts** (one per ten members) and **boundary totems** at the edge of their land.
  - They **hunt** animals and **butcher** the carcasses: they get the carcass's normal drops, keep the meat and leave hide and bones on the ground. They also **forage** ripe berry bushes.
  - Food carried back to the totem is eaten into the clan's stores.
- **Large families, no population cap:** each child costs 600 satiety of food the clan really gathered. There's no daily birth limit: each mother rests 3 days between births, and food is the only brake. Children grow up in 6 days and don't fight. Every member eats 25 satiety a day. When food runs out, members starve.
- **No caps; a load governor instead:**
  - Wyrmbond reads server headroom from the shared governor holyorder publishes. Without holyorder, it measures tick lag itself.
  - With headroom, every member near a player gets a body.
  - Under load, orks no player can see (more than 128 blocks away) fold back into their camp as **off-screen** members. They're still real: they eat, breed and fight in raids.
  - Work handed out per tick and block changes per second (8/s on an idle server) shrink as headroom drops. No new bodies appear while the server is struggling.
  - Hard limits still exist in the config (`BodiedCapPerClan`, `BodiedCapGlobal`, `MaxClans`, `TerritoryMax`, `MaxLairs`) but are all 0, meaning off.
- **Territory:** radius 32 + 8×√population, with no limit. Survival players, Holy Order men (`holyorder:*`) and orks of rival clans inside it get attacked. **Players standing in Holy Order land are left alone**, read from holyorder 0.7's `holyorder.territories`, except during an ork raid there.
- **They love war:**
  - Bloodlust rises 20 a day and drops when they fight.
  - At 100 they raid with 60% of their adults. The target is Holy Order land if it's nearer than any rival clan, otherwise the nearest rival clan within 700 blocks, or their sworn enemy.
  - With no Order land and no rival in reach, a clan of 16 or more **splits** and the two halves go to war.
  - Raids between two camps nobody is near are settled by numbers, and only off-screen members can die that way. Raiders from an unloaded camp walk in off-screen and appear at the edge of the target's land.
- Commands: `/wyrmbond clans`, `/wyrmbond foundclan` (test: the wild orks near you found a clan), `/wyrmbond disband <id>`.
- **Coming next:** stage 2 adds mines that strip the land, collared captives (players too, held in a pen) and the ownership switch. Stage 3 adds forges with real smelting.

### Ork clans stage 2: pit mines and collared captives (`EnableMines`, `EnableCaptives`, `OrksIgnoreOwnership`, all on by default)
**Pit mines**
- At 10 members a clan opens a pit 26 blocks north of its totem.
- The pit is a terraced open cut. Each layer down is one block narrower, so orks can walk down the steps.
- Its radius grows with the clan (4 + 2 per square root of members) with no limit, and it goes as deep as it is wide. Every time it widens, the orks cut the new ring from the top down, so it keeps stripping the land around it.
- Every block is dug by an ork, or a collared ork slave, standing next to it with the best tool it carries. Harder blocks take longer (2.5 s per point of resistance, divided by the tool's mining speed), and tools wear out as they're used.
- **Pick tier (0.5.0)**: the pit only cuts blocks the clan's best pickaxe can break, judged by the game's own mining tiers. Bare hands get soil, sand, gravel and loose stones only. When the pit reaches rock it stops at that layer until the forge makes a pickaxe good enough. A miner who needs a pickaxe walks to the stockpile (or to the ork carrying it) to get it first. Before 0.5.0, orks cut rock bare-handed, which was a cheat. Every block counts against the shared block budget (`OrkBlockChangesPerSecond`, scaled by the load governor).
- Each block dug is one load, and the digger carries it. Finds (ore, nuggets, gems, crystals, coal, clay, flint, sulfur and the like, see `MineKeepItems`) go to the **camp stockpile**. Rubble goes to the **spoil heap**. Nothing is deleted.
- **Stockpile**: real vanilla ground piles (the same piles a player makes with sneak + right-click) on cells inside the camp, in rows with walkways, spiralling out as it fills. Blocks the game can't pile are set down as blocks. Items with no pile form in the game are laid on the ground there, and the server's normal item despawn applies to them. `/wyrmbond clans` counts what is really on the piles.
- **Spoil heap**: east of the pit, past its rim. Soil, sand and gravel are placed back as blocks, building a mound, lowest spot first. Loose stones go into piles around its foot. Once a mound is 6 blocks high, the next heap starts 12 blocks further out. As the pit widens it will eat old heaps, and those loads get dug and hauled again.
- Orks never dig the mantle, never dig next to water or lava (no flooding the pit), never dig inside Holy Order land, and never dig their own camp.

**Anyone's land (Bill's rule)**
- With `OrksIgnoreOwnership` on (the default), orks dig through land claims, players' included.
- Every block they break inside a land claim, and every container they break, is written to the server audit log with the clan, block, position and claim owner.
- Containers are broken properly, so their contents spill out and aren't deleted.
- Vintage Story doesn't record who placed a block, so outside land claims and containers there's no way to tell a player's block from a natural one.
- Turn the switch off and orks skip claimed land.

**Captives**
- At 8 members a clan builds a log pen (7×7 ring, 2 high) south of its palisade. Its gate is just two more logs in the ring, facing camp.
- Once 80% of the pen stands, a blow from a clan ork that would kill an enemy in their land (or on a raid) leaves the victim at 1 HP instead. The orks collar the victim and their attacker leads them to the pen. A captive player is pulled along by tugs on the lead (the same push the game gives you when you're hit, just weaker), and an NPC captive walks. Nobody is teleported. The ork waits if the captive lags. At the pen it takes the two gate logs out and carries them, pulls the captive through into the middle, and puts the logs back. If it has no logs, the gap stays open until the camp's builders fill it.
- This applies to players (outside Holy Order land, or anywhere on a raid), orks of other clans, goblins and Holy Order men.
- Collared orks aren't penned. They're put straight to work in the clan's mine, can't fight, and wait by the camp between jobs. An unwatched slave (no adult of the clan within 16 blocks) has a 5% chance per day to slip away. Captives eat half an ork's share of the clan's food.
- A captive player who gets out of the pen and is seen by an adult ork within 20 blocks is attacked again, then beaten down and dragged back. A player who gets past the clan's land (plus 8 blocks) is free. A player who dies respawns free.
- Any other player can free a captive by sneak + right-clicking with an empty hand, if no adult ork of that clan is within 8 blocks.
- Holy Order men get the agreed attributes (`wyrmbondCaptiveOf`, `wyrmbondPen`); holyorder decides how they act. Removing both attributes frees a captive.

### Ork clans stage 3: forges (`EnableForges`, on by default)
At 6 members a clan starts a forge yard 20 blocks west of its totem. It plans what it needs from the server's real recipes and its smiths make each thing step by step on the game's own blocks. Nothing is simulated and no input is paid in place of the work. The code is adapted from the Holy Order's smiths (same author), so both factions craft the same way.

- **What it wants**, in order: knives, axes, pickaxes and shovels (3 of each per 10 members), then a firestarter, then 2 ingots per member of every metal it has ore for. None of these numbers is capped.
- **Planning**: a backward-chaining planner over the game's recipes (grid, knapping, clay forming, pit kiln, charcoal pit, crucible casting, alloys and the bloomery), filtered by `ForgeMethods`. It replans every 30 s once a plan is done or fails. `/wyrmbond clans` shows what it's working on or what it's missing.
- **Smiths**: a quarter of the idle adults (`SmithShare`). A smith fetches each input from the stockpile or from another ork carrying it, in a pack of 10 slots that is saved with the ork and spills on death.
- **Gathering**: firewood from logs the clan fells, sticks from leaves, dry grass from tall grass cut with a knife (bare hands get none, as for a player). Stone, flint and ore come off the stockpile first. Failing that, a smith picks up loose stones, flints and surface ores within 48 blocks of camp (`SurfaceGatherRadius`) by hand, the way a player starts out. Until the clan has a mine, it only plans with stone it can actually find (it knaps granite if granite is what lies about). Sticks come from low leaves and bushes an ork can reach; a target it can't reach within 40 s is skipped.
- **Knapping**: two stones; a knapping surface is set beside the smith and the stone is knapped away voxel by voxel to the recipe.
- **Clay forming**: a clay form is set down and shaped voxel by voxel, adding clay as needed.
- **Pit kiln**: dug one deep, the pots laid in, then dry grass, sticks and firewood stage by stage, then lit with a firestarter held until it catches. The kiln burns for its real time and a smith opens it after.
- **Charcoal**: a pit two deep filled with firewood, a firepit built on top and turned into a charcoal pit, lit, and sealed with earth. It burns its full time; the charcoal is dug out after.
- **Casting**: a firepit (1 per 8 members, from dry grass and firewood) with a crucible of ore and charcoal fuel, kept burning. When the metal melts it's poured into an ingot or tool mold set beside it, left to harden, and broken out. Molds are reused unless they shatter.
- **Bloomery**: a bloomery and chimney are set down, iron ore and charcoal go in, it's lit and left for its real burn time, then broken open for the bloom and set back up.
- Everything made goes onto the stockpile. Tools are taken from there by miners and smiths.

**Honest limits (not yet tested in game)**
- A new clan can only start if its pit finds gravel (for flint) or loose stones. With no flint or stone, it can't knap its first tools and the forge waits. Copper for the first pickaxe has to come from loose ore or nuggets the pit digs up; until then the pit stops at rock.
- Charcoal yield in the planner is a guess (6 per pit of 37 firewood). The game decides the real yield.
- Smithing on an anvil (iron tools from blooms) isn't done yet. Iron ingots come only from blooms, which need an anvil to work; for now the clan stores the blooms.

### Dragon minds, mates, eggs and young — `EnableDragonMinds`, `EnableDragonBreeding`, both on by default
- **Hunting (0.5.9)**: a dragon short of food (below the 120 an egg needs) hunts game within 96 blocks of its lair or nest every so often (`HuntRange`, `DragonPreyCodes`): it flies at the nearest prey and its own attack AI does the killing. Food still comes only from its kills.
- **Who dragons leave alone (0.5.14)**: orks of any clan, and wild orks (`SpareOrks`), and Holy Order men on the Order's own land (`SpareOrderLand`). Either breaks for 30 s whenever one of them hurts the dragon, and for good once the dragon holds a grudge against that clan or the Order. Players are handled by the warning and opinion rules above. Food is capped at what one clutch needs (120).
- **Neighbours (0.5.7)**: with `SpareOrks` off, only clans within 160 blocks of the lair are spared (`NeighbourClanRange`).
Every Fantasy Creatures dragon gets a mind of its own (our code; nothing is copied from Fantasy Creatures).
- **Name and sex.** Each dragon gets an old-tongue name (some get an epithet, like "the Old") and is male or female. Look at it to see them.
- **It remembers people.** Each dragon keeps an opinion of every person and creature that matters to it, from -100 to 100. Hurting it lowers that opinion. Hurting its mate lowers it too, and hurting its young lowers it a lot. Tribute raises it. Opinions fade back toward neutral by 1 point per in-game day, so grudges last for months.
- **It warns first.** A hostile dragon that sees a stranger tells them to leave and gives them 20 seconds to back off or pay. After that it attacks anyone within 32 blocks of itself or its nest. It attacks at once anyone who hurts it.
- **It respects friends.** At +40 or more a hostile dragon leaves you alone unless you hurt it.
- **It holds grudges.** At -50 or less it hunts you anywhere within 64 blocks, tells you so, and won't bargain with you.
- **Tribute** (gems, gold, silver, temporal gears) works on every dragon now: right-click holding it. The item goes into the dragon's hoard and is not destroyed. Enough tribute ends a grudge.
- **It talks.** It speaks in local chat to people within 24 blocks: warnings, greetings, threats, thanks. When The BASICs is installed it uses its proximity tab, otherwise general chat. Say something within 16 blocks and the nearest dragon answers if it understood: its name, peace, eggs or young, its hoard, or "leave" (which annoys it). Idle greetings come at most once every 10 minutes per person. All lines are in `lang/en.json` (`say-*`), so you can rewrite them.
- **Hoards are real items.** A dragon with a lair or nest carries off valuables lying within 12 blocks of it (gems, gold, silver and the like; see `HoardItems`) and keeps them with any tribute. When it dies, the hoard drops where it fell. Nothing is ever created from nothing.
- **Mates.** An unmated adult dragon pairs with an unmated adult of the same kind and opposite sex within 400 blocks, as long as they aren't close kin. Wild dragons pair with wild ones. A bonded dragon pairs only with another dragon bonded to the same owner, within 32 blocks. The pair keep her lair or nest, and he gives up his own.
- **Eggs need food.** A female lays only when her mate is within 64 blocks, at least 8 days have passed since her last clutch, and she has eaten enough: 120 food per egg. Food is the max health of prey she killed herself, or 15 per meat feeding from her owner. A clutch is 1 or 2 eggs, laid next to the nest. A bonded female lays only when set to Stay.
- **Egg block.** Our own model and textures, in 5 colours. An egg must spend 5 warm days to hatch. It is warm only when a parent is within 12 blocks, or when fire, lava, a lit firepit, a forge, a bloomery or a charcoal pit is within 2 blocks. Look at an egg to see its progress. Picking up an egg from a nest gives both parents a -100 grudge against you, even if they are far away; they learn it when they next load. An egg you set down yourself is no longer "from the nest".
- **Hatchlings.** If a parent is within 24 blocks when an egg hatches, the hatchling stays wild and follows its mother. If not, it imprints on the nearest person within 8 blocks (or the owner, for a bonded dragon's egg). A hatchling of a tameable kind is then bonded to that person. A blue one follows that person and treats them as a friend for life.
- **Growing up.** A hatchling is the Fantasy Creatures dragon at 30% size and 30% health. It grows over 12 in-game days to full size. It won't fight until it is 40% grown, and nobody can ride it until it is fully grown. Hatchlings and dragons with a mate, nest, hoard or memories don't despawn and don't swap into Fantasy Creatures' flying form.
- `/wyrmbond minds` (admin) lists loaded dragons with their names, mates, food, eggs laid, hoard size, how many people they remember, and how grown their young are.

### Blue dragons bargain
- Right-click a blue (Sapphire) dragon holding **tribute** (gems, gold or silver ingots, native gold, temporal gears). It takes one item and you gain favor.
- **Sneak + right-click with an empty hand** spends favor:
  - 4 favor: a **rumor**. It tells you the distance and direction to the nearest lair and the nearest warband.
  - 30 favor: a **wing-oath**. It follows you for 24 in-game hours and fights whoever attacks you, using its own AI.
- A plain right-click is left to Fantasy Creatures' own dialogue.

### Vendettas (0.5.15)
If two or more attackers from one side hit a dragon within a minute (one ork clan, the Holy Order, or players) and it survives, it does not forget. Once the fight has been quiet for 20 seconds it follows the nearest attacker for up to 3 minutes, then flies to where that side lives: the clan's camp, the nearest Order land, or the players' nearest land claim (else a bed they set as spawn). There it razes for up to 10 minutes: wood and other burnable blocks get real fire that burns and spreads the vanilla way, other built blocks are broken. It is bounded: one act every 4 seconds (slower under load), at most 60 acts, and it breaks off below 30% health. A vendetta overrides the sparing rules for that side only. Every block it burns or breaks is written to the server audit log.

### Living Wild herds (0.5.18, optional)
If the Living Wild mod is installed, a hungry dragon that sees no prey near itself or its home asks it where the nearest herd lives (up to 4 times its hunt range from home, `HerdRangeFactor`), flies there and hunts the real animals it finds. Ork hunters ask it for a herd grazing within the clan's leash when none is in their land. Without Living Wild nothing changes.

### Orks and the Holy Order (0.5.19)
Each clan keeps its own view of the Order: a standing from -100 to 100 (it starts at -20 when they first meet), the blood the Order owes it, trades, refusals and battles. `/wyrmbond clans` shows it.
- **Contact:** the first time one of its orks comes within 24 blocks of an Order man.
- **Envoys and trade:** a clan at peace that has 8 or more of some non-food good sends one ork with up to 4 of it to wait just outside Order land for 3 minutes. If the Order accepts, the envoy drops its goods and picks up whatever the Order laid on the ground nearby, then carries it home. A refusal sends it home with its goods. An envoy the Order attacks or kills puts blood on the account.
- **Feuds:** each ork the Order kills adds blood and lowers standing. At standing -50, 3 blood owed, or a declared war, the clan feuds: its orks attack Order men on sight, it raids more, and it calls battles. Each Order man it kills pays back one blood. A feud ends once nothing is owed and standing is back above -35. Grudges fade a little each day. Outside a feud, orks only attack Order men who walk onto clan land, or during a raid.
- **Battles:** a feuding clan with 10 or more grown males loaded musters all of them at a field 30 blocks outside the Order's border. It advances as a wedge, fights with the game's own AI, and routs after losing half. It wins if the Order loses more.

### Dragons and the Murmur blight (0.5.15)
- Dragons hate the blight. Every 20 seconds a dragon looks around its lair or nest (48 blocks) and around itself for Murmur blocks, flies over and breathes fire on them. That calls Murmur's own ignite, so the burn wave runs through connected rot and hurts a heart the same way a player's torch does, and a real fire block is placed above.
- A healthy dragon sets a blighted dragon within 12 blocks on fire.
- With Murmur 0.5.0 or later, any creature the blight fully takes keeps its body. A clan casts out a taken member, captive or slave right away (0.5.22). After that, orks and dragons treat it, and every Murmur creature, as an enemy.
- Infection is Murmur's. With Murmur 0.4.0 or later, dragons catch the blight at 0.35 times the normal rate. A dragon that is fully taken keeps its body, loses its bond, and spits Murmur's spore plasma. Wyrmbond's mind then stands down: no burning, speech, taming, bargaining, mating, eggs, nest or vendettas, and it may attack anything that isn't Murmur. With an older Murmur, a taken dragon dies and rises as a thrall.

### Spawn, stat and loot tuning
`ModConfig/wyrmbond.json` → `Tuning` has groups for dragons, orks, goblins, skeletons, treants and slimes. Each group can turn spawning off or scale spawn chance, max quantity, health or drop quantity. **Every multiplier defaults to 1.0, so nothing changes unless you edit it.**

## Commands

**A world that lives with no players online (`KeepWorldAlive`, on by default, 0.5.2).** Vanilla Vintage Story only keeps chunks loaded near players and only runs a creature's AI and physics while a player is within 128 blocks. With `KeepWorldAlive` on, Wyrmbond does what the Holy Order does since 0.8.17:
- Every NPC of ours holds the 3x3 chunk columns around it while it is loaded (0.5.20): clansmen and their captives, every dragon with a mind, tamed dragons, and every ork and goblin the warband director follows. Clansmen, lair, mated, young and tamed dragons, and members of a formed warband are also remembered where last seen, so their column is loaded again if it drops. The refresh slows under load through the shared governor. There is no cap on how many.
- It keeps chunk columns loaded around every clan camp (wide enough to take in the mine and the forge yard), every bodied clansman and every dragon lair. It remembers where each clansman and lair dragon was last seen and holds those columns too, so one whose column unloaded comes back when it loads again. It lets a column go once none of ours has needed it for 2 real minutes (`KeepLoadedIdleSeconds`), unless a player is near. Held columns are saved and loaded again after a restart.
- It keeps clansmen, their captives, lair dragons, dragons with eggs or young, and every creature within 32 blocks of them (`WakeRadius`) simulated. It does this with the same two Harmony patches the Holy Order uses, reached by reflection.
- It switches the server's `PassTimeWhenEmpty` on in memory, so time runs with nobody online.
- Each clan keeps at least 8 orks in the world (`MinBodiesPerClan`) whatever the load. More come out of the camp while there's headroom, and only real overload (headroom under 0.15) folds the rest back in. Before 0.5.3, orks were folded whenever headroom fell under 0.4 and only came back out near a player, so an empty server's clan vanished into its camp for good.
- The refresh slows down under load, through the shared governor. `/wyrmbond clans` shows how many creatures are awake and how many columns are held.
- What it can't do: the game still only *spawns* wild creatures near players. So a world that has never had a player near Fantasy Creatures orks has no clans to keep alive. Clans that were founded while someone was around keep going, and so do their births.

To test without waiting for natural spawns, run `/wyrmbond testsite [orks] [dragon] [x] [z]` (admin, testing only). It spawns that many Fantasy Creatures orks (default 8) and founds a clan from them, plus one wild dragon 200 blocks away (in the direction farthest from Holy Order land and other clans, on the real surface once its chunks load) that claims a lair. In game, it puts them next to you. From the server console it uses absolute block coordinates `x z`, or the world spawn if you give none: it loads the chunks first and writes the result to the server log. If it says no type matches, run `/wyrmbond scan` and fix the codes in `ModConfig/wyrmbond.json`.
- `/wyrmbond scan` (admin): lists every Fantasy Creatures entity code loaded and what Wyrmbond added to each. **Run this first on the server.** Our default code globs come from Fantasy Creatures 0.7.2's files. If 0.8.3 renamed anything, fix the globs in the config.
- `/wyrmbond lairs` (admin), `/wyrmbond bands` (admin), `/wyrmbond minds` (admin)
- `/wyrmbond dragons`: lists your loaded bonded dragons.
- `/wyrmbond seat <up> <forward> [side]`

## For other mods (holyorder)
Watched attributes on dragons:
- `wyrmbondTamed` (bool)
- `wyrmbondOwnerUid` (string, player UID)
- `wyrmbondLair` (tree with x, y, z), set while the dragon guards a lair
- `wyrmbondMind` (tree: name, sex, mate, mateName)
- `wyrmbondYoung` (tree: born, growDays, mother, father, imprint), present while it is a hatchling
- `wyrmbondVendetta` (tree: group `order` / `clan:N` / `players`, x, y, z of the home it is going for, phase `follow` / `travel` / `raze`), present during a vendetta
- Blighted dragons carry Murmur's own `murmur:blighted` (bool)

Ork clans and the Order (0.5.19), in `sapi.ObjectCache`:
- `wyrmbond.clans`: `List<object[]>` {int id, string name, double x, double z, double radius, int population, double standingToOrder, bool feud, int bloodOwed, bool met, double y}, for every clan, loaded or not, refreshed every 5 s while any clan is loaded
- `wyrmbond.envoys`: `List<object[]>` {int clanId, long envoyEntityId, double x, double z, int phase (1 fetching goods, 2 walking, 3 waiting for an answer, 4 trading, 5 going home), string goodsCode, int qty}
- `wyrmbond.musters`: `List<double[]>` {x, z, clanId, warriors, phase (1 mustering, 2 advancing, 3 engaged), targetX, targetZ}
- `wyrmbond.answerEnvoy`: `Action<long envoyEntityId, string answer>`, where answer is "accept", "refuse" or "attack". It counts during phases 2 and 3. On accept, lay your goods on the ground within 5 blocks of the envoy first.
- `wyrmbond.orderDeclares`: `Action<int clanId, string stance>`, where stance is "truce" or "war"
- `wyrmbond.orderStanding`: `Func<int clanId, double>`
- `wyrmbond.job`: `Func<long entityId, string>`, a short label for what a loaded clansman or captive is doing ("Miner", "Raiding the Order", "Envoy to the Order"), or null

`sapi.ObjectCache["wyrmbond.lairs"]` is a `List<double[]>` of {x, y, z, dragonEntityId}, one per lair, loaded or not (0.5.17).

`sapi.ObjectCache["wyrmbond.vendettas"]` is a `List<double[]>` of {x, z, dragonEntityId, phase (1 follow, 2 travel, 3 raze), side (1 Order, 2 clan, 3 players)}, one per running vendetta.

Murmur hooks wyrmbond uses when present: `murmur.findRot` (`Func<Vec3d,int,BlockPos>`), `murmur.ignite` (`Action<BlockPos,string>`, else `MurmurSystem.Ignite` by reflection) and `murmur.isBlighted` (`Func<Entity,bool>`).

## Known risks to check in game
- **Leading captive players** uses the game's knockback push, sent to the captive's client. If a server's anti-cheat or another mod fights knockback, the lead won't pull them.
- **Pit paths**: orks walk down the pit's steps with the game's pathfinder. A digger that can't reach its block gives that block up after 2 minutes.
- **Hatchling size**: hatchlings are shrunk on the client the same way vanilla baby animals grow, by changing that one entity's size. If the game ever shares that setting across entities, the code detects it and leaves the size alone. The hatchling then looks full-size but keeps its small hitbox and health.
- **Dragon chat**: when The BASICs takes over chat, the vanilla chat event may not fire, so dragons might not answer what people say. Their own warnings and greetings still work.
- **Ork clans**: children are full-size orks, because the shape can't be scaled per entity. Their paths use the game's pathfinder, so expect some orks to get stuck on cliffs. Stuck jobs are dropped after 2 minutes.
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
