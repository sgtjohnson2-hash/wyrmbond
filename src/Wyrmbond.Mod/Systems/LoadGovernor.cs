using System;
using System.Diagnostics;
using Vintagestory.API.Server;

namespace Wyrmbond.Mod.Systems
{
    /// <summary>
    /// How much CPU headroom the server has, 0..1. Uses the shared governor that holyorder publishes in
    /// sapi.ObjectCache ("holyorder.governor.factor" as Func&lt;double&gt;) when present, so both mods share one budget.
    /// Otherwise measures it here: a 100 ms timer that fires late means the server tick is overloaded.
    /// </summary>
    public class LoadGovernor
    {
        readonly ICoreServerAPI sapi;
        readonly Stopwatch sw = Stopwatch.StartNew();
        long lastMs = -1;
        double localFactor = 1;
        double spentMs;

        public LoadGovernor(ICoreServerAPI sapi)
        {
            this.sapi = sapi;
            sapi.Event.RegisterGameTickListener(Measure, 100);
        }

        void Measure(float dt)
        {
            long now = sw.ElapsedMilliseconds;
            if (lastMs >= 0)
            {
                double ratio = (now - lastMs) / 100.0;          // 1.0 = on time
                double target = Math.Clamp(1.6 - 0.6 * ratio, 0.05, 1.0);
                localFactor += (target - localFactor) * 0.1;      // smooth over ~1 s
            }
            lastMs = now;

            if (spentMs > 0 && sapi.ObjectCache.TryGetValue("holyorder.governor.report", out var r) && r is Action<string, double> report)
            {
                try { report("wyrmbond", spentMs); } catch { }
            }
            spentMs = 0;
        }

        public double Factor
        {
            get
            {
                // Fair share against holyorder/magesguild when offered, else the server-wide factor. Looked up every time.
                if (sapi.ObjectCache.TryGetValue("holyorder.governor.share", out var sh) && sh is Func<string, double> share)
                {
                    try { return Math.Clamp(share("wyrmbond"), 0, 1); } catch { }
                }
                if (sapi.ObjectCache.TryGetValue("holyorder.governor.factor", out var f) && f is Func<double> shared)
                {
                    try { return Math.Clamp(shared(), 0, 1); } catch { }
                }
                return localFactor;
            }
        }

        public bool Shared => sapi.ObjectCache.ContainsKey("holyorder.governor.factor");

        /// <summary>Times a piece of work so it can be reported to the shared governor.</summary>
        public void Spent(double ms) => spentMs += ms;
    }
}
