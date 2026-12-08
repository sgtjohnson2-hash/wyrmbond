using System;
using System.Collections.Generic;
using System.Linq;

namespace Wyrmbond.Core
{
    public class ClanSettings
    {
        // Founding
        /// <summary>A wild ork band at least this big, with no clan near, settles and founds a clan.</summary>
        public int FoundingMinBand = 4;
        /// <summary>0 = no limit.</summary>
        public int MaxClans = 0;
        public double MinClanSpacing = 250;
        /// <summary>How far from the band to look for a ruin to settle in.</summary>
        public int RuinSearchRadius = 48;

        // Population
        /// <summary>Satiety the clan must have eaten (stored) to bear one child.</summary>
        public double BirthCost = 600;
        /// <summary>0 = no limit (mothers and food are the limit).</summary>
        public int MaxBirthsPerDay = 0;
        /// <summary>In-game days between births for one mother.</summary>
        public double MotherCooldownDays = 3;
        /// <summary>Satiety each member eats per in-game day (bodied or off-screen).</summary>
        public double UpkeepPerMemberPerDay = 25;
        /// <summary>Days a clan can go hungry before anyone starves to death (people last weeks without food; orks a few days).</summary>
        public double StarveAfterDays = 4;
        /// <summary>Members straying more than this many blocks beyond the clan's land are called home (raiders and escorts excepted).</summary>
        public double LeashBeyondLand = 48;
        /// <summary>How far from camp smiths look for loose stones, flints and surface ores to pick up.</summary>
        public int SurfaceGatherRadius = 48;
        public double GrowUpDays = 6;
        /// <summary>
        /// Optional hard limits on bodies (0 = none, the default). Normally the load governor decides: orks get bodies
        /// near players while the server has headroom, and far-off ones fold back into the camp's off-screen count under load.
        /// </summary>
        public int BodiedCapPerClan = 0;
        public int BodiedCapGlobal = 0;
        /// <summary>Orks farther than this from every player are first to fold off-screen under load.</summary>
        public double LodDistance = 128;
        /// <summary>With KeepWorldAlive, each clan keeps at least this many orks bodied (in the world) whatever the load.</summary>
        public int MinBodiesPerClan = 8;

        // Territory
        public double TerritoryBase = 32;
        public double TerritoryPerSqrtMember = 8;
        /// <summary>0 = no limit.</summary>
        public double TerritoryMax = 0;

        // War
        /// <summary>Bloodlust gained per in-game day without a fight. At 100 the clan goes raiding.</summary>
        public double BloodlustPerDay = 20;
        public double BloodlustFromBattle = -60;
        public double RaidRange = 700;
        /// <summary>Fraction of adults who march on a raid.</summary>
        public double RaidFraction = 0.6;
        public double RaidHours = 6;
        /// <summary>With no rival in reach, a clan this big splits and the halves go to war.</summary>
        public int SplitMinSize = 16;

        // Work
        public double ChopSeconds = 8;
        public double PlaceSeconds = 2;
        public int PalisadeRadius = 9;
        public int PalisadeHeight = 2;
        // ---- Mines (stage 2) ----
        /// <summary>Population at which a clan opens its pit mine.</summary>
        public int MineAtPopulation = 10;
        /// <summary>Blocks from the totem to the pit's centre (north of camp).</summary>
        public int MineOffset = 26;
        public double MineRadiusBase = 4;
        public double MineRadiusPerSqrtMember = 2;
        /// <summary>0 = no limit: the pit keeps widening as the clan grows.</summary>
        public double MineMaxRadius = 0;
        /// <summary>0 = no limit (down to the mantle).</summary>
        public int MineMaxDepth = 0;
        /// <summary>Seconds of bare-handed digging per point of block resistance (stone ~2, soil ~0.5).</summary>
        public double MineSecondsPerResistance = 2.5;
        /// <summary>Share of idle adults sent to the mine, 0..1 (slaves always mine).</summary>
        public double MinerShare = 0.3;

        // ---- Forges (stage 3) ----
        /// <summary>Population at which a clan starts working stone, clay and metal.</summary>
        public int ForgeAtPopulation = 6;
        /// <summary>Blocks west of the totem to the forge yard.</summary>
        public int ForgeOffset = 20;
        /// <summary>One firepit per this many members (no limit: big clans run huge forges).</summary>
        public int MembersPerFirepit = 8;
        /// <summary>0 = no limit.</summary>
        public int MaxFirepits = 0;
        /// <summary>Share of idle adults working the forge, 0..1.</summary>
        public double SmithShare = 0.25;
        /// <summary>Picks, axes and knives the clan keeps per ten members (they wear out).</summary>
        public int ToolsPerTenMembers = 3;
        /// <summary>Ingots a clan aims to keep per member before it stops smelting a metal.</summary>
        public int IngotsPerMember = 2;

        // ---- Captives (stage 2) ----
        public int PenAtPopulation = 8;
        public int PenRadius = 3;
        public int PenOffset = 16;
        /// <summary>Pen counts as built once this share of its logs stand.</summary>
        public double PenReadyShare = 0.8;
        /// <summary>Chance per in-game day that an unwatched slave slips away.</summary>
        public double SlaveEscapeChancePerDay = 0.05;
        /// <summary>A slave is "watched" when an adult of the clan is this close.</summary>
        public double SlaveWatchRange = 16;

        public int HutsPerTenMembers = 1;
    }

    public class ClanState
    {
        public int Id;
        public string Name;
        public double X, Y, Z;
        public int Dimension;
        public double FoundedDays;
        public List<long> Bodied = new List<long>();
        public int OffScreen;
        /// <summary>Days in a row the clan has gone short of food.</summary>
        public double HungryDays;
        public double Food;
        public double Bloodlust;
        public double LastTickDays = -1;
        public int ParentClan;          // clan it split from, 0 if founded
        public int AtWarWith;           // clan id, 0 if none
        public double RaidUntilHours = -1;
        /// <summary>Clan id being raided, -1 for a raid on Holy Order land (at RaidX/RaidZ), 0 for none.</summary>
        public int RaidTargetClan;
        public double RaidX, RaidZ;
        public double LastBattleDays;
        public int Born, Died;
        public Dictionary<long, double> MotherLastBirth = new Dictionary<long, double>();
        public int BuildIndex;          // next block of the build plan
        public int Kills;
        /// <summary>Entity code new members are born as (the founders' kind).</summary>
        public string BodyCode;
        // ---- Stage 2 ----
        public bool MineOpen;
        public int MineX, MineZ, MineTopY;
        public int MineLayer;
        /// <summary>What the clan has dug up and carried home, by item code. Real items, kept at the totem.</summary>
        public Dictionary<string, int> Stock = new Dictionary<string, int>();
        public int BlocksMined;
        /// <summary>Stockpile piles the clan made (x, y, z): real ground piles of what it dug up.</summary>
        public List<int[]> Piles = new List<int[]>();
        /// <summary>How many times the spoil heap has moved on because the old one got too tall.</summary>
        public int HeapShift;
        public int BlocksHauled;
        /// <summary>Lit kilns, charcoal pits and bloomeries waiting to be opened: x, y, z, kind (1 kiln, 2 charcoal, 3 bloomery), ready day x100.</summary>
        public List<long[]> Fires = new List<long[]>();
        /// <summary>Best pickaxe tier the clan has (the mine only cuts what it can break).</summary>
        public int PickTier;
        public int ItemsMade;
        public bool PenReady;
        /// <summary>Captive keys: player uid, or "e:"+entity id.</summary>
        public List<string> Captives = new List<string>();
        public int Captured, Escaped;
        // ---- Dealings with the Holy Order (0.5.19) ----
        public OrderTies Order = new OrderTies();

        public int Population => Bodied.Count + OffScreen;
    }

    public enum ClanIntent { Settle, Raid, Split }

    public static class ClanRules
    {
        public static double TerritoryRadius(ClanState c, ClanSettings s) =>
            Cap(s.TerritoryBase + s.TerritoryPerSqrtMember * Math.Sqrt(Math.Max(0, c.Population)), s.TerritoryMax);

        static double Cap(double v, double max) => max > 0 ? Math.Min(v, max) : v;

        public static bool InTerritory(ClanState c, double x, double z, ClanSettings s)
        {
            double r = TerritoryRadius(c, s);
            return (x - c.X) * (x - c.X) + (z - c.Z) * (z - c.Z) <= r * r;
        }

        public static bool CanFound(double x, double z, IEnumerable<ClanState> clans, int bandSize, ClanSettings s)
        {
            if (bandSize < s.FoundingMinBand) return false;
            var list = clans.ToList();
            if (s.MaxClans > 0 && list.Count >= s.MaxClans) return false;
            return list.All(c => (c.X - x) * (c.X - x) + (c.Z - z) * (c.Z - z) >= s.MinClanSpacing * s.MinClanSpacing);
        }

        /// <summary>Eats the day's upkeep. Returns how many off-screen members starve to death (bodied ones are handled by the caller: it picks who).</summary>
        public static int Upkeep(ClanState c, double days, ClanSettings s, out int bodiedStarving)
        {
            bodiedStarving = 0;
            double need = c.Population * s.UpkeepPerMemberPerDay * days;
            if (c.Food >= need) { c.Food -= need; c.HungryDays = 0; return 0; }
            double shortfall = need - c.Food;
            c.Food = 0;
            c.HungryDays += days;
            if (c.HungryDays < s.StarveAfterDays) return 0;
            int starve = (int)Math.Ceiling(shortfall / Math.Max(1, s.UpkeepPerMemberPerDay * Math.Max(days, 1)) * 0.25);
            int offDeaths = Math.Min(c.OffScreen, starve);
            c.OffScreen -= offDeaths;
            bodiedStarving = starve - offDeaths;
            c.Died += offDeaths;
            return offDeaths;
        }

        /// <summary>
        /// How many children are born now. Each needs an adult mother off cooldown, an adult father in the clan,
        /// and BirthCost of eaten food. Mothers are listed by id; off-screen members count as mothers too (id 0).
        /// </summary>
        public static List<long> Births(ClanState c, IList<long> adultMothers, int adultFathers, int offScreenAdults, double nowDays, ClanSettings s)
        {
            var births = new List<long>();
            if (adultFathers + offScreenAdults / 2 <= 0) return births;
            var candidates = adultMothers.Where(m => !c.MotherLastBirth.TryGetValue(m, out var t) || nowDays - t >= s.MotherCooldownDays).ToList();
            // Off-screen mothers: assume half the off-screen adults, each able to bear every cooldown period.
            int offMothers = offScreenAdults / 2;
            double offReady = c.MotherLastBirth.TryGetValue(0, out var lastOff) ? nowDays - lastOff : double.MaxValue;
            while ((s.MaxBirthsPerDay <= 0 || births.Count < s.MaxBirthsPerDay) && c.Food >= s.BirthCost)
            {
                if (candidates.Count > 0)
                {
                    var m = candidates[0];
                    candidates.RemoveAt(0);
                    births.Add(m);
                    c.MotherLastBirth[m] = nowDays;
                }
                else if (offMothers > 0 && offReady >= s.MotherCooldownDays / Math.Max(1, offMothers))
                {
                    births.Add(0);
                    c.MotherLastBirth[0] = nowDays;
                    offReady = 0;
                    offMothers = 0;
                }
                else break;
                c.Food -= s.BirthCost;
                c.Born++;
            }
            return births;
        }

        public static void Bloodlust(ClanState c, double days, ClanSettings s)
        {
            c.Bloodlust = Math.Max(0, Math.Min(150, c.Bloodlust + days * s.BloodlustPerDay));
        }

        public static void Fought(ClanState c, double nowDays, ClanSettings s)
        {
            c.Bloodlust = Math.Max(0, c.Bloodlust + s.BloodlustFromBattle);
            c.LastBattleDays = nowDays;
        }

        /// <summary>
        /// Decide what a clan's war urge does now: raid the nearest rival in range, or, with none and enough members,
        /// split into two clans that hate each other. Orks love war: an outside enemy in their land (handled by the caller)
        /// always comes first, rivals second, kin last.
        /// </summary>
        public static ClanIntent DecideWar(ClanState c, IEnumerable<ClanState> all, ClanSettings s, out ClanState target)
        {
            target = null;
            if (c.Bloodlust < 100 || c.RaidTargetClan != 0) return ClanIntent.Settle;
            ClanState best = null; double bestD = double.MaxValue;
            foreach (var o in all)
            {
                if (o.Id == c.Id || o.Population == 0 || o.Dimension != c.Dimension) continue;
                double d = Math.Sqrt((o.X - c.X) * (o.X - c.X) + (o.Z - c.Z) * (o.Z - c.Z));
                if (d > s.RaidRange) continue;
                // Sworn enemies first, then the nearest.
                double score = d - (o.Id == c.AtWarWith ? 10000 : 0);
                if (score < bestD) { bestD = score; best = o; }
            }
            if (best != null) { target = best; return ClanIntent.Raid; }
            if (c.Population >= s.SplitMinSize) return ClanIntent.Split;
            return ClanIntent.Settle;
        }

        public static int RaidPartySize(int adults, ClanSettings s) => Math.Max(adults > 0 ? 1 : 0, (int)Math.Round(adults * s.RaidFraction));

        /// <summary>Sum strength used when two off-screen forces meet: bodies count fully, off-screen members at half (they must walk there).</summary>
        public static double Strength(ClanState c) => c.Bodied.Count + c.OffScreen * 0.5;
    }

    /// <summary>A block the clan wants placed, relative to the camp center.</summary>
    public struct PlanBlock
    {
        public int Dx, Dy, Dz;
        public string Part;
        public PlanBlock(int dx, int dy, int dz, string part) { Dx = dx; Dy = dy; Dz = dz; Part = part; }
    }

    /// <summary>
    /// Crude ork camp built from logs only (logs are what orks can get with bare hands): a war totem, a ring palisade
    /// with two gaps, log huts as the clan grows, and boundary totems at the edge of the territory.
    /// </summary>
    public static class CampPlanner
    {
        /// <summary>The pen's closed log ring (no gate: captives are lifted over).</summary>
        public static List<(int dx, int dz)> PenRing(ClanSettings s)
        {
            var (cx, cz) = PenPlan.Center(s);
            int r = s.PenRadius;
            var ring = new List<(int, int)>();
            for (int dx = -r; dx <= r; dx++)
                for (int dz = -r; dz <= r; dz++)
                    if (Math.Max(Math.Abs(dx), Math.Abs(dz)) == r) ring.Add((cx + dx, cz + dz));
            return ring;
        }

        public static List<PlanBlock> Plan(int population, double territoryRadius, ClanSettings s)
        {
            var plan = new List<PlanBlock>();
            // 1. War totem, 3 high, in the middle.
            for (int y = 0; y < 3; y++) plan.Add(new PlanBlock(0, y, 0, "totem"));

            // 2. Palisade ring with gates on the east and west.
            int r = s.PalisadeRadius;
            var ring = new List<(int, int)>();
            for (int a = 0; a < 360; a += 3)
            {
                double rad = a * Math.PI / 180;
                int dx = (int)Math.Round(Math.Cos(rad) * r), dz = (int)Math.Round(Math.Sin(rad) * r);
                if (Math.Abs(dz) <= 1 && Math.Abs(dx) >= r - 1) continue; // gates
                if (!ring.Contains((dx, dz))) ring.Add((dx, dz));
            }
            for (int y = 0; y < s.PalisadeHeight; y++)
                foreach (var (dx, dz) in ring) plan.Add(new PlanBlock(dx, y, dz, "palisade"));

            // 3. Huts: 3x3 log rings, 2 high, one per ten members, inside the palisade.
            int huts = Math.Max(1, population / 10 * Math.Max(1, s.HutsPerTenMembers));
            var hutSpots = new[] { (-5, -5), (5, -5), (-5, 5), (5, 5), (0, -6), (0, 6) };
            for (int h = 0; h < Math.Min(huts, hutSpots.Length); h++)
            {
                var (hx, hz) = hutSpots[h];
                for (int y = 0; y < 2; y++)
                    for (int dx = -1; dx <= 1; dx++)
                        for (int dz = -1; dz <= 1; dz++)
                        {
                            if (dx == 0 && dz == 0) continue;
                            if (y == 0 && dx == 0 && dz == 1) continue; // doorway
                            plan.Add(new PlanBlock(hx + dx, y, hz + dz, "hut"));
                        }
            }

            // 4. A closed log pen for captives, outside the palisade on the south side, once the clan is big enough.
            if (population >= s.PenAtPopulation)
            {
                foreach (var (dx, dz) in PenRing(s))
                    for (int y = 0; y < 2; y++) plan.Add(new PlanBlock(dx, y, dz, "pen"));
            }

            // 5. Boundary totems marking the tribe's land, 2 high, at the 8 compass points.
            int tr = (int)territoryRadius;
            for (int i = 0; i < 8; i++)
            {
                double rad = i * Math.PI / 4;
                int dx = (int)Math.Round(Math.Cos(rad) * tr), dz = (int)Math.Round(Math.Sin(rad) * tr);
                for (int y = 0; y < 2; y++) plan.Add(new PlanBlock(dx, y, dz, "boundary"));
            }
            return plan;
        }
    }

    public static class PenPlan
    {
        public static (int dx, int dz) Center(ClanSettings s) => (0, s.PenOffset);
        /// <summary>The gate cell of the pen's ring, on the side facing camp. It's built like the rest; orks take it out to let a captive in.</summary>
        public static (int dx, int dz) Gate(ClanSettings s) => (0, s.PenOffset - s.PenRadius);
    }

    /// <summary>
    /// A terraced open pit: layer k (0 = surface) is a disc of radius R - k, so every layer leaves a one-block step
    /// orks can walk down. R grows with the clan, so older layers widen too: the pit strips the land around it.
    /// </summary>
    public static class MinePlanner
    {
        public static double Radius(int population, ClanSettings s)
        {
            double r = s.MineRadiusBase + s.MineRadiusPerSqrtMember * Math.Sqrt(Math.Max(0, population));
            return s.MineMaxRadius > 0 ? Math.Min(r, s.MineMaxRadius) : r;
        }

        public static int MaxDepth(double radius, ClanSettings s)
        {
            int d = (int)Math.Floor(radius);
            return s.MineMaxDepth > 0 ? Math.Min(d, s.MineMaxDepth) : d;
        }

        /// <summary>Cells of one layer, nearest the centre first (so diggers work inward-out and leave the step at the rim).</summary>
        public static List<(int dx, int dz)> Layer(int layer, double radius)
        {
            var list = new List<(int, int)>();
            double r = radius - layer;
            if (r < 0.5) return list;
            int ri = (int)Math.Ceiling(r);
            for (int dx = -ri; dx <= ri; dx++)
                for (int dz = -ri; dz <= ri; dz++)
                    if (dx * dx + dz * dz <= r * r) list.Add((dx, dz));
            list.Sort((a, b) => (a.Item1 * a.Item1 + a.Item2 * a.Item2).CompareTo(b.Item1 * b.Item1 + b.Item2 * b.Item2));
            return list;
        }

        public static (int dx, int dz) Center(ClanSettings s) => (0, -s.MineOffset);

        /// <summary>Seconds to dig a block bare-handed.</summary>
        public static double DigSeconds(double resistance, ClanSettings s) => Math.Max(0.5, resistance * s.MineSecondsPerResistance);
    }

    public enum ForgeStation { Firepit, Kiln, Charcoal, Bloomery }

    /// <summary>Forge yard layout and what the smiths should make next.</summary>
    public static class ForgeRules
    {
        public static int Firepits(int population, ClanSettings s)
        {
            if (population < s.ForgeAtPopulation) return 0;
            int n = 1 + population / Math.Max(1, s.MembersPerFirepit);
            return s.MaxFirepits > 0 ? Math.Min(n, s.MaxFirepits) : n;
        }

        /// <summary>Station spot i of a kind, relative to the totem. Rows run north-south in the yard west of camp, 3 apart.</summary>
        public static (int dx, int dz) Spot(ForgeStation kind, int i, ClanSettings s)
        {
            int col = kind switch { ForgeStation.Firepit => 0, ForgeStation.Kiln => -4, ForgeStation.Charcoal => -8, _ => -12 };
            int row = (i % 2 == 0 ? 1 : -1) * (i + 1) / 2 * 3; // 0, 3, -3, 6, -6 ...
            return (-s.ForgeOffset + col, row);
        }

        public static int Spots(ForgeStation kind, int population, ClanSettings s) => kind switch
        {
            ForgeStation.Firepit => Firepits(population, s),
            ForgeStation.Bloomery => population >= s.ForgeAtPopulation * 3 ? 1 + population / 40 : 0,
            _ => Math.Max(1, Firepits(population, s) / 2 + 1),
        };

        /// <summary>
        /// What to make next, most urgent first: tools for the work the clan does, then a firestarter, then ingots of every
        /// metal it has ore for. Keys are item globs; counts are what it wants on hand.
        /// </summary>
        public static List<(string Key, int Want)> Goals(int population, Func<string, int> have, IEnumerable<string> oreMetals, ClanSettings s)
        {
            var goals = new List<(string, int)>();
            if (population < s.ForgeAtPopulation) return goals;
            int tools = Math.Max(1, population * s.ToolsPerTenMembers / 10);
            foreach (var t in new[] { "game:knife-*", "game:axe-*", "game:pickaxe-*", "game:shovel-*" })
                if (have(t) < (t == "game:knife-*" || t == "game:shovel-*" ? Math.Max(1, tools / 3) : tools)) goals.Add((t, t == "game:knife-*" || t == "game:shovel-*" ? Math.Max(1, tools / 3) : tools));
            if (have("game:firestarter") < 1 + population / 15) goals.Add(("game:firestarter", 1 + population / 15));
            foreach (var metal in oreMetals)
            {
                int want = population * s.IngotsPerMember;
                if (have("game:ingot-" + metal) < want) goals.Add(("game:ingot-" + metal, want));
            }
            return goals;
        }
    }

    public static class CaptiveRules
    {
        /// <summary>Does a blow that would kill instead leave the victim at 1 HP for the taking?</summary>
        public static bool TakesAlive(double health, double damage, bool penReady, bool alreadyCaptive, bool enemy)
            => penReady && !alreadyCaptive && enemy && damage >= health && health > 1;

        /// <summary>A captive out of the pen who gets past the clan's land, plus a margin, is free.</summary>
        public static bool Escaped(double distFromCamp, double territoryRadius, double margin = 8) => distFromCamp > territoryRadius + margin;

        public static bool SlaveSlipsAway(bool watched, double chancePerDay, double days, double roll)
            => !watched && roll < 1 - Math.Pow(1 - Math.Max(0, Math.Min(1, chancePerDay)), Math.Max(0, days));
    }

    public static class OrkNames
    {
        static readonly string[] A = { "Gr", "Ug", "Kr", "Mog", "Zug", "Brak", "Durg", "Sk", "Gor", "Nar", "Ruk", "Thr", "Vrog", "Az" };
        static readonly string[] B = { "ukk", "ash", "og", "ak", "ul", "rot", "gul", "ub", "ish", "oth", "uz", "ar" };
        static readonly string[] Tribe1 = { "Blood", "Skull", "Black", "Iron", "Rot", "Bone", "Red", "Broken", "Gut", "Ash" };
        static readonly string[] Tribe2 = { "fang", "tusk", "maw", "hand", "eye", "axe", "jaw", "claw", "skin", "teeth" };

        public static string Person(Random r) => A[r.Next(A.Length)] + B[r.Next(B.Length)];
        public static string Tribe(Random r) => Tribe1[r.Next(Tribe1.Length)] + Tribe2[r.Next(Tribe2.Length)];
    }

    public static class RuinRules
    {
        /// <summary>Default globs for blocks that mark old ruins in vanilla world generation.</summary>
        public static readonly string[] DefaultRuinBlocks =
        {
            "game:*cobblestone*", "game:*brick*", "game:*aged*", "game:*mossy*", "game:*ruined*", "game:*rusty*", "game:*crackedbrick*",
        };

        /// <summary>Picks the densest cell of ruin blocks. Input: (dx, dz) offsets of ruin blocks found. Returns null if too few.</summary>
        public static (int dx, int dz)? BestCell(IEnumerable<(int dx, int dz)> hits, int cellSize = 12, int minHits = 12)
        {
            var counts = new Dictionary<(int, int), int>();
            foreach (var (dx, dz) in hits)
            {
                var key = ((int)Math.Floor(dx / (double)cellSize), (int)Math.Floor(dz / (double)cellSize));
                counts[key] = counts.TryGetValue(key, out var n) ? n + 1 : 1;
            }
            if (counts.Count == 0) return null;
            var best = counts.OrderByDescending(kv => kv.Value).First();
            if (best.Value < minHits) return null;
            return (best.Key.Item1 * cellSize + cellSize / 2, best.Key.Item2 * cellSize + cellSize / 2);
        }
    }
}
