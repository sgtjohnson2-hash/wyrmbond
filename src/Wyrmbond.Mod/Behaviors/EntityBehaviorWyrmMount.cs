using System;
using System.Linq;
using System.Text;
using Vintagestory.API.Client;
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
    /// Added at load time to Fantasy Creatures' hostile dragons. Handles taming (beat it down, then feed it),
    /// bonding to an owner, and riding with real flight. Never changes the dragon's health, damage or drops.
    /// </summary>
    public class EntityBehaviorWyrmMount : EntityBehaviorSeatable, IMountableListener, IRenderer
    {
        public const string Code = "wyrmbond.mount";
        public const string TreeKey = "wyrmbond";

        ICoreClientAPI capi;
        ICoreServerAPI sapi;
        readonly EntityAgent eagent;
        public TamingState Taming = new TamingState();
        FlightState flight;
        AnimationMetaData walkAnim, flyAnim;
        bool hookedTasks;
        float slowAccum;
        bool persistentDone;

        public double RenderOrder => 1;
        public int RenderRange => 100;

        public EntityBehaviorWyrmMount(Entity entity) : base(entity)
        {
            eagent = entity as EntityAgent;
        }

        static WyrmbondConfig Cfg => WyrmbondSystem.Config ?? new WyrmbondConfig();

        // ---------- persisted state ----------
        ITreeAttribute Tree
        {
            get
            {
                var t = entity.WatchedAttributes.GetTreeAttribute(TreeKey);
                if (t == null) { t = new TreeAttribute(); entity.WatchedAttributes[TreeKey] = t; }
                return t;
            }
        }

        void Load()
        {
            var t = entity.WatchedAttributes.GetTreeAttribute(TreeKey);
            if (t == null) return;
            Taming.Trust = t.GetDouble("trust");
            Taming.Tamed = t.GetBool("tamed");
            Taming.OwnerUid = t.GetString("owner");
            Taming.OwnerName = t.GetString("ownerName");
            Taming.SubduedUntilHours = t.GetDouble("subduedUntil", -1);
            Taming.LastFedHours = t.GetDouble("lastFed", -1e9);
            Taming.LastDecayDays = t.GetDouble("lastDecay", -1);
            Taming.Loyalty = t.GetDouble("loyalty");
            flight.Stamina = t.GetDouble("stamina", Cfg.Flight.StaminaMax);
        }

        string lastSaved;

        string Snapshot() => $"{Taming.Trust:0.0}|{Taming.Tamed}|{Taming.OwnerUid}|{Taming.SubduedUntilHours:0.00}|{Taming.LastFedHours:0.00}|{Taming.Loyalty:0.0}|{(int)(flight.Stamina / 5)}|{Taming.LastDecayDays:0.0}";

        void SaveIfChanged()
        {
            if (Snapshot() != lastSaved) Save();
        }

        void Save()
        {
            lastSaved = Snapshot();
            var t = Tree;
            t.SetDouble("trust", Taming.Trust);
            t.SetBool("tamed", Taming.Tamed);
            if (Taming.OwnerUid != null) t.SetString("owner", Taming.OwnerUid); else t.RemoveAttribute("owner");
            if (Taming.OwnerName != null) t.SetString("ownerName", Taming.OwnerName); else t.RemoveAttribute("ownerName");
            t.SetDouble("subduedUntil", Taming.SubduedUntilHours);
            t.SetDouble("lastFed", Taming.LastFedHours);
            t.SetDouble("lastDecay", Taming.LastDecayDays);
            t.SetDouble("loyalty", Taming.Loyalty);
            t.SetDouble("stamina", flight.Stamina);
            // Flat copies other mods can read without knowing our tree (holyorder checks these).
            entity.WatchedAttributes.SetBool("wyrmbondTamed", Taming.Tamed);
            if (Taming.OwnerUid != null) entity.WatchedAttributes.SetString("wyrmbondOwnerUid", Taming.OwnerUid);
            else entity.WatchedAttributes.RemoveAttribute("wyrmbondOwnerUid");
            entity.WatchedAttributes.MarkPathDirty(TreeKey);
        }

        public string Mode
        {
            get => entity.WatchedAttributes.GetTreeAttribute(TreeKey)?.GetString("mode", "follow") ?? "follow";
            set { Tree.SetString("mode", value); entity.WatchedAttributes.MarkPathDirty(TreeKey); }
        }

        public double SeatUp => Tree.GetDouble("seatUp", Cfg.SeatUp);
        public double SeatForward => Tree.GetDouble("seatForward", Cfg.SeatForward);
        public double SeatSide => Tree.GetDouble("seatSide", Cfg.SeatSide);

        public void SetSeat(double up, double forward, double side)
        {
            var t = Tree;
            t.SetDouble("seatUp", up); t.SetDouble("seatForward", forward); t.SetDouble("seatSide", side);
            entity.WatchedAttributes.MarkPathDirty(TreeKey);
        }

        public bool IsOwner(IPlayer p) => Taming.Tamed && p != null && p.PlayerUID == Taming.OwnerUid;
        public bool HasLair => entity.WatchedAttributes.HasAttribute("wyrmbondLair");

        // ---------- lifecycle ----------
        public override void Initialize(EntityProperties properties, JsonObject attributes)
        {
            base.Initialize(properties, attributes);
            capi = entity.Api as ICoreClientAPI;
            sapi = entity.Api as ICoreServerAPI;
            Load();
            if (capi != null)
            {
                // Server owns the taming state; keep the client's copy current for riding checks and the info text.
                entity.WatchedAttributes.RegisterModifiedListener(TreeKey, Load);
                capi.Event.RegisterRenderer(this, EnumRenderStage.Before, "wyrmbondflight");
            }
        }

        public override void AfterInitialized(bool onFirstSpawn)
        {
            base.AfterInitialized(onFirstSpawn);
            if (sapi == null) return;
            var tm = entity.GetBehavior<EntityBehaviorTaskAI>()?.TaskManager;
            if (tm != null && !hookedTasks)
            {
                tm.OnShouldExecuteTask += ShouldExecuteTask;
                hookedTasks = true;
            }
            if (Taming.Tamed || Taming.Trust > 0 || HasLair) MakePersistent();
        }

        public override void OnEntityDespawn(EntityDespawnData despawn)
        {
            capi?.Event.UnregisterRenderer(this, EnumRenderStage.Before);
            base.OnEntityDespawn(despawn);
        }

        protected override IMountableSeat CreateSeat(string seatId, SeatConfig config) => new WyrmSeat(this, seatId, config);

        /// <summary>
        /// Fantasy Creatures dragons despawn when nobody is near and swap between walking and flying entities over time,
        /// which would lose a bonded dragon. For dragons that are being tamed, bonded or hold a lair we drop those two behaviors.
        /// </summary>
        public void MakePersistent()
        {
            if (sapi == null || persistentDone) return;
            persistentDone = true;
            sapi.Event.EnqueueMainThreadTask(() =>
            {
                var list = entity.SidedProperties?.Behaviors;
                if (list == null) return;
                list.RemoveAll(b => b.PropertyName() == "despawn" || b.PropertyName() == "grow");
            }, "wyrmbond-persist");
        }

        // ---------- interaction ----------
        public bool IsFood(ItemStack stack) => stack != null && Glob.MatchAny(Cfg.DragonFoods, stack.Collectible.Code.ToString());

        public override void OnInteract(EntityAgent byEntity, ItemSlot itemslot, Vec3d hitPosition, EnumInteractMode mode, ref EnumHandling handled)
        {
            if (mode != EnumInteractMode.Interact || !entity.Alive || byEntity is not EntityPlayer eplr) return;
            var player = eplr.Player;
            var cfg = Cfg;

            if (cfg.EnableTaming && IsFood(itemslot.Itemstack))
            {
                handled = EnumHandling.PreventSubsequent;
                if (sapi != null) TryFeed(player as IServerPlayer, itemslot);
                return;
            }

            if (Taming.Tamed && byEntity.Controls.Sneak && itemslot.Empty && IsOwner(player))
            {
                handled = EnumHandling.PreventSubsequent;
                if (sapi != null)
                {
                    string next = Mode switch { "follow" => "stay", "stay" => "roam", _ => "follow" };
                    Mode = next;
                    Tell(player as IServerPlayer, Lang.Get("wyrmbond:mode-" + next, Name));
                }
                return;
            }

            if (!cfg.EnableRiding || !Taming.Tamed || byEntity.MountedOn != null) return;
            base.OnInteract(byEntity, itemslot, hitPosition, mode, ref handled);
        }

        /// <summary>Null when the player may ride, else the reason shown to them.</summary>
        public string WhyCantRide(EntityPlayer player, bool controllable)
        {
            var cfg = Cfg;
            if (!cfg.EnableRiding) return Lang.Get("wyrmbond:ride-disabled");
            if (!Taming.Tamed) return Lang.Get("wyrmbond:ride-wild");
            if (!entity.Alive) return Lang.Get("wyrmbond:ride-dead");
            if (entity.WatchedAttributes.HasAttribute(EntityBehaviorDragonMind.YoungKey)) return Lang.Get("wyrmbond:ride-young");
            if (Taming.OwnerUid != player.PlayerUID && !cfg.AllowOthersToRide) return Lang.Get("wyrmbond:ride-notowner", Taming.OwnerName ?? "?");
            return null;
        }

        string Name => entity.GetName();

        void TryFeed(IServerPlayer player, ItemSlot slot)
        {
            if (player == null) return;
            var cfg = Cfg;
            double now = entity.World.Calendar.TotalHours;
            var outcome = TamingRules.Feed(Taming, player.PlayerUID, player.PlayerName, now, cfg.Taming);
            switch (outcome)
            {
                case FeedOutcome.NotReceptive:
                    Tell(player, Lang.Get("wyrmbond:feed-refused", Name));
                    return;
                case FeedOutcome.TooSoon:
                    Tell(player, Lang.Get("wyrmbond:feed-toosoon", Name));
                    return;
                case FeedOutcome.NotOwner:
                    Tell(player, Lang.Get("wyrmbond:feed-notowner", Name, Taming.OwnerName ?? "?"));
                    return;
            }

            if (player.WorldData.CurrentGameMode != EnumGameMode.Creative)
            {
                slot.TakeOut(1);
                slot.MarkDirty();
            }
            entity.World.PlaySoundAt(new AssetLocation("game:sounds/player/eat"), entity, null, true, 16);
            MakePersistent();
            entity.GetBehavior<EntityBehaviorTaskAI>()?.TaskManager.StopTasks();

            // A fed dragon has eaten: it counts toward eggs, as hunting does.
            entity.GetBehavior<EntityBehaviorDragonMind>()?.AddFood(Cfg.Dragons.FoodPerFeeding);
            if (outcome == FeedOutcome.Bonded)
            {
                Mode = "follow";
                Tell(player, Lang.Get("wyrmbond:bonded", Name));
                WyrmbondSystem.Instance?.Lairs?.Release(entity);
                sapi.Logger.Audit("[wyrmbond] {0} bonded with {1} ({2}) at {3}", player.PlayerName, Name, entity.EntityId, entity.Pos.AsBlockPos);
            }
            else if (outcome == FeedOutcome.LoyaltyRestored)
            {
                Tell(player, Lang.Get("wyrmbond:fed-loyal", Name, (int)Taming.Loyalty));
            }
            else
            {
                Tell(player, Lang.Get("wyrmbond:fed-trust", Name, (int)Taming.Trust, (int)cfg.Taming.TrustToTame));
            }
            Save();
        }

        /// <summary>Bonds the dragon to a player without taming steps: only used when a hatchling imprints on whoever hatched it.</summary>
        public void BondTo(IServerPlayer player, bool imprinted)
        {
            if (sapi == null || player == null) return;
            Taming.Tamed = true;
            Taming.OwnerUid = player.PlayerUID;
            Taming.OwnerName = player.PlayerName;
            Taming.Trust = Cfg.Taming.TrustToTame;
            Taming.Loyalty = Cfg.Taming.LoyaltyMax;
            Taming.LastDecayDays = entity.World.Calendar.TotalDays;
            Mode = "follow";
            MakePersistent();
            WyrmbondSystem.Instance?.Lairs?.Release(entity);
            Save();
            sapi.Logger.Audit("[wyrmbond] {0} ({1}) {2} {3}", Name, entity.EntityId, imprinted ? "imprinted on" : "bonded with", player.PlayerName);
        }

        static void Tell(IServerPlayer p, string msg) => p?.SendMessage(GlobalConstants.GeneralChatGroup, msg, EnumChatType.Notification);

        public override void OnEntityReceiveDamage(DamageSource damageSource, ref float damage)
        {
            base.OnEntityReceiveDamage(damageSource, ref damage);
            if (sapi == null || damage <= 0) return;

            var attacker = damageSource.GetCauseEntity();
            if (attacker != null)
            {
                Tree.SetLong("lastHurtBy", attacker.EntityId);
                Tree.SetDouble("lastHurtAt", entity.World.ElapsedMilliseconds);
            }

            if (Taming.Tamed || !Cfg.EnableTaming) return;
            var health = entity.GetBehavior<EntityBehaviorHealth>();
            if (health == null) return;
            double after = health.Health - damage;
            double now = entity.World.Calendar.TotalHours;
            if (!TamingRules.IsSubdued(Taming, now) && TamingRules.ShouldSubdue(Taming, after, health.MaxHealth, Cfg.Taming))
            {
                TamingRules.Subdue(Taming, now, Cfg.Taming);
                MakePersistent();
                entity.GetBehavior<EntityBehaviorTaskAI>()?.TaskManager.StopTasks();
                Save();
                if (attacker is EntityPlayer ep) Tell(ep.Player as IServerPlayer, Lang.Get("wyrmbond:subdued", Name));
            }
        }

        // ---------- AI gating ----------
        bool ShouldExecuteTask(IAiTask task)
        {
            if (AnyMounted()) return false;
            double now = entity.World.Calendar.TotalHours;
            Entity target = TaskTargets.Of(task);

            if (TamingRules.IsSubdued(Taming, now) && TaskTargets.IsTargeting(task)) return false;

            if (Taming.Tamed)
            {
                if (target != null && IsFriend(target)) return false;
                if (Mode == "stay" && TaskTargets.IsWander(task)) return false;
                if (Mode == "follow" && TaskTargets.IsWander(task)) return false;
            }
            else if (!TamingRules.IsSubdued(Taming, now) && Taming.Trust > 0 && target is EntityPlayer tp && tp.PlayerUID != null)
            {
                // Mid-taming it tolerates whoever is feeding it, unless they hurt it.
                if (!HurtRecentlyBy(target)) return false;
            }
            return true;
        }

        bool HurtRecentlyBy(Entity e)
        {
            var t = entity.WatchedAttributes.GetTreeAttribute(TreeKey);
            if (t == null) return false;
            return t.GetLong("lastHurtBy") == e.EntityId && entity.World.ElapsedMilliseconds - t.GetDouble("lastHurtAt") < 30000;
        }

        /// <summary>A bonded dragon leaves its owner, players who haven't hurt it, and its owner's other dragons alone.</summary>
        public bool IsFriend(Entity target)
        {
            if (target is EntityPlayer p)
            {
                if (p.PlayerUID == Taming.OwnerUid) return true;
                return !HurtRecentlyBy(target);
            }
            if (target.WatchedAttributes.GetBool("wyrmbondTamed") && target.WatchedAttributes.GetString("wyrmbondOwnerUid") == Taming.OwnerUid) return true;
            return false;
        }

        // ---------- ticking ----------
        public override void OnGameTick(float dt)
        {
            base.OnGameTick(dt);
            if (sapi != null)
            {
                if (AnyMounted()) UpdateMotion(dt);
                slowAccum += dt;
                if (slowAccum >= 1f)
                {
                    SlowTick(slowAccum);
                    slowAccum = 0;
                }
            }
        }

        void SlowTick(float dt)
        {
            bool wasTamed = Taming.Tamed;
            if (TamingRules.Decay(Taming, entity.World.Calendar.TotalDays, Cfg.Taming) && wasTamed)
            {
                foreach (var seat in Seats) (seat.Passenger as EntityAgent)?.TryUnmount();
                sapi.Logger.Audit("[wyrmbond] {0} ({1}) went wild again: loyalty ran out", Name, entity.EntityId);
            }
            if (!AnyMounted() && !flight.Flying)
                flight.Stamina = Math.Min(Cfg.Flight.StaminaMax, flight.Stamina + Cfg.Flight.StaminaRegenPerSecond * dt);
            SaveIfChanged();

            if (Taming.Tamed && Mode == "follow" && !AnyMounted())
            {
                var owner = sapi.World.PlayerByUid(Taming.OwnerUid)?.Entity;
                var dir = entity.GetBehavior<EntityBehaviorDirected>();
                if (owner != null && dir != null && owner.Pos.Dimension == entity.Pos.Dimension)
                {
                    // Defend the owner: whoever hurt them in the last 20 s, if close, becomes a target for its own attack AI.
                    var foe = RecentAttackerOf(owner);
                    if (foe != null && !IsFriend(foe) && foe.Pos.DistanceTo(owner.Pos) < 24) TaskTargets.Alert(entity, foe);

                    double d = owner.Pos.DistanceTo(entity.Pos);
                    if (d > Cfg.FollowDistance && d < 128 && !TaskTargets.InCombat(entity))
                        dir.MoveTo(owner.Pos.XYZ, (float)Cfg.FollowSpeed, 4, 6, vetoAttack: false);
                }
            }
        }

        public static Entity RecentAttackerOf(Entity victim)
        {
            long id = victim.Attributes.GetLong("wyrmbondLastAttacker");
            if (id == 0 || victim.World.ElapsedMilliseconds - victim.Attributes.GetLong("wyrmbondLastAttackedAt") > 20000) return null;
            var foe = victim.World.GetEntityById(id);
            return foe != null && foe.Alive ? foe : null;
        }

        public void OnRenderFrame(float dt, EnumRenderStage stage)
        {
            if (capi == null || capi.IsGamePaused) return;
            if (AnyMounted()) UpdateMotion(dt);
        }

        void UpdateMotion(float dt)
        {
            dt = Math.Min(0.5f, dt);
            IMountableSeat pilot = null;
            foreach (var seat in Seats)
                if (seat.Config?.Controllable == true && seat.Passenger != null) { pilot = seat; break; }

            if (pilot?.Passenger is EntityPlayer rider && rider.PlayerUID != Taming.OwnerUid && !Cfg.AllowOthersToRide) pilot = null;
            Controller = pilot?.Passenger;
            var c = eagent.Controls;
            if (pilot == null)
            {
                c.StopAllMovement();
                c.IsFlying = false;
                return;
            }

            var sc = pilot.Controls;
            var input = new RiderInput
            {
                Forward = sc.Forward, Backward = sc.Backward, Left = sc.Left, Right = sc.Right,
                Ascend = sc.Jump, Descend = sc.Sprint,
            };
            var o = FlightModel.Step(input, flight, entity.OnGround, entity.Pos.Yaw, dt, Cfg.Flight);
            flight.Flying = o.Flying;
            flight.Stamina = o.Stamina;

            entity.Pos.Yaw = (float)((entity.Pos.Yaw + o.YawDelta) % GameMath.TWOPI);
            c.IsFlying = o.Flying;
            c.Up = o.Up;
            c.Down = o.Down;
            c.Jump = false;
            c.Sprint = false;
            if (o.Flying)
            {
                c.WalkVector.Set(0, 0, 0);
                c.FlyVector.Set(o.MoveX, 0, o.MoveZ);
            }
            else
            {
                c.FlyVector.Set(0, 0, 0);
                c.WalkVector.Set(o.MoveX, 0, o.MoveZ);
            }
            c.Forward = input.Forward;
            c.Backward = input.Backward;

            UpdateAnimations(o);
        }

        void UpdateAnimations(FlightOutput o)
        {
            var cfg = Cfg;
            walkAnim ??= new AnimationMetaData { Code = "wyrmbond-walk", Animation = cfg.MountWalkAnimation, AnimationSpeed = 1f }.Init();
            flyAnim ??= new AnimationMetaData { Code = "wyrmbond-fly", Animation = cfg.MountFlyAnimation, AnimationSpeed = 1f }.Init();
            var am = entity.AnimManager;
            if (am == null) return;

            if (o.Flying)
            {
                if (!am.IsAnimationActive(flyAnim.Code)) am.StartAnimation(flyAnim);
                if (am.IsAnimationActive(walkAnim.Code)) am.StopAnimation(walkAnim.Code);
            }
            else
            {
                if (am.IsAnimationActive(flyAnim.Code)) am.StopAnimation(flyAnim.Code);
                bool moving = o.MoveX != 0 || o.MoveZ != 0;
                if (moving && !am.IsAnimationActive(walkAnim.Code)) am.StartAnimation(walkAnim);
                if (!moving && am.IsAnimationActive(walkAnim.Code)) am.StopAnimation(walkAnim.Code);
            }
        }

        public void DidMount(EntityAgent entityAgent)
        {
            entity.WatchedAttributes.MarkPathDirty("seatdata");
            entity.GetBehavior<EntityBehaviorTaskAI>()?.TaskManager.StopTasks();
            entity.GetBehavior<EntityBehaviorDirected>()?.Clear();
        }

        public void DidUnmount(EntityAgent entityAgent)
        {
            Controller = null;
            eagent.Controls.StopAllMovement();
            eagent.Controls.IsFlying = false;
            flight.Flying = false;
            var am = entity.AnimManager;
            am?.StopAnimation("wyrmbond-fly");
            am?.StopAnimation("wyrmbond-walk");
        }

        public override void GetInfoText(StringBuilder infotext)
        {
            base.GetInfoText(infotext);
            double now = entity.World.Calendar.TotalHours;
            if (Taming.Tamed)
            {
                infotext.AppendLine(Lang.Get("wyrmbond:info-owner", Taming.OwnerName ?? "?"));
                infotext.AppendLine(Lang.Get("wyrmbond:info-loyalty", (int)Taming.Loyalty, Lang.Get("wyrmbond:mode-name-" + Mode)));
                if (Cfg.Flight.StaminaMax > 0) infotext.AppendLine(Lang.Get("wyrmbond:info-stamina", (int)flight.Stamina, (int)Cfg.Flight.StaminaMax));
            }
            else
            {
                if (TamingRules.IsSubdued(Taming, now)) infotext.AppendLine(Lang.Get("wyrmbond:info-subdued"));
                if (Taming.Trust > 0) infotext.AppendLine(Lang.Get("wyrmbond:info-trust", (int)Taming.Trust, (int)Cfg.Taming.TrustToTame));
                if (HasLair) infotext.AppendLine(Lang.Get("wyrmbond:info-lair"));
            }
        }

        // Vanilla mount code looks the seat supplier up by the name "seatable".
        public override string PropertyName() => "seatable";

        public void Dispose() { }
    }
}
