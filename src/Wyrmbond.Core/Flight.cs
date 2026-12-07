using System;

namespace Wyrmbond.Core
{
    public class FlightSettings
    {
        /// <summary>Ground speed added per physics tick while walking (same scale as AI walk speeds, ~0.02-0.04).</summary>
        public double WalkSpeed = 0.03;
        /// <summary>Air thrust added per physics tick while flying. Creative-flight drag gives a top speed of about 9x this per tick.</summary>
        public double FlySpeed = 0.025;
        public double BackwardFactor = 0.35;
        /// <summary>Turn rate in radians per second (A/D).</summary>
        public double TurnRate = 2.2;
        public bool InvertTurn = false;
        /// <summary>Seconds of flight from a full rest. 0 disables stamina.</summary>
        public double StaminaMax = 120;
        public double StaminaDrainPerSecond = 1;
        public double StaminaRegenPerSecond = 2;
        /// <summary>Stamina needed to take off.</summary>
        public double TakeoffStamina = 10;
    }

    public struct RiderInput
    {
        public bool Forward, Backward, Left, Right, Ascend, Descend;
    }

    public struct FlightState
    {
        public bool Flying;
        public double Stamina;
    }

    public struct FlightOutput
    {
        public bool Flying;
        public bool Up, Down;
        public double MoveX, MoveZ;     // WalkVector when on ground, FlyVector when flying
        public double YawDelta;
        public bool Moving;
        public double Stamina;
        public bool Exhausted;
    }

    public static class FlightModel
    {
        /// <summary>
        /// Converts the rider's keys into the mount's controls for one step. Yaw convention matches entity AI:
        /// yaw = atan2(dx, dz), so forward is (sin yaw, cos yaw).
        /// </summary>
        public static FlightOutput Step(RiderInput input, FlightState state, bool onGround, double yaw, double dt, FlightSettings cfg)
        {
            var o = new FlightOutput { Flying = state.Flying, Stamina = state.Stamina };
            bool staminaOn = cfg.StaminaMax > 0;

            // Take off / land
            if (!o.Flying && input.Ascend && (!staminaOn || o.Stamina >= cfg.TakeoffStamina)) o.Flying = true;
            if (o.Flying && onGround && input.Descend) o.Flying = false;

            if (staminaOn)
            {
                if (o.Flying) o.Stamina = Math.Max(0, o.Stamina - cfg.StaminaDrainPerSecond * dt);
                else o.Stamina = Math.Min(cfg.StaminaMax, o.Stamina + cfg.StaminaRegenPerSecond * dt);
                o.Exhausted = o.Flying && o.Stamina <= 0;
            }

            int turn = (input.Left ? 1 : 0) - (input.Right ? 1 : 0);
            if (cfg.InvertTurn) turn = -turn;
            o.YawDelta = turn * cfg.TurnRate * dt;

            double newYaw = yaw + o.YawDelta;
            double fwd = (input.Forward ? 1 : 0) - (input.Backward ? cfg.BackwardFactor : 0);
            double speed = o.Flying ? cfg.FlySpeed : cfg.WalkSpeed;
            o.MoveX = Math.Sin(newYaw) * fwd * speed;
            o.MoveZ = Math.Cos(newYaw) * fwd * speed;
            o.Moving = fwd != 0 || turn != 0;

            if (o.Flying)
            {
                // An exhausted dragon glides down and cannot climb.
                o.Up = input.Ascend && !o.Exhausted;
                o.Down = input.Descend || o.Exhausted;
                if (o.Exhausted && onGround) o.Flying = false;
            }
            return o;
        }
    }
}
