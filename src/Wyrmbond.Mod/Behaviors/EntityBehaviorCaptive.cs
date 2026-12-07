using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;
using Wyrmbond.Core;

namespace Wyrmbond.Mod.Behaviors
{
    /// <summary>
    /// Server-side, on players and on creatures orks can take alive. Placed first in the behavior list so it sees a lethal
    /// blow before health does: when an ork of a clan with a finished pen would kill an enemy in its land, the victim is left
    /// at 1 HP and collared instead, then dragged to the pen. Attributes (shared with holyorder):
    /// "wyrmbondCaptiveOf" (clan id as string) and tree "wyrmbondPen" {x,y,z,dim}. Removing both frees the captive.
    /// A captive player is free once they get out of the clan's land; another player can free a captive by
    /// sneak + right-click with an empty hand when no ork of that clan is close.
    /// </summary>
    public class EntityBehaviorCaptive : EntityBehavior
    {
        public const string Code = "wyrmbond.captive";
        public const string CaptiveKey = "wyrmbondCaptiveOf";
        public const string PenKey = "wyrmbondPen";
        float accum;

        public EntityBehaviorCaptive(Entity entity) : base(entity) { }

        public int CaptiveOf => int.TryParse(entity.WatchedAttributes.GetString(CaptiveKey), out int id) ? id : 0;

        public Vec3d Pen
        {
            get
            {
                var t = entity.WatchedAttributes.GetTreeAttribute(PenKey);
                return t == null ? null : new Vec3d(t.GetDouble("x"), t.GetDouble("y"), t.GetDouble("z"));
            }
        }

        public override void OnEntityReceiveDamage(DamageSource damageSource, ref float damage)
        {
            if (entity.Api.Side != EnumAppSide.Server || damage <= 0 || !entity.Alive) return;
            var cfg = WyrmbondSystem.Config;
            if (cfg == null || !cfg.EnableOrkClans || !cfg.EnableCaptives) return;
            var captor = damageSource.GetCauseEntity();
            var clans = WyrmbondSystem.Instance?.Clans;
            if (captor == null || clans == null) return;
            var cm = captor.GetBehavior<EntityBehaviorClansman>();
            if (cm == null || !cm.InClan) return;
            var clan = clans.Get(cm.ClanId);
            var health = entity.GetBehavior<EntityBehaviorHealth>();
            if (clan == null || health == null) return;
            bool enemy = clans.IsEnemyOf(clan, entity, raiding: cm.Job == ClanJob.Raid);
            if (!CaptiveRules.TakesAlive(health.Health, damage, clan.PenReady, CaptiveOf != 0, enemy)) return;
            damage = System.Math.Max(0, health.Health - 1);
            clans.Capture(entity, clan, captor);
        }

        public override void OnGameTick(float dt)
        {
            if (entity.Api.Side != EnumAppSide.Server) return;
            accum += dt;
            if (accum < 1f) return;
            accum = 0;
            int clanId = CaptiveOf;
            if (clanId == 0) return;
            WyrmbondSystem.Instance?.Clans?.CaptiveTick(entity, clanId);
        }

        public override void OnInteract(EntityAgent byEntity, ItemSlot itemslot, Vec3d hitPosition, EnumInteractMode mode, ref EnumHandling handled)
        {
            if (entity.Api.Side != EnumAppSide.Server || mode != EnumInteractMode.Interact) return;
            if (CaptiveOf == 0 || byEntity is not EntityPlayer ep || ep == entity || !byEntity.Controls.Sneak || !itemslot.Empty) return;
            if (ep.WatchedAttributes.HasAttribute(CaptiveKey)) return; // the collared can't free each other
            handled = EnumHandling.PreventSubsequent;
            var clans = WyrmbondSystem.Instance?.Clans;
            if (clans == null) return;
            var sp = ep.Player as IServerPlayer;
            if (clans.GuardNear(entity, CaptiveOf, 8))
            {
                sp?.SendMessage(GlobalConstants.GeneralChatGroup, Lang.Get("wyrmbond:free-guarded"), EnumChatType.Notification);
                return;
            }
            clans.Free(entity, "freed by " + (sp?.PlayerName ?? "someone"));
            sp?.SendMessage(GlobalConstants.GeneralChatGroup, Lang.Get("wyrmbond:free-done", entity.GetName()), EnumChatType.Notification);
        }

        public override string PropertyName() => Code;
    }
}
