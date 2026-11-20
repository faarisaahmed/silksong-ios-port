using System.Collections.Generic;
using System.IO;
using System.Linq;
using dnlib.DotNet;
using HybridCLR;
using HybridCLR.CodeGen.MethodBridge;
using HybridCLR.Commands;
using HybridCLR.Meta;
using HybridCLR.Mod;
using HybridCLR.Utils;
using UnityEditor;
using UnityEngine;

namespace IOSPort
{
    // HybridCLR's MethodBridgeGeneratorCommand.GenerateMethodBridgeAndReversePInvokeWrapper, plus bridges for
    // delegates and interfaces that compiled code may call into mod code with. HybridCLR only makes a bridge for each
    // call shape it finds in the game's DLLs, and a mod's lambda with a new shape (say a Select from a dictionary
    // entry to a tuple) fails with NotSupportNative2Managed when compiled code calls it. Mods aren't known at build
    // time, so this covers the common delegate and interface shapes over common argument types instead.
    // Bridges are shared by layout (all references are one shape, a 16-byte struct of two references is another).
    // Only copied into the mod loader's project, which has the HybridCLR package.
    public static class ModLoaderBridges
    {
        public static void Generate(BuildTarget target)
        {
            string aotDllDir = SettingsUtil.GetAssembliesPostIl2CppStripDir(target);
            var aotAssemblyNames = Directory.GetFiles(aotDllDir, "*.dll", SearchOption.TopDirectoryOnly).Select(Path.GetFileNameWithoutExtension).ToList();
            var collector = new AssemblyReferenceDeepCollector(MetaUtil.CreateAOTAssemblyResolver(target), aotAssemblyNames);
            var analyzer = new MethodBridgeAnalyzer(new MethodBridgeAnalyzer.Options
            {
                MaxIterationCount = System.Math.Min(20, SettingsUtil.HybridCLRSettings.maxMethodBridgeGenericIteration),
                Collector = collector,
            });
            analyzer.Run();

            var methods = new HashSet<GenericMethod>(analyzer.GenericMethods);
            int before = methods.Count;
            AddCommonShapes(collector.GetLoadedModules(), methods);

            List<string> hotUpdateDlls = SettingsUtil.HotUpdateAssemblyNamesExcludePreserved;
            var cache = new AssemblyCache(MetaUtil.CreateHotUpdateAndAOTAssemblyResolver(target, hotUpdateDlls));
            var reversePInvoke = new MonoPInvokeCallbackAnalyzer(cache, hotUpdateDlls);
            reversePInvoke.Run();
            var calli = new CalliAnalyzer(cache, hotUpdateDlls);
            calli.Run();

            MethodBridgeGeneratorCommand.GenerateMethodBridgeCppFile(methods, reversePInvoke.ReversePInvokeMethods,
                calli.CalliMethodSignatures.ToList(), $"{SettingsUtil.GeneratedCppDir}/MethodBridge.inc");
            Debug.Log($"[IOSPort] method bridges: {before} from the game, {methods.Count - before} extra for mods");
        }

        static void AddCommonShapes(List<ModuleDefMD> modules, HashSet<GenericMethod> methods)
        {
            // .NET and Unity's own copies first (0Harmony, for one, has a private System.ValueTuple).
            var ordered = modules.OrderBy(m => m.Assembly.Name == "mscorlib" ? 0 : m.Assembly.Name.StartsWith("System") ? 1 : m.Assembly.Name.StartsWith("UnityEngine") ? 2 : 3).ToList();
            TypeDef Find(string fullName) => ordered.Select(m => m.Find(fullName, false)).FirstOrDefault(t => t != null);
            var corlib = modules.First(m => m.Assembly.Name == "mscorlib").CorLibTypes;

            TypeSig Struct(string fullName, params TypeSig[] args)
            {
                var def = Find(fullName);
                if (def == null)
                    return null;
                return args.Length == 0 ? new ValueTypeSig(def) : (TypeSig)new GenericInstSig(new ValueTypeSig(def), args);
            }

            var obj = corlib.Object;
            // Argument/return types for one- and two-parameter shapes.
            var basic = new List<TypeSig> { obj, corlib.Boolean, corlib.Int32, corlib.Single };
            var wide = basic.Concat(new[]
            {
                corlib.Int64, corlib.Double,
                Struct("System.Collections.Generic.KeyValuePair`2", obj, obj),
                Struct("System.Collections.Generic.KeyValuePair`2", obj, corlib.Int32),
                Struct("System.Collections.Generic.KeyValuePair`2", corlib.Int32, obj),
                Struct("System.Collections.Generic.KeyValuePair`2", obj, corlib.Single),
                Struct("System.ValueTuple`2", obj, obj),
                Struct("System.ValueTuple`3", obj, obj, obj),
                Struct("System.ValueTuple`2", obj, corlib.Int32),
                Struct("System.ValueTuple`2", corlib.Int32, obj),
                Struct("UnityEngine.Vector2"), Struct("UnityEngine.Vector3"), Struct("UnityEngine.Vector4"),
                Struct("UnityEngine.Quaternion"), Struct("UnityEngine.Color"), Struct("UnityEngine.Color32"),
                Struct("UnityEngine.Vector2Int"), Struct("UnityEngine.Vector3Int"), Struct("UnityEngine.Rect"),
                Struct("UnityEngine.Bounds"),
            }).Where(t => t != null).ToList();
            var pair = basic.Concat(new[]
            {
                Struct("System.Collections.Generic.KeyValuePair`2", obj, obj), Struct("UnityEngine.Vector2"), Struct("UnityEngine.Vector3"),
            }).Where(t => t != null).ToList();

            void AddAll(string typeName, IEnumerable<List<TypeSig>> instantiations)
            {
                var def = Find(typeName);
                if (def == null)
                {
                    Debug.LogWarning("[IOSPort] method bridges: " + typeName + " isn't in the build");
                    return;
                }
                foreach (var inst in instantiations)
                    foreach (var method in def.Methods.Where(m => !m.HasGenericParameters))
                        methods.Add(new GenericMethod(method, inst, null).ToGenericShare());
            }
            IEnumerable<List<TypeSig>> One(List<TypeSig> set) => set.Select(a => new List<TypeSig> { a });
            IEnumerable<List<TypeSig>> Combine(int n, List<TypeSig> set) =>
                n == 0 ? new[] { new List<TypeSig>() } : Combine(n - 1, set).SelectMany(prefix => set.Select(a => prefix.Concat(new[] { a }).ToList()));

            AddAll("System.Func`1", One(wide));
            AddAll("System.Func`2", Combine(2, wide));
            AddAll("System.Func`3", Combine(3, pair));
            AddAll("System.Func`4", Combine(4, basic));
            AddAll("System.Func`5", Combine(5, basic));
            AddAll("System.Action`1", One(wide));
            AddAll("System.Action`2", Combine(2, pair));
            AddAll("System.Action`3", Combine(3, basic));
            AddAll("System.Action`4", Combine(4, basic));
            AddAll("System.Predicate`1", One(wide));
            AddAll("System.Comparison`1", One(wide));
            AddAll("System.Converter`2", Combine(2, wide));
            AddAll("UnityEngine.Events.UnityAction`1", One(wide));
            AddAll("UnityEngine.Events.UnityAction`2", Combine(2, pair));
            // Mod classes implementing these get called from compiled code (sorting, dictionaries, foreach).
            AddAll("System.Collections.Generic.IComparer`1", One(wide));
            AddAll("System.Collections.Generic.IEqualityComparer`1", One(wide));
            AddAll("System.Collections.Generic.IEnumerator`1", One(wide));
            AddAll("System.IComparable`1", One(wide));
            AddAll("System.IEquatable`1", One(wide));
        }
    }
}
