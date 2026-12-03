using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using NLog;

namespace Lidarr.Plugin.AlbumManager.Rules
{
    // A Must Contain / Must Not Contain / Preferred term: plain text (case-insensitive substring) or
    // /pattern/flags. Only a term of that exact shape is a regular expression: the pattern must not be
    // empty and the flags may only be i, m, s, x, so "/Live/Edition" is plain text, not /Live/ with flags.
    public static class RuleTerm
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
        private static readonly Regex Syntax = new Regex(@"^/(.+)/([imsx]*)$", RegexOptions.Singleline | RegexOptions.Compiled);

        // NonBacktracking runs in linear time, so no pattern can stall rule evaluation; the timeout is a
        // last guard. Rules run for every release of every album, so each term is parsed (and its regex
        // built) once.
        private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(200);
        private static readonly ConcurrentDictionary<string, Parsed> Cache = new ConcurrentDictionary<string, Parsed>();
        private static readonly ConcurrentDictionary<string, bool> Warned = new ConcurrentDictionary<string, bool>();

        // Plain text, or a regex (Regex null: one that can't be used, which matches nothing).
        private sealed class Parsed
        {
            public bool Plain;
            public Regex Regex;
        }

        public static bool IsRegex(string term)
        {
            return term != null && Syntax.IsMatch(term);
        }

        // Why the term can't be used, or null when it can (plain text always can).
        public static string Error(string term)
        {
            term = term?.Trim();
            if (!IsRegex(term))
            {
                return null;
            }

            try
            {
                Build(term);
                return null;
            }
            catch (NotSupportedException)
            {
                return $"{term}: backreferences, lookarounds and atomic groups are not supported";
            }
            catch (ArgumentException ex)
            {
                return $"{term}: not a valid regular expression ({ex.Message})";
            }
        }

        public static bool Matches(string term, List<string> fields)
        {
            if (term == null)
            {
                return false;
            }

            var parsed = Get(term);
            if (parsed.Plain)
            {
                return fields.Any(f => f.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0);
            }

            var regex = parsed.Regex;
            if (regex == null)
            {
                return false;
            }

            try
            {
                return fields.Any(f => regex.IsMatch(f));
            }
            catch (RegexMatchTimeoutException)
            {
                // Skip the term from now on rather than paying the timeout for every release.
                parsed.Regex = null;
                Warn(term, "took too long to match and is ignored");
                return false;
            }
        }

        private static Parsed Get(string term)
        {
            if (Cache.TryGetValue(term, out var known))
            {
                return known;
            }

            if (Cache.Count > 1000)
            {
                Cache.Clear();
            }

            return Cache.GetOrAdd(term, t =>
            {
                if (!IsRegex(t))
                {
                    return new Parsed { Plain = true };
                }

                try
                {
                    return new Parsed { Regex = Build(t) };
                }
                catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException)
                {
                    // Saved before validation checked regexes: it matches nothing.
                    Warn(t, "is not a usable regular expression and matches nothing (" + ex.Message + ")");
                    return new Parsed();
                }
            });
        }

        private static Regex Build(string term)
        {
            var m = Syntax.Match(term);
            var options = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;
            foreach (var flag in m.Groups[2].Value)
            {
                options |= flag switch
                {
                    'i' => RegexOptions.IgnoreCase,
                    'm' => RegexOptions.Multiline,
                    's' => RegexOptions.Singleline,
                    _ => RegexOptions.IgnorePatternWhitespace
                };
            }

            return new Regex(m.Groups[1].Value, options, Timeout);
        }

        private static void Warn(string term, string what)
        {
            if (Warned.TryAdd(term, true))
            {
                Logger.Warn("Release rules: the term {0} {1}. Edit it in Settings → Connect → Release Rules.", term, what);
            }
        }
    }
}
