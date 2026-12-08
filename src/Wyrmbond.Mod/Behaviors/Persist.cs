using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.GameContent;

namespace Wyrmbond.Mod.Behaviors
{
    /// <summary>
    /// Takes the despawn timer (and optionally Fantasy Creatures' grow/swap) off an entity. The vanilla despawn behavior is
    /// registered as "despawn" but calls itself "timeddespawn", so matching on the name alone missed it before 0.5.4 and
    /// clan orks and lair dragons were expired 5 minutes after the last player left.
    /// </summary>
    public static class Persist
    {
        public static void Strip(Entity entity, bool alsoGrow)
        {
            var list = entity?.SidedProperties?.Behaviors;
            if (list == null) return;
            int n = list.RemoveAll(b => b is EntityBehaviorDespawn || b is ITimedDespawn || b.PropertyName() is "despawn" or "timeddespawn" || alsoGrow && b.PropertyName() == "grow");
            entity.Attributes.RemoveAttribute("deathTime");
            if (n > 0 && entity.Api.Side == EnumAppSide.Server) entity.CacheServerBehaviors();
        }
    }
}
