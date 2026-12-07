using System.Collections.Generic;
using Wyrmbond.Core;

namespace Wyrmbond.Mod
{
    /// <summary>Server config, ModConfig/wyrmbond.json. Entity codes are globs; check them with /wyrmbond scan.</summary>
    public class WyrmbondConfig
    {
        public string ConfigVersion = "0.2.0";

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
        /// <summary>Most lairs in the world at once. Each lair keeps one dragon from despawning.</summary>
        public int MaxLairs = 6;
        public double MinLairSpacing = 400;
        /// <summary>A lair dragon that strays farther than this from its lair, and isn't fighting, walks home.</summary>
        public double LairLeash = 40;
        public double LairHomeSpeed = 0.03;

        // ---- Ork warbands ----
        public bool EnableWarbands = true;
        public WarbandSettings Warband = new();
        public double WarbandTickSeconds = 1.5;
        /// <summary>Stop managing bands beyond this many tracked orks/goblins (server load guard).</summary>
        public int MaxTrackedFighters = 300;
        public double RallySpeed = 0.03;
        public double RoutSpeed = 0.045;

        // ---- Ork clans (one switch; turn off when another orc faction mod takes over) ----
        public bool EnableOrkClans = true;
        public ClanSettings Clans = new();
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
        /// <summary>Server-wide limit on block breaks/places by orks, per second.</summary>
        public double OrkBlockChangesPerSecond = 4;
        public double ClanTickSeconds = 1.0;
        /// <summary>Members given new work per clan tick (round-robin), the main CPU knob.</summary>
        public int ClanMembersPerTick = 16;
        public float WorkSpeed = 0.03f;
        public float RaidSpeed = 0.04f;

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
