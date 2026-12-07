using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.GameContent;

namespace Wyrmbond.Mod.Behaviors
{
    /// <summary>Reads what vanilla AI tasks are doing, for both the old and the refactored (1.22) task classes.</summary>
    public static class TaskTargets
    {
        public static Entity Of(IAiTask task) => task switch
        {
            AiTaskBaseTargetable a => a.TargetEntity,
            AiTaskBaseTargetableR r => r.TargetEntity,
            _ => null,
        };

        public static bool IsTargeting(IAiTask task) => task is AiTaskBaseTargetable || task is AiTaskBaseTargetableR;

        static string CodeOf(IAiTask task) =>
            AiTaskRegistry.TaskCodes.TryGetValue(task.GetType(), out var code) ? code : task.GetType().Name.ToLowerInvariant();

        public static bool IsAttack(IAiTask task)
        {
            if (!IsTargeting(task)) return false;
            string c = CodeOf(task);
            return c.Contains("melee") || c.Contains("seek") || c.Contains("ranged") || c.Contains("attack") || c.Contains("throw");
        }

        public static bool IsWander(IAiTask task)
        {
            string c = CodeOf(task);
            return c.Contains("wander") || c.Contains("idle") || c.Contains("lookaround") || c.Contains("stayclose");
        }

        /// <summary>The live target of whatever attack task is running, or null.</summary>
        public static Entity ActiveTarget(Entity e)
        {
            var tm = e.GetBehavior<EntityBehaviorTaskAI>()?.TaskManager;
            if (tm == null) return null;
            foreach (var t in tm.ActiveTasksBySlot)
            {
                if (t == null || !IsAttack(t)) continue;
                var target = Of(t);
                if (target != null && target.Alive) return target;
            }
            return null;
        }

        public static bool InCombat(Entity e) => ActiveTarget(e) != null;

        /// <summary>Tells an entity's attack tasks that this foe attacked it, so their own retaliation logic picks it up. No damage is dealt.</summary>
        public static void Alert(Entity e, Entity foe)
        {
            var tm = e.GetBehavior<EntityBehaviorTaskAI>()?.TaskManager;
            if (tm == null || foe == null) return;
            var src = new DamageSource { Source = EnumDamageSource.Entity, SourceEntity = foe, CauseEntity = foe, Type = EnumDamageType.BluntAttack };
            foreach (var t in tm.AllTasks)
                if (IsAttack(t)) t.OnEntityHurt(src, 0);
        }
    }
}
