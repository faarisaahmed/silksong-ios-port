using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Weaver;

static class Rewrites
{
    // Harmony: route patching to HookRegistry instead of MonoMod detours (impossible on iOS).
    public static void PatchHarmony(AssemblyDefinition harmony, ModuleDefinition runtime)
    {
        var module = harmony.MainModule;
        var update = module.ImportReference(runtime.GetType("IOSPort.Mods.HookRegistry").Methods.First(m => m.Name == "Update"));

        var wrapper = module.GetType("HarmonyLib.PatchFunctions").Methods.First(m => m.Name == "UpdateWrapper");
        ReplaceBody(wrapper, il =>
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, update);
            il.Emit(OpCodes.Ret);
        });

        // MethodInvoker.GetHandler builds a DynamicMethod (used by AccessTools' static constructor, among others).
        var fastInvoker = module.ImportReference(runtime.GetType("IOSPort.Mods.HookRegistry").Methods.First(m => m.Name == "FastInvoker"));
        var handlerType = module.GetType("HarmonyLib.FastInvokeHandler");
        var corlib = module.TypeSystem.CoreLibrary;
        var typeType = new TypeReference("System", "Type", module, corlib);
        var getTypeFromHandle = new MethodReference("GetTypeFromHandle", typeType, typeType);
        getTypeFromHandle.Parameters.Add(new ParameterDefinition(new TypeReference("System", "RuntimeTypeHandle", module, corlib, true)));
        foreach (var getHandler in module.GetType("HarmonyLib.MethodInvoker").Methods.Where(m => m.Name == "GetHandler").ToList())
        {
            ReplaceBody(getHandler, il =>
            {
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldtoken, handlerType);
                il.Emit(OpCodes.Call, getTypeFromHandle);
                il.Emit(OpCodes.Call, fastInvoker);
                il.Emit(OpCodes.Castclass, handlerType);
                il.Emit(OpCodes.Ret);
            });
        }

        // GeneralExtensions.FullDescription (used to build log messages) hits reflection IL2CPP doesn't support
        // for some generic types; fall back to a plain name instead of failing the patch.
        foreach (var describe in module.GetType("HarmonyLib.GeneralExtensions").Methods.Where(m => m.Name == "FullDescription"
            && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "System.Reflection.MethodBase").ToList())
            WrapWithFallback(describe, module);

        // Harmony's static constructor installs stack-trace detours.
        var stackTraceFixes = module.GetType("HarmonyLib.Internal.RuntimeFixes.StackTraceFixes")
            ?? module.GetTypes().First(t => t.Name == "StackTraceFixes");
        ReplaceBody(stackTraceFixes.Methods.First(m => m.Name == "Install"), il => il.Emit(OpCodes.Ret));
    }

    // Things that can't work on iOS, for the report.
    public static IEnumerable<string> Problems(ModuleDefinition mod)
    {
        var seen = new HashSet<string>();
        foreach (var type in mod.GetTypes())
        {
            foreach (var method in type.Methods.Where(m => m.HasBody))
            {
                foreach (var ins in method.Body.Instructions)
                {
                    if (ins.Operand is not MethodReference mr)
                        continue;
                    string owner = mr.DeclaringType.FullName;
                    string? problem =
                        owner.StartsWith("System.Reflection.Emit.") ? "generates code at runtime (Reflection.Emit), which iOS blocks" :
                        owner.StartsWith("MonoMod.RuntimeDetour.") || owner.StartsWith("On.") || owner.StartsWith("IL.") ? "uses MonoMod hooks, which need runtime code patching" :
                        owner == "System.Reflection.Assembly" && mr.Name is "LoadFile" or "LoadFrom" ? "loads DLLs from disk at runtime" :
                        mr.Name == "ReversePatch" || owner == "HarmonyLib.ReversePatcher" ? "uses Harmony reverse patches" :
                        owner == "HarmonyLib.AccessTools" && mr.Name.Contains("FieldRefAccess") && ins.Previous?.OpCode != OpCodes.Ldstr ? "uses AccessTools.*FieldRefAccess with a computed field name, which generates code at runtime and won't work on iOS" :
                        owner == "HarmonyLib.AccessTools" && mr.Name == "MethodDelegate" ? "uses AccessTools.MethodDelegate (works for most methods, but not with virtualCall: false)" :
                        null;
                    if (problem != null && seen.Add(problem))
                        yield return $"{type.FullName}.{method.Name} {problem}";
                }
            }
            foreach (var method in type.Methods)
            {
                if (method.CustomAttributes.Any(a => a.AttributeType.FullName == "HarmonyLib.HarmonyTranspiler") || method.Name == "Transpiler" && type.CustomAttributes.Any(a => a.AttributeType.FullName == "HarmonyLib.HarmonyPatch"))
                {
                    string problem = "has a Harmony transpiler (IL rewrite), which will be skipped";
                    if (seen.Add(problem + type.FullName))
                        yield return $"{type.FullName}.{method.Name} {problem}";
                }
            }
        }
    }

    // Patchers run here under .NET 8, so references they import through reflection (typeof(...), MethodInfo)
    // point at .NET 8's System.Private.CoreLib/System.Runtime. Unity's runtime has those types in mscorlib.
    public static int RetargetCoreLib(ModuleDefinition module)
    {
        var modern = module.AssemblyReferences.Where(r => r.Name is "System.Private.CoreLib" or "System.Runtime" or "netstandard" && r.Version.Major >= 5).ToList();
        if (modern.Count == 0)
            return 0;
        var mscorlib = module.AssemblyReferences.FirstOrDefault(r => r.Name == "mscorlib");
        if (mscorlib == null)
        {
            mscorlib = new AssemblyNameReference("mscorlib", new Version(4, 0, 0, 0))
            {
                PublicKeyToken = new byte[] { 0xb7, 0x7a, 0x5c, 0x56, 0x19, 0x34, 0xe0, 0x89 },
            };
            module.AssemblyReferences.Add(mscorlib);
        }
        int count = 0;
        foreach (var type in module.GetTypeReferences())
        {
            if (type.Scope is AssemblyNameReference scope && modern.Contains(scope))
            {
                type.Scope = mscorlib;
                count++;
            }
        }
        foreach (var r in modern)
            module.AssemblyReferences.Remove(r);
        return count;
    }

    // string M(MethodBase m) => try { M__iosport_orig(m) } catch { m.Name }
    static void WrapWithFallback(MethodDefinition method, ModuleDefinition module)
    {
        var original = HookWeaver.Clone(method);
        method.DeclaringType.Methods.Add(original);
        var corlib = module.TypeSystem.CoreLibrary;
        var memberInfo = new TypeReference("System.Reflection", "MemberInfo", module, corlib);
        var getName = new MethodReference("get_Name", module.TypeSystem.String, memberInfo) { HasThis = true };
        var exception = new TypeReference("System", "Exception", module, corlib);

        var body = method.Body;
        body.Instructions.Clear();
        body.ExceptionHandlers.Clear();
        body.Variables.Clear();
        var result = new VariableDefinition(module.TypeSystem.String);
        body.Variables.Add(result);
        body.InitLocals = true;
        var il = body.GetILProcessor();
        var ret = il.Create(OpCodes.Ldloc, result);

        var tryStart = il.Create(OpCodes.Ldarg_0);
        il.Append(tryStart);
        il.Emit(OpCodes.Call, original);
        il.Emit(OpCodes.Stloc, result);
        il.Emit(OpCodes.Leave, ret);
        var handlerStart = il.Create(OpCodes.Pop);
        il.Append(handlerStart);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, getName);
        il.Emit(OpCodes.Stloc, result);
        il.Emit(OpCodes.Leave, ret);
        il.Append(ret);
        il.Emit(OpCodes.Ret);
        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
        {
            CatchType = exception,
            TryStart = tryStart, TryEnd = handlerStart,
            HandlerStart = handlerStart, HandlerEnd = ret,
        });
    }

    static void ReplaceBody(MethodDefinition method, Action<ILProcessor> emit)
    {
        var body = method.Body;
        body.Instructions.Clear();
        body.ExceptionHandlers.Clear();
        body.Variables.Clear();
        emit(body.GetILProcessor());
    }
}
