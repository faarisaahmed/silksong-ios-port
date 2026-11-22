using Newtonsoft.Json.Linq;

namespace IOSPort
{
    // Saves made by mod loader builds before the AssemblyLocation fix (2026-11-21) were written without the game's
    // Unity JSON converters, so vectors went in with every property: {x, y, normalized: {...}, magnitude, ...}. The
    // converter reading them back stops at the extra properties and the rest of the save loads empty (quests, tools,
    // scenes), so loading the save fails. This puts those vectors back to {x, y}.
    public static class SaveVectorFix
    {
        public static string Apply(string json)
        {
            if (json == null || !json.Contains("\"normalized\":{"))
            {
                return json;
            }
            JToken root = JToken.Parse(json);
            int fixedCount = Clean(root);
            if (fixedCount == 0)
            {
                return json;
            }
            UnityEngine.Debug.Log("[IOSPort] save: repaired " + fixedCount + " vectors saved by an older mods build");
            return root.ToString(Newtonsoft.Json.Formatting.None);
        }

        static int Clean(JToken token)
        {
            int count = 0;
            if (token is JObject obj)
            {
                if (obj["x"] != null && obj["y"] != null && (obj["normalized"] != null || obj["magnitude"] != null))
                {
                    obj.Remove("normalized");
                    obj.Remove("magnitude");
                    obj.Remove("sqrMagnitude");
                    return 1;
                }
                foreach (JProperty p in obj.Properties())
                {
                    count += Clean(p.Value);
                }
            }
            else if (token is JArray arr)
            {
                foreach (JToken t in arr)
                {
                    count += Clean(t);
                }
            }
            return count;
        }
    }
}
