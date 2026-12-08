using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;
using Wyrmbond.Core;
using Wyrmbond.Mod.Behaviors;
using Wyrmbond.Mod.Blocks;

namespace Wyrmbond.Mod.Systems
{
    class DragonSave
    {
        /// <summary>Grudges for dragons that weren't loaded when the wrong was done (egg stolen far from its parent).</summary>
        public Dictionary<long, Dictionary<string, double>> PendingGrudges = new();
        /// <summary>Ids of minded dragons that died, so a mate loaded later knows it is widowed.</summary>
        public HashSet<long> Dead = new();
    }

    /// <summary>
    /// Ties the dragon minds together: who is loaded, mates finding each other, egg laying, food from kills, kin defence,
    /// egg thieves, and dragons answering what players say near them. Runs on a slow tick scaled by the load governor.
    /// </summary>
    public class DragonSystem
    {
        const string SaveKey = "wyrmbond-dragons";
        readonly ICoreServerAPI sapi;
        readonly Func<WyrmbondConfig> cfg;
        readonly Dictionary<long, EntityBehaviorDragonMind> minds = new();
        DragonSave save = new();
        static readonly Regex Tags = new("<[^>]*>");

        public DragonSystem(ICoreServerAPI sapi, Func<WyrmbondConfig> cfg)
        {
            this.sapi = sapi;
            this.cfg = cfg;
            sapi.Event.SaveGameLoaded += Load;
            sapi.Event.GameWorldSave += Save;
            sapi.Event.OnEntityDeath += OnEntityDeath;
            sapi.Event.OnEntityDespawn += (e, _) => minds.Remove(e.EntityId);
            sapi.Event.PlayerChat += OnPlayerChat;
            sapi.Event.RegisterGameTickListener(Tick, 5000, 2500);
        }

        DragonSettings D => cfg().Dragons;
        public IEnumerable<EntityBehaviorDragonMind> Loaded => minds.Values.Where(m => m.entity.Alive);

        void Load()
        {
            try
            {
                var data = sapi.WorldManager.SaveGame.GetData(SaveKey);
                if (data != null) save = JsonConvert.DeserializeObject<DragonSave>(Encoding.UTF8.GetString(data)) ?? new();
            }
            catch (Exception e)
            {
                sapi.Logger.Error("[wyrmbond] Could not read dragon data, starting fresh: {0}", e.Message);
                save = new();
            }
        }

        void Save() => sapi.WorldManager.SaveGame.StoreData(SaveKey, Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(save)));

        // ---------------- registry ----------------
        public void OnMindLoaded(EntityBehaviorDragonMind m)
        {
            minds[m.entity.EntityId] = m;
            bool changed = false;
            if (save.PendingGrudges.TryGetValue(m.entity.EntityId, out var g))
            {
                foreach (var kv in g) m.ChangeOpinion(kv.Key, kv.Value);
                save.PendingGrudges.Remove(m.entity.EntityId);
                changed = true;
            }
            if (m.Mind.MateId != 0 && save.Dead.Contains(m.Mind.MateId))
            {
                m.Mind.MateId = 0;
                m.Mind.MateName = null;
                changed = true;
            }
            if (changed) m.Save();
        }

        public void OnMindDied(EntityBehaviorDragonMind m)
        {
            long id = m.entity.EntityId;
            minds.Remove(id);
            if (m.Mind.MateId != 0 || m.IsYoung || m.Mind.EggsLaid > 0) save.Dead.Add(id);
            if (m.Mind.MateId != 0 && minds.TryGetValue(m.Mind.MateId, out var mate))
            {
                mate.Mind.MateId = 0;
                mate.Mind.MateName = null;
                mate.Save();
                sapi.Logger.Notification("[wyrmbond] {0} lost its mate {1}", mate.Name, m.Name);
            }
        }

        EntityBehaviorDragonMind Get(long id) => id != 0 && minds.TryGetValue(id, out var m) && m.entity.Alive ? m : null;

        // ---------------- food, kin ----------------
        void OnEntityDeath(Entity victim, DamageSource source)
        {
            if (!cfg().EnableDragonMinds) return;
            var killer = source?.GetCauseEntity();
            if (killer == null || killer == victim) return;
            var mind = killer.GetBehavior<EntityBehaviorDragonMind>();
            if (mind == null) return;
            // Food is what the prey was worth: its max health (a player counts like any other prey).
            var h = victim.GetBehavior<EntityBehaviorHealth>();
            mind.AddFood(h != null ? Math.Max(10, Math.Max(h.BaseMaxHealth, h.MaxHealth)) : 10);
        }

        public void KinHurt(EntityBehaviorDragonMind hurt, Entity attacker, double damage)
        {
            if (attacker.GetBehavior<EntityBehaviorDragonMind>() is EntityBehaviorDragonMind am &&
                (am.Mind.MateId == hurt.entity.EntityId || am.ParentId == hurt.entity.EntityId || hurt.ParentId == attacker.EntityId)) return;
            double range = 64;
            var mate = Get(hurt.Mind.MateId);
            if (mate != null && mate.entity.Pos.DistanceTo(hurt.entity.Pos) < range) mate.OnKinHurt(attacker, damage, false);
            if (hurt.IsYoung)
            {
                var y = hurt.entity.WatchedAttributes.GetTreeAttribute(EntityBehaviorDragonMind.YoungKey);
                foreach (long pid in new[] { y?.GetLong("mother") ?? 0, y?.GetLong("father") ?? 0 })
                {
                    var parent = Get(pid);
                    if (parent != null && parent.entity.Pos.DistanceTo(hurt.entity.Pos) < range) parent.OnKinHurt(attacker, damage, true);
                }
            }
        }

        public void EggStolen(long motherId, long fatherId, IServerPlayer thief)
        {
            foreach (long id in new[] { motherId, fatherId })
            {
                if (id == 0 || save.Dead.Contains(id)) continue;
                var m = Get(id);
                if (m != null) m.OnEggStolen(thief);
                else
                {
                    if (!save.PendingGrudges.TryGetValue(id, out var g)) save.PendingGrudges[id] = g = new();
                    g[thief.PlayerUID] = (g.TryGetValue(thief.PlayerUID, out var v) ? v : 0) + D.EggThiefOpinion;
                }
            }
            sapi.Logger.Audit("[wyrmbond] {0} took a dragon egg (mother {1}, father {2}) at {3}", thief.PlayerName, motherId, fatherId, thief.Entity.Pos.AsBlockPos);
        }

        // ---------------- talk ----------------
        void OnPlayerChat(IServerPlayer byPlayer, int channelId, ref string message, ref string data, BoolRef consumed)
        {
            if (!cfg().EnableDragonMinds || byPlayer?.Entity == null || minds.Count == 0) return;
            string text = message ?? "";
            int idx = text.IndexOf("</strong>", StringComparison.Ordinal);
            if (idx >= 0) text = text.Substring(idx + 9);
            text = Tags.Replace(text, "").Trim();
            if (text.StartsWith("/")) return;
            var pos = byPlayer.Entity.Pos;
            EntityBehaviorDragonMind best = null; double bestD = D.ListenRange;
            foreach (var m in Loaded)
            {
                if (m.entity.Pos.Dimension != pos.Dimension || m.Blighted) continue;
                double d = m.entity.Pos.DistanceTo(pos);
                if (d <= bestD) { bestD = d; best = m; }
            }
            if (best == null) return;
            var said = text;
            sapi.Event.RegisterCallback(_ => { if (best.entity.Alive) best.Answer(byPlayer, said); }, 900);
        }

        // ---------------- mates and eggs ----------------
        void Tick(float dt)
        {
            var c = cfg();
            if (!c.EnableDragonMinds || !c.EnableDragonBreeding || minds.Count == 0) return;
            var gov = WyrmbondSystem.Instance?.Governor;
            if (gov != null && gov.Factor < 0.25) return; // mating can wait for a quieter moment
            var sw = System.Diagnostics.Stopwatch.StartNew();
            double now = sapi.World.Calendar.TotalDays;
            var all = Loaded.Where(m => !m.Blighted).ToList();

            foreach (var f in all.Where(m => m.Sex == "f" && m.Mind.MateId == 0 && !m.IsYoung))
            {
                EntityBehaviorDragonMind best = null; double bestD = D.MateSearchRange;
                foreach (var m in all)
                {
                    if (m == f || m.Sex != "m" || m.entity.Pos.Dimension != f.entity.Pos.Dimension) continue;
                    if (!DragonRules.CanPair(f.Kind, f.Sex, f.Mind.MateId != 0, f.IsYoung, m.Kind, m.Sex, m.Mind.MateId != 0, m.IsYoung)) continue;
                    // Wild with wild; bonded only with a dragon bonded to the same person.
                    if (f.Bonded != m.Bonded || (f.Bonded && f.OwnerUid != m.OwnerUid)) continue;
                    if (IsKin(f, m)) continue;
                    double d = m.entity.Pos.DistanceTo(f.entity.Pos);
                    if (f.Bonded && d > 32) continue;
                    if (d < bestD) { bestD = d; best = m; }
                }
                if (best != null) Pair(f, best);
            }

            foreach (var f in all.Where(m => m.Sex == "f" && m.Mind.MateId != 0 && !m.IsYoung))
            {
                var mate = Get(f.Mind.MateId);
                bool near = mate != null && mate.entity.Pos.DistanceTo(f.entity.Pos) < D.MateNearForLaying;
                if (!DragonRules.ReadyToLay(f.Mind, now, near, D)) continue;
                Vec3d nest = f.Nest;
                if (f.Bonded)
                {
                    // An owner's dragon lays where it was told to stay.
                    if (f.entity.GetBehavior<EntityBehaviorWyrmMount>()?.Mode != "stay") continue;
                    nest = f.entity.Pos.XYZ;
                }
                if (nest == null) { f.Mind.HasNest = true; f.Mind.NestX = f.entity.Pos.X; f.Mind.NestY = f.entity.Pos.Y; f.Mind.NestZ = f.entity.Pos.Z; nest = f.Nest; }
                if (f.entity.Pos.XYZ.DistanceTo(nest) > 10)
                {
                    if (!TaskTargets.InCombat(f.entity)) f.entity.GetBehavior<EntityBehaviorDirected>()?.MoveTo(nest, 0.03f, 3, 20, vetoAttack: false, reason: "lay");
                    continue;
                }
                Lay(f, mate, nest, now);
            }
            gov?.Spent(sw.Elapsed.TotalMilliseconds);
        }

        static bool IsKin(EntityBehaviorDragonMind a, EntityBehaviorDragonMind b)
        {
            long aid = a.entity.EntityId, bid = b.entity.EntityId;
            long am = a.Mind.MotherId, af = a.Mind.FatherId, bm = b.Mind.MotherId, bf = b.Mind.FatherId;
            if (am == bid || af == bid || bm == aid || bf == aid) return true;
            return (am != 0 && am == bm) || (af != 0 && af == bf);
        }

        void Pair(EntityBehaviorDragonMind f, EntityBehaviorDragonMind m)
        {
            f.Mind.MateId = m.entity.EntityId; f.Mind.MateName = m.Name;
            m.Mind.MateId = f.entity.EntityId; m.Mind.MateName = f.Name;
            if (!f.Bonded)
            {
                // They keep her nest (or lair). His own lair is given up.
                var nest = f.Nest ?? f.entity.Pos.XYZ;
                f.Mind.HasNest = true; f.Mind.NestX = nest.X; f.Mind.NestY = nest.Y; f.Mind.NestZ = nest.Z;
                WyrmbondSystem.Instance?.Lairs?.Release(m.entity);
                m.Mind.HasNest = true; m.Mind.NestX = nest.X; m.Mind.NestY = nest.Y; m.Mind.NestZ = nest.Z;
            }
            f.Save(); m.Save();
            sapi.Logger.Notification("[wyrmbond] {0} and {1} ({2}) became mates near {3}", f.Name, m.Name, f.Kind, f.entity.Pos.AsBlockPos);
            foreach (var p in sapi.World.AllOnlinePlayers.OfType<IServerPlayer>())
                if (p.Entity != null && p.Entity.Pos.DistanceTo(f.entity.Pos) < D.SpeechRange) f.SayTo(p, "pair", f.AttitudeTo(p.Entity), force: true);
        }

        void Lay(EntityBehaviorDragonMind f, EntityBehaviorDragonMind mate, Vec3d nest, double now)
        {
            var block = sapi.World.GetBlock(new AssetLocation("wyrmbond", "dragonegg-" + EggColor(f.Kind)));
            if (block == null) { sapi.Logger.Warning("[wyrmbond] Egg block missing; can't lay"); return; }
            var spots = FreeSpots(nest.AsBlockPos, 4).Take(Math.Max(1, D.EggsPerClutchMax)).ToList();
            if (spots.Count == 0) return;
            int n = Math.Min(spots.Count, DragonRules.Lay(f.Mind, now, D));
            string code = DragonRules.GroundCode(f.entity.Code.ToString());
            for (int i = 0; i < n; i++)
            {
                var pos = spots[i];
                sapi.World.BlockAccessor.SetBlock(block.BlockId, pos);
                var be = sapi.World.BlockAccessor.GetBlockEntity(pos) as BlockEntityDragonEgg;
                be?.Setup(code, f.entity.EntityId, mate?.entity.EntityId ?? f.Mind.MateId, f.Bonded ? f.OwnerUid : null, now);
            }
            f.Save();
            sapi.Logger.Notification("[wyrmbond] {0} laid {1} egg(s) at {2}", f.Name, n, spots[0]);
        }

        public static string EggColor(string kind)
        {
            var map = WyrmbondSystem.Config?.EggColors;
            if (map != null && kind != null && map.TryGetValue(kind, out var c)) return c;
            return "red";
        }

        IEnumerable<BlockPos> FreeSpots(BlockPos center, int r)
        {
            var ba = sapi.World.BlockAccessor;
            var list = new List<BlockPos>();
            for (int dx = -r; dx <= r; dx++)
                for (int dz = -r; dz <= r; dz++)
                    for (int dy = -3; dy <= 3; dy++)
                    {
                        var p = center.AddCopy(dx, dy, dz);
                        var b = ba.GetBlock(p);
                        if (b.Replaceable < 6000 || b.IsLiquid()) continue;
                        if (b.Id != 0 && b.Replaceable < 9000) continue;
                        var below = ba.GetBlock(p.DownCopy());
                        if (!below.SideSolid[BlockFacing.UP.Index]) continue;
                        list.Add(p);
                    }
            return list.OrderBy(p => p.DistanceSqTo(center.X, center.Y, center.Z));
        }

        public string Describe()
        {
            var all = Loaded.ToList();
            if (all.Count == 0) return "No dragon minds loaded.";
            var sb = new StringBuilder();
            foreach (var m in all.OrderBy(m => m.Name))
            {
                var p = m.entity.Pos;
                sb.Append($"{m.Name} ({m.Sex}, {m.Kind}) #{m.entity.EntityId} at {p.X:0} {p.Y:0} {p.Z:0}");
                if (m.Mind.MateId != 0) sb.Append($", mate {m.Mind.MateName}");
                if (m.IsYoung) sb.Append($", young {(int)(m.Age * 100)}%");
                sb.Append($", food {m.Mind.Food:0}/{D.FoodPerEgg:0}, eggs laid {m.Mind.EggsLaid}, hoard {m.HoardCount} stacks, remembers {m.Mind.Opinions.Count}");
                if (m.Bonded) sb.Append(", bonded");
                var e = m.entity;
                var tm = e.GetBehavior<Vintagestory.GameContent.EntityBehaviorTaskAI>()?.TaskManager;
                string tasks = tm == null ? "none" : string.Join(" ", tm.ActiveTasksBySlot.Where(t => t != null).Select(t => t.GetType().Name));
                sb.Append($" | {e.Code.Path}, {e.State}, tracked {e.IsTracked}, on ground {e.OnGround}, tasks: {(tasks.Length == 0 ? "none" : tasks)}");
                sb.AppendLine();
            }
            return sb.ToString();
        }
    }
}
