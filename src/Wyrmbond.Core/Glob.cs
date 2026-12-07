using System;
using System.Collections.Generic;

namespace Wyrmbond.Core
{
    /// <summary>
    /// Matches entity codes such as "fantasycreatures:dragon-red" against globs such as "fantasycreatures:dragon-*".
    /// A glob without a domain matches any domain. '*' matches any run of characters, '?' one character.
    /// </summary>
    public static class Glob
    {
        public static bool Match(string glob, string code)
        {
            if (string.IsNullOrEmpty(glob) || string.IsNullOrEmpty(code)) return false;
            glob = glob.ToLowerInvariant();
            code = code.ToLowerInvariant();

            if (glob.IndexOf(':') < 0)
            {
                int c = code.IndexOf(':');
                if (c >= 0) code = code.Substring(c + 1);
            }
            else if (code.IndexOf(':') < 0)
            {
                code = "game:" + code;
            }
            return Wild(glob, 0, code, 0);
        }

        public static bool MatchAny(IEnumerable<string> globs, string code)
        {
            if (globs == null) return false;
            foreach (var g in globs) if (Match(g, code)) return true;
            return false;
        }

        static bool Wild(string p, int pi, string s, int si)
        {
            int star = -1, mark = 0;
            while (si < s.Length)
            {
                if (pi < p.Length && (p[pi] == '?' || p[pi] == s[si])) { pi++; si++; continue; }
                if (pi < p.Length && p[pi] == '*') { star = pi++; mark = si; continue; }
                if (star >= 0) { pi = star + 1; si = ++mark; continue; }
                return false;
            }
            while (pi < p.Length && p[pi] == '*') pi++;
            return pi == p.Length;
        }
    }
}
