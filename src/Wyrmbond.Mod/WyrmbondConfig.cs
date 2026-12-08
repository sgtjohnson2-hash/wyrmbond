using System.Collections.Generic;
using Wyrmbond.Core;

namespace Wyrmbond.Mod
{
    /// <summary>Server config, ModConfig/wyrmbond.json. Entity codes are globs; check them with /wyrmbond scan.</summary>
    public class WyrmbondConfig
    {
        public string ConfigVersion = "0.5.2";

        // ---- Which Fantasy Creatures entities we work with ----
        /// <summary>Hostile dragons that can be beaten, tamed and ridden, and that hold lairs.</summary>
        public List<string> TameableDragonCodes = new()
        {
            "fantasycreatures:dragon-red*", "fantasycreatures:dragon-ruby*",
            "fantasycreatures:dragon-black*", "fantasycreatures:dragon-scorched*",
        };
        /// <summary>Neutral dragons that bargain (Sapphire / blue).</summary>
        public List<string> FriendlyDragonCodes = new()
        {
            "fantasycreatures:dragon-blue*", "fantasycreatures:dragon-sapphire*", "fantasycreatures:*sapphire*",
        };
        public List<string> OrkCodes = new() { "fantasycreatures:ork-*", "fantasycreatures:orc-*" };
        public List<string> GoblinCodes = new() { "fantasycreatures:*goblin-*" };

        // ---- Taming and riding ----
        public bool EnableTaming = true;
        public bool EnableRiding = true;
        public TamingSettings Taming = new();
        public FlightSettings Flight = new();
        /// <summary>Items a dragon will eat (globs). One is taken per feeding.</summary>
        public List<string> DragonFoods = new() { "game:redmeat-raw", "game:bushmeat-raw", "game:poultry-raw", "game:fish-raw", "game:fish-*-raw", "game:redmeat-cured", "game:bushmeat-cured" };
        /// <summary>Let players other than the owner ride a bonded dragon (they can't steer unless AllowOthersToSteer).</summary>
        public bool AllowOthersToRide = false;
        /// <summary>
        /// Where the rider sits, in blocks, relative to the dragon's feet: Up, Forward (along its facing), Side (to its right).
        /// The dragon models have no seat point, so the rider is placed by code. Owners can fine-tune each dragon with /wyrmbond seat.
        /// </summary>
        public double SeatUp = 2.3;
        public double SeatForward = 0.2;
        public double SeatSide = 0.0;
        public double RiderEyeHeight = 1.5;
        /// <summary>Animation the rider plays (player shape). Empty = none.</summary>
        public string RiderAnimation = "sitflooridle";
        /// <summary>Dragon shape animations used while ridden. The Fantasy Creatures dragon shape has "walk" and "flying".</summary>
        public string MountWalkAnimation = "walk";
        public string MountFlyAnimation = "flying";
        /// <summary>A bonded dragon on Follow walks to its owner when farther than this.</summary>
        public double FollowDistance = 12;
        public double FollowSpeed = 0.035;

        // ---- Lairs ----
        public bool EnableLairs = true;
        /// <summary>Most lairs in the world at once, 0 = no limit. Each lair keeps one dragon from despawning.</summary>
        public int MaxLairs = 0;
        public double MinLairSpacing = 400;
        /// <summary>A lair dragon that strays farther than this from its lair, and isn't fighting, walks home.</summary>
        public double LairLeash = 40;
        public double LairHomeSpeed = 0.03;

        // ---- Ork warbands ----
        public bool EnableWarbands = true;
        public WarbandSettings Warband = new();
        public double WarbandTickSeconds = 1.5;
        /// <summary>Stop managing bands beyond this many tracked orks/goblins, 0 = no limit (the load governor slows the director instead).</summary>
        public int MaxTrackedFighters = 0;
        public double RallySpeed = 0.03;
        public double RoutSpeed = 0.045;

        // ---- Ork clans (one switch; turn off when another orc faction mod takes over) ----
        public bool EnableOrkClans = true;
        public ClanSettings Clans = new();
        /// <summary>How ork clans deal with the Holy Order: contact, envoys and trade, feuds, pitched battles (0.5.19).</summary>
        public OrderRelationSettings OrderRelations = new();
        /// <summary>Ork entity types that can found and join clans (Fantasy Creatures orks).</summary>
        public List<string> ClanOrkCodes = new() { "fantasycreatures:ork-*", "fantasycreatures:orc-*" };
        /// <summary>Animals clan hunters go after.</summary>
        public List<string> HuntableCodes = new()
        {
            "game:hare-*", "game:deer-*", "game:pig-*", "game:sheep-*", "game:chicken-*", "game:goat-*",
            "game:moose-*", "game:aurochs-*", "game:fox-*", "game:raccoon-*", "game:bighorn*", "game:caribou-*", "game:bison-*",
        };
        /// <summary>Non-ork enemies the clans attack on sight in their land (players always count). Holy Order men by default.</summary>
        public List<string> ClanEnemyCodes = new() { "holyorder:*" };
        /// <summary>Logs orks will fell. Only natural (grown) logs, so they don't tear down their own camp.</summary>
        public List<string> ChoppableLogs = new() { "game:log-grown-*", "game:logsection-grown-*" };
        public List<string> RuinBlocks = new(RuinRules.DefaultRuinBlocks);
        /// <summary>Ork block breaks/places per second on an idle server; scaled down by the load governor.</summary>
        public double OrkBlockChangesPerSecond = 8;
        public double ClanTickSeconds = 1.0;
        /// <summary>Members given new work per clan tick on an idle server (round-robin); scaled by the load governor.</summary>
        public int ClanMembersPerTick = 24;
        // ---- Stage 2: mines and captives ----
        public bool EnableMines = true;
        public bool EnableCaptives = true;
        /// <summary>
        /// Orks dig through anyone's land, claimed or not, players' included (Bill's rule). Every block they break in a land
        /// claim, and every container they break, is written to the server audit log. Off = they skip claimed land.
        /// </summary>
        public bool OrksIgnoreOwnership = true;
        /// <summary>Dug-up things a miner carries home to the clan's stock. Other drops from stone, soil, sand and gravel are rubble.</summary>
        public List<string> MineKeepItems = new()
        {
            "game:ore-*", "game:nugget-*", "game:gem-*", "game:crystal-*", "game:coal*", "game:charcoal", "game:clay-*",
            "game:flint", "game:quartz*", "game:sulfur*", "game:saltpeter*", "game:powdered*", "game:metalbit-*",
        };
        /// <summary>Blocks orks never dig.</summary>
        public List<string> MineNeverDig = new() { "game:mantle*", "game:bedrock*" };
        /// <summary>Creatures (besides players) that orks take alive instead of killing, when their clan has a pen.</summary>
        public List<string> CaptureCodes = new() { "fantasycreatures:ork-*", "fantasycreatures:orc-*", "fantasycreatures:*goblin-*", "holyorder:*" };

        // ---- Stage 3: forges ----
        /// <summary>Ork smiths: knapping, clay forming, pit kilns, charcoal pits, casting at firepits, bloomeries. Needs EnableOrkClans.</summary>
        public bool EnableForges = true;
        /// <summary>Recipe methods ork smiths carry out (all on the game's own blocks).</summary>
        public List<string> ForgeMethods = new() { "grid", "knap", "clayform", "kiln", "charcoal", "foundry", "bloomery" };
        /// <summary>Item glob -> how orks get it: "wood" (fell a tree), "sticks" (strip leaves), "fiber" (cut grass with a knife), "pile" (only from the mine's piles).</summary>
        public Dictionary<string, string> ForgeGatherItems = new()
        {
            { "game:log-*", "wood" }, { "game:stick", "sticks" }, { "game:drygrass", "fiber" },
            { "game:stone-*", "pile" }, { "game:flint", "pile" }, { "game:clay-*", "pile" }, { "game:ore-*", "pile" }, { "game:nugget-*", "pile" },
            { "game:soil-*", "pile" }, { "game:sand-*", "pile" }, { "game:gravel-*", "pile" }, { "game:rock-*", "pile" },
        };
        /// <summary>Seconds per voxel stroke when knapping or clay forming.</summary>
        public float VoxelStrokeSeconds = 0.6f;
        /// <summary>Give up waiting on a fire after this many seconds of tending it.</summary>
        public float HearthGiveUpSeconds = 300;

        // ---- A world that lives with no players online ----
        /// <summary>
        /// Ork clans and dragon lairs keep living when no player is near: their chunks stay loaded and they and the creatures
        /// around them keep being simulated (vanilla freezes everything out of a player's range). Also switches the server's
        /// PassTimeWhenEmpty on in memory. Off = vanilla: they only live while a player is near.
        /// </summary>
        public bool KeepWorldAlive = true;
        /// <summary>Chunk columns (radius) kept loaded around every clansman and lair dragon. Camps also hold their mine and forge yard.</summary>
        public int KeepLoadedRadius = 1;
        /// <summary>Real seconds a column we no longer need stays loaded before it's let go.</summary>
        public double KeepLoadedIdleSeconds = 120;
        /// <summary>Creatures within this many blocks of a clansman or lair dragon are kept simulated too (prey, enemies).</summary>
        public int WakeRadius = 32;

        public float WorkSpeed = 0.03f;
        public float RaidSpeed = 0.04f;

        // ---- Dragon minds, mates, eggs and young ----
        /// <summary>Dragons remember people, warn, hold grudges, talk, hoard, take mates. Off = plain Fantasy Creatures dragons (plus taming).</summary>
        public bool EnableDragonMinds = true;
        /// <summary>Mates, eggs and hatchlings. Needs EnableDragonMinds.</summary>
        public bool EnableDragonBreeding = true;
        public DragonSettings Dragons = new();
        /// <summary>Which entities get a mind. Default: every Fantasy Creatures dragon, walking and flying.</summary>
        public List<string> DragonMindCodes = new() { "fantasycreatures:dragon*" };
        /// <summary>What hungry dragons hunt. Ork clans near their lair are spared (NeighbourClanRange); other orks and goblins count as prey.</summary>
        public List<string> DragonPreyCodes = new()
        {
            "game:deer-*", "game:pig-*", "game:sheep-*", "game:goat-*", "game:moose-*", "game:aurochs-*", "game:bighorn*",
            "game:caribou-*", "game:bison-*", "game:wolf-*", "game:bear-*", "game:hyena-*", "game:boar-*", "game:hare-*",
            "fantasycreatures:*goblin-*",
        };
        /// <summary>Seconds a stranger has, after a hostile dragon warns them, to back off or pay before it attacks.</summary>
        public double DragonWarningSeconds = 20;
        /// <summary>After the warning, a hostile dragon attacks strangers within this range of itself or its nest.</summary>
        public double DragonTerritoryRange = 32;
        /// <summary>Loose items a dragon carries off to its hoard (tribute items count too).</summary>
        public List<string> HoardItems = new()
        {
            "game:gem-*", "game:ingot-gold", "game:ingot-silver", "game:nugget-nativegold", "game:nugget-nativesilver",
            "game:metalbit-gold", "game:metalbit-silver", "game:gear-temporal", "game:metalplate-gold", "game:metalplate-silver",
        };
        /// <summary>Blocks that keep an egg warm when within Dragons.HeatRange of it.</summary>
        public List<string> HeatBlocks = new() { "game:fire*", "game:lava*", "game:firepit-lit*", "game:forge*", "game:bloomery*", "game:charcoalpit*" };
        /// <summary>Dragon kind (from its code) -> egg colour: red, black, blue, green, gold.</summary>
        public Dictionary<string, string> EggColors = new()
        {
            { "red", "red" }, { "ruby", "red" }, { "scorched", "black" }, { "black", "black" },
            { "blue", "blue" }, { "sapphire", "blue" }, { "green", "green" }, { "gold", "gold" },
        };

        // ---- Bargaining ----
        public bool EnableBargaining = true;
        public BargainSettings Bargain = new();

        // ---- Spawn, stat and loot tuning (1.0 = unchanged) ----
        public List<TuningGroup> Tuning = new()
        {
            new TuningGroup { Name = "dragons", Codes = new() { "fantasycreatures:dragon*" } },
            new TuningGroup { Name = "orks", Codes = new() { "fantasycreatures:ork-*", "fantasycreatures:orc-*" } },
            new TuningGroup { Name = "goblins", Codes = new() { "fantasycreatures:*goblin-*" } },
            new TuningGroup { Name = "skeletons", Codes = new() { "fantasycreatures:*skeleton*" } },
            new TuningGroup { Name = "treants", Codes = new() { "fantasycreatures:treant*", "fantasycreatures:ent-*" } },
            new TuningGroup { Name = "slimes", Codes = new() { "fantasycreatures:slime*" } },
        };
    }

    public class TuningGroup
    {
        public string Name;
        public List<string> Codes = new();
        /// <summary>Set false to stop these from spawning at all.</summary>
        public bool Spawn = true;
        public double SpawnChanceMultiplier = 1.0;
        public double MaxQuantityMultiplier = 1.0;
        public double HealthMultiplier = 1.0;
        public double DropQuantityMultiplier = 1.0;
    }
}
