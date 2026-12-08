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
            public bool MineTierBlocked;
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
                UpdatePickTier(clan, members);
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
                    // Rock the clan can't cut yet holds the pit at this layer until someone forges a better pickaxe.
                    if (rt.MineQueue.Count == 0 && rt.MineTierBlocked) return false;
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
            rt.MineTierBlocked = false;
            int y = clan.MineTopY - layer;
            // Two blocks per layer cell height-wise would make walls too steep; one block per layer keeps the steps walkable.
            foreach (var (dx, dz) in MinePlanner.Layer(layer, radius))
            {
                var p = new BlockPos(clan.MineX + dx, y, clan.MineZ + dz, clan.Dimension);
                if (rt.Failed.Contains(p.Key())) continue;
                if (!Diggable(clan, p, ba))
                {
                    var b = ba.GetBlock(p);
                    if (b.Id != 0 && b.GetRequiredMiningTier(sapi.World, p) > clan.PickTier) rt.MineTierBlocked = true;
                    continue;
                }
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
            // Only what the clan's best pickaxe can break (bare hands and stone tools break tier 0 only).
            if (b.GetRequiredMiningTier(sapi.World, p) > clan.PickTier) return false;
            if (!Cfg.OrksIgnoreOwnership && sapi.World.Claims.Get(p)?.Length > 0) return false;
            return true;
        }

        /// <summary>The best pickaxe tier the clan owns, on its piles or in its orks' packs.</summary>
        void UpdatePickTier(ClanState clan, List<Entity> members)
        {
            int best = 0;
            void Look(ItemStack st) { if (st?.Collectible?.Tool == EnumTool.Pickaxe) best = Math.Max(best, st.Collectible.ToolTier); }
            foreach (var a in clan.Piles) Look(Piles.Contents(sapi.World, new BlockPos(a[0], a[1], a[2], clan.Dimension), out _));
            foreach (var e in members) foreach (var st in Crafting.OrkPack.Of(e).All()) Look(st);
            clan.PickTier = best;
        }

        bool IsStockItem(ItemStack s) => s?.Collectible?.Code != null && Glob.MatchAny(Cfg.MineKeepItems, s.Collectible.Code.ToString());

        void WorkMine(EntityBehaviorClansman m, ClanState clan, float dt, ref double accum)
        {
            var ba = sapi.World.BlockAccessor;
            var e = m.entity;
            var p = m.WorkPos;
            var b = ba.GetBlock(p);
            if (b.Id == 0 || b.IsLiquid()) { m.Finish(); return; }
            int needTier = b.GetRequiredMiningTier(sapi.World, p);
            var (tool, speed, tier) = BestTool(e, b);
            if (needTier > tier)
            {
                // Go get a pickaxe from the piles (or from whoever carries one) before cutting rock.
                if (needTier > clan.PickTier) { m.Finish(); return; }
                var got = Fetch(m, clan, "game:pickaxe-*", 1);
                if (got == false || got == true && BestTool(e, b).tier < needTier) { m.Finish(); }
                return;
            }
            if (!Reach(m, Center(p), 2.6, Cfg.WorkSpeed)) return;
            Face(e, p);
            Swing(e);
            accum += dt;
            if (accum < MinePlanner.DigSeconds(b.Resistance, S) / Math.Max(1, speed) || !TakeToken()) return;
            if (!Diggable(clan, p, ba)) { m.Finish(); return; }
            if (tool?.Itemstack != null && tool.Itemstack.Collectible.GetMaxDurability(tool.Itemstack) > 0)
            {
                tool.Itemstack.Collectible.DamageItem(sapi.World, e, tool, 1);
                Crafting.OrkPack.Of(e).Save();
            }

            LogOwnership(clan, p, b);
            var drops = new List<ItemStack>();
            if (ba.GetBlockEntity(p) != null)
            {
                // Chests and the like: break it properly so whatever is inside spills out rather than vanishing.
                ba.BreakBlock(p, null);
            }
            else
            {
                foreach (var d in b.GetDrops(sapi.World, p, null) ?? Array.Empty<ItemStack>())
                    if (d != null && d.StackSize > 0) drops.Add(d);
                ba.SetBlock(0, p);
            }
            ba.TriggerNeighbourBlockUpdate(p);
            clan.BlocksMined++;

            // The digger carries one load: finds before rubble. Anything else the block gave stays where it fell, for the next trip.
            var load = drops.FirstOrDefault(IsStockItem) ?? drops.FirstOrDefault();
            foreach (var extra in drops.Where(d => d != load)) sapi.World.SpawnItemEntity(extra, Center(p));
            if (load == null) { m.Finish(); return; }
            if (m.Carried != null) { sapi.World.SpawnItemEntity(load, Center(p)); m.Finish(); return; }
            m.Carried = load;
            m.Assign(IsRubble(load) && !IsStockItem(load) ? ClanJob.Haul : ClanJob.Return);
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

        public static bool IsRubble(ItemStack s)
        {
            if (s?.Collectible == null) return false;
            if (s.Block != null) return s.Block.BlockMaterial is EnumBlockMaterial.Soil or EnumBlockMaterial.Sand or EnumBlockMaterial.Gravel or EnumBlockMaterial.Stone;
            string path = s.Collectible.Code.Path;
            return path.StartsWith("stone-") || path.StartsWith("rock-");
        }

        /// <summary>Lowest free ground spot of a column: the first air above solid footing, from the top down.</summary>
        BlockPos Ground(int x, int z, int dim)
        {
            var ba = sapi.World.BlockAccessor;
            int h = ba.GetRainMapHeightAt(x, z);
            if (h <= 0) return null;
            var p = new BlockPos(x, h, z, dim);
            while (p.Y > 1)
            {
                var b = ba.GetBlock(p);
                if (b.Id == 0 || (b.Replaceable >= 6000 && !(ba.GetBlockEntity(p) is Vintagestory.GameContent.BlockEntityGroundStorage))) { p.Y--; continue; }
                break;
            }
            // p is now the topmost solid block or pile; a pile is itself the spot.
            return ba.GetBlockEntity(p) is Vintagestory.GameContent.BlockEntityGroundStorage ? p : p.UpCopy();
        }

        HashSet<(int, int)> PlanCells(ClanState clan, ClanRuntime rt) => new(PlanOf(clan, rt).Select(pb => (pb.Dx, pb.Dz)));

        /// <summary>Carries a find to the camp stockpile and sets it down as real piles (or as a block, for blocks the game won't pile).</summary>
        void WorkStore(EntityBehaviorClansman m, ClanState clan, float dt, ref double accum)
        {
            var carried = m.Carried;
            if (carried == null) { m.Finish(); return; }
            var rt = Rt(clan);
            var spot = StockSpot(clan, rt, carried);
            if (spot == null && clan.MineOpen) { m.Assign(ClanJob.Haul); return; } // nowhere left at camp: it goes on the heap rather than vanishing
            if (spot == null)
            {
                if (!Reach(m, new Vec3d(clan.X, clan.Y, clan.Z), 3, Cfg.WorkSpeed)) return;
                sapi.World.SpawnItemEntity(carried, m.entity.Pos.XYZ); // laid down at the totem; the server's normal item rules apply
                m.Carried = null;
                m.Finish();
                return;
            }
            if (!Reach(m, Center(spot), 2.5, Cfg.WorkSpeed)) return;
            accum += dt;
            if (accum < 1 || !TakeToken()) return;
            int put = Piles.Put(sapi.World, spot, carried);
            if (put == 0 && !Piles.CanPile(carried) && carried.Block != null && sapi.World.BlockAccessor.GetBlock(spot).Replaceable >= 6000)
            {
                sapi.World.BlockAccessor.SetBlock(carried.Block.BlockId, spot);
                put = 1;
            }
            else if (put == 0 && !Piles.CanPile(carried) && carried.Block == null)
            {
                // The game has no pile for this item: it is laid at the stockpile, where the server's normal item rules apply.
                sapi.World.SpawnItemEntity(carried, Center(spot));
                sapi.Logger.Notification("[wyrmbond] {0}: {1} can't be piled; laid on the ground at the stockpile", clan.Name, carried.Collectible.Code);
                put = carried.StackSize;
            }
            if (put > 0 && !clan.Piles.Any(a => a[0] == spot.X && a[1] == spot.Y && a[2] == spot.Z)) clan.Piles.Add(new[] { spot.X, spot.Y, spot.Z });
            carried.StackSize -= put;
            m.Carried = carried.StackSize > 0 ? carried : null;
            accum = 0;
            if (m.Carried == null) m.Finish();
        }

        /// <summary>A pile of the same thing with room, else the nearest free stockpile cell inside the camp, spiralling out from beside the totem.</summary>
        BlockPos StockSpot(ClanState clan, ClanRuntime rt, ItemStack s)
        {
            foreach (var a in clan.Piles)
            {
                var p = new BlockPos(a[0], a[1], a[2], clan.Dimension);
                if (Piles.RoomIn(sapi.World, p, s) > 0) return p;
            }
            var plan = PlanCells(clan, rt);
            int cx = (int)Math.Floor(clan.X), cz = (int)Math.Floor(clan.Z);
            int maxR = (int)ClanRules.TerritoryRadius(clan, S);
            for (int r = 2; r <= maxR; r++)
                for (int dx = -r; dx <= r; dx++)
                    for (int dz = -r; dz <= r; dz++)
                    {
                        if (Math.Max(Math.Abs(dx), Math.Abs(dz)) != r) continue;
                        if (plan.Contains((dx, dz)) || (Math.Abs(dz) <= 1 && Math.Abs(dx) >= S.PalisadeRadius - 2)) continue; // keep the gates' path clear
                        if (dx % 2 != 0) continue; // leave walkways between rows of piles
                        var p = Ground(cx + dx, cz + dz, clan.Dimension);
                        if (p == null || rt.Failed.Contains(p.Key())) continue;
                        var b = sapi.World.BlockAccessor.GetBlock(p);
                        if (sapi.World.BlockAccessor.GetBlockEntity(p) is Vintagestory.GameContent.BlockEntityGroundStorage) { if (Piles.RoomIn(sapi.World, p, s) > 0) return p; continue; }
                        if (b.Replaceable >= 6000 && !b.IsLiquid()) return p;
                    }
            return null;
        }

        /// <summary>The spoil heap: east of the pit, past its rim. When a heap gets tall the next one starts further out.</summary>
        Vec3d HeapCenter(ClanState clan)
        {
            double r = MinePlanner.Radius(clan.Population, S);
            return new Vec3d(clan.MineX + r + 10 + 12 * clan.HeapShift + 0.5, 0, clan.MineZ + 0.5);
        }

        void WorkHaul(EntityBehaviorClansman m, ClanState clan, float dt, ref double accum)
        {
            var carried = m.Carried;
            if (carried == null) { m.Finish(); return; }
            if (!clan.MineOpen) { m.Assign(ClanJob.Return); return; }
            var spot = m.WorkPos ?? HeapSpot(clan, carried);
            if (spot == null) { m.Assign(ClanJob.Return); return; }
            m.WorkPos = spot;
            if (!Reach(m, Center(spot), 2.8, Cfg.WorkSpeed)) return;
            accum += dt;
            Swing(m.entity);
            if (accum < 1.5 || !TakeToken()) return;
            var ba = sapi.World.BlockAccessor;
            int done = 0;
            if (carried.Block != null && !Piles.CanPile(carried))
            {
                if (ba.GetBlock(spot).Replaceable >= 6000 && sapi.World.GetEntitiesAround(Center(spot), 0.9f, 1.5f, x => x.Alive).Length == 0)
                {
                    ba.SetBlock(carried.Block.BlockId, spot);
                    ba.TriggerNeighbourBlockUpdate(spot);
                    done = 1;
                }
            }
            else done = Piles.Put(sapi.World, spot, carried);
            if (done == 0 && carried.Block == null && !Piles.CanPile(carried))
            {
                sapi.World.SpawnItemEntity(carried, Center(spot)); // no pile exists for it in the game: laid on the heap
                done = carried.StackSize;
            }
            clan.BlocksHauled += done;
            carried.StackSize -= done;
            m.Carried = carried.StackSize > 0 ? carried : null;
            m.WorkPos = null;
            accum = 0;
            if (m.Carried == null) m.Finish();
        }

        /// <summary>
        /// Where the next load goes: blocks build a mound (lowest spot first, weighted toward the middle); pileable rubble goes in
        /// piles around its foot. A heap more than 6 blocks over the ground moves on.
        /// </summary>
        BlockPos HeapSpot(ClanState clan, ItemStack load)
        {
            var c = HeapCenter(clan);
            int cx = (int)Math.Floor(c.X), cz = (int)Math.Floor(c.Z);
            var baseGround = Ground(cx, cz, clan.Dimension);
            if (baseGround == null) return null;
            bool asBlock = load.Block != null && !Piles.CanPile(load);
            BlockPos best = null; double bestScore = double.MaxValue;
            for (int dx = -5; dx <= 5; dx++)
                for (int dz = -5; dz <= 5; dz++)
                {
                    double dist = Math.Sqrt(dx * dx + dz * dz);
                    if (dist > 5.5) continue;
                    if (!asBlock && dist < 4) continue; // piles ring the mound
                    var p = Ground(cx + dx, cz + dz, clan.Dimension);
                    if (p == null) continue;
                    var b = sapi.World.BlockAccessor.GetBlock(p);
                    if (b.IsLiquid()) continue;
                    if (asBlock && sapi.World.BlockAccessor.GetBlockEntity(p) != null) continue;
                    if (!asBlock && !(b.Replaceable >= 6000 || Piles.RoomIn(sapi.World, p, load) > 0)) continue;
                    double score = p.Y + dist * 0.9;
                    if (score < bestScore) { bestScore = score; best = p; }
                }
            if (best == null || best.Y - baseGround.Y > 6)
            {
                clan.HeapShift++;
                sapi.Logger.Notification("[wyrmbond] {0}'s spoil heap is full; starting a new one further out", clan.Name);
                return null;
            }
            return best;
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
            // Collared orks are put straight to work; everyone else is led to the pen on a lead.
            if (victim.GetBehavior<EntityBehaviorClansman>() == null || victim is EntityPlayer)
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
            // Slave orks wait by the camp between jobs; other captives stay in the pen (they were led in through its gate).
            var m = e.GetBehavior<EntityBehaviorClansman>();
            if (m != null)
            {
                if (m.Busy) return;
                var camp = new Vec3d(clan.X, clan.Y, clan.Z);
                if (e.Pos.XYZ.HorizontalSquareDistanceTo(camp) > 144)
                    e.GetBehavior<EntityBehaviorDirected>()?.MoveTo(camp, 0.03f, 6, 20, vetoAttack: true, reason: "slave", pathfind: true);
                return;
            }
            if (BeingEscorted(e, clan)) return;
            if (e.Pos.XYZ.HorizontalSquareDistanceTo(pen) > S.PenRadius * S.PenRadius)
                e.GetBehavior<EntityBehaviorDirected>()?.MoveTo(pen, 0.025f, 1.5f, 10, vetoAttack: true, reason: "pen", pathfind: true);
        }

        /// <summary>
        /// A pull on the lead: the same push the game gives a player who is hit (knockback), toward the ork holding the lead.
        /// The player's own client moves them; nobody is teleported.
        /// </summary>
        static void Tug(Entity captive, Vec3d toward, double strength)
        {
            double dx = toward.X - captive.Pos.X, dz = toward.Z - captive.Pos.Z;
            double len = Math.Sqrt(dx * dx + dz * dz);
            if (len < 0.01) return;
            var w = captive.WatchedAttributes;
            w.SetDouble("kbdirX", dx / len * strength);
            w.SetDouble("kbdirY", 0.08); // enough to hop a one-block step
            w.SetDouble("kbdirZ", dz / len * strength);
            w.SetInt("onHurtCounter", w.GetInt("onHurtCounter") + 1);
            w.SetFloat("onHurt", 0.01f); // below the game's flinch threshold: a pull, not a hit
            captive.Attributes.SetInt("dmgkb", 1);
        }

        void Lead(Entity captive, Vec3d to, double slack)
        {
            double d = Math.Sqrt(captive.Pos.XYZ.HorizontalSquareDistanceTo(to));
            if (d <= slack) return;
            if (captive is EntityPlayer) Tug(captive, to, Math.Min(0.25, 0.06 + 0.04 * d));
            else captive.GetBehavior<EntityBehaviorDirected>()?.MoveTo(to, 0.04f, (float)Math.Max(1, slack - 0.5), 3, vetoAttack: true, reason: "led", pathfind: false);
        }

        /// <summary>
        /// Phases (kept in PlanIndex): 0 lead the captive to the pen gate; 1 take the gate logs out (they're carried);
        /// 2 pull the captive through into the pen; 3 put the gate logs back. Captor waits whenever the captive lags.
        /// </summary>
        void WorkEscort(EntityBehaviorClansman m, ClanState clan, float dt)
        {
            var captive = sapi.World.GetEntityById(m.TargetEntityId);
            if (captive == null || !captive.Alive || captive.WatchedAttributes.GetString(EntityBehaviorCaptive.CaptiveKey) != clan.Id.ToString()) { CloseGateOrFinish(m, clan); return; }
            var e = m.entity;
            var rt = Rt(clan);
            var pen = PenCenter(clan);
            var (gx, gz) = PenPlan.Gate(S);
            var gate = PlanPos(clan, rt, new PlanBlock(gx, 0, gz, "pen"));
            if (gate == null) { m.Finish(); return; }
            var outside = new Vec3d(gate.X + 0.5, gate.Y, gate.Z + 0.5 - 2); // gate faces north, toward camp
            int phase = Math.Max(0, m.PlanIndex);
            if (phase > 0 && m.Carried != null && !(m.Carried.Block?.Code.Path.StartsWith("log-") ?? false)) { sapi.World.SpawnItemEntity(m.Carried, e.Pos.XYZ); m.Carried = null; }

            switch (phase)
            {
                case 0:
                {
                    Lead(captive, e.Pos.XYZ, 2.5);
                    if (captive.Pos.DistanceTo(e.Pos) > 7) return; // wait for the captive
                    if (!Reach(m, outside, 1.5, Cfg.WorkSpeed)) return;
                    if (captive.Pos.DistanceTo(e.Pos) <= 4) m.PlanIndex = 1;
                    return;
                }
                case 1:
                {
                    Lead(captive, e.Pos.XYZ, 2.5);
                    var ba = sapi.World.BlockAccessor;
                    for (int y = 0; y < 2; y++)
                    {
                        var p = gate.UpCopy(y);
                        var b = ba.GetBlock(p);
                        if (b.Id == 0 || b.Replaceable >= 6000) continue;
                        if (!b.Code.Path.StartsWith("log-")) { m.Finish(); return; } // something else blocks the gate
                        if (!TakeToken()) return;
                        var drops = b.GetDrops(sapi.World, p, null) ?? Array.Empty<ItemStack>();
                        ba.SetBlock(0, p);
                        ba.TriggerNeighbourBlockUpdate(p);
                        foreach (var d in drops)
                        {
                            if (d == null) continue;
                            if (m.Carried == null) m.Carried = d;
                            else if (m.Carried.Equals(sapi.World, d, GlobalConstants.IgnoredStackAttributes)) m.Carried.StackSize += d.StackSize;
                            else sapi.World.SpawnItemEntity(d, Center(p));
                        }
                        return; // one log per tick
                    }
                    m.PlanIndex = 2;
                    return;
                }
                case 2:
                {
                    Face(e, gate);
                    // Through the gap and into the middle.
                    var through = new Vec3d(gate.X + 0.5, gate.Y, gate.Z + 0.5);
                    bool pastGate = captive.Pos.Z > gate.Z + 0.8;
                    Lead(captive, pastGate ? pen : through, pastGate ? S.PenRadius - 1.5 : 0.4);
                    if (pastGate && captive.Pos.XYZ.HorizontalSquareDistanceTo(pen) <= (S.PenRadius - 1.2) * (S.PenRadius - 1.2)) m.PlanIndex = 3;
                    return;
                }
                default:
                    CloseGateOrFinish(m, clan);
                    return;
            }
        }

        /// <summary>Puts the carried gate logs back. Without logs the gap stays open and the camp's builders fill it (it's in the plan).</summary>
        void CloseGateOrFinish(EntityBehaviorClansman m, ClanState clan)
        {
            var rt = Rt(clan);
            var (gx, gz) = PenPlan.Gate(S);
            var gate = PlanPos(clan, rt, new PlanBlock(gx, 0, gz, "pen"));
            var log = m.Carried;
            if (gate == null || log?.Block == null || !log.Block.Code.Path.StartsWith("log-")) { m.Finish(); return; }
            var ba = sapi.World.BlockAccessor;
            for (int y = 0; y < 2; y++)
            {
                var p = gate.UpCopy(y);
                if (ba.GetBlock(p).Replaceable < 6000) continue;
                if (sapi.World.GetEntitiesAround(Center(p), 0.9f, 1.5f, x => x.Alive).Length > 0) return; // someone in the gap
                if (!TakeToken()) return;
                ba.SetBlock(log.Block.BlockId, p);
                ba.TriggerNeighbourBlockUpdate(p);
                log.StackSize--;
                m.Carried = log.StackSize > 0 ? log : null;
                if (m.Carried == null) { m.Finish(); return; }
                return;
            }
            m.Finish(); // gate shut; any spare log is carried on to the next job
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

        /// <summary>What's really on the clan's piles right now (loaded ones only).</summary>
        public Dictionary<string, int> StockCounts(ClanState c)
        {
            var d = new Dictionary<string, int>();
            foreach (var a in c.Piles.ToList())
            {
                var p = new BlockPos(a[0], a[1], a[2], c.Dimension);
                if (sapi.World.BlockAccessor.GetChunkAtBlockPos(p) == null) continue;
                var st = Piles.Contents(sapi.World, p, out int n);
                if (st == null)
                {
                    var b = sapi.World.BlockAccessor.GetBlock(p);
                    if (b.Id == 0) { c.Piles.Remove(a); continue; }
                    st = new ItemStack(b); n = 1;
                }
                string code = st.Collectible.Code.ToString();
                d[code] = (d.TryGetValue(code, out int have) ? have : 0) + n;
            }
            return d;
        }

        string DescribeStage2(ClanState c)
        {
            var sb = new StringBuilder();
            if (c.MineOpen) sb.Append($" | pit at {c.MineX} {c.MineZ}, layer {c.MineLayer}, r={MinePlanner.Radius(c.Population, S):0}, {c.BlocksMined} blocks dug");
            var stock = StockCounts(c);
            if (stock.Count > 0) sb.Append($" | stockpile ({c.Piles.Count} piles): " + string.Join(", ", stock.OrderByDescending(kv => kv.Value).Take(8).Select(kv => $"{kv.Value} {kv.Key.Replace("game:", "")}")));
            if (c.BlocksHauled > 0) sb.Append($" | {c.BlocksHauled} loads on the spoil heap");
            if (c.PenReady || c.Captives.Count > 0) sb.Append($" | pen {(c.PenReady ? "built" : "unfinished")}, {c.Captives.Count} captives (taken {c.Captured}, lost {c.Escaped})");
            return sb.ToString();
        }
    }
}
