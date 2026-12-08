using System;
using System.Collections.Generic;
using System.Linq;

namespace Wyrmbond.Core
{
    /// <summary>Numbers for dragon minds, mating, eggs and growing up. 0 on a limit means "no limit".</summary>
    public class DragonSettings
    {
        /// <summary>Ork clans camped within this many blocks of a dragon's nest or lair are neighbours: their orks aren't prey
        /// unless the clan hurts the dragon. 0 = dragons treat every ork as prey.</summary>
        public double NeighbourClanRange = 160;
        /// <summary>Dragons leave orks alone (any clan, wild ones too) unless orks hurt them or they hold a grudge. Off = only
        /// neighbour clans within NeighbourClanRange are spared and other orks are prey.</summary>
        public bool SpareOrks = true;
        /// <summary>Dragons leave Holy Order men alone on the Order's land unless the Order hurts them or they hold a grudge.</summary>
        public bool SpareOrderLand = true;
        /// <summary>Bill's rule: attacked by a group (2+ of one side within a minute) and still alive, a dragon follows them home and razes it.</summary>
        public bool Vendettas = true;
        public double VendettaFollowMinutes = 3;
        public double VendettaTravelMinutes = 8;
        /// <summary>Longest a dragon spends razing one home.</summary>
        public double RazeMinutes = 10;
        /// <summary>Most blocks one vendetta sets alight or breaks (fire may spread further the vanilla way).</summary>
        public int RazeBlocks = 60;
        public double RazeSecondsPerAct = 4;
        public double RazeRadius = 16;
        /// <summary>Breaks off the vendetta below this share of its health.</summary>
        public double VendettaFleeHealth = 0.3;
        // Murmur blight (Bill 12-08): dragons hate it and burn it out around their lair, nest and themselves.
        public bool BurnBlight = true;
        public double BlightBurnRadius = 48;
        public double BlightScanSeconds = 20;
        public int BlightSamples = 24;
        public double BlightBreathSeconds = 3;
        public double BlightGiveUpSeconds = 45;
        // A dragon the blight takes over stays a dragon (with murmur 0.3.3+ hooks) and breathes spore plasma.
        public bool BlightedDragons = true;
        public double SporePlasmaSeconds = 8;
        public double SporePlasmaRange = 24;
        public double SporePlasmaRadius = 3;
        public double SporePlasmaInfection = 0.25;
        /// <summary>A dragon short of food (below FoodPerEgg) hunts game within this range of its lair or nest.</summary>
        public double HuntRange = 96;
        /// <summary>Seconds between looks for prey when none is in range.</summary>
        public double HuntSearchSeconds = 60;
        /// <summary>With Living Wild installed, a hungry dragon looks for herds this many times HuntRange from home.</summary>
        public double HerdRangeFactor = 4;

        // ---- Memory of people ----
        /// <summary>Opinion lost per point of damage someone deals it (dragons have ~100 HP in Fantasy Creatures).</summary>
        public double OpinionPerDamage = -1.5;
        /// <summary>Opinion its mate loses toward whoever hurts it, per point of damage.</summary>
        public double MateOpinionPerDamage = -1.0;
        /// <summary>Opinion lost toward whoever hurts its young, per point of damage.</summary>
        public double YoungOpinionPerDamage = -3.0;
        /// <summary>Opinion gained per point of tribute value (gold ingot = 5).</summary>
        public double OpinionPerTribute = 4;
        public double EggThiefOpinion = -100;
        /// <summary>Opinions drift back toward 0 by this much per in-game day. Grudges last a long time.</summary>
        public double OpinionDecayPerDay = 1;
        /// <summary>At or below this it hunts you down when you come near.</summary>
        public double GrudgeAt = -50;
        /// <summary>At or above this a hostile dragon leaves you alone unless you hurt it.</summary>
        public double RespectAt = 40;
        public double GrudgeHuntRange = 64;
        /// <summary>People it remembers at most, 0 = no limit (the weakest feelings are forgotten first).</summary>
        public int MaxRemembered = 0;

        // ---- Speech ----
        public double SpeechRange = 24;
        /// <summary>Idle greetings to the same person at most this often. Warnings, answers and events ignore it.</summary>
        public double SpeechCooldownSeconds = 600;
        public double ListenRange = 16;

        // ---- Hoards ----
        public double HoardRadius = 12;
        public double HoardScanSeconds = 20;

        // ---- Mates and eggs ----
        public double MateSearchRange = 400;
        /// <summary>Food (sum of the max health of prey the dragon killed itself, or meat its owner fed it) for one egg.</summary>
        public double FoodPerEgg = 120;
        public double FoodPerFeeding = 15;
        public double MinDaysBetweenClutches = 8;
        public int EggsPerClutchMin = 1;
        public int EggsPerClutchMax = 2;
        /// <summary>Mates must be within this of each other when she lays.</summary>
        public double MateNearForLaying = 64;
        /// <summary>Warm days an egg needs to hatch. It only warms near a parent or a heat source.</summary>
        public double EggWarmDaysToHatch = 5;
        public double ParentWarmRange = 12;
        public double HeatRange = 2;
        public double NestLeash = 40;

        // ---- Young ----
        public double GrowUpDays = 12;
        public double HatchlingSize = 0.3;
        /// <summary>Young don't fight until they reach this age fraction.</summary>
        public double FightAtAge = 0.4;
        public double ImprintRange = 8;
        public double FollowParentDistance = 8;
    }

    public enum Attitude { Grudge, Wary, Neutral, Respect, Bonded }

    public class DragonMindState
    {
        public string Name;
        /// <summary>"m" or "f".</summary>
        public string Sex;
        public long MateId;
        public string MateName;
        public double Food;
        public double LastClutchDay = -1e9;
        public double LastDecayDay = -1;
        public bool HasNest;
        public double NestX, NestY, NestZ;
        /// <summary>Key: player uid, or "e:"+entity id for creatures. Value -100..100.</summary>
        public Dictionary<string, double> Opinions = new();
        /// <summary>Keys this dragon has spoken to at least once.</summary>
        public HashSet<string> Met = new();
        public int EggsLaid;
        public long MotherId, FatherId;
    }

    public static class DragonRules
    {
        public static double Clamp(double v) => Math.Max(-100, Math.Min(100, v));

        public static double OpinionOf(DragonMindState s, string key) => key != null && s.Opinions.TryGetValue(key, out var v) ? v : 0;

        public static double Change(DragonMindState s, string key, double delta, DragonSettings cfg)
        {
            if (key == null || delta == 0) return OpinionOf(s, key);
            double v = Clamp(OpinionOf(s, key) + delta);
            s.Opinions[key] = v;
            if (cfg.MaxRemembered > 0 && s.Opinions.Count > cfg.MaxRemembered)
            {
                var weakest = s.Opinions.Where(kv => kv.Key != key).OrderBy(kv => Math.Abs(kv.Value)).First().Key;
                s.Opinions.Remove(weakest);
            }
            return v;
        }

        /// <summary>Lowers opinion toward someone who hurt it. Never raises it.</summary>
        public static double Hurt(DragonMindState s, string key, double damage, double perDamage, DragonSettings cfg)
            => Change(s, key, Math.Min(0, damage * perDamage), cfg);

        public static double Tribute(DragonMindState s, string key, int value, DragonSettings cfg)
            => Change(s, key, Math.Max(0, value) * cfg.OpinionPerTribute, cfg);

        /// <summary>Opinions fade toward neutral with time. Returns true if anything changed.</summary>
        public static bool Decay(DragonMindState s, double nowDays, DragonSettings cfg)
        {
            if (s.LastDecayDay < 0) { s.LastDecayDay = nowDays; return false; }
            double days = nowDays - s.LastDecayDay;
            if (days < 0.25) return false;
            s.LastDecayDay = nowDays;
            double step = cfg.OpinionDecayPerDay * days;
            bool changed = false;
            foreach (var k in s.Opinions.Keys.ToList())
            {
                double v = s.Opinions[k];
                double nv = v > 0 ? Math.Max(0, v - step) : Math.Min(0, v + step);
                if (Math.Abs(nv) < 0.5) s.Opinions.Remove(k);
                else s.Opinions[k] = nv;
                changed |= nv != v;
            }
            return changed;
        }

        public static Attitude AttitudeOf(double opinion, bool bonded, DragonSettings cfg)
        {
            if (bonded) return Attitude.Bonded;
            if (opinion <= cfg.GrudgeAt) return Attitude.Grudge;
            if (opinion >= cfg.RespectAt) return Attitude.Respect;
            if (opinion < -10) return Attitude.Wary;
            return Attitude.Neutral;
        }

        /// <summary>The kind of dragon from its code: "fantasycreatures:dragon-flying-red" -> "red".</summary>
        public static string KindOf(string code)
        {
            if (string.IsNullOrEmpty(code)) return "";
            int colon = code.IndexOf(':');
            string path = colon >= 0 ? code.Substring(colon + 1) : code;
            var parts = path.Split('-').Where(p => p != "dragon" && p != "flying" && p != "land").ToArray();
            return parts.Length == 0 ? path : string.Join("-", parts);
        }

        /// <summary>The walking form's code for a dragon code (hatchlings are always born on the ground).</summary>
        public static string GroundCode(string code) => code?.Replace("dragon-flying-", "dragon-");

        public static bool CanPair(string kindA, string sexA, bool matedA, bool youngA, string kindB, string sexB, bool matedB, bool youngB)
            => !matedA && !matedB && !youngA && !youngB && kindA == kindB && sexA != null && sexB != null && sexA != sexB;

        public static bool ReadyToLay(DragonMindState s, double nowDays, bool mateNear, DragonSettings cfg)
            => s.Sex == "f" && s.MateId != 0 && mateNear && s.Food >= cfg.FoodPerEgg && nowDays - s.LastClutchDay >= cfg.MinDaysBetweenClutches;

        /// <summary>Lays: takes the food and returns how many eggs (more food stored, more eggs, up to the max).</summary>
        public static int Lay(DragonMindState s, double nowDays, DragonSettings cfg)
        {
            int n = Math.Max(1, Math.Min(cfg.EggsPerClutchMax, (int)(s.Food / cfg.FoodPerEgg)));
            n = Math.Max(cfg.EggsPerClutchMin, n);
            s.Food = Math.Max(0, s.Food - n * cfg.FoodPerEgg);
            s.LastClutchDay = nowDays;
            s.EggsLaid += n;
            return n;
        }

        /// <summary>Age as a fraction 0..1 of growing up.</summary>
        public static double Age(double bornDays, double nowDays, double growDays)
            => growDays <= 0 ? 1 : Math.Max(0, Math.Min(1, (nowDays - bornDays) / growDays));

        public static double SizeAt(double age, DragonSettings cfg) => cfg.HatchlingSize + (1 - cfg.HatchlingSize) * Math.Max(0, Math.Min(1, age));

        /// <summary>Adds warm time to an egg. Returns the new warm days.</summary>
        public static double Warm(double warmDays, double elapsedDays, bool warm) => warm ? warmDays + Math.Max(0, elapsedDays) : warmDays;

        public static bool ShouldHatch(double warmDays, DragonSettings cfg) => warmDays >= cfg.EggWarmDaysToHatch;
    }

    /// <summary>Picks what a dragon says. Lines are lang keys; the mod fills them in.</summary>
    public static class DragonSpeech
    {
        public enum Topic { Greet, Name, Peace, Egg, Hoard, Leave, Unknown }

        public static Topic Classify(string message, string dragonName)
        {
            if (string.IsNullOrWhiteSpace(message)) return Topic.Unknown;
            string m = message.ToLowerInvariant();
            bool Has(params string[] words) => words.Any(w => m.Contains(w));
            if (Has("egg", "child", "young", "hatchling", "whelp", "brood")) return Topic.Egg;
            if (Has("hoard", "gold", "treasure", "gem", "riches")) return Topic.Hoard;
            if (Has("peace", "sorry", "forgive", "mercy", "truce", "spare")) return Topic.Peace;
            if (Has("leave", "go away", "begone", "be gone", "get out")) return Topic.Leave;
            if (Has("who are you", "your name", "who art thou", "what are you") || (dragonName != null && m.Contains(dragonName.ToLowerInvariant()))) return Topic.Name;
            if (Has("hello", "hail", "greetings", "well met", "hi ")) return Topic.Greet;
            return Topic.Unknown;
        }

        /// <summary>The lang key for a line: wyrmbond:say-{topic}-{attitude}-{n}. Variant chosen by the caller's random.</summary>
        public static string Key(Topic topic, Attitude att, int variant) => $"wyrmbond:say-{topic.ToString().ToLowerInvariant()}-{att.ToString().ToLowerInvariant()}-{variant}";
    }

    /// <summary>Old-tongue dragon names, the same for the same seed.</summary>
    public static class DragonNames
    {
        static readonly string[] Start = { "Vy", "Kar", "Ith", "Mor", "Sael", "Thra", "Uln", "Zar", "Aes", "Drak", "Ghor", "Ny", "Ost", "Rha", "Vel", "Skar", "Ylth", "Bra", "Cael", "Ferr" };
        static readonly string[] Mid = { "a", "e", "i", "o", "u", "ae", "y", "ou", "", "" };
        static readonly string[] End = { "ryth", "gon", "math", "rix", "shar", "thax", "zel", "dros", "vyre", "mir", "nax", "loth", "kesh", "rion", "dal", "sith" };
        static readonly string[] Epithet = { "the Old", "Ashwing", "the Hungry", "Goldbelly", "Stormcrest", "the Patient", "Cinderjaw", "the Grey", "Nightscale", "the Proud", "Bonebreaker", "the Quiet" };

        public static string Make(long seed, bool epithet)
        {
            var r = new Random((int)(seed ^ (seed >> 32)) ^ 0x2F6B);
            string n = Start[r.Next(Start.Length)] + Mid[r.Next(Mid.Length)] + End[r.Next(End.Length)];
            return epithet ? n + " " + Epithet[r.Next(Epithet.Length)] : n;
        }
    }
}
