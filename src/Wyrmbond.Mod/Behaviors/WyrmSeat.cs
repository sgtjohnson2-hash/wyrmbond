using System;
using System.Linq;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace Wyrmbond.Mod.Behaviors
{
    /// <summary>
    /// A seat with no attachment point in the model. The rider is placed at a fixed offset from the dragon's feet,
    /// turned with the dragon's yaw, so we never touch the Fantasy Creatures shape files.
    /// </summary>
    public class WyrmSeat : EntityRideableSeat
    {
        public const string ClassName = "wyrmbondseat";
        readonly EntityPos pos = new EntityPos();
        AnimationMetaData riderAnim;

        public WyrmSeat(IMountable mount, string seatId, SeatConfig config) : base(mount, seatId, config)
        {
            RideableClassName = ClassName;
        }

        EntityBehaviorWyrmMount Mount => mountedEntity as EntityBehaviorWyrmMount;

        public override EnumMountAngleMode AngleMode => EnumMountAngleMode.Unaffected;

        public override AnimationMetaData SuggestedAnimation
        {
            get
            {
                string anim = WyrmbondSystem.Config?.RiderAnimation;
                if (string.IsNullOrEmpty(anim)) return null;
                if (riderAnim == null || riderAnim.Animation != anim)
                {
                    riderAnim = new AnimationMetaData { Code = "wyrmbond-ride", Animation = anim, Weight = 10, BlendMode = EnumAnimationBlendMode.Average }.Init();
                }
                return riderAnim;
            }
        }

        public override Vec3f LocalEyePos => new Vec3f(0, (float)(WyrmbondSystem.Config?.RiderEyeHeight ?? 1.5), 0);

        public override EntityPos SeatPosition
        {
            get
            {
                var e = Entity;
                var m = Mount;
                double up = m?.SeatUp ?? 2.3, fwd = m?.SeatForward ?? 0.2, side = m?.SeatSide ?? 0;
                double yaw = e.Pos.Yaw;
                // Entity AI convention: yaw = atan2(dx, dz) so forward is (sin, cos); right is forward turned -90 degrees.
                double fx = Math.Sin(yaw), fz = Math.Cos(yaw);
                double rx = -fz, rz = fx;
                pos.SetFrom(mountedEntity.Position);
                pos.Add(fx * fwd + rx * side, up, fz * fwd + rz * side);
                pos.Roll = 0;
                pos.Pitch = 0;
                pos.Yaw = e.Pos.Yaw;
                return pos;
            }
        }

        public override Matrixf RenderTransform => new Matrixf();

        public override bool CanMount(EntityAgent agent)
        {
            if (agent is not EntityPlayer player) return false;
            var m = Mount;
            if (m == null) return false;
            string err = m.WhyCantRide(player, config?.Controllable == true);
            if (err != null)
            {
                (player.World.Api as ICoreClientAPI)?.TriggerIngameError(this, "wyrmbond-cantride", err);
                return false;
            }
            return true;
        }

        public static new IMountableSeat GetMountable(IWorldAccessor world, TreeAttribute tree)
        {
            Entity e = world.GetEntityById(tree.GetLong("entityIdMount"));
            var bh = e?.GetBehavior<EntityBehaviorWyrmMount>();
            return bh?.Seats?.FirstOrDefault(s => s.SeatId == tree.GetString("seatId"));
        }
    }
}
