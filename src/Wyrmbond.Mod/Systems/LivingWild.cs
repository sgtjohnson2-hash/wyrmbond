using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace Wyrmbond.Mod.Systems
{
    /// <summary>
    /// Soft dependency on the Living Wild mod (modid livingwild, persistent herds). It publishes in sapi.ObjectCache:
    /// "livingwild.find"(x, z, radius, glob) → double[]{x, y, z, count, herdId, denX, denY, denZ} or null.
    /// We only use it to know where a herd lives, so a hunter can go there; the animals are still found and hunted
    /// as real entities by the normal AI. Called through Delegate with argument conversion, so a float/int signature works too.
    /// </summary>
    public static class LivingWild
    {
        static bool warned;

        /// <summary>The nearest herd matching any of the globs within radius of (x, z): (position, herdId, count), or null.</summary>
        public static (Vec3d pos, long herdId, int count)? NearestHerd(ICoreServerAPI api, double x, double z, double radius, IEnumerable<string> globs)
        {
            if (!api.ObjectCache.TryGetValue("livingwild.find", out var o) || o is not Delegate find) return null;
            (Vec3d, long, int)? best = null; double bestD = double.MaxValue;
            foreach (var glob in globs)
            {
                double[] r;
                try { r = ToDoubles(Call(find, x, z, radius, glob)); }
                catch (Exception e)
                {
                    if (!warned) { warned = true; api.Logger.Warning("[wyrmbond] livingwild.find failed: {0}", e.InnerException?.Message ?? e.Message); }
                    return null;
                }
                if (r == null || r.Length < 5) continue;
                double d = (r[0] - x) * (r[0] - x) + (r[2] - z) * (r[2] - z);
                if (d < bestD) { bestD = d; best = (new Vec3d(r[0], r[1], r[2]), (long)r[4], (int)r[3]); }
            }
            return best;
        }

        static object Call(Delegate d, params object[] args)
        {
            var ps = d.Method.GetParameters();
            // A closed delegate over an instance method lists only the real parameters; static lambdas may carry a closure first.
            if (ps.Length != args.Length) ps = ps.Skip(ps.Length - args.Length).ToArray();
            var conv = new object[args.Length];
            for (int i = 0; i < args.Length; i++) conv[i] = Convert.ChangeType(args[i], ps[i].ParameterType);
            return d.DynamicInvoke(conv);
        }

        static double[] ToDoubles(object o) => o switch
        {
            null => null,
            double[] d => d,
            float[] f => f.Select(v => (double)v).ToArray(),
            int[] i => i.Select(v => (double)v).ToArray(),
            long[] l => l.Select(v => (double)v).ToArray(),
            _ => null,
        };
    }
}
