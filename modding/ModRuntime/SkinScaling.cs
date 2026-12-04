using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using BepInEx.Logging;

namespace IOSPort.Mods
{
    // The iPhone build stores the biggest tk2d sprite atlases at half resolution to save memory, so a Stitchwork skin's
    // PC-size sprites (Sprites/<Collection>/<atlasN>/<sprite>.png) don't fit their slots: Stitchwork draws them at
    // double size and grows the atlas for them until the GPU gives up. The build shrinks the skins built into it
    // (Weaver's SkinScaler); this does the same on the phone, before the mods start, for skins added on the phone.
    //
    // Each shrunk file is listed with its new size in iosport/scaled-skins.txt, so it's done once; a file replaced with
    // a new PC-size copy no longer matches and gets shrunk again. Files that came with the app are already done.
    static class SkinScaling
    {
        const string FactorsFile = "iosport/atlas-scale.txt";
        const string DoneFile = "iosport/scaled-skins.txt";

        [DllImport("__Internal")]
        static extern int IOSPortScalePng(string path, double factor);

        public static void Run(string bundled, string root, ManualLogSource log)
        {
            string factorsPath = Path.Combine(bundled, FactorsFile);
            string plugins = Path.Combine(root, "plugins");
            if (!File.Exists(factorsPath) || !Directory.Exists(plugins))
                return;
            var factors = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (string line in File.ReadAllLines(factorsPath))
            {
                string[] parts = line.Split('\t');
                if (parts.Length == 2 && double.TryParse(parts[1], System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out double f))
                    factors[parts[0]] = f;
            }

            string donePath = Path.Combine(root, DoneFile);
            var done = new Dictionary<string, long>(StringComparer.Ordinal);
            if (File.Exists(donePath))
                foreach (string line in File.ReadAllLines(donePath))
                {
                    int tab = line.LastIndexOf('\t');
                    if (tab > 0 && long.TryParse(line.Substring(tab + 1), out long length))
                        done[line.Substring(0, tab)] = length;
                }

            var jobs = new List<(string file, string relative, double factor)>();
            foreach (string file in Directory.EnumerateFiles(plugins, "*.png", SearchOption.AllDirectories))
            {
                string relative = file.Substring(plugins.Length + 1).Replace('\\', '/');
                string[] parts = relative.Split('/');
                // .../Sprites/<Collection>/<atlasN>/<sprite>.png, but not Stitchwork's dumps of the game's own sprites.
                if (parts.Length < 4 || !parts[parts.Length - 4].Equals("Sprites", StringComparison.OrdinalIgnoreCase)
                    || parts.Any(p => p.Equals("Dumps", StringComparison.OrdinalIgnoreCase)))
                    continue;
                if (!factors.TryGetValue(parts[parts.Length - 3] + "/" + parts[parts.Length - 2], out double factor))
                    continue;
                long size = new FileInfo(file).Length;
                if (done.TryGetValue(relative, out long doneSize) && doneSize == size)
                    continue;
                string shipped = Path.Combine(bundled, "plugins", relative);
                if (File.Exists(shipped) && new FileInfo(shipped).Length == size)
                    continue;
                jobs.Add((file, relative, factor));
            }
            if (jobs.Count == 0)
                return;

            var started = DateTime.UtcNow;
            int scaled = 0, failed = 0;
            var results = new long[jobs.Count];
            try
            {
                Parallel.For(0, jobs.Count, i =>
                {
                    if (IOSPortScalePng(jobs[i].file, jobs[i].factor) == 1)
                    {
                        results[i] = new FileInfo(jobs[i].file).Length;
                        Interlocked.Increment(ref scaled);
                    }
                    else
                        Interlocked.Increment(ref failed);
                });
            }
            catch (Exception e) when (e is EntryPointNotFoundException || e is DllNotFoundException
                || e is AggregateException a && a.InnerExceptions.All(x => x is EntryPointNotFoundException || x is DllNotFoundException))
            {
                return; // not on a phone (the editor)
            }
            for (int i = 0; i < jobs.Count; i++)
                if (results[i] > 0)
                    done[jobs[i].relative] = results[i];
            File.WriteAllLines(donePath, done.Select(d => d.Key + "\t" + d.Value));
            log.LogInfo($"Shrank {scaled} skin sprite(s) to fit the iPhone build's smaller sprite atlases, in {(DateTime.UtcNow - started).TotalSeconds:F1} s"
                + (failed > 0 ? $"; {failed} couldn't be read" : ""));
        }
    }
}
