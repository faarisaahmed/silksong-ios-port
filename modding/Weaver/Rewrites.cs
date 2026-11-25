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

    // MonoDetour: hooks go to IOSPort.Mods.MonoDetours instead of MonoMod ILHooks.
    public static void PatchMonoDetour(AssemblyDefinition monoDetour, ModuleDefinition runtime)
    {
        var module = monoDetour.MainModule;
        var detours = runtime.GetType("IOSPort.Mods.MonoDetours");
        MethodReference Runtime(string name) => module.ImportReference(detours.Methods.First(m => m.Name == name));

        // Installs MonoMod fixes (more ILHooks).
        ReplaceBody(module.GetType("MonoDetour.ModuleInitialization").Methods.First(m => m.Name == "InitializeModule"), il => il.Emit(OpCodes.Ret));

        var hook = module.GetType("MonoDetour.MonoDetourHook");
        foreach (var ctor in hook.Methods.Where(m => m.IsConstructor && !m.IsStatic))
        {
            var il = ctor.Body.GetILProcessor();
            foreach (var ins in ctor.Body.Instructions.ToList())
            {
                if (ins.Operand is not MethodReference mr)
                    continue;
                if (mr.Name == "ConstructILHook")
                {
                    // Applier = null (its arguments are dropped)
                    ins.OpCode = OpCodes.Pop;
                    ins.Operand = null;
                    var last = ins;
                    for (int i = 1; i < mr.Parameters.Count; i++)
                        il.InsertAfter(last, last = il.Create(OpCodes.Pop));
                    il.InsertAfter(last, il.Create(OpCodes.Ldnull));
                }
                else if (mr.Name == "Apply" && mr.DeclaringType.Name == "ILHook")
                {
                    // Applier.Apply() -> MonoDetours.Apply(this)
                    ins.OpCode = OpCodes.Pop;
                    ins.Operand = null;
                    var self = il.Create(OpCodes.Ldarg_0);
                    il.InsertAfter(ins, self);
                    il.InsertAfter(self, il.Create(OpCodes.Call, Runtime("Apply")));
                }
            }
        }
        void Forward(string method, string to) => ReplaceBody(hook.Methods.First(m => m.Name == method), il =>
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, Runtime(to));
            il.Emit(OpCodes.Ret);
        });
        Forward("Apply", "Apply");
        Forward("Undo", "Undo");
        Forward("Dispose", "Undo");
        Forward("get_IsApplied", "IsApplied");
        ReplaceBody(hook.Methods.First(m => m.Name == "get_IsValid"), il =>
        {
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);
        });

        // Console output goes to LogOutput.log instead.
        ReplaceBody(module.GetType("MonoDetour.Logging.MonoDetourLogger").Methods.First(m => m.Name == "DefaultLog"), il =>
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, Runtime("Log"));
            il.Emit(OpCodes.Ret);
        });
    }

    // MonoMod.RuntimeDetour: Hook goes to IOSPort.Mods.MonoModHooks instead of a native detour.
    public static void PatchMonoModHook(AssemblyDefinition runtimeDetour, ModuleDefinition runtime)
    {
        var module = runtimeDetour.MainModule;
        var hooks = runtime.GetType("IOSPort.Mods.MonoModHooks");
        MethodReference Runtime(string name) => module.ImportReference(hooks.Methods.First(m => m.Name == name));
        var hook = module.GetType("MonoMod.RuntimeDetour.Hook");
        FieldReference Field(string name) => hook.Fields.First(f => f.Name == name);
        var objectCtor = module.ImportReference(new MethodReference(".ctor", module.TypeSystem.Void, module.TypeSystem.Object) { HasThis = true });
        var manualApply = module.GetType("MonoMod.RuntimeDetour.HookConfig").Fields.First(f => f.Name == "ManualApply");

        // Every other constructor ends up in Hook(MethodBase from, MethodInfo to, object target, ref HookConfig config).
        var main = hook.Methods.First(m => m.IsConstructor && !m.IsStatic && m.Parameters.Count == 4
            && m.Parameters[1].ParameterType.FullName == "System.Reflection.MethodInfo" && m.Parameters[3].ParameterType.IsByReference);
        ReplaceBody(main, il =>
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, objectCtor);
            foreach (var (field, arg) in new[] { ("Method", 1), ("Target", 2), ("DelegateTarget", 3) })
            {
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg, main.Parameters[arg - 1]);
                il.Emit(OpCodes.Stfld, Field(field));
            }
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg, main.Parameters[3]);
            il.Emit(OpCodes.Ldfld, manualApply);
            il.Emit(OpCodes.Call, Runtime("Create"));
            il.Emit(OpCodes.Ret);
        });
        void Forward(string method, string to) => ReplaceBody(hook.Methods.First(m => m.Name == method && !m.HasParameters), il =>
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, Runtime(to));
            il.Emit(OpCodes.Ret);
        });
        Forward("Apply", "Apply");
        Forward("Undo", "Undo");
        Forward("Free", "Undo");
        Forward("Dispose", "Undo");
        Forward("get_IsApplied", "IsApplied");
        ReplaceBody(hook.Methods.First(m => m.Name == "get_IsValid"), il =>
        {
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);
        });
    }

    // MonoMod.RuntimeDetour: ILHook goes to IOSPort.Mods.ILHooks, which builds the edited method as interpreted code.
    public static void PatchMonoModILHook(AssemblyDefinition runtimeDetour, ModuleDefinition runtime)
    {
        var module = runtimeDetour.MainModule;
        var hooks = runtime.GetType("IOSPort.Mods.ILHooks");
        MethodReference Runtime(string name) => module.ImportReference(hooks.Methods.First(m => m.Name == name));
        var hook = module.GetType("MonoMod.RuntimeDetour.ILHook");
        var objectCtor = module.ImportReference(new MethodReference(".ctor", module.TypeSystem.Void, module.TypeSystem.Object) { HasThis = true });
        var manualApply = module.GetType("MonoMod.RuntimeDetour.ILHookConfig").Fields.First(f => f.Name == "ManualApply");

        // ILHook(MethodBase from, ILContext.Manipulator manipulator, ref ILHookConfig config); the other constructors call it.
        var main = hook.Methods.First(m => m.IsConstructor && !m.IsStatic && m.Parameters.Count == 3 && m.Parameters[2].ParameterType.IsByReference);
        ReplaceBody(main, il =>
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, objectCtor);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stfld, hook.Fields.First(f => f.Name == "Method"));
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Stfld, hook.Fields.First(f => f.Name == "Manipulator"));
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Ldfld, manualApply);
            il.Emit(OpCodes.Call, Runtime("Create"));
            il.Emit(OpCodes.Ret);
        });
        void Forward(string method, string to) => ReplaceBody(hook.Methods.First(m => m.Name == method && !m.HasParameters), il =>
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, Runtime(to));
            il.Emit(OpCodes.Ret);
        });
        Forward("Apply", "Apply");
        Forward("Undo", "Undo");
        Forward("Free", "Undo");
        Forward("Dispose", "Undo");
        Forward("get_IsApplied", "IsApplied");
        ReplaceBody(hook.Methods.First(m => m.Name == "get_IsValid"), il =>
        {
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);
        });
        // Ordering (Priority, ID, Before, After) isn't supported: hooks apply in the order they're added.
        foreach (var setter in hook.Methods.Where(m => m.Name is "set_Priority" or "set_ID" or "set_Before" or "set_After"))
            ReplaceBody(setter, il => il.Emit(OpCodes.Ret));
    }

    // Mono.Cecil, for ILHooks on the phone: importing a member of a generic type looks up its definition with
    // Module.ResolveMethod/ResolveField(token), and new modules ask for the runtime's version; IL2CPP has neither.
    public static void PatchCecil(AssemblyDefinition cecil)
    {
        var module = cecil.MainModule;
        var importer = module.GetType("Mono.Cecil.DefaultReflectionImporter");
        var corlib = module.TypeSystem.CoreLibrary;
        TypeReference Type(string ns, string name, bool valueType = false) => new TypeReference(ns, name, module, corlib, valueType);
        var memberInfo = Type("System.Reflection", "MemberInfo");
        var methodBase = Type("System.Reflection", "MethodBase");
        var fieldInfo = Type("System.Reflection", "FieldInfo");
        var type = Type("System", "Type");
        var methodHandle = Type("System", "RuntimeMethodHandle", true);
        var fieldHandle = Type("System", "RuntimeFieldHandle", true);
        var typeHandle = Type("System", "RuntimeTypeHandle", true);
        MethodReference Method(TypeReference owner, string name, TypeReference returns, bool instance, params TypeReference[] parameters)
        {
            var m = new MethodReference(name, returns, owner) { HasThis = instance };
            foreach (var p in parameters)
                m.Parameters.Add(new ParameterDefinition(p));
            return module.ImportReference(m);
        }

        // ResolveMethodDefinition(MethodBase method) / ResolveFieldDefinition(FieldInfo field):
        //   MethodBase.GetMethodFromHandle(method.MethodHandle, method.DeclaringType.GetGenericTypeDefinition().TypeHandle)
        void Resolve(string name, TypeReference member, TypeReference handle, string getHandle, string fromHandle)
        {
            ReplaceBody(importer.Methods.First(m => m.Name == name), il =>
            {
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Callvirt, Method(member, getHandle, handle, true));
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Callvirt, Method(memberInfo, "get_DeclaringType", type, true));
                il.Emit(OpCodes.Callvirt, Method(type, "GetGenericTypeDefinition", type, true));
                il.Emit(OpCodes.Callvirt, Method(type, "get_TypeHandle", typeHandle, true));
                il.Emit(OpCodes.Call, Method(member, fromHandle, member, false, handle, typeHandle));
                il.Emit(OpCodes.Ret);
            });
        }
        Resolve("ResolveMethodDefinition", methodBase, methodHandle, "get_MethodHandle", "GetMethodFromHandle");
        Resolve("ResolveFieldDefinition", fieldInfo, fieldHandle, "get_FieldHandle", "GetFieldFromHandle");

        // ModuleParameters.GetCurrentRuntime(): TargetRuntime.Net_4_0.
        ReplaceBody(module.GetType("Mono.Cecil.ModuleParameters").Methods.First(m => m.Name == "GetCurrentRuntime"), il =>
        {
            il.Emit(OpCodes.Ldc_I4, (int)TargetRuntime.Net_4_0);
            il.Emit(OpCodes.Ret);
        });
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
                        owner.StartsWith("MonoMod.RuntimeDetour.Hook") && !owner.StartsWith("MonoMod.RuntimeDetour.HookGen") ? null : // MonoModHooks
                        owner == "MonoMod.RuntimeDetour.ILHook" ? null : // ILHooks
                        owner.StartsWith("MonoMod.RuntimeDetour.") || owner.StartsWith("On.") || owner.StartsWith("IL.") ? "uses MonoMod hooks, which need runtime code patching" :
                        owner == "MonoDetour.MonoDetourManager" && mr.Name == "ILHook" ? "uses MonoDetour ILHooks (IL rewriting), which will be skipped; its Prefix/Postfix hooks work" :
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
