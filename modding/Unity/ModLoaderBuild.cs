using System;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.iOS.Xcode;
using UnityEngine;

namespace IOSPort
{
    // Mod loader builds (./build --mod-loader): HybridCLR adds an IL interpreter to IL2CPP so the game can load
    // mod DLLs from Documents/BepInEx/plugins at runtime. Only copied into the mod loader's own project, which has
    // the HybridCLR package (ModLoaderBridges.cs uses its API directly).
    public static class ModLoaderBuild
    {
        const string Settings = "HybridCLR.Settings.HybridCLRSettings, HybridCLR.Editor";

        // -executeMethod IOSPort.ModLoaderBuild.Install: fetches HybridCLR's libil2cpp into Library/HybridCLR (once).
        public static void Install()
        {
            Configure();
            var installer = Activator.CreateInstance(Type.GetType("HybridCLR.Installer.InstallerController, HybridCLR.Editor", true));
            if ((bool)installer.GetType().GetMethod("HasInstalledHybridCLR").Invoke(installer, null)
                && (string)installer.GetType().GetProperty("InstalledLibil2cppVersion").GetValue(installer)
                   == (string)installer.GetType().GetProperty("PackageVersion").GetValue(installer))
            {
                Debug.Log("[IOSPort] HybridCLR already installed");
                return;
            }
            installer.GetType().GetMethod("InstallDefaultHybridCLR").Invoke(installer, null);
            Debug.Log("[IOSPort] HybridCLR installed");
        }

        // -executeMethod IOSPort.ModLoaderBuild.BuildPlayer: IOSBuild.BuildPlayerOnly with HybridCLR. The method
        // bridges (native glue for calls between interpreted mods and compiled game code) are generated from the
        // stripped game DLLs that build leaves behind, then put into the exported Xcode project's libil2cpp, which
        // Xcode compiles; the same DLLs go into the app for HybridCLR's generic metadata.
        public static void BuildPlayer()
        {
            Configure();
            var target = BuildTarget.iOS;
            EditorUserBuildSettings.development = Environment.GetCommandLineArgs().Contains("-iosportSimulator");
            Command("Il2CppDefGeneratorCommand").GetMethod("GenerateIl2CppDef").Invoke(null, null);
            var bridges = Command("MethodBridgeGeneratorCommand");
            bridges.GetMethod("GenerateEmptyMethodBridgeAndReversePInvokeWrapper", new[] { typeof(BuildTarget) }).Invoke(null, new object[] { target });

            IOSBuild.BuildPlayerOnly();

            // HybridCLR's own bridge generation, plus common shapes mods may need (ModLoaderBridges.cs).
            ModLoaderBridges.Generate(target);
            string xcode = Arg("-iosportOut");
            string project = Path.GetDirectoryName(Application.dataPath);
            string generated = Path.Combine(project, "Library/HybridCLR/LocalIl2CppData-OSXEditor/il2cpp/libil2cpp/hybridclr/generated");
            string xcodeGenerated = Path.Combine(xcode, "Il2CppOutputProject/IL2CPP/libil2cpp/hybridclr/generated");
            if (!Directory.Exists(xcodeGenerated))
                throw new Exception("[IOSPort] HybridCLR's libil2cpp isn't in the Xcode project (" + xcodeGenerated + ")");
            foreach (string file in Directory.GetFiles(generated))
                File.Copy(file, Path.Combine(xcodeGenerated, Path.GetFileName(file)), true);

            string aotSource = Path.Combine(project, "Library/HybridCLR/AssembliesPostIl2CppStrip/iOS");
            string aotTarget = Path.Combine(xcode, "Data/Raw/BepInEx/iosport/aot");
            Directory.CreateDirectory(aotTarget);
            int count = 0;
            foreach (string file in Directory.GetFiles(aotSource, "*.dll"))
            {
                File.Copy(file, Path.Combine(aotTarget, Path.GetFileName(file)), true);
                count++;
            }

            // Its own name on the home screen, next to the normal game (./build --app-name gives another, for a
            // copy built from a newer game version).
            string plistPath = Path.Combine(xcode, "Info.plist");
            var plist = new PlistDocument();
            plist.ReadFromFile(plistPath);
            plist.root.SetString("CFBundleDisplayName", Arg("-iosportAppName") ?? "Silksong Mods");
            plist.WriteToFile(plistPath);
            Debug.Log("[IOSPort] mod loader: method bridges generated, " + count + " AOT DLLs added for generic metadata");
        }

        static Type Command(string name) => Type.GetType("HybridCLR.Commands." + name + ", HybridCLR.Editor", true);

        static string Arg(string name)
        {
            var args = Environment.GetCommandLineArgs();
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        static void Configure()
        {
            var type = Type.GetType(Settings, true);
            var settings = type.GetProperty("instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.FlattenHierarchy).GetValue(null);
            void Set(string field, object value) => type.GetField(field).SetValue(settings, value);
            Set("enable", true);
            Set("useGlobalIl2cpp", false);
            Set("hybridclrRepoURL", "https://github.com/focus-creative-games/hybridclr");
            Set("il2cppPlusRepoURL", "https://github.com/focus-creative-games/il2cpp_plus");
            // No hot update assemblies of our own: the mods are unknown at build time.
            Set("hotUpdateAssemblies", new string[0]);
            type.GetMethod("Save", BindingFlags.Static | BindingFlags.Public).Invoke(null, null);
        }
    }
}
