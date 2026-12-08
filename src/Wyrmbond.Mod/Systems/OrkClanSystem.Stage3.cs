using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;
using Wyrmbond.Core;
using Wyrmbond.Core.Crafting;
using Wyrmbond.Mod.Behaviors;
using Wyrmbond.Mod.Crafting;

namespace Wyrmbond.Mod.Systems
{
    /// <summary>
    /// Stage 3: the forges. A clan plans what it needs (tools first, then a firestarter, then ingots of every metal it has
    /// ore for) over the server's real recipes, and its smiths do every step on the game's own blocks: stones knapped on a
    /// knapping surface, clay shaped voxel by voxel on a clay form, pots fired in a pit kiln, firewood burned to charcoal in a
    /// charcoal pit, ore melted in a crucible on a firepit and poured into molds, iron ore fed to a bloomery. The game's
    /// blocks decide what comes out. Adapted from the Holy Order mod's smiths (same author), so both factions craft alike.
    /// Inputs come from the clan's piles (and what other orks carry); outputs go back onto the piles.
    /// </summary>
    public partial class OrkClanSystem
    {
        OrkRecipeBook book;
        RecipePlanner planner;
        OrkRecipeBook Book => book ??= new OrkRecipeBook(sapi, cfgf);
        RecipePlanner Planner => planner ??= new RecipePlanner(Book, Cfg.ForgeMethods) { MaxExpansions = 3000 };

        static readonly FieldInfo KilnStageField = typeof(BlockEntityPitKiln).GetField("currentBuildStage", BindingFlags.Instance | BindingFlags.NonPublic);
        static readonly MethodInfo KilnSelective = typeof(BlockEntityPitKiln).GetMethod("updateSelectiveElements", BindingFlags.Instance | BindingFlags.NonPublic);
        static readonly FieldInfo BloomeryInv = typeof(BlockEntityBloomery).GetField("bloomeryInv", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        static readonly FieldInfo KnapRecipeField = typeof(BlockEntityKnappingSurface).GetField("selectedRecipeId", BindingFlags.Instance | BindingFlags.NonPublic);
        static readonly MethodInfo ClaySelect = typeof(BlockEntityClayForm).GetMethod("setSelectedRecipe", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        public class ForgeTask
        {
            public int Id;
            /// <summary>gather, craft, firepit, collect, fetch</summary>
            public string Kind;
            public PlanStep Step;
            public long Worker;
            public bool Done, Failed;
            public int Phase;
            public float Timer, Wait, Ignite, Pour;
            public int Times = 1, Made;
            public BlockPos Pos, Station, Mold;
            public ItemStack Crucible;
            public string Glob;
            public int Qty;
            public long[] Fire;
            public double StartedMs, TargetSince, TargetDist;
            public long TargetKey;
        }

        partial class ClanRuntime
        {
            public List<ForgeTask> Forge = new();
            public double LastForgePlanMs = -1e9;
            public int NextTaskId;
            public string ForgeNote, ForgeWhy;
            public HashSet<string> SurfaceFinds;
            /// <summary>Gather targets a smith couldn't reach, and when; skipped for 10 minutes, then tried again.</summary>
            public Dictionary<long, double> ForgeSkip = new();
            public double SurfaceSurveyMs = -1e9;
        }

        // ======================= planning =======================
        void Stage3Tick(ClanState clan, ClanRuntime rt, List<Entity> members)
        {
            if (!Cfg.EnableForges || clan.Population < S.ForgeAtPopulation || Book.Count == 0) return;
            rt.Forge.RemoveAll(t => t.Done || (t.Failed && (t.Worker == 0 || !IsWorkingOn(t))));
            // A smith pulled off its step (called home, sent raiding, timed out, died, unloaded) frees the step for another.
            foreach (var t in rt.Forge)
                if (t.Worker != 0 && !t.Done && !t.Failed && !IsWorkingOn(t))
                {
                    t.Worker = 0;
                    // A gather target its smith gave up on (couldn't reach it) isn't tried again.
                    if (t.Kind == "gather") t.Pos = null; // the next smith picks its own target
                }

            // Fires that have burned out wait to be opened.
            double now = NowDays;
            foreach (var f in clan.Fires)
                if (f[4] / 100.0 <= now && !rt.Forge.Any(t => t.Kind == "collect" && t.Fire == f))
                    Enqueue(rt, new ForgeTask { Kind = "collect", Fire = f });

            if (!rt.Forge.Any(t => t.Kind != "collect" && t.Kind != "fetch") && NowMs - rt.LastForgePlanMs > 30000)
            {
                rt.LastForgePlanMs = NowMs;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                PlanForge(clan, rt, members);
                Gov?.Spent(sw.Elapsed.TotalMilliseconds);
            }

            // Smiths: a share of the idle adults.
            var adults = members.Select(e => e.GetBehavior<EntityBehaviorClansman>()).Where(b => b != null && !b.IsYoung(NowDays, S.GrowUpDays)).ToList();
            int want = Math.Max(1, (int)Math.Round(adults.Count * S.SmithShare));
            int working = adults.Count(b => b.Job == ClanJob.Forge);
            var idle = adults.Where(b => !b.Busy && b.Carried == null).ToList();
            var next = NextTask(rt);
            rt.ForgeWhy = next == null
                ? (rt.Forge.Any(t => t.Worker != 0) ? null : rt.Forge.Count > 0 ? "next step waits on an earlier one" : null)
                : working >= want ? $"next step ({Label(next)}) waits: {working} of {want} smiths already busy"
                : idle.Count == 0 ? $"next step ({Label(next)}) waits: no idle adult ({adults.Count} adults all at other work)"
                : null;
            foreach (var m in idle)
            {
                if (working >= want) break;
                var task = NextTask(rt);
                if (task == null) break;
                task.Worker = m.entity.EntityId;
                task.StartedMs = NowMs;
                m.Assign(ClanJob.Forge, targetId: task.Id);
                working++;
            }
        }

        string Label(ForgeTask t) => t.Kind switch
        {
            "gather" => $"gather {t.Glob?.Replace("game:", "")} ({(t.Worker != 0 && sapi.World.GetEntityById(t.Worker) is Entity w ? OrkPack.Of(w).Count(t.Glob) : 0)}/{t.Qty}, {t.Made} broken, " +
                (t.Pos != null && sapi.World.GetEntityById(t.Worker) is Entity w2 ? $"target {sapi.World.BlockAccessor.GetBlock(t.Pos).Code.Path} {Math.Sqrt(t.Pos.DistanceSqTo(w2.Pos.X, w2.Pos.Y, w2.Pos.Z)):0} m away)" : "no target)"),
            "craft" => (t.Step as CraftStep)?.Recipe.Method + " " + (t.Step as CraftStep)?.Recipe.OutputKey.Replace("game:", ""),
            _ => t.Kind,
        };

        bool IsWorkingOn(ForgeTask t)
        {
            var e = sapi.World.GetEntityById(t.Worker);
            var m = e?.GetBehavior<EntityBehaviorClansman>();
            return m != null && e.Alive && m.Job == ClanJob.Forge && m.TargetEntityId == t.Id;
        }

        static void Enqueue(ClanRuntime rt, ForgeTask t)
        {
            t.Id = ++rt.NextTaskId;
            rt.Forge.Add(t);
        }

        /// <summary>Gathers and collections can run side by side; a craft waits until everything planned before it is done.</summary>
        static ForgeTask NextTask(ClanRuntime rt)
        {
            for (int i = 0; i < rt.Forge.Count; i++)
            {
                var t = rt.Forge[i];
                if (t.Worker != 0 || t.Done || t.Failed) continue;
                if (t.Kind is "collect" or "fetch" or "gather") return t;
                if (rt.Forge.Take(i).All(p => p.Done || p.Kind is "collect" or "fetch")) return t;
                return null;
            }
            return null;
        }

        /// <summary>Everything the clan has on hand: its piles and what its loaded orks carry.</summary>
        Dictionary<string, int> ClanHave(ClanState clan, List<Entity> members)
        {
            var have = StockCounts(clan);
            foreach (var e in members)
                foreach (var st in OrkPack.Of(e).All())
                {
                    string k = st.Collectible.Code.ToString();
                    have[k] = (have.TryGetValue(k, out int n) ? n : 0) + st.StackSize;
                }
            return have;
        }

        void PlanForge(ClanState clan, ClanRuntime rt, List<Entity> members)
        {
            var have = ClanHave(clan, members);
            int Have(string glob) => have.Where(kv => Glob.Match(glob, kv.Key)).Sum(kv => kv.Value);

            UpdatePickTier(clan, members);
            rt.ForgeNote = null;
            // Plan only with stone the clan can really get: stock, the ground near camp, or anything once it has a mine.
            if (clan.MineOpen) Book.PileAvailable = null;
            else
            {
                var avail = new HashSet<string>(SurfaceFinds(clan, rt));
                foreach (var kv in have) if (kv.Value > 0) avail.Add(kv.Key);
                Book.PileAvailable = avail;
            }

            // Firepits first: each one is dry grass and firewood laid stage by stage.
            int pits = ForgeRules.Spots(ForgeStation.Firepit, clan.Population, S);
            for (int i = 0; i < pits; i++)
            {
                var spot = ForgeSpot(clan, ForgeStation.Firepit, i);
                if (spot == null) continue;
                var b = sapi.World.BlockAccessor.GetBlock(spot);
                if (b is BlockFirepit fp && fp.Stage >= 5 || sapi.World.BlockAccessor.GetBlockEntity(spot) is BlockEntityFirepit) continue;
                // Plan both before queueing either, so a half plan doesn't sit in the queue.
                var probe = new ClanRuntime();
                if (PlanInto(probe, "game:firewood", 4, have) && PlanInto(probe, "game:drygrass", 1, have))
                {
                    PlanInto(rt, "game:firewood", 4, have);
                    PlanInto(rt, "game:drygrass", 1, have);
                    Enqueue(rt, new ForgeTask { Kind = "firepit", Station = spot });
                    rt.ForgeNote = "building a firepit";
                    return;
                }
                // Can't lay a firepit yet (firewood needs an axe): make tools first.
                rt.ForgeNote = "can't lay a firepit yet (no firewood or dry grass plan)";
                break;
            }

            var metals = Book.FirepitOres.Where(kv => kv.Value.Any(o => Have(o) > 0)).Select(kv => kv.Key).ToList();
            if (Have("game:ore-*iron*") > 0 || Have("game:nugget-*iron*") > 0) metals.Add("iron");
            var goals = ForgeRules.Goals(clan.Population, Have, metals, S);
            string blocked = rt.ForgeNote;
            foreach (var (key, wantCount) in goals.Take(4))
            {
                string goal = key == "game:ingot-iron" ? "game:ironbloom" : key;
                if (PlanInto(rt, goal, 1, have)) { rt.ForgeNote = $"making {goal.Replace("game:", "")} (want {wantCount}, have {Have(key)})"; return; }
            }
            rt.ForgeNote = (goals.Count == 0 ? "has all it wants" : "can't make " + string.Join(", ", goals.Take(4).Select(g => g.Key.Replace("game:", ""))) + " yet") +
                (blocked != null && blocked.StartsWith("can't lay") ? "; " + blocked : "");
        }

        /// <summary>What lies loose on the ground near camp (by the item it drops), surveyed every 5 minutes.</summary>
        HashSet<string> SurfaceFinds(ClanState clan, ClanRuntime rt)
        {
            if (rt.SurfaceFinds != null && NowMs - rt.SurfaceSurveyMs < 300000) return rt.SurfaceFinds;
            rt.SurfaceSurveyMs = NowMs;
            var found = new HashSet<string>();
            int r = S.SurfaceGatherRadius;
            var c = new BlockPos((int)clan.X, (int)clan.Y, (int)clan.Z, clan.Dimension);
            sapi.World.BlockAccessor.WalkBlocks(c.AddCopy(-r, -10, -r), c.AddCopy(r, 12, r), (b, x, y, z) =>
            {
                if (b.Id == 0 || !b.Code.Path.StartsWith("loose") || b.Drops == null) return;
                foreach (var d in b.Drops) if (d?.ResolvedItemstack != null) found.Add(d.ResolvedItemstack.Collectible.Code.ToString());
            });
            return rt.SurfaceFinds = found;
        }

        bool PlanInto(ClanRuntime rt, string key, int qty, Dictionary<string, int> have)
        {
            var steps = Planner.Plan(key, qty, have);
            if (steps == null) return false;
            foreach (var st in steps)
            {
                if (st is GatherStep g) Enqueue(rt, new ForgeTask { Kind = "gather", Step = g, Glob = g.MatchKey, Qty = g.Quantity });
                else if (st is CraftStep c) Enqueue(rt, new ForgeTask { Kind = "craft", Step = c, Times = Math.Max(1, Math.Min(c.Times, c.Recipe.MaxBatch)) });
            }
            return true;
        }

        BlockPos ForgeSpot(ClanState clan, ForgeStation kind, int i)
        {
            var (dx, dz) = ForgeRules.Spot(kind, i, S);
            return Ground((int)Math.Floor(clan.X) + dx, (int)Math.Floor(clan.Z) + dz, clan.Dimension);
        }

        BlockPos FreeSpot(ClanState clan, ForgeStation kind)
        {
            var ba = sapi.World.BlockAccessor;
            for (int i = 0; i < 64; i++)
            {
                var p = ForgeSpot(clan, kind, i);
                if (p == null) continue;
                var below = p.DownCopy();
                if (ba.GetBlockEntity(below) != null || ba.GetBlockEntity(p) != null) continue; // in use
                if (clan.Fires.Any(f => Math.Abs(f[0] - p.X) <= 1 && Math.Abs(f[2] - p.Z) <= 1)) continue;
                return p;
            }
            return null;
        }

        // ======================= working =======================
        void WorkForge(EntityBehaviorClansman m, ClanState clan, float dt)
        {
            var rt = Rt(clan);
            var t = rt.Forge.FirstOrDefault(x => x.Id == m.TargetEntityId);
            if (t == null || t.Done || t.Failed) { StorePack(m, clan, dt, finishWhenEmpty: true); return; }
            bool? r;
            try
            {
                r = t.Kind switch
                {
                    "gather" => Gather(m, clan, t, dt),
                    "craft" => Craft(m, clan, t, dt),
                    "firepit" => BuildFirepit(m, clan, t, dt),
                    "collect" => Collect(m, clan, t, dt),
                    "fetch" => Fetch(m, clan, t.Glob, t.Qty),
                    _ => false,
                };
            }
            catch (Exception ex)
            {
                // A bug in one step fails that step (logged once per 5 min), instead of throwing every tick.
                Fail(clan, t, $"error on {Label(t)}: {ex.GetType().Name}: {ex.Message}");
                sapi.Logger.Debug("[wyrmbond] forge step error: {0}", ex);
                r = false;
            }
            if (r == null) return;
            if (r == false) { t.Failed = true; t.Worker = 0; rt.LastForgePlanMs = NowMs - 20000; m.Finish(); return; }
            t.Done = true;
            clan.ItemsMade += t.Kind == "craft" ? t.Times : 0;
            if (t.Kind == "fetch") { m.Finish(); return; }
            // Done: everything carried goes back to the piles (the next step's smith fetches it from there).
            m.Assign(ClanJob.Forge, targetId: -1);
        }

        readonly Dictionary<string, double> failLogged = new();

        void Fail(ClanState clan, ForgeTask t, string why)
        {
            Rt(clan).ForgeNote = why;
            string key = clan.Id + why;
            if (!failLogged.TryGetValue(key, out var at) || NowMs - at > 300000)
            {
                failLogged[key] = NowMs;
                sapi.Logger.Notification("[wyrmbond] {0} forge: {1}", clan.Name, why);
            }
        }

        /// <summary>Puts what an ork carries onto the stockpile; things the game can't pile stay in its pack for a smith to take.</summary>
        void StorePack(EntityBehaviorClansman m, ClanState clan, float dt, bool finishWhenEmpty)
        {
            var pack = OrkPack.Of(m.entity);
            var slot = pack.Slots.FirstOrDefault(s => !s.Empty && Piles.CanPile(s.Itemstack));
            if (slot == null) { if (finishWhenEmpty) m.Finish(); return; }
            var rt = Rt(clan);
            var spot = StockSpot(clan, rt, slot.Itemstack);
            if (spot == null) { m.Finish(); return; }
            if (!Reach(m, Center(spot), 2.5, Cfg.WorkSpeed)) return;
            // Only what the game can pile goes onto the stockpile. Logs and the like stay in the pack, where a smith who
            // needs them takes them from this ork (setting a log down as a block would hide it from the stock).
            int put = Piles.Put(sapi.World, spot, slot.Itemstack);
            if (put > 0)
            {
                slot.Itemstack.StackSize -= put;
                if (slot.Itemstack.StackSize <= 0) slot.Itemstack = null;
                pack.Save();
                if (!clan.Piles.Any(a => a[0] == spot.X && a[1] == spot.Y && a[2] == spot.Z)) clan.Piles.Add(new[] { spot.X, spot.Y, spot.Z });
            }
            else m.Finish();
        }

        /// <summary>
        /// Gets qty of an item into the ork's pack: from the piles, else from another ork of the clan who carries it.
        /// null = on the way, true = has it, false = nobody has it.
        /// </summary>
        bool? Fetch(EntityBehaviorClansman m, ClanState clan, string glob, int qty)
        {
            var pack = OrkPack.Of(m.entity);
            int have = pack.Count(glob);
            if (have >= qty) return true;
            BlockPos pile = null; double best = double.MaxValue;
            foreach (var a in clan.Piles)
            {
                var p = new BlockPos(a[0], a[1], a[2], clan.Dimension);
                var st = Piles.Contents(sapi.World, p, out int n);
                if (st == null || n <= 0 || !OrkPack.Matches(st, glob)) continue;
                double d = p.DistanceSqTo(m.entity.Pos.X, m.entity.Pos.Y, m.entity.Pos.Z);
                if (d < best) { best = d; pile = p; }
            }
            if (pile != null)
            {
                if (!Reach(m, Center(pile), 2.5, Cfg.WorkSpeed)) return null;
                var got = Piles.Take(sapi.World, pile, s => OrkPack.Matches(s, glob), qty - have);
                if (got != null)
                {
                    var left = pack.Give(got);
                    if (left != null) Piles.Put(sapi.World, pile, left);
                }
                return null;
            }
            // Someone else carries it: walk over and take it from them.
            var holder = LoadedMembers(clan).FirstOrDefault(e => e != m.entity && OrkPack.Of(e).Count(glob) > 0);
            if (holder == null) return false;
            if (!Reach(m, holder.Pos.XYZ, 2, Cfg.WorkSpeed, pathfind: false)) return null;
            foreach (var st in OrkPack.Of(holder).Take(glob, qty - have))
            {
                var left = pack.Give(st);
                if (left != null) OrkPack.Of(holder).Give(left);
            }
            return null;
        }

        // ---------------- gathering ----------------
        bool? Gather(EntityBehaviorClansman m, ClanState clan, ForgeTask t, float dt)
        {
            var pack = OrkPack.Of(m.entity);
            if (pack.Count(t.Glob) >= t.Qty) return true;
            Book.PileAvailable = null;
            string kind = Book.GatherKindFor(t.Glob);
            var have = StockCounts(clan).Where(kv => Glob.Match(t.Glob, kv.Key)).Sum(kv => kv.Value);
            switch (kind)
            {
                case "pile":
                {
                    // Done if the piles hold enough. Otherwise pick it up off the ground the way a player starts out: loose
                    // stones, flints and surface ores near camp, broken by hand for whatever the game drops. Beyond that, the mine.
                    if (have + pack.Count(t.Glob) >= t.Qty) return true;
                    if (t.Pos == null || sapi.World.BlockAccessor.GetBlock(t.Pos).Id == 0)
                    {
                        var around = new BlockPos((int)clan.X, (int)clan.Y, (int)clan.Z, clan.Dimension);
                        t.Pos = FindNear(around, S.SurfaceGatherRadius, b => b.Code.Path.StartsWith("loose") && DropsMatch(b, t.Glob), Skip(clan));
                        if (t.Pos == null) { Fail(clan, t, "waiting on the mine for " + t.Glob.Replace("game:", "")); return false; }
                    }
                    var r = DigInto(m, t, t.Pos, dt, null);
                    if (r != null) t.Pos = null;
                    // Counts blocks broken (or given up), not ticks: before 0.5.10 every tick counted and the step failed in seconds.
                    if (r != null && ++t.Made > 200) { Fail(clan, t, "can't pick up enough " + t.Glob.Replace("game:", "")); return false; }
                    return null;
                }
                case "wood":
                {
                    if (have + pack.Count(t.Glob) >= t.Qty) return true;
                    var rt = Rt(clan);
                    t.Pos ??= rt.Logs.OrderBy(p => p.DistanceSqTo(m.entity.Pos.X, m.entity.Pos.Y, m.entity.Pos.Z)).FirstOrDefault();
                    if (t.Pos == null) { Fail(clan, t, "no trees to fell"); return false; }
                    var b = sapi.World.BlockAccessor.GetBlock(t.Pos);
                    if (!Glob.MatchAny(Cfg.ChoppableLogs, b.Code.ToString())) { rt.Logs.Remove(t.Pos); t.Pos = null; return null; }
                    var r = DigInto(m, t, t.Pos, dt, null);
                    if (r == true) { rt.Logs.Remove(t.Pos); t.Pos = null; }
                    return r == false ? false : null;
                }
                case "sticks":
                {
                    // Strip leaves near the trees the clan knows: they drop sticks (and saplings) as for a player's bare hands.
                    if (t.Pos == null)
                    {
                        // Low leaves only (bushes, the lowest branches): crowns are out of an ork's reach.
                        // Blocks whose drops include sticks (branchy leaves, bushes, loose sticks) first; any low leaves otherwise.
                        var at = new BlockPos((int)clan.X, (int)clan.Y, (int)clan.Z, clan.Dimension);
                        t.Pos = FindNear(at, S.SurfaceGatherRadius, b => (b.BlockMaterial == EnumBlockMaterial.Leaves || b.Code.Path.StartsWith("loose")) && DropsMatch(b, t.Glob), Skip(clan), LowEnough)
                            ?? FindNear(at, S.SurfaceGatherRadius, b => b.BlockMaterial == EnumBlockMaterial.Leaves, Skip(clan), LowEnough);
                        if (t.Pos == null) { Fail(clan, t, "no leaves for sticks"); return false; }
                    }
                    var r = DigInto(m, t, t.Pos, dt, null);
                    if (r != null) t.Pos = null;
                    if (r != null && ++t.Made > 400) { Fail(clan, t, "not enough sticks"); return false; }
                    return null;
                }
                case "fiber":
                {
                    // Grass cut with a knife gives dry grass; bare hands give nothing.
                    var knife = pack.Find("game:knife-*");
                    if (knife == null)
                    {
                        var f = Fetch(m, clan, "game:knife-*", 1);
                        if (f == false) { Fail(clan, t, "no knife to cut grass"); return false; }
                        return null;
                    }
                    if (t.Pos == null)
                    {
                        t.Pos = FindNear(m.entity.Pos.AsBlockPos, 24, b => b.Code.Path.StartsWith("tallgrass-"), Skip(clan));
                        if (t.Pos == null) { Fail(clan, t, "no tall grass"); return false; }
                    }
                    var r = DigInto(m, t, t.Pos, dt, EnumTool.Knife);
                    if (r != null) t.Pos = null;
                    if (r != null && ++t.Made > 400) { Fail(clan, t, "not enough grass"); return false; }
                    return null;
                }
            }
            Fail(clan, t, "doesn't know how to get " + t.Glob);
            return false;
        }

        HashSet<long> Skip(ClanState clan)
        {
            var rt = Rt(clan);
            foreach (var k in rt.ForgeSkip.Where(kv => NowMs - kv.Value > 600000).Select(kv => kv.Key).ToList()) rt.ForgeSkip.Remove(k);
            return new HashSet<long>(rt.ForgeSkip.Keys);
        }

        static bool DropsMatch(Block b, string glob) =>
            b.Drops != null && b.Drops.Any(d => d?.ResolvedItemstack != null && OrkPack.Matches(d.ResolvedItemstack, glob));

        BlockPos FindNear(BlockPos around, int r, System.Func<Block, bool> match, HashSet<long> skip = null, System.Func<IBlockAccessor, BlockPos, bool> posOk = null)
        {
            var ba = sapi.World.BlockAccessor;
            BlockPos best = null; int bestD = int.MaxValue;
            ba.WalkBlocks(around.AddCopy(-r, -6, -r), around.AddCopy(r, 10, r), (b, x, y, z) =>
            {
                if (b.Id == 0 || !match(b)) return;
                int d = (x - around.X) * (x - around.X) + (z - around.Z) * (z - around.Z) + (y - around.Y) * (y - around.Y);
                if (d >= bestD) return;
                var p = new BlockPos(x, y, z, around.dimension);
                if (skip != null && skip.Contains(p.Key())) return;
                if (posOk != null && !posOk(ba, p)) return;
                bestD = d; best = p;
            });
            return best;
        }

        /// <summary>A block an ork can reach standing on the ground: solid footing within 3 blocks below it.</summary>
        static bool LowEnough(IBlockAccessor ba, BlockPos p)
        {
            for (int dy = 1; dy <= 3; dy++)
            {
                var b = ba.GetBlock(p.DownCopy(dy));
                if (b.BlockMaterial is EnumBlockMaterial.Leaves) continue;
                if (b.SideSolid[BlockFacing.UP.Index]) return true;
            }
            return false;
        }

        /// <summary>The best tool in the pack for a block, and how fast it cuts.</summary>
        (ItemSlot slot, float speed, int tier) BestTool(Entity e, Block b)
        {
            ItemSlot best = null; float speed = 1; int tier = 0;
            foreach (var s in OrkPack.Of(e).Slots)
            {
                if (s.Empty || s.Itemstack.Collectible.Tool == null) continue;
                // The tool's listed speed for this material (GetMiningSpeed needs a player and a block selection; with
                // none it threw a NullReferenceException every tick in 0.5.10).
                float sp = 1;
                var speeds = s.Itemstack.Collectible.MiningSpeed;
                if (speeds != null && speeds.TryGetValue(b.BlockMaterial, out var v)) sp = v;
                if (sp > speed) { speed = sp; best = s; }
                if (s.Itemstack.Collectible.Tool == EnumTool.Pickaxe) tier = Math.Max(tier, s.Itemstack.Collectible.ToolTier);
            }
            return (best, speed, tier);
        }

        /// <summary>Breaks a block with the best tool it carries, drops into its pack (tool-only drops only with that tool). null while working.</summary>
        bool? DigInto(EntityBehaviorClansman m, ForgeTask t, BlockPos pos, float dt, EnumTool? needTool)
        {
            var ba = sapi.World.BlockAccessor;
            var b = ba.GetBlock(pos);
            if (b.Id == 0 || b.IsLiquid()) return true;
            if (t.TargetSince == 0 || t.TargetKey != pos.Key()) { t.TargetKey = pos.Key(); t.TargetSince = NowMs; t.TargetDist = Math.Sqrt(pos.DistanceSqTo(m.entity.Pos.X, m.entity.Pos.Y, m.entity.Pos.Z)); }
            if (!Reach(m, Center(pos), 2.4, Cfg.WorkSpeed))
            {
                // 40 s plus 1.5 s a block of the walk: a smith sent 56 m off was given up on mid-walk before 0.5.16.
                double allow = 40000 + t.TargetDist * 1500;
                if (NowMs - t.TargetSince > allow)
                {
                    var wc = Get(m.WorkClanId);
                    Rt(wc).ForgeSkip[pos.Key()] = NowMs; t.TargetSince = 0;
                    Fail(wc, t, $"couldn't reach {b.Code.Path} at {pos.X} {pos.Y} {pos.Z} in {allow / 1000:0} s (stood {Math.Sqrt(pos.DistanceSqTo(m.entity.Pos.X, m.entity.Pos.Y, m.entity.Pos.Z)):0} m off)");
                    return false;
                }
                return null;
            }
            var (tool, speed, tier) = BestTool(m.entity, b);
            if (b.GetRequiredMiningTier(sapi.World, pos) > tier) return false;
            Face(m.entity, pos);
            Swing(m.entity);
            t.Timer += dt;
            if (t.Timer < MinePlanner.DigSeconds(b.Resistance, S) / Math.Max(1, speed) || !TakeToken()) return null;
            t.Timer = 0;
            LogOwnership(Get(m.WorkClanId), pos, b);
            var drops = new List<ItemStack>(b.GetDrops(sapi.World, pos, null) ?? Array.Empty<ItemStack>());
            if (needTool != null && b.Drops != null)
                foreach (var d in b.Drops)
                    if (d?.Tool == needTool && d.ResolvedItemstack != null) { var st = d.GetNextItemStack(); if (st != null) drops.Add(st); }
            ba.SetBlock(0, pos);
            ba.TriggerNeighbourBlockUpdate(pos);
            var slot = needTool != null ? OrkPack.Of(m.entity).Find("game:" + needTool.Value.ToString().ToLowerInvariant() + "-*") : tool;
            if (slot?.Itemstack != null && slot.Itemstack.Collectible.GetMaxDurability(slot.Itemstack) > 0)
            {
                slot.Itemstack.Collectible.DamageItem(sapi.World, m.entity, slot, 1);
                OrkPack.Of(m.entity).Save();
            }
            foreach (var d in drops.Where(d => d != null && d.StackSize > 0))
            {
                var left = OrkPack.Of(m.entity).Give(d);
                if (left != null) sapi.World.SpawnItemEntity(left, Center(pos));
            }
            return true;
        }

        // ---------------- crafting ----------------
        bool? Craft(EntityBehaviorClansman m, ClanState clan, ForgeTask t, float dt)
        {
            var c = (CraftStep)t.Step;
            var o = c.Recipe;
            var pack = OrkPack.Of(m.entity);
            if (t.Phase == 0)
            {
                // Fetch every input (and tool) from the piles or from whoever carries it.
                foreach (var ing in o.Inputs)
                {
                    int need = ing.IsTool ? 1 : ing.Quantity * t.Times;
                    if (pack.Count(ing.MatchKey) >= need) continue;
                    var f = Fetch(m, clan, ing.MatchKey, need);
                    if (f == null) return null;
                    if (f == false) { Fail(clan, t, "missing " + ing.MatchKey.Replace("game:", "")); return false; }
                }
                t.Phase = 1;
                return null;
            }
            switch (o.Method)
            {
                case "grid": return Grid(m, t, o, dt);
                case "knap": return Book.KnapById.TryGetValue(o.Id, out var kr) ? Knap(m, t, kr, dt) : false;
                case "clayform": return Book.ClayById.TryGetValue(o.Id, out var cr) ? ClayForm(m, t, cr, dt) : false;
                case "kiln": return PitKiln(m, clan, t, o, dt);
                case "charcoal": return CharcoalPit(m, clan, t, dt);
                case "foundry": return Cast(m, clan, t, o, dt);
                case "bloomery": return Bloomery(m, clan, t, o, dt);
            }
            return false;
        }

        bool? Grid(EntityBehaviorClansman m, ForgeTask t, RecipeOption o, float dt)
        {
            var pack = OrkPack.Of(m.entity);
            if (t.Phase == 1)
            {
                foreach (var ing in o.Inputs)
                    if (pack.Count(ing.MatchKey) < (ing.IsTool ? 1 : ing.Quantity * t.Times)) return false;
                foreach (var ing in o.Inputs)
                {
                    if (ing.IsTool)
                    {
                        var ts = pack.Find(ing.MatchKey);
                        if (ts?.Itemstack != null && ts.Itemstack.Collectible.GetMaxDurability(ts.Itemstack) > 1) ts.Itemstack.Collectible.DamageItem(sapi.World, m.entity, ts, 1);
                        continue;
                    }
                    pack.Take(ing.MatchKey, ing.Quantity * t.Times);
                }
                pack.Save();
                t.Timer = (float)Math.Max(3, o.LabourSeconds * t.Times);
                t.Phase = 2;
                return null;
            }
            Swing(m.entity);
            t.Timer -= dt;
            if (t.Timer > 0) return null;
            foreach (var st in Book.WorkById[o.Id].Outputs)
                for (int i = 0; i < t.Times; i++) { var left = pack.Give(st.Clone()); if (left != null) sapi.World.SpawnItemEntity(left, m.entity.Pos.XYZ); }
            return true;
        }

        /// <summary>An open spot beside the ork on solid ground, for a work block.</summary>
        BlockPos SpotBeside(Entity e)
        {
            var ba = sapi.World.BlockAccessor;
            var here = e.Pos.AsBlockPos;
            foreach (var f in BlockFacing.HORIZONTALS)
            {
                var p = here.AddCopy(f);
                if (ba.GetBlock(p).Replaceable < 6000 || ba.GetBlock(p).IsLiquid()) continue;
                if (ba.GetBlock(p.DownCopy()).SideSolid[BlockFacing.UP.Index]) return p;
            }
            return null;
        }

        bool? Knap(EntityBehaviorClansman m, ForgeTask t, KnappingRecipe r, float dt)
        {
            var world = sapi.World; var ba = world.BlockAccessor;
            var pack = OrkPack.Of(m.entity);
            if (t.Pos == null)
            {
                var stone = pack.Slots.FirstOrDefault(s => !s.Empty && r.Ingredient.SatisfiesAsIngredient(s.Itemstack, false));
                if (stone == null || pack.Slots.Where(s => !s.Empty && r.Ingredient.SatisfiesAsIngredient(s.Itemstack, false)).Sum(s => s.StackSize) < 2) return false;
                var spot = SpotBeside(m.entity);
                var surface = world.GetBlock(new AssetLocation("knappingsurface"));
                if (spot == null || surface == null) return false;
                var laid = stone.TakeOut(1);
                pack.Save();
                ba.SetBlock(surface.BlockId, spot);
                if (ba.GetBlockEntity(spot) is not BlockEntityKnappingSurface be) { pack.Give(laid); return false; }
                be.BaseMaterial = laid; be.BaseMaterial.StackSize = 1;
                be.CreateInitialWorkItem();
                KnapRecipeField?.SetValue(be, r.RecipeId);
                be.MarkDirty(true);
                t.Pos = spot;
                t.Timer = Cfg.VoxelStrokeSeconds;
                return null;
            }
            if (ba.GetBlockEntity(t.Pos) is not BlockEntityKnappingSurface ks) return false;
            Face(m.entity, t.Pos);
            t.Timer -= dt;
            if (t.Timer > 0) return null;
            t.Timer = Cfg.VoxelStrokeSeconds;
            Swing(m.entity);
            for (int x = 0; x < 16; x++)
                for (int z = 0; z < 16; z++)
                    if (ks.Voxels[x, z] && !r.Voxels[x, 0, z])
                    {
                        ks.Voxels[x, z] = false;
                        ks.MarkDirty(true);
                        world.PlaySoundAt(new AssetLocation("sounds/player/knap" + (world.Rand.Next(2) + 1)), m.entity, null, true, 12);
                        return null;
                    }
            pack.Give(r.Output.ResolvedItemStack.Clone());
            ba.SetBlock(0, t.Pos);
            t.Pos = null;
            return ++t.Made >= t.Times ? true : null;
        }

        bool? ClayForm(EntityBehaviorClansman m, ForgeTask t, ClayFormingRecipe r, float dt)
        {
            var world = sapi.World; var ba = world.BlockAccessor;
            var pack = OrkPack.Of(m.entity);
            ItemSlot Clay() => pack.Slots.FirstOrDefault(s => !s.Empty && r.Ingredient.SatisfiesAsIngredient(s.Itemstack, false));
            if (t.Pos == null)
            {
                var clay = Clay();
                var spot = SpotBeside(m.entity);
                var form = world.GetBlock(new AssetLocation("clayform"));
                if (clay == null || spot == null || form == null) return false;
                ba.SetBlock(form.BlockId, spot);
                if (ba.GetBlockEntity(spot) is not BlockEntityClayForm cf) return false;
                cf.PutClay(clay);
                pack.Save();
                ClaySelect?.Invoke(cf, new object[] { r.RecipeId });
                cf.MarkDirty(true);
                t.Pos = spot;
                t.Timer = Cfg.VoxelStrokeSeconds;
                return null;
            }
            if (ba.GetBlockEntity(t.Pos) is not BlockEntityClayForm f) return false;
            Face(m.entity, t.Pos);
            t.Timer -= dt;
            if (t.Timer > 0) return null;
            t.Timer = Cfg.VoxelStrokeSeconds;
            for (int y = 0; y < 16; y++)
                for (int x = 0; x < 16; x++)
                    for (int z = 0; z < 16; z++)
                    {
                        bool want = r.Voxels[x, y, z];
                        if (f.Voxels[x, y, z] == want) continue;
                        if (want && f.AvailableVoxels <= 0)
                        {
                            var more = Clay();
                            if (more == null) return false;
                            f.PutClay(more);
                            pack.Save();
                        }
                        f.Voxels[x, y, z] = want;
                        f.AvailableVoxels += want ? -1 : 1;
                        f.MarkDirty(true);
                        Swing(m.entity);
                        world.PlaySoundAt(new AssetLocation("sounds/player/clayform"), m.entity, null, true, 8);
                        return null;
                    }
            pack.Give(r.Output.ResolvedItemstack.Clone());
            ba.SetBlock(0, t.Pos);
            t.Pos = null;
            return ++t.Made >= t.Times ? true : null;
        }

        // ---------------- fire ----------------
        static void MoveSlot(ItemSlot from, ItemSlot to, int qty, IWorldAccessor world)
        {
            var op = new ItemStackMoveOperation(world, EnumMouseButton.Left, 0, EnumMergePriority.DirectMerge, qty);
            from.TryPutInto(to, ref op);
            from.MarkDirty(); to.MarkDirty();
        }

        /// <summary>Holds the firestarter to a block until it catches, the way a player does. null = still trying.</summary>
        bool? HoldFirestarter(EntityBehaviorClansman m, ForgeTask t, BlockPos pos, float dt, Action lightIt = null)
        {
            var pack = OrkPack.Of(m.entity);
            var starter = pack.Find(OrkRecipeBook.Firestarter);
            if (starter == null) return false;
            var ign = sapi.World.BlockAccessor.GetBlock(pos).GetInterface<IIgnitable>(sapi.World, pos);
            if (ign == null || m.entity is not EntityAgent agent) return false;
            t.Ignite += dt;
            Face(m.entity, pos);
            Swing(m.entity);
            var st = ign.OnTryIgniteBlock(agent, pos, t.Ignite);
            if (st == EnumIgniteState.IgniteNow)
            {
                starter.Itemstack.Collectible.DamageItem(sapi.World, m.entity, starter, 1);
                pack.Save();
                if (lightIt != null) lightIt();
                else { EnumHandling h = EnumHandling.PassThrough; ign.OnTryIgniteBlockOver(agent, pos, t.Ignite, ref h); }
                t.Ignite = 0;
                return true;
            }
            if (st is EnumIgniteState.NotIgnitable or EnumIgniteState.NotIgnitablePreventDefault && t.Ignite > 10) return false;
            return null;
        }

        static bool SoundPit(IBlockAccessor ba, BlockPos pos)
        {
            foreach (var face in BlockFacing.HORIZONTALS.Append(BlockFacing.DOWN))
            {
                var b = ba.GetBlock(pos.AddCopy(face));
                if (b.Id == 0 || b.Replaceable >= 5000 || b.IsLiquid() || !b.SideSolid[face.Opposite.Index] || b.CombustibleProps != null) return false;
            }
            return true;
        }

        void LeaveBurning(ClanState clan, BlockPos at, int kind, double hours)
        {
            clan.Fires.Add(new long[] { at.X, at.Y, at.Z, kind, (long)((NowDays + hours / 24.0) * 100) });
        }

        bool? PitKiln(EntityBehaviorClansman m, ClanState clan, ForgeTask t, RecipeOption o, float dt)
        {
            var world = sapi.World; var ba = world.BlockAccessor;
            var pack = OrkPack.Of(m.entity);
            var raw = o.Inputs.First(i => !i.IsTool);
            switch (t.Phase)
            {
                case 1:
                {
                    t.Station ??= FreeSpot(clan, ForgeStation.Kiln);
                    if (t.Station == null) return false;
                    t.Pos = t.Station.DownCopy();
                    if (ba.GetBlock(t.Pos).Id != 0)
                    {
                        var dug = DigInto(m, t, t.Pos, dt, null);
                        if (dug == null) return null;
                        if (dug == false) return false;
                    }
                    if (!SoundPit(ba, t.Pos) || ba.GetBlock(t.Pos.UpCopy()).Replaceable < 6000) { t.Station = null; return false; }
                    t.Phase = 2;
                    return null;
                }
                case 2:
                {
                    if (!Reach(m, Center(t.Station), 2.5, Cfg.WorkSpeed)) return null;
                    var src = pack.Find(raw.MatchKey);
                    var gsBlock = world.GetBlock(new AssetLocation("groundstorage"));
                    if (src == null || gsBlock == null) return false;
                    ba.SetBlock(gsBlock.Id, t.Pos);
                    if (ba.GetBlockEntity(t.Pos) is not BlockEntityGroundStorage gs) return false;
                    gs.DetermineStorageProperties(src);
                    var props = gs.StorageProps;
                    if (props == null) { ba.SetBlock(0, t.Pos); return false; }
                    if (props.Layout == EnumGroundStorageLayout.Quadrants)
                        for (int i = 0; i < 4; i++) { var s = pack.Find(raw.MatchKey); if (s == null) break; MoveSlot(s, gs.Inventory[i], 1, world); }
                    else MoveSlot(src, gs.Inventory[0], Math.Max(1, props.MaxFireable), world);
                    pack.Save();
                    gs.DetermineStorageProperties(null);
                    gs.MarkDirty(true);
                    if (!gs.OnTryCreateKiln()) return false;
                    var kilnBlock = world.Blocks.OfType<BlockPitkiln>().FirstOrDefault();
                    if (kilnBlock == null) return false;
                    var stacks = Enumerable.Range(0, gs.Inventory.Count).Select(i => gs.Inventory[i].Itemstack).ToArray();
                    ba.SetBlock(kilnBlock.Id, t.Pos);
                    if (ba.GetBlockEntity(t.Pos) is not BlockEntityPitKiln pk) return false;
                    for (int i = 0; i < stacks.Length && i < pk.Inventory.Count; i++) pk.Inventory[i].Itemstack = stacks[i];
                    pk.DetermineBuildStages();
                    pk.DetermineStorageProperties(null);
                    t.Phase = 3;
                    t.Wait = 0;
                    return null;
                }
                case 3:
                {
                    if (ba.GetBlockEntity(t.Pos) is not BlockEntityPitKiln pk) return false;
                    t.Wait -= dt;
                    if (t.Wait > 0) return null;
                    t.Wait = (float)S.PlaceSeconds * 2;
                    if (pk.IsComplete) { t.Phase = 4; return null; }
                    int stage = (int)KilnStageField.GetValue(pk);
                    var bs = pk.NextBuildStage;
                    foreach (var mat in bs.Materials)
                    {
                        var want = mat.ItemStack;
                        if (want == null) continue;
                        var src = pack.Slots.FirstOrDefault(s => !s.Empty && s.Itemstack.Equals(world, want, GlobalConstants.IgnoredStackAttributes) && s.StackSize >= want.StackSize);
                        if (src == null) continue;
                        int toMove = want.StackSize;
                        for (int j = 4; j < pk.Inventory.Count && toMove > 0; j++) toMove -= src.TryPutInto(world, pk.Inventory[j], toMove);
                        pack.Save();
                        KilnStageField.SetValue(pk, stage + 1);
                        KilnSelective?.Invoke(pk, null);
                        pk.MarkMeshesDirty();
                        pk.MarkDirty(true);
                        Face(m.entity, t.Pos);
                        Swing(m.entity);
                        return null;
                    }
                    // Short of grass, sticks or firewood: fetch more and come back to the half-built kiln.
                    var need = bs.Materials.FirstOrDefault()?.ItemStack;
                    if (need == null) return false;
                    var f = Fetch(m, clan, need.Collectible.Code.ToString(), need.StackSize);
                    return f == false ? false : null;
                }
                case 4:
                {
                    if (ba.GetBlockEntity(t.Pos) is not BlockEntityPitKiln pk) return false;
                    if (!Reach(m, Center(t.Station), 2.5, Cfg.WorkSpeed)) return null;
                    var lit = HoldFirestarter(m, t, t.Pos, dt, () => pk.TryIgnite(null));
                    if (lit == null) return null;
                    if (lit == false) return false;
                    LeaveBurning(clan, t.Pos, 1, pk.BurnTimeHours);
                    return true;
                }
            }
            return false;
        }

        /// <summary>Lays a firepit stage by stage: dry grass first, then firewood. Returns the stage reached, or null if short.</summary>
        int? LayFirepit(OrkPack pack, BlockPos pos)
        {
            var world = sapi.World; var ba = world.BlockAccessor;
            var here = ba.GetBlock(pos);
            if (here is BlockFirepit fp)
            {
                if (fp.Stage >= 5) return 5;
                var wood = pack.Find("game:firewood");
                var next = world.GetBlock(fp.CodeWithParts(fp.NextStageCodePart));
                if (wood == null || next == null) return null;
                wood.TakeOut(1); pack.Save();
                ba.ExchangeBlock(next.Id, pos);
                ba.MarkBlockDirty(pos);
                if (next.Sounds != null) world.PlaySoundAt(next.Sounds.Place, pos, 0);
                return (next as BlockFirepit)?.Stage ?? 5;
            }
            var grass = pack.Find("game:drygrass");
            var first = world.GetBlock(new AssetLocation("firepit-construct1"));
            if (grass == null || first == null || here.Replaceable < 6000) return null;
            grass.TakeOut(1); pack.Save();
            ba.SetBlock(first.Id, pos);
            if (first.Sounds != null) world.PlaySoundAt(first.Sounds.Place, pos, 0);
            return 1;
        }

        bool? BuildFirepit(EntityBehaviorClansman m, ClanState clan, ForgeTask t, float dt)
        {
            var pack = OrkPack.Of(m.entity);
            if (t.Phase == 0)
            {
                foreach (var (g, n) in new[] { ("game:drygrass", 1), ("game:firewood", 4) })
                {
                    if (pack.Count(g) >= n) continue;
                    var f = Fetch(m, clan, g, n);
                    if (f == null) return null;
                    if (f == false) return false;
                }
                t.Phase = 1;
                return null;
            }
            if (!Reach(m, Center(t.Station), 2.2, Cfg.WorkSpeed)) return null;
            t.Wait -= dt;
            if (t.Wait > 0) return null;
            t.Wait = (float)S.PlaceSeconds;
            Face(m.entity, t.Station);
            Swing(m.entity);
            var st = LayFirepit(pack, t.Station);
            if (st == null) return false;
            return st >= 5 ? true : null;
        }

        bool? CharcoalPit(EntityBehaviorClansman m, ClanState clan, ForgeTask t, float dt)
        {
            var world = sapi.World; var ba = world.BlockAccessor;
            var pack = OrkPack.Of(m.entity);
            t.Station ??= FreeSpot(clan, ForgeStation.Charcoal);
            if (t.Station == null) return false;
            var spot = t.Station; var top = spot.DownCopy(); var pile = spot.DownCopy(2);
            switch (t.Phase)
            {
                case 1:
                    // Two deep; the earth dug out is kept to seal it with.
                    foreach (var p in new[] { top, pile })
                    {
                        if (ba.GetBlock(p).Id == 0) continue;
                        var r = DigInto(m, t, p, dt, null);
                        if (r == null) return null;
                        if (r == false) return false;
                    }
                    if (!SoundPit(ba, pile)) { t.Station = null; t.Phase = 1; return false; }
                    t.Phase = 2;
                    return null;
                case 2:
                {
                    if (!Reach(m, Center(spot), 2.5, Cfg.WorkSpeed)) return null;
                    var wood = pack.Find("game:firewood");
                    var gsBlock = world.GetBlock(new AssetLocation("groundstorage"));
                    if (wood == null || gsBlock == null) return false;
                    ba.SetBlock(gsBlock.Id, pile);
                    if (ba.GetBlockEntity(pile) is not BlockEntityGroundStorage gs) return false;
                    gs.DetermineStorageProperties(wood);
                    int cap = gs.StorageProps?.StackingCapacity ?? 32;
                    int put = Math.Min(cap, pack.Count("game:firewood") - 5); // four for the firepit, one to turn it into the pit
                    if (put <= 0) { ba.SetBlock(0, pile); return false; }
                    while (put > 0 && pack.Find("game:firewood") is ItemSlot s)
                    {
                        int before = gs.Inventory[0].StackSize;
                        MoveSlot(s, gs.Inventory[0], put, world);
                        int moved = gs.Inventory[0].StackSize - before;
                        if (moved <= 0) break;
                        put -= moved;
                    }
                    pack.Save();
                    gs.DetermineStorageProperties(null);
                    gs.MarkDirty(true);
                    t.Phase = 3;
                    return null;
                }
                case 3:
                {
                    t.Wait -= dt;
                    if (t.Wait > 0) return null;
                    t.Wait = (float)S.PlaceSeconds;
                    if (ba.GetBlock(top) is BlockFirepit fp && fp.Stage >= 4)
                    {
                        var wood = pack.Find("game:firewood");
                        var pitBlock = world.GetBlock(new AssetLocation("charcoalpit"));
                        if (wood == null || pitBlock == null || !BlockFirepit.IsFirewoodPile(world, pile)) return false;
                        wood.TakeOut(1); pack.Save();
                        ba.SetBlock(pitBlock.Id, top);
                        (ba.GetBlockEntity(top) as BlockEntityCharcoalPit)?.Init(null);
                        t.Phase = 4;
                        return null;
                    }
                    if (LayFirepit(pack, top) == null) return false;
                    Face(m.entity, top);
                    Swing(m.entity);
                    return null;
                }
                case 4:
                {
                    var lit = HoldFirestarter(m, t, top, dt);
                    if (lit == null) return null;
                    if (lit == false) return false;
                    t.Phase = 5;
                    return null;
                }
                default:
                {
                    // Seal it with the earth dug from it.
                    var earth = pack.Slots.FirstOrDefault(s => !s.Empty && s.Itemstack.Block != null && s.Itemstack.Block.BlockMaterial is EnumBlockMaterial.Soil or EnumBlockMaterial.Gravel or EnumBlockMaterial.Sand);
                    if (earth == null) { var f = Fetch(m, clan, "game:soil-*", 1); return f == false ? false : null; }
                    if (ba.GetBlock(spot).Replaceable < 6000) return false;
                    ba.SetBlock(earth.Itemstack.Block.BlockId, spot);
                    earth.TakeOut(1); pack.Save();
                    LeaveBurning(clan, top, 2, 18.5);
                    return true;
                }
            }
        }

        bool? Cast(EntityBehaviorClansman m, ClanState clan, ForgeTask t, RecipeOption o, float dt)
        {
            var world = sapi.World; var ba = world.BlockAccessor;
            var pack = OrkPack.Of(m.entity);
            if (t.Station == null)
            {
                for (int i = 0; i < ForgeRules.Spots(ForgeStation.Firepit, clan.Population, S) && t.Station == null; i++)
                {
                    var p = ForgeSpot(clan, ForgeStation.Firepit, i);
                    if (p != null && ba.GetBlockEntity(p) is BlockEntityFirepit fpx && fpx.inputSlot.Empty && fpx.outputSlot.Empty) t.Station = p;
                }
                if (t.Station == null) { Rt(clan).ForgeNote = "no free firepit"; return false; }
            }
            if (ba.GetBlockEntity(t.Station) is not BlockEntityFirepit fp) return false;
            if (!Reach(m, Center(t.Station), 2.2, Cfg.WorkSpeed)) return null;
            var moldIng = o.Inputs.First(i => i.IsTool && i.MatchKey.Contains("mold"));
            var crucibleIng = o.Inputs.First(i => i.IsTool && !i.MatchKey.Contains("mold") && i.MatchKey != OrkRecipeBook.Firestarter);
            var ores = o.Inputs.Where(i => !i.IsTool && !i.MatchKey.Contains("charcoal")).ToList();
            t.Wait += dt;
            switch (t.Phase)
            {
                case 1:
                {
                    var moldSlot = pack.Find(moldIng.MatchKey);
                    var spot = SpotBeside(m.entity);
                    if (moldSlot == null || spot == null) return false;
                    var moldStack = moldSlot.TakeOut(1); pack.Save();
                    ba.SetBlock(moldStack.Block.Id, spot, moldStack);
                    if (ba.GetBlockEntity(spot) is BlockEntityIngotMold im && im.MoldLeft == null) { im.MoldLeft = moldStack.Clone(); im.MarkDirty(true); }
                    t.Mold = spot;
                    t.Phase = 2;
                    return null;
                }
                case 2:
                {
                    var cr = pack.Find(crucibleIng.MatchKey);
                    if (cr == null && fp.inputSlot.Empty) return false;
                    if (cr != null) MoveSlot(cr, fp.inputSlot, 1, world);
                    foreach (var ore in ores)
                    {
                        int left = ore.Quantity;
                        foreach (var dst in fp.otherCookingSlots)
                        {
                            if (left <= 0) break;
                            var src = pack.Find(ore.MatchKey);
                            if (src == null) break;
                            if (!dst.Empty && !OrkPack.Matches(dst.Itemstack, ore.MatchKey)) continue;
                            int before = src.StackSize;
                            MoveSlot(src, dst, left, world);
                            left -= before - (src.Empty ? 0 : src.StackSize);
                        }
                    }
                    pack.Save();
                    t.Wait = 0;
                    t.Phase = 3;
                    return null;
                }
                case 3:
                {
                    if (!TendFire(m, t, fp, "game:charcoal", dt)) return false;
                    if (!fp.outputSlot.Empty && fp.outputSlot.Itemstack.Collectible is BlockSmeltedContainer)
                    {
                        t.Crucible = fp.outputSlot.TakeOutWhole();
                        fp.outputSlot.MarkDirty();
                        t.Phase = 4;
                        return null;
                    }
                    return t.Wait > Cfg.HearthGiveUpSeconds * 2 ? false : null;
                }
                case 4:
                {
                    if (t.Mold == null || ba.GetBlockEntity(t.Mold) is not ILiquidMetalSink sink || t.Crucible?.Collectible is not BlockSmeltedContainer sc)
                    { if (t.Crucible != null) pack.Give(t.Crucible); return false; }
                    Face(m.entity, t.Mold);
                    t.Pour -= dt;
                    if (t.Pour > 0) return null;
                    t.Pour = 0.1f;
                    var contents = sc.GetContents(world, t.Crucible);
                    float temp = sc.GetTemperature(world, t.Crucible);
                    if (contents.Key == null || contents.Value <= 0 || !sink.CanReceive(contents.Key) || temp < 0.8f * contents.Key.Collectible.GetMeltingPoint(world, null, new DummySlot(contents.Key)))
                    {
                        if (contents.Value <= 0) t.Crucible = Emptied(sc) ?? t.Crucible;
                        t.Wait = 0; t.Phase = 5;
                        return null;
                    }
                    int amount = Math.Min(6, contents.Value), offered = amount;
                    sink.ReceiveLiquidMetal(contents.Key, ref amount, temp);
                    int poured = offered - amount;
                    if (poured <= 0) { t.Wait = 0; t.Phase = 5; return null; }
                    t.Crucible.Attributes.SetInt("units", contents.Value - poured);
                    if (contents.Value - poured <= 0) t.Crucible = Emptied(sc) ?? t.Crucible;
                    return null;
                }
                default:
                {
                    if (t.Mold == null) return true;
                    var be = ba.GetBlockEntity(t.Mold);
                    ItemStack[] got = null;
                    if (be is BlockEntityToolMold tm)
                    {
                        if (tm.MetalContent != null && !tm.IsHardened) return t.Wait > Cfg.HearthGiveUpSeconds * 2 ? false : null;
                        if (tm.IsFull || tm.Shattered) got = tm.GetStateAwareMoldedStacks();
                        tm.MetalContent = null; tm.FillLevel = 0; tm.MarkDirty(true);
                        if (!tm.Shattered) pack.Give(new ItemStack(tm.Block));
                    }
                    else if (be is BlockEntityIngotMold im)
                    {
                        if (im.ContentsLeft != null && !im.IsHardenedLeft) return t.Wait > Cfg.HearthGiveUpSeconds * 2 ? false : null;
                        im.IsRightSideSelected = false;
                        var drop = im.GetSelectedStateAwareContents();
                        if (drop != null) got = new[] { drop };
                        im.ContentsLeft = null; im.FillLevelLeft = 0; im.MarkDirty(true);
                        if (!im.ShatteredLeft && im.MoldLeft != null) pack.Give(im.MoldLeft.Clone());
                    }
                    ba.SetBlock(0, t.Mold);
                    t.Mold = null;
                    if (t.Crucible != null) { pack.Give(t.Crucible); t.Crucible = null; }
                    if (got == null) return false;
                    foreach (var g in got) { var left = pack.Give(g); if (left != null) world.SpawnItemEntity(left, m.entity.Pos.XYZ); }
                    sapi.Logger.Notification("[wyrmbond] {0} cast {1}", clan.Name, string.Join(", ", got.Select(g => g.Collectible.Code)));
                    return true;
                }
            }
        }

        ItemStack Emptied(BlockSmeltedContainer sc)
        {
            string code = sc.Attributes?["emptiedBlockCode"].AsString();
            var b = code == null ? null : sapi.World.GetBlock(AssetLocation.Create(code, sc.Code.Domain));
            return b == null ? null : new ItemStack(b);
        }

        bool TendFire(EntityBehaviorClansman m, ForgeTask t, BlockEntityFirepit fp, string fuelKey, float dt)
        {
            var pack = OrkPack.Of(m.entity);
            if (fp.fuelSlot.Empty || fp.fuelSlot.StackSize < 2)
            {
                var fuel = pack.Find(fuelKey) ?? pack.Slots.FirstOrDefault(s => !s.Empty && s.Itemstack.Collectible.CombustibleProps?.BurnDuration > 0 && s.Itemstack.Collectible.Tool == null);
                if (fuel != null) { MoveSlot(fuel, fp.fuelSlot, Math.Min(4, fuel.StackSize), sapi.World); pack.Save(); }
            }
            if (fp.IsBurning || fp.IsSmoldering) { t.Ignite = 0; return true; }
            if (fp.fuelSlot.Empty) return false;
            var lit = HoldFirestarter(m, t, fp.Pos, dt);
            return lit != false;
        }

        bool? Bloomery(EntityBehaviorClansman m, ClanState clan, ForgeTask t, RecipeOption o, float dt)
        {
            var world = sapi.World; var ba = world.BlockAccessor;
            var pack = OrkPack.Of(m.entity);
            if (t.Station == null)
            {
                for (int i = 0; i < ForgeRules.Spots(ForgeStation.Bloomery, clan.Population, S) + 1 && t.Station == null; i++)
                {
                    var p = ForgeSpot(clan, ForgeStation.Bloomery, i);
                    if (p == null) continue;
                    if (ba.GetBlockEntity(p) is BlockEntityBloomery b0 && !b0.IsBurning) t.Station = p;
                    else if (ba.GetBlock(p).Replaceable >= 6000 && pack.Find("game:bloomery-*") != null) t.Station = p;
                }
                if (t.Station == null) return false;
            }
            if (!Reach(m, Center(t.Station), 2.2, Cfg.WorkSpeed)) return null;
            if (ba.GetBlockEntity(t.Station) is not BlockEntityBloomery be)
            {
                // Set the bloomery down (it was made like any other piece).
                var bl = pack.Find("game:bloomery-*");
                if (bl?.Itemstack?.Block == null || ba.GetBlock(t.Station).Replaceable < 6000) return false;
                ba.SetBlock(bl.Itemstack.Block.BlockId, t.Station);
                bl.TakeOut(1); pack.Save();
                return null;
            }
            if (!ba.GetBlock(t.Station.UpCopy()).Code.Path.Contains("bloomerychimney"))
            {
                var ch = pack.Find("game:bloomerychimney*");
                if (ch == null) { var f = Fetch(m, clan, "game:bloomerychimney*", 1); return f == false ? false : null; }
                var chimney = ch.TakeOut(1); pack.Save();
                ba.SetBlock(chimney.Block.Id, t.Station.UpCopy());
                return null;
            }
            var inv = BloomeryInv?.GetValue(be) as InventoryGeneric;
            if (inv == null) return false;
            var fuelSlot = inv[0]; var oreSlot = inv[1]; var outSlot = inv[2];
            if (t.Phase == 1)
            {
                if (be.IsBurning || !outSlot.Empty) return false;
                var ore = o.Inputs.First(i => !i.IsTool && !i.MatchKey.Contains("charcoal"));
                foreach (var src in pack.Slots.Where(s => !s.Empty && OrkPack.Matches(s.Itemstack, ore.MatchKey)).ToList())
                    if (be.CanAdd(src.Itemstack, 1)) MoveSlot(src, oreSlot, Math.Min(src.StackSize, ore.Quantity), world);
                foreach (var src in pack.Slots.Where(s => !s.Empty && OrkPack.Matches(s.Itemstack, "game:charcoal")).ToList())
                {
                    int need = (int)Math.Ceiling(oreSlot.StackSize / 2.0) - fuelSlot.StackSize;
                    if (need > 0 && be.CanAdd(src.Itemstack, 1)) MoveSlot(src, fuelSlot, need, world);
                }
                pack.Save();
                be.MarkDirty(true);
                if (!be.CanIgnite()) return false;
                t.Phase = 2;
                return null;
            }
            var lit = HoldFirestarter(m, t, t.Station, dt);
            if (lit == null) return null;
            if (lit == false || !be.IsBurning) return false;
            LeaveBurning(clan, t.Station, 3, 10.5);
            return true;
        }

        /// <summary>Opens a burned-out kiln, charcoal pit or bloomery and takes what the game made.</summary>
        bool? Collect(EntityBehaviorClansman m, ClanState clan, ForgeTask t, float dt)
        {
            var ba = sapi.World.BlockAccessor;
            var f = t.Fire;
            var pos = new BlockPos((int)f[0], (int)f[1], (int)f[2], clan.Dimension);
            if (!Reach(m, Center(pos), 2.5, Cfg.WorkSpeed)) return null;
            var pack = OrkPack.Of(m.entity);
            switch (f[3])
            {
                case 1:
                    if (ba.GetBlockEntity(pos) is BlockEntityPitKiln) return true; // not done yet; asked again later
                    if (ba.GetBlockEntity(pos) is BlockEntityGroundStorage gs)
                        for (int i = 0; i < gs.Inventory.Count; i++)
                        {
                            var s = gs.Inventory[i];
                            if (s.Empty) continue;
                            var left = pack.Give(s.TakeOutWhole());
                            if (left != null) sapi.World.SpawnItemEntity(left, Center(pos));
                        }
                    ba.SetBlock(0, pos);
                    break;
                case 2:
                {
                    if (ba.GetBlockEntity(pos) is BlockEntityCharcoalPit) return true;
                    foreach (var p in new[] { pos.UpCopy(), pos, pos.DownCopy() })
                    {
                        var b = ba.GetBlock(p);
                        if (b.Id == 0) continue;
                        if (p.Y == pos.Y + 1 || b.Code.Path.StartsWith("charcoalpile"))
                        {
                            var r = DigInto(m, t, p, dt, null);
                            if (r == null) return null;
                        }
                    }
                    break;
                }
                case 3:
                {
                    if (ba.GetBlockEntity(pos) is not BlockEntityBloomery be) break;
                    if (be.IsBurning) return true;
                    // Break it to get the bloom out (the game spills it), then set it back up.
                    var block = ba.GetBlock(pos);
                    var chimney = ba.GetBlock(pos.UpCopy());
                    if (!TakeToken()) return null;
                    ba.BreakBlock(pos, null);
                    foreach (var it in sapi.World.GetEntitiesAround(Center(pos), 3, 3, x => x is EntityItem ei && ei.Alive))
                    {
                        var ei = (EntityItem)it;
                        var left = pack.Give(ei.Itemstack.Clone());
                        if (left == null) ei.Die(EnumDespawnReason.PickedUp);
                    }
                    var bl = pack.Find(block.Code.ToString());
                    if (bl != null) { bl.TakeOut(1); pack.Save(); ba.SetBlock(block.Id, pos); }
                    break;
                }
            }
            clan.Fires.Remove(f);
            return true;
        }

        string DescribeStage3(ClanState c)
        {
            if (!Cfg.EnableForges || c.Population < S.ForgeAtPopulation) return "";
            var rt = Rt(c);
            int open = rt.Forge.Count(t => !t.Done && !t.Failed);
            var active = rt.Forge.Where(t => t.Worker != 0 && !t.Done && !t.Failed).Select(t =>
            {
                var w = sapi.World.GetEntityById(t.Worker);
                return $"{w?.GetName() ?? "#" + t.Worker} on {Label(t)} (phase {t.Phase})";
            }).ToList();
            return $" | forge: {ForgeRules.Firepits(c.Population, S)} firepits planned, {open} steps queued, {c.Fires.Count} fires burning, {c.ItemsMade} items made, pick tier {c.PickTier}" +
                (rt.ForgeNote != null ? $", {rt.ForgeNote}" : "") +
                (active.Count > 0 ? "; smiths: " + string.Join(", ", active) : "") +
                (rt.ForgeWhy != null ? "; " + rt.ForgeWhy : "");
        }
    }
}
