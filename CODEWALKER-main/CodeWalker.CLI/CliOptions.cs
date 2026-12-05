using System;
using System.Collections.Generic;

namespace CodeWalker.Cli
{
    /// <summary>
    /// Разобранные аргументы командной строки.
    /// </summary>
    internal sealed class CliOptions
    {
        public string Command;
        public List<string> Positionals = new List<string>();

        public bool Json;
        public bool Verbose;
        public bool Recursive;
        public bool Raw;
        public bool Gen9;

        public string Gta;
        public string Key;
        public string Out;
        public string Extension;
        public string PathFilter;
        public string CancelFile;
        public string Conflict = "replace";
        public long? MinSize;
        public long? MaxSize;
        public List<string> MoveEntries = new List<string>();
        public List<string> MoveSources = new List<string>();

        public string Rpf => Positionals.Count > 0 ? Positionals[0] : null;
        public string Selector => Positionals.Count > 1 ? Positionals[1] : null;

        public static CliOptions Parse(string[] args, out string error)
        {
            error = null;
            var o = new CliOptions();

            for (var i = 0; i < args.Length; i++)
            {
                var a = args[i];
                switch (a)
                {
                    case "--json": o.Json = true; break;
                    case "-v":
                    case "--verbose": o.Verbose = true; break;
                    case "-r":
                    case "--recursive": o.Recursive = true; break;
                    case "--raw": o.Raw = true; break;
                    case "--gen9": o.Gen9 = true; break;
                    case "--gta": o.Gta = Next(args, ref i, a, ref error); break;
                    case "--key": o.Key = Next(args, ref i, a, ref error); break;
                    case "--out": o.Out = Next(args, ref i, a, ref error); break;
                    case "--ext": o.Extension = Next(args, ref i, a, ref error); break;
                    case "--path-filter": o.PathFilter = Next(args, ref i, a, ref error); break;
                    case "--cancel-file": o.CancelFile = Next(args, ref i, a, ref error); break;
                    case "--conflict": o.Conflict = Next(args, ref i, a, ref error); break;
                    case "--move-entry":
                        var moveEntry = Next(args, ref i, a, ref error);
                        if (moveEntry != null) o.MoveEntries.Add(moveEntry);
                        break;
                    case "--move-source":
                        var moveSource = Next(args, ref i, a, ref error);
                        if (moveSource != null) o.MoveSources.Add(moveSource);
                        break;
                    case "--min-size": o.MinSize = NextLong(args, ref i, a, ref error); break;
                    case "--max-size": o.MaxSize = NextLong(args, ref i, a, ref error); break;
                    default:
                        if (a.StartsWith("-", StringComparison.Ordinal))
                        {
                            error = "Unknown option: " + a;
                            return o;
                        }
                        if (o.Command == null) o.Command = a;
                        else o.Positionals.Add(a);
                        break;
                }
                if (error != null) return o;
            }

            return o;
        }

        private static string Next(string[] args, ref int i, string opt, ref string error)
        {
            if (i + 1 >= args.Length)
            {
                error = "Option " + opt + " requires a value.";
                return null;
            }
            return args[++i];
        }

        private static long? NextLong(string[] args, ref int i, string opt, ref string error)
        {
            var value = Next(args, ref i, opt, ref error);
            if (value == null) return null;
            if (long.TryParse(value, out var parsed) && parsed >= 0) return parsed;
            error = "Option " + opt + " requires a non-negative integer.";
            return null;
        }
    }
}
