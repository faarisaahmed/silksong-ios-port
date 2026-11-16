using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using BepInEx;
using BepInEx.Logging;
using Mono.Cecil;
using UnityEngine;

namespace IOSPort.Mods
{
    // Mod loader builds: loads the mod DLLs the player put in Documents/BepInEx/plugins (Files app, or MODS on the
    // title screen). HybridCLR interprets them; before loading, each one gets the same iOS fixes the build tool
    // makes (ModRewrites), cached in BepInEx/cache/iosport so that only happens once per DLL.
    // Mods turned off in the MODS screen are moved to BepInEx/disabled.
    public static class UserMods
    {
        const string FlagFile = "iosport/mod-loader.txt";
        const string AotFolder = "iosport/aot";
        // Bump when ModRewrites changes, so cached copies get redone.
        const string RewriteVersion = "1";

        public sealed class Mod
        {
            public string File;         // relative to plugins
            public string Name;         // assembly name
            public string Error;        // why it didn't load
            public readonly List<string> Plugins = new List<string>(); // "Name version" of its BepInEx plugins
            public Assembly Assembly;
        }

        public static bool Enabled { get; private set; }
        public static readonly List<Mod> Mods = new List<Mod>();
        public static string DisabledPath => Path.Combine(Paths.BepInExRootPath, "disabled");

        static ManualLogSource log;

        internal static void Init(string bundled) => Enabled = File.Exists(Path.Combine(bundled, FlagFile));

        // Loads every mod DLL in plugins; returns those that loaded, with their files' paths.
        internal static List<(Assembly assembly, string location)> Load(string bundled, ManualLogSource logSource)
        {
            log = logSource;
            var result = new List<(Assembly, string)>();
            Directory.CreateDirectory(DisabledPath);
            var files = Directory.GetFiles(Paths.PluginPath, "*.dll", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
            if (files.Count == 0)
            {
                log.LogInfo("No mods in BepInEx/plugins");
                return result;
            }

            string aotDir = Path.Combine(bundled, AotFolder);
            LoadAotMetadata(aotDir);

            var resolver = new DefaultAssemblyResolver();
            resolver.AddSearchDirectory(aotDir);
            foreach (var dir in files.Select(Path.GetDirectoryName).Distinct())
                resolver.AddSearchDirectory(dir);

            var loadedNames = new HashSet<string>(AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetName().Name), StringComparer.OrdinalIgnoreCase);
            var pending = new List<(Mod mod, AssemblyDefinition definition, string path)>();
            foreach (string path in files)
            {
                var mod = new Mod { File = path.Substring(Paths.PluginPath.Length + 1) };
                Mods.Add(mod);
                try
                {
                    var definition = AssemblyDefinition.ReadAssembly(path, new ReaderParameters { AssemblyResolver = resolver, InMemory = true });
                    mod.Name = definition.Name.Name;
                    if (loadedNames.Contains(mod.Name))
                    {
                        // A library the game (or BepInEx) already has, like a copy of Harmony shipped with a mod.
                        mod.Error = "already part of the game, the built-in copy is used";
                        continue;
                    }
                    if (pending.Any(p => p.mod.Name == mod.Name))
                    {
                        mod.Error = "a second copy of " + mod.Name + ", skipped";
                        continue;
                    }
                    var refs = definition.MainModule.AssemblyReferences.Select(r => r.Name).ToList();
                    if (refs.Any(r => r.StartsWith("BepInEx.Core") || r.StartsWith("BepInEx.Unity")))
                    {
                        mod.Error = "a BepInEx 6 mod; only BepInEx 5 mods work";
                        continue;
                    }
                    pending.Add((mod, definition, path));
                }
                catch (BadImageFormatException)
                {
                    mod.Error = "not a .NET DLL (a Windows library?); it can't run on iPhone";
                }
                catch (Exception e)
                {
                    mod.Error = "couldn't be read: " + e.Message;
                }
            }

            // Missing dependencies, repeated until nothing else drops out.
            var available = new HashSet<string>(loadedNames, StringComparer.OrdinalIgnoreCase);
            available.UnionWith(pending.Select(p => p.mod.Name));
            foreach (var name in AotNames(aotDir))
                available.Add(name);
            bool changed = true;
            while (changed)
            {
                changed = false;
                foreach (var p in pending.Where(p => p.mod.Error == null))
                {
                    var missing = p.definition.MainModule.AssemblyReferences.Select(r => r.Name)
                        .Where(n => !available.Contains(n) && n != "netstandard" && n != "UnityEngine").ToList();
                    if (missing.Count == 0)
                        continue;
                    p.mod.Error = "needs " + string.Join(", ", missing.ToArray()) + " (add that mod too)";
                    available.Remove(p.mod.Name);
                    changed = true;
                }
            }

            foreach (var p in SortByReferences(pending.Where(p => p.mod.Error == null).ToList()))
            {
                try
                {
                    byte[] bytes = Prepared(p.definition, p.path, p.mod);
                    p.mod.Assembly = Assembly.Load(bytes);
                    result.Add((p.mod.Assembly, p.path));
                    log.LogInfo("Loaded " + p.mod.File);
                }
                catch (Exception e)
                {
                    p.mod.Error = "couldn't be loaded: " + (e.InnerException ?? e).Message;
                    log.LogError(p.mod.File + " " + p.mod.Error);
                }
            }
            foreach (var mod in Mods.Where(m => m.Error != null))
                log.Log(mod.Error.StartsWith("already") ? LogLevel.Info : LogLevel.Warning, mod.File + ": " + mod.Error);
            return result;
        }

        // The rewritten DLL, from the cache when this exact file was rewritten before.
        static byte[] Prepared(AssemblyDefinition definition, string path, Mod mod)
        {
            byte[] original = File.ReadAllBytes(path);
            string hash;
            using (var sha = SHA1.Create())
                hash = BitConverter.ToString(sha.ComputeHash(original)).Replace("-", "").Substring(0, 16);
            string cacheDir = Path.Combine(Paths.CachePath, "iosport");
            string cached = Path.Combine(cacheDir, definition.Name.Name + "." + hash + "." + RewriteVersion + ".dll");
            if (File.Exists(cached))
                return File.ReadAllBytes(cached);

            var unresolved = new List<string>();
            int fieldRefs = ModRewrites.FieldRefs(definition.MainModule, unresolved);
            int fixes = ModRewrites.PatchMod(definition);
            int keys = ModRewrites.RedirectKeys(definition.MainModule);
            foreach (var u in unresolved)
                log.LogWarning(mod.File + ": AccessTools.FieldRefAccess for " + u + " can't work on iPhone");
            if (fieldRefs + fixes + keys > 0)
                log.LogInfo($"{mod.File}: adjusted for iPhone ({fieldRefs} field accessors, {fixes} assembly lookups, {keys} key reads)");
            var stream = new MemoryStream();
            definition.Write(stream);
            byte[] bytes = stream.ToArray();
            try
            {
                Directory.CreateDirectory(cacheDir);
                foreach (var old in Directory.GetFiles(cacheDir, definition.Name.Name + ".*.dll"))
                    File.Delete(old);
                File.WriteAllBytes(cached, bytes);
            }
            catch (Exception e)
            {
                log.LogWarning("Couldn't cache " + mod.File + ": " + e.Message);
            }
            return bytes;
        }

        // Generic code in the game and .NET that the mods use with their own types runs from these DLLs' metadata.
        static void LoadAotMetadata(string aotDir)
        {
            if (!Directory.Exists(aotDir))
                return;
            var api = Type.GetType("HybridCLR.RuntimeApi, HybridCLR.Runtime");
            var mode = Type.GetType("HybridCLR.HomologousImageMode, HybridCLR.Runtime");
            var load = api?.GetMethod("LoadMetadataForAOTAssembly", BindingFlags.Static | BindingFlags.Public);
            if (load == null || mode == null)
            {
                log.LogError("HybridCLR isn't in this build; mods can't be loaded");
                return;
            }
            object superSet = Enum.ToObject(mode, 1);
            int count = 0;
            foreach (string file in Directory.GetFiles(aotDir, "*.dll"))
            {
                object code = load.Invoke(null, new object[] { File.ReadAllBytes(file), superSet });
                if (Convert.ToInt32(code) == 0)
                    count++;
                else
                    log.LogDebug("AOT metadata for " + Path.GetFileName(file) + ": " + code);
            }
            log.LogInfo("Loaded generic metadata for " + count + " game assemblies");
        }

        static IEnumerable<string> AotNames(string aotDir) =>
            Directory.Exists(aotDir) ? Directory.GetFiles(aotDir, "*.dll").Select(Path.GetFileNameWithoutExtension) : Enumerable.Empty<string>();

        // Libraries before the mods that use them.
        static List<(Mod mod, AssemblyDefinition definition, string path)> SortByReferences(List<(Mod mod, AssemblyDefinition definition, string path)> mods)
        {
            var byName = mods.ToDictionary(m => m.mod.Name, StringComparer.OrdinalIgnoreCase);
            var order = new List<(Mod, AssemblyDefinition, string)>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Visit((Mod mod, AssemblyDefinition definition, string path) m)
            {
                if (!visited.Add(m.mod.Name))
                    return;
                foreach (var r in m.definition.MainModule.AssemblyReferences)
                    if (byName.TryGetValue(r.Name, out var dep))
                        Visit(dep);
                order.Add(m);
            }
            foreach (var m in mods)
                Visit(m);
            return order;
        }
    }
}
