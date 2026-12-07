using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;
using Wyrmbond.Core;
using Wyrmbond.Mod.Behaviors;

namespace Wyrmbond.Mod.Systems
{
    /// <summary>
    /// Stage 2: the pit mine and the slave pen. The pit is a terraced open cut north of camp that widens and deepens as the
    /// clan grows. Every block is dug by an ork (or a collared slave) standing next to it, bare-handed, slower for harder rock,
    /// within the shared block budget. Ore and other useful finds are carried home into the clan's stock; plain rubble is left.
    /// Enemies beaten down in the clan's land are taken alive once the pen stands, collared, and dragged to it.
    /// </summary>
    public partial class OrkClanSystem
    {
        partial class ClanRuntime
        {
            public List<BlockPos> MineQueue = new();
            public double MineRadiusSeen = -1;
            public int MineQueueLayer = -1;
            public double LastPenCheckMs = -1e9;
            public double LastMineRefillMs = -1e9;
        }

        // ======================= per-clan tick =======================
        void Stage2Tick(ClanState clan, ClanRuntime rt, List<Entity> members)
        {
            var cfg = Cfg;
            if (cfg.EnableCaptives && NowMs - rt.LastPenCheckMs > 30000)
            {
                rt.LastPenCheckMs = NowMs;
                clan.PenReady = PenBuilt(clan, rt);
            }
            if (cfg.EnableMines && !clan.MineOpen && clan.Population >= S.MineAtPopulation) OpenMine(clan);

            // Slaves: loaded collared orks of this clan get mine work.
            if (clan.Captives.Count == 0) return;
            foreach (var key in clan.Captives.ToList())
            {
                if (!key.StartsWith("e:") || !long.TryParse(key.Substring(2), out long id)) continue;
                var e = sapi.World.GetEntityById(id);
                var m = e?.GetBehavior<EntityBehaviorClansman>();
                if (m == null || !e.Alive || m.Busy || m.SlaveOf != clan.Id) continue;
                if (BeingEscorted(e, clan)) continue; // still being brought in
                if (cfg.EnableMines && clan.MineOpen && NextMineBlock(clan, rt, e, out var bp)) m.Assign(ClanJob.Mine, bp);
                else if (m.Carried != null) m.Assign(ClanJob.Return);
            }
        }

        bool PenBuilt(ClanState clan, ClanRuntime rt)
        {
            if (clan.Population < S.PenAtPopulation && clan.Captives.Count == 0) return false;
            var ba = sapi.World.BlockAccessor;
            var plan = PlanOf(clan, rt);
            int total = 0, built = 0;
            foreach (var pb in plan)
            {
                if (pb.Part != "pen") continue;
                total++;
                var p = PlanPos(clan, rt, pb);
                if (p != null && ba.GetBlock(p).Code.Path.StartsWith("log-")) built++;
            }
            return total > 0 && built >= total * S.PenReadyShare;
        }

        public Vec3d PenCenter(ClanState clan)
        {
            var rt = Rt(clan);
            var (cx, cz) = PenPlan.Center(S);
            var p = PlanPos(clan, rt, new PlanBlock(cx, 0, cz, "pen"));
            return p == null ? new Vec3d(clan.X + cx, clan.Y, clan.Z + cz) : new Vec3d(p.X + 0.5, p.Y, p.Z + 0.5);
        }

        // ======================= mine =======================
        void OpenMine(ClanState clan)
        {
            var (dx, dz) = MinePlanner.Center(S);
            int x = (int)Math.Floor(clan.X) + dx, z = (int)Math.Floor(clan.Z) + dz;
            int h = sapi.World.BlockAccessor.GetRainMapHeightAt(x, z);
            if (h <= 0) return;
            clan.MineOpen = true;
            clan.MineX = x; clan.MineZ = z; clan.MineTopY = h + 2; // start above ground so hills around the rim are cut too
            clan.MineLayer = 0;
            sapi.Logger.Notification("[wyrmbond] {0} opened a pit mine at {1} {2} {3}", clan.Name, x, h, z);
        }

        bool TryAssignMine(ClanState clan, ClanRuntime rt, EntityBehaviorClansman m, int index)
        {
            if (!Cfg.EnableMines || !clan.MineOpen) return false;
            int share = (int)Math.Round(S.MinerShare * 10);
            if (index % 10 >= share) return false;
            if (!NextMineBlock(clan, rt, m.entity, out var bp)) return false;
            m.Assign(ClanJob.Mine, bp);
            return true;
        }

        bool NextMineBlock(ClanState clan, ClanRuntime rt, Entity digger, out BlockPos pos)
        {
            pos = null;
            double radius = MinePlanner.Radius(clan.Population, S);
            // The pit grew: its upper layers have a new outer ring to cut, so start again from the top.
            if (radius - rt.MineRadiusSeen >= 1) { rt.MineRadiusSeen = radius; clan.MineLayer = 0; rt.MineQueue.Clear(); rt.MineQueueLayer = -1; }
            int maxDepth = MinePlanner.MaxDepth(radius, S) + 2;

            for (int guard = 0; guard < 4; guard++)
            {
                if (rt.MineQueue.Count == 0 || rt.MineQueueLayer != clan.MineLayer)
                {
                    if (NowMs - rt.LastMineRefillMs < 2000 && rt.MineQueueLayer == clan.MineLayer) return false;
                    rt.LastMineRefillMs = NowMs;
                    if (clan.MineLayer > maxDepth || clan.MineTopY - clan.MineLayer <= 3) return false; // as deep as it goes for now
                    rt.MineQueue = MineLayerTargets(clan, rt, clan.MineLayer, radius);
                    rt.MineQueueLayer = clan.MineLayer;
                    if (rt.MineQueue.Count == 0) { clan.MineLayer++; continue; }
                }
                var dp = digger.Pos;
                var pick = rt.MineQueue.OrderBy(p => p.DistanceSqTo(dp.X, dp.Y, dp.Z)).First();
                rt.MineQueue.Remove(pick);
                pos = pick;
                return true;
            }
            return false;
        }

        List<BlockPos> MineLayerTargets(ClanState clan, ClanRuntime rt, int layer, double radius)
        {
            var ba = sapi.World.BlockAccessor;
            var list = new List<BlockPos>();
            int y = clan.MineTopY - layer;
            // Two blocks per layer cell height-wise would make walls too steep; one block per layer keeps the steps walkable.
            foreach (var (dx, dz) in MinePlanner.Layer(layer, radius))
            {
                var p = new BlockPos(clan.MineX + dx, y, clan.MineZ + dz, clan.Dimension);
                if (rt.Failed.Contains(p.Key())) continue;
                if (!Diggable(clan, p, ba)) continue;
                list.Add(p);
            }
            return list;
        }

        bool Diggable(ClanState clan, BlockPos p, IBlockAccessor ba)
        {
            var b = ba.GetBlock(p);
            if (b.Id == 0 || b.IsLiquid() || b.Replaceable >= 6000 && b.BlockMaterial == EnumBlockMaterial.Plant && b.CollisionBoxes == null) return false;
            string code = b.Code.ToString();
            if (Glob.MatchAny(Cfg.MineNeverDig, code)) return false;
            if (b.Code.Path.StartsWith("log-") && Math.Abs(p.X - clan.X) < S.PalisadeRadius + 4 && Math.Abs(p.Z - clan.Z) < S.PalisadeRadius + 4) return false; // our own camp
            // Don't open a lake or river into the pit.
            foreach (var f in BlockFacing.ALLFACES)
                if (f != BlockFacing.DOWN && ba.GetBlock(p.AddCopy(f), BlockLayersAccess.Fluid).IsLiquid()) return false;
            if (InOrderLand(p.X, p.Z, p.dimension)) return false;
            if (!Cfg.OrksIgnoreOwnership && sapi.World.Claims.Get(p)?.Length > 0) return false;
            return true;
        }

        bool IsStockItem(ItemStack s) => s?.Collectible?.Code != null && Glob.MatchAny(Cfg.MineKeepItems, s.Collectible.Code.ToString());

        void WorkMine(EntityBehaviorClansman m, ClanState clan, float dt, ref double accum)
        {
            var ba = sapi.World.BlockAccessor;
            var e = m.entity;
            var p = m.WorkPos;
            var b = ba.GetBlock(p);
            if (b.Id == 0 || b.IsLiquid()) { m.Finish(); return; }
            if (!Reach(m, Center(p), 2.6, Cfg.WorkSpeed)) return;
            Face(e, p);
            Swing(e);
            accum += dt;
            if (accum < MinePlanner.DigSeconds(b.Resistance, S) || !TakeToken()) return;
            if (!Diggable(clan, p, ba)) { m.Finish(); return; }

            LogOwnership(clan, p, b);
            var keep = new List<ItemStack>();
            bool rubble = b.BlockMaterial is EnumBlockMaterial.Stone or EnumBlockMaterial.Soil or EnumBlockMaterial.Gravel or EnumBlockMaterial.Sand or EnumBlockMaterial.Ore;
            if (ba.GetBlockEntity(p) != null)
            {
                // Chests and the like: break it properly so whatever is inside spills out rather than vanishing.
                ba.BreakBlock(p, null);
            }
            else
            {
                var drops = b.GetDrops(sapi.World, p, null) ?? Array.Empty<ItemStack>();
                ba.SetBlock(0, p);
                foreach (var d in drops)
                {
                    if (d == null || d.StackSize <= 0) continue;
                    if (IsStockItem(d)) keep.Add(d);
                    else if (!rubble) sapi.World.SpawnItemEntity(d, Center(p));
                    // Plain stone, soil, sand and gravel drops are rubble: left behind, not carried or kept.
                }
            }
            ba.TriggerNeighbourBlockUpdate(p);
            clan.BlocksMined++;

            if (keep.Count > 0)
            {
                var carry = keep[0];
                foreach (var extra in keep.Skip(1)) sapi.World.SpawnItemEntity(extra, Center(p));
                if (m.Carried == null) { m.Carried = carry; m.Assign(ClanJob.Return); return; }
                sapi.World.SpawnItemEntity(carry, Center(p));
            }
            m.Finish();
        }

        /// <summary>Bill's rule: orks dig anyone's land. Every block in a land claim and every container broken is logged.</summary>
        void LogOwnership(ClanState clan, BlockPos p, Block b)
        {
            var claims = sapi.World.Claims.Get(p);
            string owner = claims != null && claims.Length > 0 ? (claims[0].LastKnownOwnerName ?? claims[0].OwnedByPlayerUid ?? claims[0].OwnedByPlayerGroupUid.ToString()) : null;
            bool container = sapi.World.BlockAccessor.GetBlockEntity(p) != null;
            if (owner == null && !container) return;
            sapi.Logger.Audit("[wyrmbond] Ork clan {0} (#{1}) dug {2} at {3}{4}{5}", clan.Name, clan.Id, b.Code, p,
                owner != null ? " in the land claim of " + owner : "", container ? " (container, contents dropped)" : "");
        }

        /// <summary>Stock deposit at the totem: real items carried home.</summary>
        void Deposit(ClanState clan, ItemStack s)
        {
            string code = s.Collectible.Code.ToString();
            clan.Stock[code] = (clan.Stock.TryGetValue(code, out int n) ? n : 0) + s.StackSize;
        }

        // ======================= captives =======================
        static string KeyOf(Entity e) => e is EntityPlayer p ? p.PlayerUID : "e:" + e.EntityId;

        public void Capture(Entity victim, ClanState clan, Entity captor)
        {
            var pen = PenCenter(clan);
            var t = new TreeAttribute();
            t.SetDouble("x", pen.X); t.SetDouble("y", pen.Y); t.SetDouble("z", pen.Z); t.SetInt("dim", clan.Dimension);
            victim.WatchedAttributes.SetString(EntityBehaviorCaptive.CaptiveKey, clan.Id.ToString());
            victim.WatchedAttributes[EntityBehaviorCaptive.PenKey] = t;
            victim.WatchedAttributes.MarkPathDirty(EntityBehaviorCaptive.PenKey);

            // A clansman taken by another clan leaves its own.
            int own = victim.WatchedAttributes.GetInt(EntityBehaviorClansman.ClanKey);
            if (own != 0)
            {
                Get(own)?.Bodied.Remove(victim.EntityId);
                victim.WatchedAttributes.RemoveAttribute(EntityBehaviorClansman.ClanKey);
            }
            victim.GetBehavior<EntityBehaviorClansman>()?.Finish();
            victim.GetBehavior<EntityBehaviorTaskAI>()?.TaskManager.StopTasks();
            victim.GetBehavior<EntityBehaviorClansman>()?.MakePersistent();

            string key = KeyOf(victim);
            if (!clan.Captives.Contains(key)) clan.Captives.Add(key);
            clan.Captured++;
            captor.GetBehavior<EntityBehaviorClansman>()?.Assign(ClanJob.Escort, targetId: victim.EntityId);
            // Others stop beating the captive.
            foreach (var o in sapi.World.GetEntitiesAround(victim.Pos.XYZ, 24, 8, x => x.GetBehavior<EntityBehaviorClansman>()?.ClanId == clan.Id))
                if (TaskTargets.ActiveTarget(o) == victim) o.GetBehavior<EntityBehaviorTaskAI>()?.TaskManager.StopTasks();

            if (victim is EntityPlayer ep && ep.Player is IServerPlayer sp)
                sp.SendMessage(GlobalConstants.GeneralChatGroup, Lang.Get("wyrmbond:captured", clan.Name), EnumChatType.Notification);
            sapi.Logger.Audit("[wyrmbond] {0} took {1} captive at {2}", clan.Name, victim is EntityPlayer p2 ? p2.Player?.PlayerName : victim.Code.ToString(), victim.Pos.AsBlockPos);
        }

        public void Free(Entity e, string reason)
        {
            int clanId = int.TryParse(e.WatchedAttributes.GetString(EntityBehaviorCaptive.CaptiveKey), out int id) ? id : 0;
            e.WatchedAttributes.RemoveAttribute(EntityBehaviorCaptive.CaptiveKey);
            e.WatchedAttributes.RemoveAttribute(EntityBehaviorCaptive.PenKey);
            e.GetBehavior<EntityBehaviorClansman>()?.Finish();
            var clan = Get(clanId);
            if (clan != null) { clan.Captives.Remove(KeyOf(e)); clan.Escaped++; }
            if (e is EntityPlayer ep && ep.Player is IServerPlayer sp)
                sp.SendMessage(GlobalConstants.GeneralChatGroup, Lang.Get("wyrmbond:freed"), EnumChatType.Notification);
            sapi.Logger.Audit("[wyrmbond] {0} is free of {1}: {2}", e is EntityPlayer p2 ? p2.Player?.PlayerName : e.Code.ToString(), clan?.Name ?? "#" + clanId, reason);
        }

        public bool GuardNear(Entity captive, int clanId, double range) =>
            sapi.World.GetNearestEntity(captive.Pos.XYZ, (float)range, (float)range, x => x.Alive && x.WatchedAttributes.GetInt(EntityBehaviorClansman.ClanKey) == clanId
                && !(x.GetBehavior<EntityBehaviorClansman>()?.IsYoung(NowDays, S.GrowUpDays) ?? true)) != null;

        bool BeingEscorted(Entity captive, ClanState clan) =>
            sapi.World.GetNearestEntity(captive.Pos.XYZ, 12, 6, x => x.GetBehavior<EntityBehaviorClansman>() is EntityBehaviorClansman m
                && m.ClanId == clan.Id && m.Job == ClanJob.Escort && m.TargetEntityId == captive.EntityId) != null;

        /// <summary>Once a second for every captive. Keeps NPC captives at the pen when idle, and lets players go once out of the land.</summary>
        public void CaptiveTick(Entity e, int clanId)
        {
            var clan = Get(clanId);
            if (clan == null || !Cfg.EnableOrkClans || !Cfg.EnableCaptives) { Free(e, "the clan is gone"); return; }
            if (!e.Alive) return;
            var pen = e.GetBehavior<EntityBehaviorCaptive>()?.Pen;
            if (pen == null) return;
            double fromCamp = Math.Sqrt((e.Pos.X - clan.X) * (e.Pos.X - clan.X) + (e.Pos.Z - clan.Z) * (e.Pos.Z - clan.Z));
            if (CaptiveRules.Escaped(fromCamp, ClanRules.TerritoryRadius(clan, S)) && !BeingEscorted(e, clan))
            {
                Free(e, "escaped the clan's land");
                return;
            }
            if (e is EntityPlayer)
            {
                // Out of the pen and seen: the guards beat them down and drag them back (the capture rule does the rest).
                if (e.Pos.XYZ.HorizontalSquareDistanceTo(pen) > (S.PenRadius + 1) * (S.PenRadius + 1) && !BeingEscorted(e, clan))
                {
                    var guard = sapi.World.GetNearestEntity(e.Pos.XYZ, 20, 8, x => x.Alive && x.WatchedAttributes.GetInt(EntityBehaviorClansman.ClanKey) == clan.Id
                        && !(x.GetBehavior<EntityBehaviorClansman>()?.IsYoung(NowDays, S.GrowUpDays) ?? true));
                    if (guard != null)
                    {
                        // Fair game again until beaten down and dragged back.
                        e.WatchedAttributes.RemoveAttribute(EntityBehaviorCaptive.CaptiveKey);
                        e.WatchedAttributes.RemoveAttribute(EntityBehaviorCaptive.PenKey);
                        clan.Captives.Remove(KeyOf(e));
                        clan.Escaped++;
                        ((e as EntityPlayer)?.Player as IServerPlayer)?.SendMessage(GlobalConstants.GeneralChatGroup, Lang.Get("wyrmbond:spotted"), EnumChatType.Notification);
                        TaskTargets.Alert(guard, e);
                    }
                }
                return;
            }
            // NPC captives not working or being escorted wait in the pen.
            var m = e.GetBehavior<EntityBehaviorClansman>();
            if (m != null && m.Busy) return;
            if (BeingEscorted(e, clan)) return;
            if (e.Pos.XYZ.HorizontalSquareDistanceTo(pen) > 6.25)
                e.GetBehavior<EntityBehaviorDirected>()?.MoveTo(pen, 0.025f, 1.5f, 10, vetoAttack: true, reason: "pen", pathfind: true);
        }

        void WorkEscort(EntityBehaviorClansman m, ClanState clan, float dt)
        {
            var captive = sapi.World.GetEntityById(m.TargetEntityId);
            if (captive == null || !captive.Alive || captive.WatchedAttributes.GetString(EntityBehaviorCaptive.CaptiveKey) != clan.Id.ToString()) { m.Finish(); return; }
            var pen = PenCenter(clan);
            var e = m.entity;

            // Drag the captive along behind: it can't get away from the ork holding it.
            double d = captive.Pos.DistanceTo(e.Pos);
            if (d > 3)
            {
                double yaw = e.Pos.Yaw;
                var behind = new Vec3d(e.Pos.X - Math.Sin(yaw) * 1.2, e.Pos.Y, e.Pos.Z - Math.Cos(yaw) * 1.2);
                if (captive is EntityPlayer) captive.TeleportToDouble(behind.X, behind.Y, behind.Z);
                else captive.GetBehavior<EntityBehaviorDirected>()?.MoveTo(e.Pos.XYZ, 0.04f, 1.5f, 3, vetoAttack: true, reason: "dragged");
                if (d > 12) captive.TeleportToDouble(behind.X, behind.Y, behind.Z); // NPC fell behind on a cliff
            }

            // At the pen fence: lift the captive over it.
            if (e.Pos.XYZ.HorizontalSquareDistanceTo(pen) <= (S.PenRadius + 2.5) * (S.PenRadius + 2.5))
            {
                captive.TeleportToDouble(pen.X, pen.Y + 0.1, pen.Z);
                m.Finish();
                return;
            }
            Reach(m, pen, S.PenRadius + 2, Cfg.WorkSpeed);
        }

        void SlaveDay(ClanState clan, double days)
        {
            if (clan.Captives.Count == 0) return;
            // Captives are fed from the clan's food: half an ork's share.
            clan.Food = Math.Max(0, clan.Food - clan.Captives.Count * S.UpkeepPerMemberPerDay * 0.5 * days);
            foreach (var key in clan.Captives.ToList())
            {
                if (!key.StartsWith("e:") || !long.TryParse(key.Substring(2), out long id)) continue;
                var e = sapi.World.GetEntityById(id);
                if (e == null || !e.Alive) continue;
                bool watched = GuardNear(e, clan.Id, S.SlaveWatchRange);
                if (CaptiveRules.SlaveSlipsAway(watched, S.SlaveEscapeChancePerDay, days, rng.NextDouble()))
                {
                    Free(e, "slipped away unwatched");
                    var away = e.Pos.XYZ.AddCopy(e.Pos.X - clan.X, 0, e.Pos.Z - clan.Z).Normalize();
                    e.GetBehavior<EntityBehaviorDirected>()?.MoveTo(e.Pos.XYZ.AddCopy(away.X * 80, 0, away.Z * 80), 0.045f, 4, 60, vetoAttack: true, reason: "flee", pathfind: false);
                }
            }
        }

        void CaptiveDied(Entity dead)
        {
            string c = dead.WatchedAttributes.GetString(EntityBehaviorCaptive.CaptiveKey);
            if (c == null || !int.TryParse(c, out int id)) return;
            Get(id)?.Captives.Remove(KeyOf(dead));
            // A dead player respawns free.
            dead.WatchedAttributes.RemoveAttribute(EntityBehaviorCaptive.CaptiveKey);
            dead.WatchedAttributes.RemoveAttribute(EntityBehaviorCaptive.PenKey);
        }

        void FreeAll(ClanState c)
        {
            foreach (var key in c.Captives.ToList())
            {
                Entity e = key.StartsWith("e:") && long.TryParse(key.Substring(2), out long id) ? sapi.World.GetEntityById(id) : sapi.World.PlayerByUid(key)?.Entity;
                if (e != null) Free(e, "the clan broke up");
            }
            c.Captives.Clear();
        }

        string DescribeStage2(ClanState c)
        {
            var sb = new StringBuilder();
            if (c.MineOpen) sb.Append($" | pit at {c.MineX} {c.MineZ}, layer {c.MineLayer}, r={MinePlanner.Radius(c.Population, S):0}, {c.BlocksMined} blocks dug");
            if (c.Stock.Count > 0) sb.Append(" | stock: " + string.Join(", ", c.Stock.OrderByDescending(kv => kv.Value).Take(8).Select(kv => $"{kv.Value} {kv.Key.Replace("game:", "")}")));
            if (c.PenReady || c.Captives.Count > 0) sb.Append($" | pen {(c.PenReady ? "built" : "unfinished")}, {c.Captives.Count} captives (taken {c.Captured}, lost {c.Escaped})");
            return sb.ToString();
        }
    }
}
