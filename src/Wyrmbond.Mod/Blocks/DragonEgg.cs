using System;
using System.Linq;
using System.Text;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Wyrmbond.Core;
using Wyrmbond.Mod.Behaviors;

namespace Wyrmbond.Mod.Blocks
{
    /// <summary>
    /// A dragon egg. Laid only by a mated, well-fed dragon. It can be picked up (taking one from a nest earns the parents'
    /// hatred) and set down anywhere; it only hatches after enough warm days, near a parent or a fire/lava/forge.
    /// Whoever stands closest when it hatches, with no parent near, is who the hatchling imprints on.
    /// </summary>
    public class BlockDragonEgg : Block
    {
        public const string ClassName = "wyrmbond.BlockDragonEgg";

        public override ItemStack[] GetDrops(IWorldAccessor world, BlockPos pos, IPlayer byPlayer, float dropQuantityMultiplier = 1)
        {
            var stack = new ItemStack(this);
            (world.BlockAccessor.GetBlockEntity(pos) as BlockEntityDragonEgg)?.WriteTo(stack);
            return new[] { stack };
        }

        public override ItemStack OnPickBlock(IWorldAccessor world, BlockPos pos) => GetDrops(world, pos, null)[0];

        public override void OnBlockBroken(IWorldAccessor world, BlockPos pos, IPlayer byPlayer, float dropQuantityMultiplier = 1)
        {
            if (world.Side == EnumAppSide.Server && byPlayer is IServerPlayer sp && world.BlockAccessor.GetBlockEntity(pos) is BlockEntityDragonEgg be && be.FromNest)
                WyrmbondSystem.Instance?.Dragons?.EggStolen(be.MotherId, be.FatherId, sp);
            base.OnBlockBroken(world, pos, byPlayer, dropQuantityMultiplier);
        }

        public override bool DoPlaceBlock(IWorldAccessor world, IPlayer byPlayer, BlockSelection blockSel, ItemStack byItemStack)
        {
            bool ok = base.DoPlaceBlock(world, byPlayer, blockSel, byItemStack);
            if (ok && world.BlockAccessor.GetBlockEntity(blockSel.Position) is BlockEntityDragonEgg be)
            {
                be.ReadFrom(byItemStack);
                be.FromNest = false; // set down by a person: taking it again is not a theft from its parents
                be.MarkDirty();
            }
            return ok;
        }

        public override void GetHeldItemInfo(ItemSlot inSlot, StringBuilder dsc, IWorldAccessor world, bool withDebugInfo)
        {
            base.GetHeldItemInfo(inSlot, dsc, world, withDebugInfo);
            var a = inSlot.Itemstack?.Attributes;
            if (a == null) return;
            double warm = a.GetDouble("warmDays");
            var cfg = WyrmbondSystem.Config?.Dragons ?? new DragonSettings();
            if (a.HasAttribute("entityCode")) dsc.AppendLine(Lang.Get("wyrmbond:egg-warmth", warm.ToString("0.0"), cfg.EggWarmDaysToHatch.ToString("0")));
            else dsc.AppendLine(Lang.Get("wyrmbond:egg-dead"));
        }
    }

    public class BlockEntityDragonEgg : BlockEntity
    {
        public const string ClassName = "wyrmbond.DragonEgg";
        public string EntityCode;
        public long MotherId, FatherId;
        public string OwnerUid;
        public double LaidDays, WarmDays, LastTickDays = -1;
        public bool FromNest = true;
        bool warm;
        long tickId;

        public void Setup(string entityCode, long mother, long father, string ownerUid, double nowDays)
        {
            EntityCode = entityCode; MotherId = mother; FatherId = father; OwnerUid = ownerUid;
            LaidDays = nowDays; LastTickDays = nowDays; WarmDays = 0;
            FromNest = ownerUid == null; // a bonded dragon's egg belongs to its owner
            MarkDirty();
        }

        public override void Initialize(ICoreAPI api)
        {
            base.Initialize(api);
            if (api.Side == EnumAppSide.Server) tickId = RegisterGameTickListener(OnTick, 10000, api.World.Rand.Next(5000));
        }

        static DragonSettings D => WyrmbondSystem.Config?.Dragons ?? new DragonSettings();

        void OnTick(float dt)
        {
            if (EntityCode == null || WyrmbondSystem.Config?.EnableDragonBreeding == false) return;
            double now = Api.World.Calendar.TotalDays;
            if (LastTickDays < 0) LastTickDays = now;
            double elapsed = now - LastTickDays;
            LastTickDays = now;
            warm = IsWarm();
            WarmDays = DragonRules.Warm(WarmDays, elapsed, warm);
            if (DragonRules.ShouldHatch(WarmDays, D)) Hatch();
            else MarkDirty();
        }

        bool IsWarm()
        {
            var center = Pos.ToVec3d().Add(0.5, 0.5, 0.5);
            foreach (long id in new[] { MotherId, FatherId })
            {
                if (id == 0) continue;
                var e = Api.World.GetEntityById(id);
                if (e != null && e.Alive && e.Pos.XYZ.DistanceTo(center) <= D.ParentWarmRange) return true;
            }
            var heat = WyrmbondSystem.Config?.HeatBlocks;
            if (heat == null || heat.Count == 0) return false;
            int r = (int)Math.Ceiling(D.HeatRange);
            bool found = false;
            Api.World.BlockAccessor.WalkBlocks(Pos.AddCopy(-r, -r, -r), Pos.AddCopy(r, r, r), (b, x, y, z) =>
            {
                if (!found && b.Id != 0 && Glob.MatchAny(heat, b.Code.ToString())) found = true;
            });
            return found;
        }

        void Hatch()
        {
            var sapi = Api as ICoreServerAPI;
            var type = sapi.World.GetEntityType(new AssetLocation(EntityCode));
            if (type == null)
            {
                sapi.Logger.Warning("[wyrmbond] Egg at {0} can't hatch: no entity type {1}", Pos, EntityCode);
                EntityCode = null;
                MarkDirty();
                return;
            }
            var center = Pos.ToVec3d().Add(0.5, 0.1, 0.5);

            // Imprinting: a parent close by keeps it wild; otherwise the nearest person within reach becomes its own.
            bool parentNear = new[] { MotherId, FatherId }.Any(id =>
            {
                var e = id == 0 ? null : sapi.World.GetEntityById(id);
                return e != null && e.Alive && e.Pos.XYZ.DistanceTo(center) < 24;
            });
            IServerPlayer imprint = null;
            if (!parentNear)
            {
                double best = D.ImprintRange;
                foreach (var p in sapi.World.AllOnlinePlayers.OfType<IServerPlayer>())
                {
                    if (p.Entity == null || !p.Entity.Alive || p.Entity.Pos.Dimension != Pos.dimension) continue;
                    if (p.WorldData.CurrentGameMode == EnumGameMode.Spectator) continue;
                    double d = p.Entity.Pos.XYZ.DistanceTo(center);
                    if (d <= best) { best = d; imprint = p; }
                }
                // An owner's egg is theirs, even if they aren't the one standing closest.
                if (OwnerUid != null && sapi.World.PlayerByUid(OwnerUid) is IServerPlayer owner && owner.Entity != null && owner.Entity.Pos.XYZ.DistanceTo(center) < 24) imprint = owner;
            }

            var entity = sapi.World.ClassRegistry.CreateEntity(type);
            entity.Pos.SetPos(center);
            entity.Pos.Yaw = (float)(sapi.World.Rand.NextDouble() * GameMath.TWOPI);
            entity.Pos.Dimension = Pos.dimension;
            sapi.World.BlockAccessor.SetBlock(0, Pos);
            sapi.World.SpawnEntity(entity);

            var mind = entity.GetBehavior<EntityBehaviorDragonMind>();
            mind?.BeginYouth(MotherId, FatherId, imprint?.PlayerUID, sapi.World.Calendar.TotalDays);
            var mount = entity.GetBehavior<EntityBehaviorWyrmMount>();
            if (imprint != null && mount != null) mount.BondTo(imprint, imprinted: true);
            sapi.Logger.Notification("[wyrmbond] A {0} hatched at {1}{2}", EntityCode, Pos, imprint != null ? " and imprinted on " + imprint.PlayerName : "");
            if (imprint != null && mind != null) mind.SayTo(imprint, "hatch", Attitude.Bonded, force: true);
        }

        public void WriteTo(ItemStack stack)
        {
            if (EntityCode == null) return;
            var a = stack.Attributes;
            a.SetString("entityCode", EntityCode);
            a.SetLong("mother", MotherId);
            a.SetLong("father", FatherId);
            if (OwnerUid != null) a.SetString("owner", OwnerUid);
            a.SetDouble("laid", LaidDays);
            a.SetDouble("warmDays", WarmDays);
        }

        public void ReadFrom(ItemStack stack)
        {
            var a = stack?.Attributes;
            if (a == null || !a.HasAttribute("entityCode")) { EntityCode = null; return; }
            EntityCode = a.GetString("entityCode");
            MotherId = a.GetLong("mother");
            FatherId = a.GetLong("father");
            OwnerUid = a.GetString("owner");
            LaidDays = a.GetDouble("laid");
            WarmDays = a.GetDouble("warmDays");
            LastTickDays = Api?.World.Calendar.TotalDays ?? -1;
        }

        public override void ToTreeAttributes(ITreeAttribute tree)
        {
            base.ToTreeAttributes(tree);
            if (EntityCode != null) tree.SetString("entityCode", EntityCode);
            tree.SetLong("mother", MotherId);
            tree.SetLong("father", FatherId);
            if (OwnerUid != null) tree.SetString("owner", OwnerUid);
            tree.SetDouble("laid", LaidDays);
            tree.SetDouble("warmDays", WarmDays);
            tree.SetDouble("lastTick", LastTickDays);
            tree.SetBool("fromNest", FromNest);
            tree.SetBool("warm", warm);
        }

        public override void FromTreeAttributes(ITreeAttribute tree, IWorldAccessor worldAccessForResolve)
        {
            base.FromTreeAttributes(tree, worldAccessForResolve);
            EntityCode = tree.GetString("entityCode");
            MotherId = tree.GetLong("mother");
            FatherId = tree.GetLong("father");
            OwnerUid = tree.GetString("owner");
            LaidDays = tree.GetDouble("laid");
            WarmDays = tree.GetDouble("warmDays");
            LastTickDays = tree.GetDouble("lastTick", -1);
            FromNest = tree.GetBool("fromNest", true);
            warm = tree.GetBool("warm");
        }

        public override void GetBlockInfo(IPlayer forPlayer, StringBuilder dsc)
        {
            base.GetBlockInfo(forPlayer, dsc);
            if (EntityCode == null) { dsc.AppendLine(Lang.Get("wyrmbond:egg-dead")); return; }
            dsc.AppendLine(Lang.Get("wyrmbond:egg-warmth", WarmDays.ToString("0.0"), D.EggWarmDaysToHatch.ToString("0")));
            dsc.AppendLine(Lang.Get(warm ? "wyrmbond:egg-warm" : "wyrmbond:egg-cold"));
        }
    }
}
