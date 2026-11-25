using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

namespace IOSPort.Mods
{
    // Embedded resources (sprites, sounds, data files inside a mod's DLL). IL2CPP serves them from data files it writes
    // at build time, so a DLL loaded on the phone has none: GetManifestResourceStream returns null. UserMods keeps each
    // loaded mod's resources here, and mods' calls are pointed at these methods when they're loaded
    // (ModRewrites.RedirectResources); anything else falls through to the normal call.
    public static class ModResources
    {
        static readonly Dictionary<string, Dictionary<string, byte[]>> byAssembly = new Dictionary<string, Dictionary<string, byte[]>>(StringComparer.Ordinal);

        internal static void Register(string assemblyName, Dictionary<string, byte[]> resources)
        {
            if (resources.Count > 0)
                byAssembly[assemblyName] = resources;
        }

        static Dictionary<string, byte[]> Of(Assembly assembly) =>
            assembly != null && byAssembly.TryGetValue(assembly.GetName().Name, out var r) ? r : null;

        public static Stream GetManifestResourceStream(Assembly assembly, string name)
        {
            var resources = Of(assembly);
            if (resources != null && name != null && resources.TryGetValue(name, out var data))
                return new MemoryStream(data, false);
            return assembly.GetManifestResourceStream(name);
        }

        public static Stream GetManifestResourceStream(Assembly assembly, Type type, string name)
        {
            var resources = Of(assembly);
            if (resources != null && name != null)
            {
                string full = type != null && !string.IsNullOrEmpty(type.Namespace) ? type.Namespace + "." + name : name;
                if (resources.TryGetValue(full, out var data))
                    return new MemoryStream(data, false);
            }
            return assembly.GetManifestResourceStream(type, name);
        }

        public static string[] GetManifestResourceNames(Assembly assembly)
        {
            var resources = Of(assembly);
            return resources != null ? resources.Keys.ToArray() : assembly.GetManifestResourceNames();
        }

        public static ManifestResourceInfo GetManifestResourceInfo(Assembly assembly, string name)
        {
            var resources = Of(assembly);
            if (resources != null && name != null && resources.ContainsKey(name))
                return new ManifestResourceInfo(assembly, null, ResourceLocation.Embedded | ResourceLocation.ContainedInManifestFile);
            return assembly.GetManifestResourceInfo(name);
        }
    }
}
