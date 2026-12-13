using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using UnityEngine;

namespace IOSPort.Mods
{
    // AssetHelper (which Architect and other mods load the game's objects through) reads the game's bundle files
    // itself, by the names the PC game gives them: StandaloneWindows64/<name>.bundle, scenes in
    // scenes_scenes_scenes/<scene>.bundle. The iPhone build's bundles are named by Unity's defaults instead:
    // aa/iOS/<name with '/' as '_'>_assets_all_<hash>.bundle, scenes as scenes_scenes_scenes_<scene>_scenes_all_<hash>.bundle.
    // ModRewrites.FixAssetHelper points AssetHelper's name and path handling here, so the names it keeps are the PC
    // names with '/' as '_' (scenes keep their PC names) and each one opens the iPhone file.
    public static class AssetHelperBundles
    {
        const string ScenePrefix = "scenes_scenes_scenes/";
        static readonly Regex HashSuffix = new Regex("_[0-9a-fA-F]{32}\\.bundle+$", RegexOptions.Compiled);
        static string folder;
        static Dictionary<string, string> files;

        static string Folder => folder ?? (folder = Path.Combine(Application.streamingAssetsPath, "aa", "iOS"));

        // A catalog key (the file's path under aa/iOS) to its name; false when it isn't a bundle key.
        public static bool TryStrip(string key, out string stripped)
        {
            if (key == null || !HashSuffix.IsMatch(key))
            {
                stripped = key;
                return false;
            }
            string name = HashSuffix.Replace(key, "").Replace('\\', '/');
            if (name.StartsWith("scenes_scenes_scenes_", StringComparison.Ordinal) && name.EndsWith("_scenes_all", StringComparison.Ordinal))
                name = ScenePrefix + name.Substring(21, name.Length - 21 - 11);
            else if (name.EndsWith("_assets_all", StringComparison.Ordinal))
                name = name.Substring(0, name.Length - 11);
            stripped = Normalize(name);
            return true;
        }

        // A bundle name as a mod or AssetHelper gives it (PC style, maybe ending in .bundle) to the name kept here.
        public static string Normalize(string name)
        {
            if (name == null || HashSuffix.IsMatch(name))
                return name;
            name = name.Replace('\\', '/');
            if (name.EndsWith(".bundle", StringComparison.Ordinal))
                name = name.Substring(0, name.Length - 7);
            if (name.StartsWith(ScenePrefix, StringComparison.Ordinal))
                return ScenePrefix + name.Substring(ScenePrefix.Length).Replace('/', '_');
            return name.Replace('/', '_');
        }

        // Path.Combine in AssetHelper: a bundle name under the bundle folder becomes the iPhone file.
        public static string Combine(string path1, string path2)
        {
            if (path2 != null && path2.EndsWith(".bundle", StringComparison.Ordinal) && IsBundleFolder(path1)
                && Files().TryGetValue(Normalize(path2), out string file))
                return Path.Combine(path1, file);
            return Path.Combine(path1, path2);
        }

        public static string Combine(string path1, string path2, string path3)
        {
            if (path2 != null && path3 != null && IsBundleFolder(path1))
                return Combine(path1, path2 + "/" + path3);
            return Path.Combine(path1, path2, path3);
        }

        // AssetHelper's catalogs (cache/AssetHelper/Catalogs) hold each bundle's full path, and iOS installs every new
        // build in a new folder (/var/containers/Bundle/Application/<new id>/Silksong.app). AssetHelper keeps a catalog
        // as long as the game version matches, so after an update every load pointed into the old folder, failed, and
        // Architect's preload waited on its loading screen ("1 / 77") for good. Before the mods load, the catalogs are
        // thrown out when the app (or its Documents folder) has moved since they were made; AssetHelper makes new ones
        // (about 40 s on the first launch after an install). The scenes it repacked aren't in there and are kept.
        public static void ForgetMovedCatalogs(string cachePath, BepInEx.Logging.ManualLogSource log)
        {
            string catalogs = Path.Combine(cachePath, "AssetHelper", "Catalogs");
            string stampFile = Path.Combine(cachePath, "iosport", "assethelper-install.txt");
            string stamp = Application.streamingAssetsPath + "\n" + Application.persistentDataPath;
            string previous = File.Exists(stampFile) ? File.ReadAllText(stampFile) : null;
            if (previous == stamp)
                return;
            if (Directory.Exists(catalogs))
            {
                Directory.Delete(catalogs, true);
                log.LogInfo("AssetHelper's catalogs were made for an earlier install of the app; they'll be made again for this one");
            }
            Directory.CreateDirectory(Path.GetDirectoryName(stampFile));
            File.WriteAllText(stampFile, stamp);
        }

        static bool IsBundleFolder(string path) =>
            path != null && string.Equals(path.TrimEnd('/'), Folder, StringComparison.Ordinal);

        static Dictionary<string, string> Files()
        {
            if (files != null)
                return files;
            var found = new Dictionary<string, string>(StringComparer.Ordinal);
            if (Directory.Exists(Folder))
                foreach (string file in Directory.EnumerateFiles(Folder, "*.bundle", SearchOption.AllDirectories))
                {
                    string relative = file.Substring(Folder.Length + 1).Replace('\\', '/');
                    if (TryStrip(relative, out string name))
                        found[name] = relative;
                }
            return files = found;
        }
    }
}
