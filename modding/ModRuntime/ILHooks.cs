using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx.Logging;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MethodAttributes = Mono.Cecil.MethodAttributes;
using ParameterAttributes = Mono.Cecil.ParameterAttributes;
using TypeAttributes = Mono.Cecil.TypeAttributes;

namespace IOSPort.Mods
{
    // MonoMod ILHooks ("new ILHook(method, il => ...)") edit a method's IL, and MonoMod then compiles the edited method
    // at runtime, which iOS doesn't allow. Here the edit runs on a Cecil copy of the original body (the game's
    // AOT DLLs in iosport/aot still have it, as Method__iosport_orig), the result is written into a small new assembly
    // as a static method, and HybridCLR loads that as interpreted code. The woven hook point then runs it in place of
    // the original, inside any Harmony patches and MonoMod Hooks. The build rewrites MonoMod.RuntimeDetour so that
    // ILHook's constructor, Apply/Undo/Dispose and IsApplied come here (Rewrites.PatchMonoModILHook).
    public static class ILHooks
    {
        internal static readonly ManualLogSource Source = Logger.CreateLogSource("ILHook");
        internal static string AotDir;

        sealed class Entry
        {
            public object Hook;
            public MethodBase Method;
            public ILContext.Manipulator Manipulator;
            public string Name;
        }

        static readonly Dictionary<object, Entry> created = new Dictionary<object, Entry>();
        static readonly List<Entry> applied = new List<Entry>();
        static readonly Dictionary<string, ModuleDefinition> modules = new Dictionary<string, ModuleDefinition>();
        static readonly object locker = new object();
        // Contexts behind each method's current build; disposing one frees the closures its EmitDelegate calls use.
        static readonly Dictionary<MethodBase, List<ILContext>> live = new Dictionary<MethodBase, List<ILContext>>();
        static DefaultAssemblyResolver resolver;
        static int generated;

        // Replaces the body of ILHook(MethodBase from, ILContext.Manipulator manipulator, ref ILHookConfig config).
        public static void Create(object hook, MethodBase from, Delegate manipulator, bool manualApply)
        {
            var entry = new Entry
            {
                Hook = hook,
                Method = from,
                Manipulator = (ILContext.Manipulator)manipulator,
                Name = manipulator == null ? "?" : manipulator.Method.DeclaringType + "." + manipulator.Method.Name,
            };
            lock (locker)
                created[hook] = entry;
            if (!manualApply)
                Apply(hook);
        }

        public static void Apply(object hook)
        {
            Entry entry;
            lock (locker)
            {
                if (!created.TryGetValue(hook, out entry) || applied.Contains(entry))
                    return;
                applied.Add(entry);
            }
            Refresh(entry.Method);
        }

        public static void Undo(object hook)
        {
            Entry entry;
            lock (locker)
            {
                if (!created.TryGetValue(hook, out entry) || !applied.Remove(entry))
                    return;
            }
            Refresh(entry.Method);
        }

        public static bool IsApplied(object hook)
        {
            lock (locker)
                return created.TryGetValue(hook, out var entry) && applied.Contains(entry);
        }

        // HookEndpointManager.Modify(method, callback): MMHOOK's IL. events.
        public static void Modify(MethodBase method, Delegate callback)
        {
            var manipulator = callback as ILContext.Manipulator
                ?? (ILContext.Manipulator)Delegate.CreateDelegate(typeof(ILContext.Manipulator), callback.Target, callback.Method);
            Create(callback, method, manipulator, false);
        }

        public static void Unmodify(MethodBase method, Delegate callback) => Undo(callback);

        // Rebuilds the method from its original body with every applied manipulator, in the order they were added.
        static void Refresh(MethodBase method)
        {
            List<Entry> hooks;
            lock (locker)
                hooks = applied.Where(e => e.Method == method).ToList();
            if (hooks.Count == 0)
            {
                HookRegistry.SetBody(method, null);
                return;
            }

            string target = HookRegistry.Describe(method);
            List<ILContext> contexts = null;
            try
            {
                // A manipulator that throws (usually: its IL pattern isn't found) is left out, as its mod would
                // only log the error on PC.
                var working = new List<Entry>();
                foreach (var hook in hooks)
                {
                    var trial = Edit(method, working.Concat(new[] { hook }).ToList(), out var trialContexts, out var failure);
                    Discard(trial, trialContexts);
                    if (failure == null)
                        working.Add(hook);
                    else
                        Source.LogError("IL hook " + hook.Name + " on " + target + " failed: " + failure);
                }

                MethodInfo body = null;
                if (working.Count > 0)
                {
                    var definition = Edit(method, working, out contexts, out _);
                    try
                    {
                        body = Compile(definition, method);
                    }
                    finally
                    {
                        definition.DeclaringType?.Methods.Remove(definition);
                    }
                }
                HookRegistry.SetBody(method, body);
                if (body != null)
                    Source.LogInfo("IL hook" + (working.Count > 1 ? "s " : " ") + string.Join(", ", working.Select(h => h.Name).ToArray()) + " applied to " + target);
            }
            catch (Exception e)
            {
                Source.LogError("IL hooks on " + target + " couldn't be applied: " + e);
                HookRegistry.SetBody(method, null);
                Discard(null, contexts);
                contexts = null;
            }
            List<ILContext> previous;
            lock (locker)
            {
                live.TryGetValue(method, out previous);
                if (contexts != null)
                    live[method] = contexts;
                else
                    live.Remove(method);
            }
            Discard(null, previous);
        }

        // A fresh copy of the original body with the manipulators run on it, added to the declaring type in the AOT
        // module (so il.Method looks like the real method).
        static MethodDefinition Edit(MethodBase method, List<Entry> hooks, out List<ILContext> contexts, out Exception failure)
        {
            failure = null;
            contexts = new List<ILContext>();
            var definition = CopyOriginal(method);
            try
            {
                foreach (var hook in hooks)
                {
                    var context = new ILContext(definition) { ReferenceBag = RuntimeILReferenceBag.Instance };
                    contexts.Add(context);
                    context.Invoke(hook.Manipulator);
                }
            }
            catch (Exception e)
            {
                failure = e;
            }
            return definition;
        }

        static void Discard(MethodDefinition definition, List<ILContext> contexts)
        {
            definition?.DeclaringType?.Methods.Remove(definition);
            if (contexts == null)
                return;
            foreach (var context in contexts)
            {
                try
                {
                    context.Dispose();
                }
                catch (Exception)
                {
                }
            }
        }

        static ModuleDefinition ModuleFor(Assembly assembly)
        {
            string name = assembly.GetName().Name;
            lock (locker)
            {
                if (modules.TryGetValue(name, out var module))
                    return module;
                string path = Path.Combine(AotDir ?? "", name + ".dll");
                if (!File.Exists(path))
                    throw new FileNotFoundException("the original code of " + name + " isn't in this build (" + path + ")");
                if (resolver == null)
                {
                    resolver = new DefaultAssemblyResolver();
                    resolver.AddSearchDirectory(AotDir);
                    resolver.AddSearchDirectory(BepInEx.Paths.PluginPath);
                }
                module = ModuleDefinition.ReadModule(path, new ReaderParameters { AssemblyResolver = resolver, ReadingMode = ReadingMode.Deferred });
                modules[name] = module;
                return module;
            }
        }

        static MethodDefinition CopyOriginal(MethodBase method)
        {
            var module = ModuleFor(method.DeclaringType.Assembly);
            var type = module.GetType(method.DeclaringType.FullName.Replace('+', '/'))
                ?? throw new MissingMemberException("type " + method.DeclaringType.FullName + " isn't in the AOT copy of " + module.Name);
            var original = OriginalDefinition(type, method)
                ?? throw new MissingMemberException(method.Name + " isn't in the AOT copy of " + type.FullName);
            var clone = type.Methods.FirstOrDefault(m => m.Name == original.Name + "__iosport_orig" && SameParameters(m, original))
                ?? throw new MissingMemberException(type.FullName + "." + original.Name + " has no hook point copy");

            var copy = new MethodDefinition(original.Name, original.Attributes & ~MethodAttributes.Abstract, original.ReturnType)
            {
                ImplAttributes = original.ImplAttributes,
            };
            foreach (var p in clone.Parameters)
                copy.Parameters.Add(new ParameterDefinition(p.Name, p.Attributes, p.ParameterType));
            type.Methods.Add(copy);

            var source = clone.Body;
            var body = copy.Body;
            body.InitLocals = source.InitLocals;
            body.MaxStackSize = source.MaxStackSize;
            var variables = new Dictionary<VariableDefinition, VariableDefinition>();
            foreach (var v in source.Variables)
            {
                var nv = new VariableDefinition(v.VariableType);
                variables[v] = nv;
                body.Variables.Add(nv);
            }
            var instructions = new Dictionary<Instruction, Instruction>();
            foreach (var i in source.Instructions)
            {
                var ni = Instruction.Create(OpCodes.Nop);
                ni.OpCode = i.OpCode;
                ni.Operand = i.Operand;
                instructions[i] = ni;
                body.Instructions.Add(ni);
            }
            Instruction Map(Instruction i) => i == null ? null : instructions[i];
            foreach (var ni in body.Instructions)
            {
                switch (ni.Operand)
                {
                    case Instruction target: ni.Operand = Map(target); break;
                    case Instruction[] targets: ni.Operand = targets.Select(Map).ToArray(); break;
                    case VariableDefinition v: ni.Operand = variables[v]; break;
                    case ParameterDefinition p:
                        ni.Operand = p == source.ThisParameter ? body.ThisParameter : copy.Parameters[p.Index];
                        break;
                }
            }
            foreach (var h in source.ExceptionHandlers)
            {
                body.ExceptionHandlers.Add(new ExceptionHandler(h.HandlerType)
                {
                    CatchType = h.CatchType,
                    TryStart = Map(h.TryStart),
                    TryEnd = Map(h.TryEnd),
                    HandlerStart = Map(h.HandlerStart),
                    HandlerEnd = Map(h.HandlerEnd),
                    FilterStart = Map(h.FilterStart),
                });
            }
            return copy;
        }

        static MethodDefinition OriginalDefinition(TypeDefinition type, MethodBase method)
        {
            try
            {
                if (type.Module.LookupToken(method.MetadataToken) is MethodDefinition byToken && byToken.Name == method.Name && byToken.DeclaringType == type)
                    return byToken;
            }
            catch (Exception)
            {
            }
            var parameters = method.GetParameters();
            var candidates = type.Methods.Where(m => m.Name == method.Name && m.Parameters.Count == parameters.Length && m.IsStatic == method.IsStatic).ToList();
            return candidates.FirstOrDefault(m => m.Parameters.Select(p => p.ParameterType.Name).SequenceEqual(parameters.Select(p => p.ParameterType.Name)))
                ?? (candidates.Count == 1 ? candidates[0] : null);
        }

        static bool SameParameters(MethodDefinition a, MethodDefinition b) =>
            a.Parameters.Count == b.Parameters.Count && a.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(b.Parameters.Select(p => p.ParameterType.FullName));

        // Moves the edited body into a new assembly as "static Run([self,] args...)" and loads it.
        static MethodInfo Compile(MethodDefinition definition, MethodBase method)
        {
            int n;
            lock (locker)
                n = ++generated;
            string name = "IOSPortILHook" + n;
            var assembly = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition(name, new Version(1, 0, 0, 0)), name,
                new ModuleParameters { Kind = ModuleKind.Dll, AssemblyResolver = resolver, Runtime = TargetRuntime.Net_4_0 });
            var module = assembly.MainModule;
            var type = new TypeDefinition("IOSPortIL", "Hook", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.Class, module.TypeSystem.Object);
            module.Types.Add(type);
            var run = new MethodDefinition("Run", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, module.ImportReference(definition.ReturnType));
            type.Methods.Add(run);

            int offset = definition.HasThis ? 1 : 0;
            if (definition.HasThis)
                run.Parameters.Add(new ParameterDefinition("self", ParameterAttributes.None, module.ImportReference(definition.DeclaringType)));
            foreach (var p in definition.Parameters)
                run.Parameters.Add(new ParameterDefinition(p.Name, p.Attributes, module.ImportReference(p.ParameterType)));

            var source = definition.Body;
            var body = run.Body;
            body.InitLocals = source.InitLocals;
            var variables = new Dictionary<VariableDefinition, VariableDefinition>();
            foreach (var v in source.Variables)
            {
                var nv = new VariableDefinition(module.ImportReference(v.VariableType));
                variables[v] = nv;
                body.Variables.Add(nv);
            }
            var instructions = new Dictionary<Instruction, Instruction>();
            var invokers = new Dictionary<Instruction, MethodDefinition>();
            Instruction previous = null;
            foreach (var i in source.Instructions)
            {
                var ni = Instruction.Create(OpCodes.Nop);
                ni.OpCode = i.OpCode;
                ni.Operand = i.Operand;
                instructions[i] = ni;
                body.Instructions.Add(ni);
                var invoker = DelegateInvoker(i, previous, type, module);
                if (invoker != null)
                    invokers[ni] = invoker;
                previous = i;
            }
            Instruction Map(Instruction i) => i == null ? null : instructions[i];
            foreach (var ni in body.Instructions)
            {
                if (invokers.TryGetValue(ni, out var invoker))
                {
                    ni.Operand = invoker;
                    continue;
                }
                switch (ni.Operand)
                {
                    case Instruction target: ni.Operand = Map(target); break;
                    case Instruction[] targets: ni.Operand = targets.Select(Map).ToArray(); break;
                    case VariableDefinition v: ni.Operand = variables[v]; break;
                    case ParameterDefinition p:
                        ni.Operand = p == source.ThisParameter ? run.Parameters[0] : run.Parameters[p.Index + offset];
                        break;
                    case TypeReference t: ni.Operand = module.ImportReference(t); break;
                    case FieldReference f: ni.Operand = module.ImportReference(f); break;
                    case MethodReference m: ni.Operand = module.ImportReference(m); break;
                    case CallSite _: throw new NotSupportedException("calli isn't supported");
                }
            }
            foreach (var h in source.ExceptionHandlers)
            {
                body.ExceptionHandlers.Add(new ExceptionHandler(h.HandlerType)
                {
                    CatchType = h.CatchType == null ? null : module.ImportReference(h.CatchType),
                    TryStart = Map(h.TryStart),
                    TryEnd = Map(h.TryEnd),
                    HandlerStart = Map(h.HandlerStart),
                    HandlerEnd = Map(h.HandlerEnd),
                    FilterStart = Map(h.FilterStart),
                });
            }

            var stream = new MemoryStream();
            assembly.Write(stream);
            var loaded = Assembly.Load(stream.ToArray());
            return loaded.GetType("IOSPortIL.Hook").GetMethod("Run", BindingFlags.Static | BindingFlags.Public);
        }

        // EmitDelegate calls a delegate that takes arguments through MonoMod's FastDelegateInvokers.Invoke<...>(args...,
        // del), which declares del as its own delegate type while the one passed is the mod's (a System.Func, say).
        // The JIT on PC doesn't mind; HybridCLR throws ExecutionEngineException. The call goes to a helper in the new
        // assembly instead that invokes the mod's delegate type, which the instruction before (InnerBag<T>.Get) names.
        static MethodDefinition DelegateInvoker(Instruction call, Instruction previous, TypeDefinition hookType, ModuleDefinition module)
        {
            if (call.OpCode != OpCodes.Call || !(call.Operand is GenericInstanceMethod invoke) || invoke.Name != "Invoke"
                || invoke.DeclaringType.FullName != "MonoMod.Cil.RuntimeILReferenceBag/FastDelegateInvokers")
                return null;
            if (previous?.Operand is not MethodReference get || get.Name != "Get" || !(get.DeclaringType is GenericInstanceType bag)
                || bag.ElementType.FullName != "MonoMod.Cil.RuntimeILReferenceBag/InnerBag`1")
                return null;

            var delegateType = module.ImportReference(bag.GenericArguments[0]);
            var invokeDef = delegateType.Resolve()?.Methods.FirstOrDefault(m => m.Name == "Invoke");
            if (invokeDef == null)
                return null;
            var instance = delegateType as GenericInstanceType;
            TypeReference Close(TypeReference t) =>
                t is GenericParameter gp && gp.Type == GenericParameterType.Type && instance != null ? instance.GenericArguments[gp.Position] : t;
            if (invokeDef.Parameters.Any(p => p.ParameterType.ContainsGenericParameter && !(p.ParameterType is GenericParameter))
                || invokeDef.ReturnType.ContainsGenericParameter && !(invokeDef.ReturnType is GenericParameter))
                return null;

            var target = new MethodReference("Invoke", invokeDef.ReturnType, delegateType) { HasThis = true };
            foreach (var p in invokeDef.Parameters)
                target.Parameters.Add(new ParameterDefinition(p.ParameterType));

            var helper = new MethodDefinition("Invoke" + hookType.Methods.Count, MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig,
                module.ImportReference(Close(invokeDef.ReturnType)));
            foreach (var p in invokeDef.Parameters)
                helper.Parameters.Add(new ParameterDefinition(module.ImportReference(Close(p.ParameterType))));
            helper.Parameters.Add(new ParameterDefinition(delegateType));
            var il = helper.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg, helper.Parameters[invokeDef.Parameters.Count]);
            for (int a = 0; a < invokeDef.Parameters.Count; a++)
                il.Emit(OpCodes.Ldarg, helper.Parameters[a]);
            il.Emit(OpCodes.Callvirt, module.ImportReference(target));
            il.Emit(OpCodes.Ret);
            hookType.Methods.Add(helper);
            return helper;
        }
    }
}
