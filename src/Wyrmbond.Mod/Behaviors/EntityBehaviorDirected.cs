using System;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace Wyrmbond.Mod.Behaviors
{
    /// <summary>
    /// Server-side. Lets our systems give a creature a short order (walk somewhere, hold back, flee) on top of
    /// its own Fantasy Creatures AI. While an order runs, idle/wander tasks are held, and optionally attack tasks.
    /// Orders only move the creature. They never change health, damage or loot.
    /// </summary>
    public class EntityBehaviorDirected : EntityBehavior
    {
        public const string Code = "wyrmbond.directed";

        EntityBehaviorTaskAI taskAi;
        bool hooked;
        bool active;
        bool vetoAttack;
        long untilMs;
        Vec3d goal;
        float speed;
        float arriveDist;
        public string Reason { get; private set; }

        public EntityBehaviorDirected(Entity entity) : base(entity) { }

        public override void AfterInitialized(bool onFirstSpawn)
        {
            base.AfterInitialized(onFirstSpawn);
            if (entity.Api.Side != EnumAppSide.Server) return;
            taskAi = entity.GetBehavior<EntityBehaviorTaskAI>();
            if (taskAi != null && !hooked)
            {
                taskAi.TaskManager.OnShouldExecuteTask += Veto;
                hooked = true;
            }
        }

        public bool Active => active && entity.World.ElapsedMilliseconds < untilMs;

        bool Veto(IAiTask task)
        {
            if (!Active) return true;
            if (TaskTargets.IsWander(task)) return false;
            if (vetoAttack && TaskTargets.IsTargeting(task)) return false;
            return true;
        }

        /// <summary>Walk towards a point for up to `seconds`. Fighting is still allowed unless vetoAttack.</summary>
        public void MoveTo(Vec3d target, float moveSpeed, float arriveDistance, double seconds, bool vetoAttack, string reason = "move", bool pathfind = false)
        {
            if (taskAi?.PathTraverser == null || !entity.Alive) return;
            // Don't restart an identical order every tick.
            if (Active && goal != null && goal.SquareDistanceTo(target) < 4 && this.vetoAttack == vetoAttack) { untilMs = entity.World.ElapsedMilliseconds + (long)(seconds * 1000); return; }

            this.vetoAttack = vetoAttack;
            goal = target.Clone();
            speed = moveSpeed;
            arriveDist = arriveDistance;
            untilMs = entity.World.ElapsedMilliseconds + (long)(seconds * 1000);
            active = true;
            Reason = reason;

            var tm = taskAi.TaskManager;
            foreach (var t in tm.ActiveTasksBySlot)
            {
                if (t == null) continue;
                if (TaskTargets.IsWander(t) || (vetoAttack && TaskTargets.IsTargeting(t))) tm.StopTask(t.GetType());
            }
            Failed = false;
            if (!pathfind || !taskAi.PathTraverser.NavigateTo_Async(goal, speed, arriveDist, Arrived, Stuck, Stuck, 2000))
                taskAi.PathTraverser.WalkTowards(goal, speed, arriveDist, Arrived, Stuck);
        }

        /// <summary>Set when the last move got stuck or found no path.</summary>
        public bool Failed { get; private set; }

        void Stuck()
        {
            Failed = true;
            if (goal != null) Clear();
        }

        /// <summary>Stand still and don't engage, for `seconds` (goblins waiting for the orks to close).</summary>
        public void HoldBack(double seconds)
        {
            if (taskAi == null) return;
            vetoAttack = true;
            goal = null;
            untilMs = entity.World.ElapsedMilliseconds + (long)(seconds * 1000);
            if (!active)
            {
                active = true;
                Reason = "hold";
                var tm = taskAi.TaskManager;
                foreach (var t in tm.ActiveTasksBySlot) if (t != null && TaskTargets.IsTargeting(t)) tm.StopTask(t.GetType());
                taskAi.PathTraverser?.Stop();
            }
        }

        /// <summary>Run directly away from a point.</summary>
        public void Flee(Vec3d from, float moveSpeed, double distance, double seconds)
        {
            var pos = entity.Pos.XYZ;
            var away = pos.SubCopy(from);
            away.Y = 0;
            double len = Math.Max(0.001, away.Length());
            var target = pos.AddCopy(away.X / len * distance, 0, away.Z / len * distance);
            MoveTo(target, moveSpeed, 2, seconds, vetoAttack: true, reason: "rout");
        }

        void Arrived()
        {
            if (goal != null) Clear();
        }

        public void Clear()
        {
            if (!active) return;
            active = false;
            goal = null;
            taskAi?.PathTraverser?.Stop();
        }

        public override void OnGameTick(float deltaTime)
        {
            if (active && entity.World.ElapsedMilliseconds >= untilMs) Clear();
        }

        public override void OnEntityDeath(DamageSource damageSourceForDeath)
        {
            active = false;
            base.OnEntityDeath(damageSourceForDeath);
        }

        public override string PropertyName() => Code;
    }
}
