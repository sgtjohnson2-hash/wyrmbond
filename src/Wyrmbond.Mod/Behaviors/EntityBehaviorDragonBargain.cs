using System;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Wyrmbond.Core;

namespace Wyrmbond.Mod.Behaviors
{
    /// <summary>
    /// Server-side, on the neutral (blue/sapphire) dragons. Right-click holding a tribute item: the dragon takes it and
    /// remembers your favor. Sneak + right-click with an empty hand: spend favor on a rumor (nearest lair, nearest warband),
    /// or, with enough favor, a wing-oath: it follows you for a while and fights whatever attacks you, using its own AI.
    /// Nothing is ever handed out. Their own dialogue (plain right-click) is left alone.
    /// </summary>
    public class EntityBehaviorDragonBargain : EntityBehavior
    {
        public const string Code = "wyrmbond.bargain";
        float accum;

        public EntityBehaviorDragonBargain(Entity entity) : base(entity) { }

        static WyrmbondConfig Cfg => WyrmbondSystem.Config ?? new WyrmbondConfig();

        ITreeAttribute FavorTree
        {
            get
            {
                var t = entity.WatchedAttributes.GetTreeAttribute("wyrmbondFavor");
                if (t == null) { t = new TreeAttribute(); entity.WatchedAttributes["wyrmbondFavor"] = t; }
                return t;
            }
        }

        public override void OnInteract(EntityAgent byEntity, ItemSlot itemslot, Vec3d hitPosition, EnumInteractMode mode, ref EnumHandling handled)
        {
            if (mode != EnumInteractMode.Interact || !Cfg.EnableBargaining || !entity.Alive || EntityBehaviorDragonMind.IsBlightedDragon(entity)) return;
            if (byEntity is not EntityPlayer eplr || eplr.Player is not IServerPlayer player) return;
            var cfg = Cfg.Bargain;
            string name = entity.GetName();

            var stack = itemslot.Itemstack;
            int value = stack == null ? 0 : BargainRules.ValueOf(stack.Collectible.Code.ToString(), cfg);
            if (value > 0)
            {
                handled = EnumHandling.PreventSubsequent;
                int favor = FavorTree.GetInt(player.PlayerUID);
                favor = BargainRules.AddTribute(favor, value, cfg);
                FavorTree.SetInt(player.PlayerUID, favor);
                entity.WatchedAttributes.MarkPathDirty("wyrmbondFavor");
                // The tribute goes into its hoard (and drops if it is ever slain); it also softens old grudges.
                var given = player.WorldData.CurrentGameMode != EnumGameMode.Creative ? itemslot.TakeOut(1) : stack.GetEmptyClone();
                if (given != null && given.StackSize <= 0) given.StackSize = 1;
                itemslot.MarkDirty();
                Say(player, Lang.Get("wyrmbond:tribute", name, favor));
                entity.GetBehavior<EntityBehaviorDragonMind>()?.ReceiveTribute(player, given, value);
                return;
            }

            if (!(byEntity.Controls.Sneak && itemslot.Empty)) return;
            handled = EnumHandling.PreventSubsequent;
            var mind = entity.GetBehavior<EntityBehaviorDragonMind>();
            if (mind != null && mind.AttitudeTo(eplr) == Attitude.Grudge)
            {
                mind.SayTo(player, "refuse", Attitude.Grudge, force: true);
                return;
            }

            int have = FavorTree.GetInt(player.PlayerUID);
            var ask = BargainRules.Choose(have, wantsOath: have >= cfg.WingOathCost, cfg);
            if (ask == null)
            {
                Say(player, Lang.Get("wyrmbond:bargain-poor", name, cfg.AskCost));
                return;
            }
            FavorTree.SetInt(player.PlayerUID, have - BargainRules.Cost(ask.Value, cfg));
            entity.WatchedAttributes.MarkPathDirty("wyrmbondFavor");

            if (ask == BargainAsk.WingOath)
            {
                var t = entity.WatchedAttributes;
                t.SetString("wyrmbondOathUid", player.PlayerUID);
                t.SetDouble("wyrmbondOathUntil", entity.World.Calendar.TotalHours + cfg.WingOathHours);
                Say(player, Lang.Get("wyrmbond:oath", name, (int)cfg.WingOathHours));
                return;
            }
            Say(player, Rumor(player, name));
        }

        string Rumor(IServerPlayer player, string name)
        {
            var sys = WyrmbondSystem.Instance;
            var p = player.Entity.Pos;
            var lair = sys?.Lairs?.Nearest(p.X, p.Z, null);
            var band = sys?.Warbands?.NearestBand(p.XYZ);
            string text = null;
            if (lair != null)
            {
                double dx = lair.X - p.X, dz = lair.Z - p.Z;
                text = Lang.Get("wyrmbond:rumor-lair", name, (int)Math.Sqrt(dx * dx + dz * dz), BargainRules.Compass(dx, dz));
            }
            if (band.HasValue)
            {
                double dx = band.Value.pos.X - p.X, dz = band.Value.pos.Z - p.Z;
                string b = Lang.Get("wyrmbond:rumor-band", band.Value.size, (int)Math.Sqrt(dx * dx + dz * dz), BargainRules.Compass(dx, dz));
                text = text == null ? Lang.Get("wyrmbond:rumor-prefix", name) + " " + b : text + " " + b;
            }
            return text ?? Lang.Get("wyrmbond:rumor-none", name);
        }

        static void Say(IServerPlayer p, string msg) => p.SendMessage(GlobalConstants.GeneralChatGroup, msg, EnumChatType.Notification);

        public override void OnGameTick(float deltaTime)
        {
            if (entity.Api.Side != EnumAppSide.Server) return;
            accum += deltaTime;
            if (accum < 1.5f) return;
            accum = 0;

            var w = entity.WatchedAttributes;
            string uid = w.GetString("wyrmbondOathUid");
            if (uid == null) return;
            if (entity.World.Calendar.TotalHours > w.GetDouble("wyrmbondOathUntil"))
            {
                w.RemoveAttribute("wyrmbondOathUid");
                w.RemoveAttribute("wyrmbondOathUntil");
                return;
            }
            var plr = entity.World.PlayerByUid(uid)?.Entity;
            if (plr == null || plr.Pos.Dimension != entity.Pos.Dimension) return;

            // Fight whoever is attacking the oath-holder (its own attack AI does the fighting).
            var foe = EntityBehaviorWyrmMount.RecentAttackerOf(plr);
            if (foe != null && foe != entity && foe.Pos.DistanceTo(plr.Pos) < 24) TaskTargets.Alert(entity, foe);

            double d = plr.Pos.DistanceTo(entity.Pos);
            if (d > 10 && d < 128 && !TaskTargets.InCombat(entity))
                entity.GetBehavior<EntityBehaviorDirected>()?.MoveTo(plr.Pos.XYZ, 0.04f, 4, 3, vetoAttack: false, reason: "oath");
        }

        public override string PropertyName() => Code;
    }
}
