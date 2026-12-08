using System.Linq;
using Vintagestory.API.Common.Entities;
using Wyrmbond.Core;
using Wyrmbond.Mod.Behaviors;

namespace Wyrmbond.Mod.Systems
{
    /// <summary>
    /// Murmur 0.5.0+: any fully taken creature keeps its body with "murmur:blighted" (or "murmur:turned") and Murmur
    /// drives it. A clan lets go of a taken member, captive or slave at once: no more jobs, no clan veto on its AI, and
    /// from then on it is a Murmur enemy like any thrall.
    /// </summary>
    public partial class OrkClanSystem
    {
        static bool IsMurmurFoe(Entity e) => e != null && (e.Code?.Domain == "murmur" || EntityBehaviorDragonMind.IsBlightedDragon(e));

        void DropBlighted(ClanState clan)
        {
            foreach (var id in clan.Bodied.ToList())
            {
                var e = sapi.World.GetEntityById(id);
                if (e == null || !e.Alive || !EntityBehaviorDragonMind.IsBlightedDragon(e)) continue;
                clan.Bodied.Remove(id);
                clan.Died++;
                e.GetBehavior<EntityBehaviorClansman>()?.Finish();
                e.WatchedAttributes.RemoveAttribute(EntityBehaviorClansman.ClanKey);
                sapi.Logger.Notification("[wyrmbond] {0} of {1} has been taken by the Murmur; the clan casts it out", e.GetName(), clan.Name);
            }
            foreach (var key in clan.Captives.ToList())
            {
                if (!key.StartsWith("e:") || !long.TryParse(key.Substring(2), out long cid)) continue;
                var e = sapi.World.GetEntityById(cid);
                if (e != null && e.Alive && EntityBehaviorDragonMind.IsBlightedDragon(e)) Free(e, "taken by the Murmur");
            }
        }
    }
}
