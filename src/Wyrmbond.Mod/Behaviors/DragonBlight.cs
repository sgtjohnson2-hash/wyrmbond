using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace Wyrmbond.Mod.Behaviors
{
    /// <summary>
    /// Bill's rule (12-08): dragons hate the Murmur blight and burn it out from around them. They can also be taken by it
    /// and become a blighted dragon that breathes spore plasma.
    ///
    /// Burning (ours): every BlightScanSeconds a healthy dragon looks for rot around its lair (or nest), out to
    /// BlightBurnRadius, and around itself. It asks Murmur's "murmur.findRot" (Murmur 0.4.0+), else samples BlightSamples
    /// random columns. It flies over and breathes fire: Murmur's "murmur.ignite" (else MurmurSystem.Ignite by reflection)
    /// runs the burn wave through the connected rot and hurts a heart as a player's torch would, and a real vanilla fire
    /// block goes above it. One breath per BlightBreathSeconds, scaled by the load governor; it gives up on a spot it can't
    /// reach after BlightGiveUpSeconds. A healthy dragon also sets a blighted dragon within 12 blocks on fire.
    ///
    /// Infection, turning and spore plasma are Murmur's (0.4.0+): a taken dragon keeps its body, gets "murmur:blighted",
    /// loses its bond, and Murmur fires the plasma. Our mind then stands down: no burning, speech, taming, bargaining,
    /// mating, eggs, nest or vendettas, and it may attack anything that isn't Murmur.
    /// </summary>
    public partial class EntityBehaviorDragonMind
    {
        public bool Blighted => IsBlightedDragon(entity);

        public static bool IsBlightedDragon(Entity e)
        {
            if (e == null) return false;
            if (e.WatchedAttributes.GetBool("murmur:blighted") || e.WatchedAttributes.GetBool("murmur:turned")) return true;
            var api = e.Api as ICoreServerAPI;
            return api != null && api.ObjectCache.TryGetValue("murmur.isBlighted", out var o) && o is System.Func<Entity, bool> f && f(e);
        }

        BlockPos blightTarget;
        double blightTargetSince, nextBlightScanMs, nextBreathMs;
        bool wasBlighted;

        // ---------- the hooks into Murmur ----------
        static MethodInfo murmurIgnite;
        static object murmurSystem;

        bool IgniteBlight(BlockPos pos)
        {
            if (sapi.ObjectCache.TryGetValue("murmur.ignite", out var o) && o is Action<BlockPos, string> ignite) { ignite(pos, Name); return true; }
            // Murmur 0.3.2 and older: MurmurSystem.Ignite(BlockPos, string) is public and documented as safe to call.
            if (murmurSystem == null)
            {
                murmurSystem = sapi.ModLoader.Systems.FirstOrDefault(s => s.GetType().FullName == "Murmur.MurmurSystem");
                murmurIgnite = murmurSystem?.GetType().GetMethod("Ignite", new[] { typeof(BlockPos), typeof(string) });
            }
            if (murmurIgnite == null) return false;
            murmurIgnite.Invoke(murmurSystem, new object[] { pos, Name });
            return true;
        }

        static bool IsBlight(Block b) => b != null && b.Id != 0 && b.Code?.Domain == "murmur";

        static bool IsMurmur(Entity e) => e.Code?.Domain == "murmur" || IsBlightedDragon(e);

        void OnBlighted()
        {
            if (vendettaGroup != null) EndVendetta("the blight took it");
            blightTarget = null;
            entity.GetBehavior<EntityBehaviorDirected>()?.Clear();
            sapi.Logger.Notification("[wyrmbond] {0} has been taken by the Murmur", Name);
        }

        /// <summary>Slow tick. True while the dragon is busy with the blight (so it doesn't wander off to hunt).</summary>
        bool TickBlight()
        {
            if (Blighted) { if (!wasBlighted) { wasBlighted = true; OnBlighted(); } return false; }
            if (!D.BurnBlight || Bonded || IsYoung && Age < D.FightAtAge) return false;
            double now = entity.World.ElapsedMilliseconds;
            double factor = Math.Max(0.2, WyrmbondSystem.Instance?.Governor?.Factor ?? 1);
            var ba = sapi.World.BlockAccessor;

            if (blightTarget != null && !IsBlight(ba.GetBlock(blightTarget))) blightTarget = null;
            if (blightTarget != null && now - blightTargetSince > D.BlightGiveUpSeconds * 1000)
            {
                sapi.Logger.Notification("[wyrmbond] {0} could not reach the blight at {1}", Name, blightTarget);
                blightTarget = null;
            }
            if (blightTarget == null)
            {
                if (now >= nextBreathMs) BurnBlightedDragons(now, factor);
                if (now < nextBlightScanMs) return false;
                nextBlightScanMs = now + D.BlightScanSeconds * 1000 / factor;
                blightTarget = FindBlight();
                if (blightTarget == null) return false;
                blightTargetSince = now;
                sapi.Logger.Notification("[wyrmbond] {0} spotted the blight at {1} and goes to burn it", Name, blightTarget);
            }

            var dir = entity.GetBehavior<EntityBehaviorDirected>();
            var at = new Vec3d(blightTarget.X + 0.5, blightTarget.Y + 1, blightTarget.Z + 0.5);
            if (entity.Pos.XYZ.DistanceTo(at) > 10)
            {
                dir?.MoveTo(at.AddCopy(0, 5, 0), 0.05f, 6, 6, vetoAttack: false, reason: "burn blight", pathfind: false);
                return true;
            }
            if (now < nextBreathMs) return true;
            nextBreathMs = now + D.BlightBreathSeconds * 1000 / factor;
            Breathe(blightTarget);
            blightTarget = null;
            nextBlightScanMs = now + 2000; // look again soon: rot rarely comes alone
            return true;
        }

        BlockPos FindBlight()
        {
            var ba = sapi.World.BlockAccessor;
            var rand = entity.World.Rand;
            var lair = entity.WatchedAttributes.GetTreeAttribute("wyrmbondLair");
            var home = lair != null ? new Vec3d(lair.GetDouble("x"), lair.GetDouble("y"), lair.GetDouble("z")) : Nest;
            var centers = new List<(Vec3d c, double r)> { (entity.Pos.XYZ, Math.Min(24, D.BlightBurnRadius)) };
            if (home != null) centers.Add((home, D.BlightBurnRadius));
            if (sapi.ObjectCache.TryGetValue("murmur.findRot", out var o) && o is System.Func<Vec3d, int, BlockPos> findRot)
            {
                foreach (var (c, r) in centers)
                {
                    var p = findRot(c, (int)r);
                    if (p != null) return p;
                }
                return null;
            }
            int dim = entity.Pos.Dimension;
            for (int i = 0; i < D.BlightSamples; i++)
            {
                var (c, r) = centers[i % centers.Count];
                int x = (int)(c.X + (rand.NextDouble() * 2 - 1) * r), z = (int)(c.Z + (rand.NextDouble() * 2 - 1) * r);
                if (ba.GetChunkAtBlockPos(x, (int)c.Y, z) == null) continue;
                int top = ba.GetRainMapHeightAt(x, z);
                if (top <= 0) continue;
                // the rain map stops at tree crowns and spire caps: look a few blocks down too
                for (int y = top; y >= top - 4; y--)
                {
                    var pos = new BlockPos(x, y, z, dim);
                    if (IsBlight(ba.GetBlock(pos))) return pos;
                }
            }
            return null;
        }

        void Breathe(BlockPos pos)
        {
            var ba = sapi.World.BlockAccessor;
            var b = ba.GetBlock(pos);
            bool lit = false;
            try { lit = IgniteBlight(pos); }
            catch (Exception ex) { sapi.Logger.Warning("[wyrmbond] Murmur ignite failed: {0}", ex.InnerException?.Message ?? ex.Message); }
            var air = pos.UpCopy();
            var fire = entity.World.GetBlock(new AssetLocation("fire"));
            if (fire != null && ba.GetBlock(air).Replaceable >= 6000)
            {
                ba.SetBlock(fire.BlockId, air);
                ba.GetBlockEntity(air)?.GetBehavior<BEBehaviorBurning>()?.OnFirePlaced(air, pos, null);
                lit = true;
            }
            if (lit) sapi.Logger.Notification("[wyrmbond] {0} breathed fire on {1} at {2}", Name, b.Code, pos);
        }

        // ---------- blighted ----------
        /// <summary>A healthy dragon sets a blighted dragon close by on fire (vanilla entity burning).</summary>
        void BurnBlightedDragons(double now, double factor)
        {
            var me = entity.Pos.XYZ;
            var foe = sapi.World.GetEntitiesAround(me, 12, 12, e => e != entity && e.Alive && !e.IsOnFire && IsBlightedDragon(e)).FirstOrDefault();
            if (foe == null) return;
            nextBreathMs = now + D.BlightBreathSeconds * 1000 / factor;
            foe.Ignite();
            sapi.Logger.Notification("[wyrmbond] {0} breathed fire on a blighted dragon ({1})", Name, foe.EntityId);
        }

        bool BlightedMayDo(IAiTask task)
        {
            var target = TaskTargets.Of(task);
            return target == null || !IsMurmur(target);
        }
    }
}
