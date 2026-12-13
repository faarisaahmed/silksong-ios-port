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
        const string RewriteVersion = "10";

        public sealed class Mod
        {
            public string File;         // relative to plugins
            public string Name;         // assembly name
            public string Error;        // why it didn't load
            public List<string> Missing = new List<string>(); // referenced DLLs that aren't installed
            public readonly List<string> Plugins = new List<string>(); // "Name version" of its BepInEx plugins
            public string FullPath;     // the DLL's path
            public Assembly Assembly;
        }

        public static bool Enabled { get; private set; }
        public static readonly List<Mod> Mods = new List<Mod>();
        public static string DisabledPath => Path.Combine(Paths.BepInExRootPath, "disabled");

        static ManualLogSource log;

        internal static void Init(string bundled)
        {
            Enabled = File.Exists(Path.Combine(bundled, FlagFile));
            ILHooks.AotDir = Path.Combine(bundled, AotFolder);
        }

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
                var mod = new Mod { File = path.Substring(Paths.PluginPath.Length + 1), FullPath = Path.GetFullPath(path) };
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

            // DLLs a mod refers to that aren't here. Often they're optional (a BepInEx soft dependency that the mod only
            // touches when that mod is installed), so the mod still loads, like on PC. Required mods are declared with
            // [BepInDependency] and checked by the chainloader; ModLoader reports the rest if the mod then fails.
            var available = new HashSet<string>(loadedNames, StringComparer.OrdinalIgnoreCase);
            available.UnionWith(pending.Select(p => p.mod.Name));
            foreach (var name in AotNames(aotDir))
                available.Add(name);
            foreach (var p in pending)
            {
                p.mod.Missing = p.definition.MainModule.AssemblyReferences.Select(r => r.Name)
                    .Where(n => !available.Contains(n) && n != "netstandard" && n != "UnityEngine").ToList();
                if (p.mod.Missing.Count > 0)
                    log.LogInfo(p.mod.File + " refers to " + string.Join(", ", p.mod.Missing.ToArray()) + ", which isn't installed (fine if it's optional)");
            }
            if (pending.Count > 0)
                LoadPlaceholders(pending.Select(p => p.definition.MainModule).ToList(), pending.SelectMany(p => p.mod.Missing).Distinct().ToList(), pending[0].path);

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

        // Mono only fails when code actually uses a type from a DLL that isn't there, so mods refer to optional mods
        // freely (Architect's SSMP multiplayer addon, FsmMaster's DebugMod support). HybridCLR checks the types a DLL
        // mentions when it's loaded, so for each missing DLL this loads a stand-in with just those type names. The
        // optional code still never runs: mods check BepInEx's plugin list, which the stand-in isn't on.
        static void LoadPlaceholders(List<ModuleDefinition> modules, List<string> missing, string template)
        {
            foreach (string name in missing)
            {
                try
                {
                    int count = LoadPlaceholder(modules, name, template);
                    log.LogInfo("Stand-in for " + name + " (" + count + " types), since a mod refers to it");
                }
                catch (Exception e)
                {
                    log.LogWarning("Couldn't make a stand-in for " + name + ": " + e.Message);
                }
            }
        }

        static int LoadPlaceholder(List<ModuleDefinition> modules, string name, string template)
        {
            var refs = modules.SelectMany(m => m.GetTypeReferences())
                .Where(t => Outermost(t).Scope is AssemblyNameReference a && a.Name == name)
                .ToList();
            var interfaces = new HashSet<string>(modules.SelectMany(m => m.GetTypes()).SelectMany(t => t.Interfaces)
                .Select(i => (i.InterfaceType is GenericInstanceType g ? g.ElementType : i.InterfaceType).FullName));
            var version = modules.SelectMany(m => m.AssemblyReferences).First(r => r.Name == name).Version;
            // An emptied copy of a mod DLL: Cecil's CreateAssembly asks the running .NET for its version, an icall
            // IL2CPP doesn't have.
            var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(File.ReadAllBytes(template)));
            var module = assembly.MainModule;
            foreach (var type in module.Types.Where(t => t.Name != "<Module>").ToList())
                module.Types.Remove(type);
            module.Resources.Clear();
            module.CustomAttributes.Clear();
            assembly.CustomAttributes.Clear();
            foreach (var reference in module.AssemblyReferences.Where(r => r.Name != "mscorlib" && r.Name != "netstandard").ToList())
                module.AssemblyReferences.Remove(reference);
            assembly.EntryPoint = null;
            assembly.Name.Name = name;
            assembly.Name.Version = version;
            assembly.Name.PublicKey = null;
            assembly.Name.HasPublicKey = false;
            module.Name = name + ".dll";
            module.Mvid = Guid.NewGuid();
            var valueType = new TypeReference("System", "ValueType", module, module.TypeSystem.CoreLibrary);
            var types = new Dictionary<string, TypeDefinition>();

            TypeDefinition Define(TypeReference r)
            {
                if (types.TryGetValue(r.FullName, out var existing))
                    return existing;
                bool isInterface = interfaces.Contains(r.FullName);
                var attributes = isInterface ? Mono.Cecil.TypeAttributes.Interface | Mono.Cecil.TypeAttributes.Abstract : Mono.Cecil.TypeAttributes.Class;
                attributes |= r.DeclaringType != null ? Mono.Cecil.TypeAttributes.NestedPublic : Mono.Cecil.TypeAttributes.Public;
                var baseType = isInterface ? null : r.IsValueType ? valueType : module.TypeSystem.Object;
                var def = new TypeDefinition(r.DeclaringType != null ? "" : r.Namespace, r.Name, attributes, baseType);
                int arity = r.Name.Contains('`') && int.TryParse(r.Name.Substring(r.Name.LastIndexOf('`') + 1), out int n) ? n : 0;
                for (int i = 0; i < arity; i++)
                    def.GenericParameters.Add(new GenericParameter("T" + i, def));
                types[r.FullName] = def;
                if (r.DeclaringType != null)
                    Define(r.DeclaringType).NestedTypes.Add(def);
                else
                    module.Types.Add(def);
                return def;
            }
            foreach (var r in refs)
                Define(r);

            var stream = new MemoryStream();
            assembly.Write(stream);
            Assembly.Load(stream.ToArray());
            return types.Count;
        }

        static TypeReference Outermost(TypeReference t)
        {
            while (t.DeclaringType != null)
                t = t.DeclaringType;
            return t;
        }

        // The rewritten DLL, from the cache when this exact file was rewritten before.
        static byte[] Prepared(AssemblyDefinition definition, string path, Mod mod)
        {
            // The mod's embedded resources, which IL2CPP can't serve for a DLL loaded at runtime.
            ModResources.Register(definition.Name.Name, definition.MainModule.Resources.OfType<EmbeddedResource>()
                .GroupBy(r => r.Name).ToDictionary(g => g.Key, g => g.First().GetResourceData()));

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
            ModRewrites.RedirectResources(definition.MainModule);
            ModRewrites.RedirectAssemblyLoads(definition.MainModule);
            int skipped = ModRewrites.SkipMethods(definition.MainModule);
            ModRewrites.FixMonoModCreateDelegate(definition.MainModule);
            ModRewrites.FixAssetHelper(definition.MainModule);
            ModRewrites.FixStitchwork(definition.MainModule);
            foreach (var u in unresolved)
                log.LogDebug(mod.File + ": AccessTools.FieldRefAccess for " + u + " is generated when it's first used");
            if (fieldRefs + fixes + keys + skipped > 0)
                log.LogInfo($"{mod.File}: adjusted for iPhone ({fieldRefs} field accessors, {fixes} assembly lookups, {keys} key reads, {skipped} methods left out)");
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

        // Assembly.LoadFrom/LoadFile in a mod (ModRewrites.RedirectAssemblyLoads). Every DLL in the mods folder was already
        // loaded, with the iOS fixes, when the game started, so that copy is the one returned.
        public static Assembly LoadFrom(string path)
        {
            string full = Path.GetFullPath(path);
            var mod = Mods.FirstOrDefault(m => m.FullPath != null && string.Equals(m.FullPath, full, StringComparison.OrdinalIgnoreCase));
            if (mod?.Assembly != null)
                return mod.Assembly;
            if (mod?.Error != null && mod.Error.StartsWith("already"))
                return AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == mod.Name)
                    ?? throw new FileLoadException(Path.GetFileName(path) + " " + mod.Error);
            if (mod?.Error != null)
                throw new FileLoadException(Path.GetFileName(path) + " " + mod.Error);
            return Assembly.Load(File.ReadAllBytes(path));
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
