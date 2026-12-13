using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using Object = UnityEngine.Object;

namespace IOSPort.Mods
{
    // Stitchwork skins a tk2d sprite sheet by drawing it into an uncompressed copy, and keeps another copy of the
    // original to go back to: about 8 times what the game's compressed sheet takes. On PC that's video memory to
    // spare; on the iPhone it comes out of the same RAM the game runs in. Two things made that run out
    // (ModRewrites.FixStitchwork points Stitchwork here):
    //
    //  - A full reload (after Architect's preload, a crest change, packs switched) skinned every sheet in memory,
    //    including the many that only Architect's object templates or inactive pools hold. Filter keeps the ones a
    //    sprite in the scene is using; Stitchwork skins the others when they're first drawn, as it always does.
    //  - Stitchwork never let go of the copies once the game unloaded a sheet, and made new ones when it loaded it
    //    again, so every area visited stayed in memory. Sweep frees the copies of sheets that are gone.
    public static class SkinMemory
    {
        sealed class Seen
        {
            public int Id;
            public Object Collection;
            public string InstanceKey, AssetKey;
            public Material[] Materials;
            public int[] MaterialIds;
        }

        static readonly Dictionary<int, Seen> seen = new Dictionary<int, Seen>();
        static bool broken;
        static Type spriteType, batcherType, loader;
        static FieldInfo spriteCollection, spriteCollectionInst, batcherCollection, materialsField;
        static FieldInfo atlases, atlasNames, originals, originalsByAsset, captureIds, texNames, texNamesByAsset, bound, kept, keptRt;
        static MethodInfo assetKey;

        static bool Ready(object collection)
        {
            if (loader != null)
                return true;
            if (broken)
                return false;
            try
            {
                Type self = collection.GetType();
                foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                    if (assembly.GetName().Name == "Stitchwork")
                        loader = assembly.GetType("Stitchwork.Handlers.SpriteLoader");
                spriteType = self.Assembly.GetType("tk2dBaseSprite");
                batcherType = self.Assembly.GetType("tk2dStaticSpriteBatcher");
                const BindingFlags any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                spriteCollection = spriteType?.GetField("collection", any);
                spriteCollectionInst = spriteType?.GetField("collectionInst", any);
                batcherCollection = batcherType?.GetField("spriteCollection", any);
                materialsField = self.GetField("materials", any);
                atlases = loader?.GetField("LoadedAtlasesTextures", any);
                atlasNames = loader?.GetField("LoadedAtlases", any);
                originals = loader?.GetField("_originalTextures", any);
                originalsByAsset = loader?.GetField("_originalTexturesByColIndex", any);
                captureIds = loader?.GetField("_vanillaCaptureSourceId", any);
                texNames = loader?.GetField("_vanillaTexNames", any);
                texNamesByAsset = loader?.GetField("_vanillaTexNamesByColIndex", any);
                bound = loader?.GetField("_boundMaterials", any);
                kept = loader?.GetField("_keptBuilds", any);
                keptRt = loader?.GetNestedType("KeptBuild", any)?.GetField("Rt", any);
                assetKey = loader?.GetMethod("AssetKey", any);
                if (spriteCollection == null || materialsField == null || atlases == null || atlasNames == null || originals == null
                    || originalsByAsset == null || bound == null || kept == null || keptRt == null || assetKey == null)
                    throw new MissingMemberException("Stitchwork's sprite loader isn't laid out as expected");
                return true;
            }
            catch (Exception e)
            {
                broken = true;
                loader = null;
                HookRegistry.Log.LogWarning("Stitchwork's skins can't be kept to the memory they need on the iPhone (" + e.Message + "); a big skin may run out of memory");
                return false;
            }
        }

        // Start of Stitchwork's SpriteLoader.LoadCollection: remember the sheet, so its copies can be freed when it's gone.
        public static void Note(object collection)
        {
            if (!(collection is Object c) || c == null || !Ready(collection))
                return;
            int id = c.GetInstanceID();
            if (seen.ContainsKey(id))
                return;
            try
            {
                var materials = (Material[])materialsField.GetValue(collection) ?? new Material[0];
                var ids = new int[materials.Length];
                for (int i = 0; i < materials.Length; i++)
                    ids[i] = materials[i] != null ? materials[i].GetInstanceID() : 0;
                seen[id] = new Seen
                {
                    Id = id,
                    Collection = c,
                    InstanceKey = c.name + "\0" + id,
                    AssetKey = (string)assetKey.Invoke(null, new[] { collection }),
                    Materials = materials,
                    MaterialIds = ids,
                };
            }
            catch (Exception e)
            {
                broken = true;
                loader = null;
                HookRegistry.Log.LogWarning("Stitchwork's skin sheets can't be tracked: " + e.Message);
            }
        }

        // End of SpriteLoader.SnapshotCollections (the sheets a full reload goes through): only the ones in use.
        public static void Filter(object list)
        {
            if (!(list is IList collections) || collections.Count == 0 || !Ready(collections[0]))
                return;
            try
            {
                var used = new HashSet<int>();
                foreach (Object sprite in Object.FindObjectsByType(spriteType, FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                {
                    Add(used, spriteCollection.GetValue(sprite));
                    if (spriteCollectionInst != null)
                        Add(used, spriteCollectionInst.GetValue(sprite));
                }
                if (batcherType != null && batcherCollection != null)
                    foreach (Object batcher in Object.FindObjectsByType(batcherType, FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                        Add(used, batcherCollection.GetValue(batcher));
                int before = collections.Count;
                for (int i = collections.Count - 1; i >= 0; i--)
                    if (!(collections[i] is Object c) || c == null || !used.Contains(c.GetInstanceID()))
                        collections.RemoveAt(i);
                if (collections.Count < before)
                    HookRegistry.Log.LogInfo($"Skins: reloading the {collections.Count} sprite sheet(s) in use; the other {before - collections.Count} loaded ones are skinned when they're first drawn");
            }
            catch (Exception e)
            {
                HookRegistry.Log.LogWarning("Skins: couldn't tell which sprite sheets are in use, reloading all of them: " + e.Message);
            }
        }

        static void Add(HashSet<int> used, object collection)
        {
            if (collection is Object c && c != null)
                used.Add(c.GetInstanceID());
        }

        // Frees the copies Stitchwork made of sheets the game has unloaded. Returns how many it freed.
        internal static int Sweep()
        {
            if (loader == null || seen.Count == 0)
                return 0;
            var dead = new List<Seen>();
            foreach (var s in seen.Values)
                if (s.Collection == null)
                    dead.Add(s);
            if (dead.Count == 0)
                return 0;
            try
            {
                return Free(dead);
            }
            catch (Exception e)
            {
                broken = true;
                loader = null;
                HookRegistry.Log.LogWarning("Skins: couldn't free the copies of unloaded sprite sheets: " + e);
                return 0;
            }
        }

        static int Free(List<Seen> dead)
        {
            var atlasMap = (IDictionary)atlases.GetValue(null);
            var nameMap = (IDictionary)atlasNames.GetValue(null);
            var originalMap = (IDictionary)originals.GetValue(null);
            var byAsset = (IDictionary)originalsByAsset.GetValue(null);
            var boundMap = (IDictionary)bound.GetValue(null);
            var keptMap = (IDictionary)kept.GetValue(null);

            // Copies something alive still shows or may go back to.
            var live = new HashSet<RenderTexture>();
            var liveAssets = new HashSet<string>();
            var liveMaterials = new HashSet<int>();
            foreach (var s in seen.Values)
            {
                if (s.Collection == null)
                    continue;
                liveAssets.Add(s.AssetKey);
                if (atlasMap[s.InstanceKey] is IDictionary rts)
                    foreach (var rt in rts.Values)
                        Keep(live, rt);
                for (int i = 0; i < s.Materials.Length; i++)
                    if (s.Materials[i] != null)
                    {
                        liveMaterials.Add(s.MaterialIds[i]);
                        Keep(live, s.Materials[i].mainTexture);
                        Keep(live, originalMap[s.MaterialIds[i]]);
                    }
            }
            foreach (DictionaryEntry e in byAsset)
                if (liveAssets.Contains(AssetOf(e.Key)))
                    Keep(live, e.Value);
            foreach (DictionaryEntry e in boundMap)
                if (Item(e.Value, "Item1") is Material m && m != null)
                    Keep(live, Item(e.Value, "Item2"));
            foreach (DictionaryEntry e in keptMap)
                if (e.Key is Material m && m != null)
                    Keep(live, keptRt.GetValue(e.Value));

            var gone = new HashSet<RenderTexture>();
            var deadAssets = new HashSet<string>();
            foreach (var s in dead)
            {
                if (atlasMap[s.InstanceKey] is IDictionary rts)
                    foreach (var rt in rts.Values)
                        Drop(gone, live, rt);
                atlasMap.Remove(s.InstanceKey);
                nameMap.Remove(s.InstanceKey);
                foreach (int id in s.MaterialIds)
                {
                    if (id == 0 || liveMaterials.Contains(id))
                        continue;
                    Drop(gone, live, originalMap[id]);
                    originalMap.Remove(id);
                    (captureIds?.GetValue(null) as IDictionary)?.Remove(id);
                    (texNames?.GetValue(null) as IDictionary)?.Remove(id);
                }
                if (!liveAssets.Contains(s.AssetKey))
                    deadAssets.Add(s.AssetKey);
                seen.Remove(s.Id);
            }
            RemoveWhere(byAsset, k => deadAssets.Contains(AssetOf(k)), v => Drop(gone, live, v));
            if (texNamesByAsset?.GetValue(null) is IDictionary names)
                RemoveWhere(names, k => deadAssets.Contains(AssetOf(k)), null);
            RemoveWhere(boundMap, null, null, v => !(Item(v, "Item1") is Material m) || m == null);
            RemoveWhere(keptMap, k => !(k is Material m) || m == null, v => Drop(gone, live, keptRt.GetValue(v)));

            long bytes = 0;
            foreach (var rt in gone)
            {
                bytes += (long)rt.width * rt.height * 4;
                rt.Release();
                Object.Destroy(rt);
            }
            if (gone.Count > 0)
                HookRegistry.Log.LogInfo($"Skins: freed {gone.Count} copies ({bytes >> 20} MB) of {dead.Count} sprite sheet(s) the game unloaded");
            return gone.Count;
        }

        // End of SpriteLoader.LoadCollection: the sprites still waiting to be let go of go at the end of the frame.
        // (Releasing Stitchwork's "_vanilla" copies of the game's sheets here, to be drawn again when read, was tried:
        // the game was closed while a save loaded, with no crash report, on the sheet skinned next. They stay.)
        public static void Done(object collection)
        {
            FreeDrawnSprites(null);
        }

        // Stitchwork's LoadCollection decodes each replacement sprite's PNG, draws it onto the sheet and calls
        // Object.Destroy on it. Destroy only takes effect at the end of the frame, and a whole sheet is drawn in one
        // frame, so every sprite of it was in memory at once (Hornet's main sheet has about 1,500).
        // ModRewrites.FixStitchwork sends those Destroy calls here instead. The sprites are let go of in batches:
        // a one-pixel read of the sheet being drawn waits for the GPU to finish the drawing queued so far, after
        // which the textures it drew from can be destroyed straight away. Anything else is destroyed as before.
        const int SpriteBatch = 32;
        const long SpriteBatchBytes = 48L << 20;
        static readonly List<Texture2D> drawnSprites = new List<Texture2D>();
        static long drawnBytes;
        static Texture2D syncPixel;

        public static void FreeSprite(Object texture)
        {
            if (!(texture is Texture2D sprite) || sprite == null)
            {
                Object.Destroy(texture);
                return;
            }
            drawnSprites.Add(sprite);
            drawnBytes += (long)sprite.width * sprite.height * 4;
            if (drawnSprites.Count >= SpriteBatch || drawnBytes >= SpriteBatchBytes)
                FreeDrawnSprites(RenderTexture.active);
        }

        static void FreeDrawnSprites(RenderTexture drawingTo)
        {
            if (drawnSprites.Count == 0)
                return;
            bool waited = false;
            if (drawingTo != null && drawingTo.IsCreated())
            {
                try
                {
                    if (syncPixel == null)
                        syncPixel = new Texture2D(1, 1, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
                    syncPixel.ReadPixels(new Rect(0, 0, 1, 1), 0, 0, false);
                    waited = true;
                }
                catch (Exception e)
                {
                    HookRegistry.Log.LogWarning("Skins: couldn't wait for the GPU while drawing a sheet: " + e.Message);
                }
            }
            foreach (var sprite in drawnSprites)
                if (sprite != null)
                {
                    if (waited)
                        Object.DestroyImmediate(sprite);
                    else
                        Object.Destroy(sprite);
                }
            drawnSprites.Clear();
            drawnBytes = 0;
        }

        // Stitchwork's own count of its sheet copies, for MemoryWatch.
        internal static long SheetBytes()
        {
            try
            {
                return loader?.GetProperty("AtlasVramBytes", BindingFlags.Static | BindingFlags.Public)?.GetValue(null) is long b ? b : 0;
            }
            catch
            {
                return 0;
            }
        }

        static void Keep(HashSet<RenderTexture> live, object texture)
        {
            if (texture is RenderTexture rt && rt != null)
                live.Add(rt);
        }

        static void Drop(HashSet<RenderTexture> gone, HashSet<RenderTexture> live, object texture)
        {
            if (texture is RenderTexture rt && rt != null && !live.Contains(rt))
                gone.Add(rt);
        }

        static string AssetOf(object key) => Item(key, "Item1") as string;

        static object Item(object tuple, string name) => tuple?.GetType().GetField(name)?.GetValue(tuple);

        static void RemoveWhere(IDictionary map, Func<object, bool> byKey, Action<object> onRemove, Func<object, bool> byValue = null)
        {
            var keys = new List<object>();
            foreach (DictionaryEntry e in map)
                if ((byKey != null && byKey(e.Key)) || (byValue != null && byValue(e.Value)))
                    keys.Add(e.Key);
            foreach (var k in keys)
            {
                onRemove?.Invoke(map[k]);
                map.Remove(k);
            }
        }
    }
}
