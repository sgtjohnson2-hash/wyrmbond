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
    /// Burning: every BlightScanSeconds a healthy dragon looks at BlightSamples random columns around its lair (or nest) and
    /// around itself, out to BlightBurnRadius. When it sees Murmur blocks (domain "murmur") it flies over and breathes on
    /// them: Murmur's own Ignite is called, so the burn wave runs through the connected rot and hurts a heart exactly as a
    /// player's torch would, and a real vanilla fire block is placed above when there is air. One breath per
    /// BlightBreathSeconds, scaled by the load governor. It gives up on a spot it can't reach after BlightGiveUpSeconds.
    ///
    /// Infection is Murmur's: a dragon fills up like any creature. When Murmur would turn it, it asks the handlers in
    /// ObjectCache "murmur.turnHandlers"; wyrmbond answers for dragons, so the dragon is not replaced by a thrall but stays
    /// itself, marked WatchedAttributes "murmur:turned" = true and "wyrmbondBlighted" = true. A blighted dragon stops
    /// burning blight, nesting and hunting for food, attacks anything that isn't Murmur, and every SporePlasmaSeconds
    /// breathes spore plasma at the nearest living non-Murmur creature or player within SporePlasmaRange through
    /// ObjectCache "murmur.sporeBurst" (Murmur owns the effect: particles, infection, rot). Without those Murmur hooks a
    /// taken dragon dies and rises as a thrall, Murmur's default.
    /// </summary>
    public partial class EntityBehaviorDragonMind
    {
        public const string BlightedKey = "wyrmbondBlighted";
        public bool Blighted => entity.WatchedAttributes.GetBool(BlightedKey);

        BlockPos blightTarget;
        double blightTargetSince, nextBlightScanMs, nextBreathMs, nextPlasmaMs;
        static bool warnedNoPlasma;

        // ---------- the hooks into Murmur ----------
        static MethodInfo murmurIgnite;
        static object murmurSystem;

        bool IgniteBlight(BlockPos pos)
        {
            if (sapi.ObjectCache.TryGetValue("murmur.ignite", out var o) && o is Action<BlockPos, string> ignite) { ignite(pos, null); return true; }
            // Murmur 0.3.2 and older: MurmurSystem.Ignite(BlockPos, string) is public and documented as safe to call.
            if (murmurSystem == null)
            {
                murmurSystem = sapi.ModLoader.Systems.FirstOrDefault(s => s.GetType().FullName == "Murmur.MurmurSystem");
                murmurIgnite = murmurSystem?.GetType().GetMethod("Ignite", new[] { typeof(BlockPos), typeof(string) });
            }
            if (murmurIgnite == null) return false;
            murmurIgnite.Invoke(murmurSystem, new object[] { pos, null });
            return true;
        }

        static bool IsBlight(Block b) => b != null && b.Id != 0 && b.Code?.Domain == "murmur";

        static bool IsMurmur(Entity e) => e.Code?.Domain == "murmur" || e.WatchedAttributes.GetBool("murmur:turned");

        /// <summary>Called by Murmur (through wyrmbond's turn handler) when the blight takes this dragon.</summary>
        public void BecomeBlighted()
        {
            if (Blighted) return;
            entity.WatchedAttributes.SetBool(BlightedKey, true);
            entity.WatchedAttributes.SetBool("murmur:turned", true);
            if (vendettaGroup != null) EndVendetta("the blight took it");
            blightTarget = null;
            entity.GetBehavior<EntityBehaviorDirected>()?.Clear();
            sapi.Logger.Notification("[wyrmbond] {0} has been taken by the Murmur and breathes spore plasma now", Name);
            dirty = true;
        }

        /// <summary>Slow tick. True while the dragon is busy with the blight (so it doesn't wander off to hunt).</summary>
        bool TickBlight()
        {
            if (Blighted) { TickSporePlasma(); return true; }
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
        void TickSporePlasma()
        {
            if (!D.BlightedDragons) return;
            double now = entity.World.ElapsedMilliseconds;
            if (now < nextPlasmaMs) return;
            if (!(sapi.ObjectCache.TryGetValue("murmur.sporeBurst", out var o) && o is Action<Vec3d, float, float, long> burst))
            {
                if (!warnedNoPlasma) { warnedNoPlasma = true; sapi.Logger.Warning("[wyrmbond] Murmur has no murmur.sporeBurst hook: blighted dragons can't breathe spore plasma"); }
                return;
            }
            double range = D.SporePlasmaRange;
            var me = entity.Pos.XYZ;
            var target = sapi.World.GetEntitiesAround(me, (float)range, (float)range, e =>
                    e != entity && e.Alive && e is EntityAgent && !IsMurmur(e) &&
                    e.GetBehavior<EntityBehaviorHealth>() != null &&
                    !(e is EntityPlayer p && p.Player?.WorldData?.CurrentGameMode is EnumGameMode.Creative or EnumGameMode.Spectator))
                .OrderBy(e => e.Pos.SquareDistanceTo(me)).FirstOrDefault();
            if (target == null) return;
            double factor = Math.Max(0.2, WyrmbondSystem.Instance?.Governor?.Factor ?? 1);
            nextPlasmaMs = now + D.SporePlasmaSeconds * 1000 / factor;
            entity.GetBehavior<EntityBehaviorDirected>()?.MoveTo(target.Pos.XYZ.AddCopy(0, 4, 0), 0.05f, 8, 4, vetoAttack: false, reason: "spore plasma", pathfind: false);
            burst(target.Pos.XYZ, (float)D.SporePlasmaRadius, (float)D.SporePlasmaInfection, entity.EntityId);
            sapi.Logger.Notification("[wyrmbond] blighted {0} spat spore plasma at {1}", Name, target.Code);
        }

        bool BlightedMayDo(IAiTask task)
        {
            var target = TaskTargets.Of(task);
            return target == null || !IsMurmur(target);
        }

        /// <summary>Registers wyrmbond's answer for dragons with Murmur's turn handlers, when Murmur offers them.</summary>
        public static void HookMurmur(ICoreServerAPI api)
        {
            if (!(api.ObjectCache.TryGetValue("murmur.turnHandlers", out var o) && o is List<System.Func<Entity, bool>> handlers)) return;
            handlers.Add(e =>
            {
                var mind = e.GetBehavior<EntityBehaviorDragonMind>();
                if (mind == null || !D.BlightedDragons) return false;
                mind.BecomeBlighted();
                return true;
            });
            api.Logger.Notification("[wyrmbond] Murmur turn handler registered: blighted dragons stay dragons");
        }
    }
}
