using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using BepInEx.Logging;

namespace IOSPort.Mods
{
    // iOS can't rewrite code at runtime, so Harmony can't detour methods there. Instead the build
    // weaves a hook point into every game method a mod might patch:
    //
    //     if (HookRegistry.Active[id]) return HookRegistry.Invoke(id, this, args);
    //     ...original body...
    //
    // and a copy of the untouched body (Method__iosport_orig) to call as "the original".
    // 0Harmony's PatchFunctions.UpdateWrapper is rewritten to call Update() below, so mods keep using
    // the normal Harmony API (PatchAll, Patch, Unpatch) and their prefixes/postfixes run from here.
    // MonoDetour hooks are added through AddDetour (see MonoDetours), MonoMod Hooks through AddAround (MonoModHooks).
    public static class HookRegistry
    {
        // Mod loader builds hook every game method.
        const int MaxHooks = 1 << 18;

        // Read by the woven stubs; Active[id] is true while the method has patches.
        public static readonly bool[] Active = new bool[MaxHooks];

        // Clones are looked up when a method is first patched (there can be a lot of hook points).
        static readonly RuntimeMethodHandle[] cloneHandles = new RuntimeMethodHandle[MaxHooks];
        static readonly RuntimeTypeHandle[] cloneTypes = new RuntimeTypeHandle[MaxHooks];
        static readonly MethodInfo[] clones = new MethodInfo[MaxHooks];
        static readonly HookEntry[] entries = new HookEntry[MaxHooks];
        static readonly object[] patchInfos = new object[MaxHooks];
        static readonly MethodInfo[] bodies = new MethodInfo[MaxHooks]; // ILHooks' edited copies of the original
        static readonly Dictionary<int, List<DetourCall>> detours = new Dictionary<int, List<DetourCall>>();
        static readonly Dictionary<int, List<AroundCall>> arounds = new Dictionary<int, List<AroundCall>>();
        static readonly Dictionary<IntPtr, int> idsByHandle = new Dictionary<IntPtr, int>();
        static readonly HashSet<IntPtr> reportedMissing = new HashSet<IntPtr>();
        static readonly object locker = new object();

        internal static readonly ManualLogSource Log = Logger.CreateLogSource("iOS Mods");
        internal static readonly List<string> MissingHooks = new List<string>();
        internal static int RegisteredCount;

        // Called from the generated IOSPortGenerated.HookIds.Register() in each woven assembly.
        public static void Map(int id, RuntimeMethodHandle original, RuntimeTypeHandle originalType, RuntimeMethodHandle clone, RuntimeTypeHandle cloneType)
        {
            lock (locker)
            {
                cloneHandles[id] = clone;
                cloneTypes[id] = cloneType;
                idsByHandle[original.Value] = id;
                RegisteredCount++;
            }
        }

        // Replacement for HarmonyLib.PatchFunctions.UpdateWrapper(original, patchInfo).
        public static MethodInfo Update(MethodBase original, object patchInfo)
        {
            if (original == null || !TryGetId(original, out int id))
                return null;
            patchInfos[id] = patchInfo;
            Rebuild(id, original);
            return null;
        }

        internal static bool AddDetour(MethodBase original, DetourCall call)
        {
            if (!TryGetId(original, out int id))
                return false;
            lock (locker)
            {
                if (!detours.TryGetValue(id, out var list))
                    detours[id] = list = new List<DetourCall>();
                list.Add(call);
                call.Id = id;
            }
            Rebuild(id, original);
            return true;
        }

        internal static void RemoveDetour(DetourCall call)
        {
            lock (locker)
            {
                if (!detours.TryGetValue(call.Id, out var list) || !list.Remove(call))
                    return;
            }
            var original = entries[call.Id]?.Original;
            if (original != null)
                Rebuild(call.Id, original);
        }

        internal static bool AddAround(MethodBase original, AroundCall call)
        {
            if (!TryGetId(original, out int id))
                return false;
            lock (locker)
            {
                if (!arounds.TryGetValue(id, out var list))
                    arounds[id] = list = new List<AroundCall>();
                list.Add(call);
                call.Id = id;
            }
            Rebuild(id, original);
            return true;
        }

        internal static void RemoveAround(AroundCall call)
        {
            lock (locker)
            {
                if (!arounds.TryGetValue(call.Id, out var list) || !list.Remove(call))
                    return;
            }
            var original = entries[call.Id]?.Original;
            if (original != null)
                Rebuild(call.Id, original);
        }

        // body (static, taking the instance first) runs in place of the original; null goes back to the original.
        internal static bool SetBody(MethodBase original, MethodInfo body)
        {
            if (!TryGetId(original, out int id))
                return false;
            lock (locker)
                bodies[id] = body;
            Rebuild(id, original);
            return true;
        }

        static bool TryGetId(MethodBase original, out int id)
        {
            lock (locker)
            {
                if (idsByHandle.TryGetValue(original.MethodHandle.Value, out id))
                    return true;
                if (reportedMissing.Add(original.MethodHandle.Value))
                {
                    string name = Describe(original);
                    MissingHooks.Add(name);
                    Log.LogWarning("A mod patched " + name + ", which has no hook point in this build. That patch won't run. " + (UserMods.Enabled
                        ? "(Constructors, generic methods and Unity engine functions can't be patched on iPhone.)"
                        : "Run ./build again after copying BepInEx/iosport/missing-hooks.txt from the phone into the BepInEx folder."));
                    ModLoader.WriteMissingHooks();
                }
                return false;
            }
        }

        static void Rebuild(int id, MethodBase original)
        {
            if (clones[id] == null)
                clones[id] = (MethodInfo)MethodBase.GetMethodFromHandle(cloneHandles[id], cloneTypes[id]);
            DetourCall[] hooks;
            AroundCall[] around;
            lock (locker)
            {
                hooks = detours.TryGetValue(id, out var list) ? list.ToArray() : new DetourCall[0];
                around = arounds.TryGetValue(id, out var aroundList) ? aroundList.ToArray() : new AroundCall[0];
            }
            var entry = HookEntry.Create(id, original, clones[id], bodies[id], patchInfos[id], hooks, around);
            lock (locker)
            {
                entries[id] = entry;
                Active[id] = entry != null;
            }
        }

        // Replacement for HarmonyLib.MethodInvoker.GetHandler, which generates IL. delegateType is FastInvokeHandler.
        public static Delegate FastInvoker(MethodInfo method, Type delegateType)
        {
            if (method == null)
                return null;
            var invoker = new ReflectionInvoker(method);
            return Delegate.CreateDelegate(delegateType, invoker, typeof(ReflectionInvoker).GetMethod(nameof(ReflectionInvoker.Invoke)));
        }

        sealed class ReflectionInvoker
        {
            readonly MethodInfo method;
            public ReflectionInvoker(MethodInfo method) => this.method = method;
            public object Invoke(object target, object[] parameters) => method.Invoke(target, parameters);
        }

        // Called from a woven stub when Active[id] is set.
        public static object Invoke(int id, object instance, object[] args)
        {
            var entry = entries[id];
            if (entry == null)
                return clones[id].Invoke(instance, args);
            return entry.Run(instance, args);
        }

        internal static string Describe(MethodBase method)
        {
            var type = method.DeclaringType;
            string parameters = string.Join(",", method.GetParameters().Select(p => p.ParameterType.FullName ?? p.ParameterType.Name).ToArray());
            return (type == null ? "" : type.Assembly.GetName().Name + "|" + type.FullName + "|") + method.Name + "(" + parameters + ")";
        }
    }

    sealed class HookEntry
    {
        public MethodBase Original;
        MethodInfo clone;
        MethodInfo body;
        Type returnType;
        PatchCall[] prefixes, postfixes, finalizers;
        DetourCall[] detourPrefixes, detourPostfixes;
        AroundCall[] arounds; // the last one added runs outermost, as with MonoMod
        bool usesState;

        static readonly Type[] noTypes = new Type[0];

        public static HookEntry Create(int id, MethodBase original, MethodInfo clone, MethodInfo body, object patchInfo, DetourCall[] detours, AroundCall[] arounds)
        {
            var prefixes = Sorted(original, patchInfo, "prefixes");
            var postfixes = Sorted(original, patchInfo, "postfixes");
            var finalizers = Sorted(original, patchInfo, "finalizers");
            foreach (var kind in new[] { "transpilers", "ilmanipulators" })
            {
                foreach (var method in Sorted(original, patchInfo, kind))
                    HookRegistry.Log.LogWarning("Skipping " + kind.TrimEnd('s') + " " + method.DeclaringType + "." + method.Name + " on " + HookRegistry.Describe(original) + ": IL rewriting isn't possible on iOS.");
            }
            if (prefixes.Count + postfixes.Count + finalizers.Count + detours.Length + arounds.Length == 0 && body == null)
                return null;

            var returnType = original is MethodInfo mi ? mi.ReturnType : typeof(void);
            var entry = new HookEntry
            {
                Original = original,
                clone = clone,
                body = body,
                detourPrefixes = detours.Where(d => d.IsPrefix).ToArray(),
                detourPostfixes = detours.Where(d => !d.IsPrefix).ToArray(),
                arounds = arounds,
                returnType = returnType,
                prefixes = prefixes.Select(m => new PatchCall(m, original, returnType)).ToArray(),
                postfixes = postfixes.Select(m => new PatchCall(m, original, returnType)).ToArray(),
                finalizers = finalizers.Select(m => new PatchCall(m, original, returnType)).ToArray(),
            };
            entry.usesState = entry.prefixes.Concat(entry.postfixes).Concat(entry.finalizers).Any(p => p.UsesState);
            return entry;
        }

        // Harmony sorts patches by priority/before/after; reuse its sorter when available.
        static List<MethodInfo> Sorted(MethodBase original, object patchInfo, string field)
        {
            var patches = patchInfo?.GetType().GetField(field)?.GetValue(patchInfo) as Array;
            if (patches == null || patches.Length == 0)
                return new List<MethodInfo>();
            try
            {
                var functions = patchInfo.GetType().Assembly.GetType("HarmonyLib.PatchFunctions");
                var sort = functions.GetMethod("GetSortedPatchMethods", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                return (List<MethodInfo>)sort.Invoke(null, new object[] { original, patches, false });
            }
            catch (Exception e)
            {
                HookRegistry.Log.LogDebug("Harmony patch sorter unavailable, sorting by priority: " + e.Message);
                return patches.Cast<object>()
                    .Select((p, index) => new { p, index })
                    .OrderByDescending(x => (int)x.p.GetType().GetField("priority").GetValue(x.p))
                    .ThenBy(x => x.index)
                    .Select(x => (MethodInfo)x.p.GetType().GetProperty("PatchMethod").GetValue(x.p, null))
                    .ToList();
            }
        }

        // MonoMod Hooks, each one's orig running the next one in, then the original.
        object RunAround(int index, object instance, object[] args)
        {
            if (index < 0)
            {
                try
                {
                    return CallOriginal(instance, args);
                }
                catch (TargetInvocationException e) when (e.InnerException != null)
                {
                    ExceptionDispatchInfo.Capture(e.InnerException).Throw();
                    throw;
                }
            }
            return arounds[index].Invoke(instance, args, (self, inner) => RunAround(index - 1, self, inner));
        }

        object CallOriginal(object instance, object[] args)
        {
            if (body == null)
                return clone.Invoke(instance, args);
            if (Original.IsStatic)
                return body.Invoke(null, args);
            var all = new object[args.Length + 1];
            all[0] = instance;
            Array.Copy(args, 0, all, 1, args.Length);
            object result = body.Invoke(null, all);
            Array.Copy(all, 1, args, 0, args.Length); // ref/out arguments
            return result;
        }

        public object Run(object instance, object[] args)
        {
            var call = new CallState
            {
                Instance = instance,
                Args = args,
                Original = Original,
                Result = returnType == typeof(void) || !returnType.IsValueType ? null : Activator.CreateInstance(returnType),
                RunOriginal = true,
                State = usesState ? new Dictionary<Type, object>() : null,
            };

            foreach (var detour in detourPrefixes)
            {
                int flow = detour.Invoke(call);
                if (flow == 2)
                    return call.Result;
                if (flow == 1)
                    call.RunOriginal = false;
            }

            foreach (var prefix in prefixes)
            {
                object ret = prefix.Invoke(call);
                if (ret is bool keepGoing && !keepGoing)
                    call.RunOriginal = false;
            }

            Exception exception = null;
            if (call.RunOriginal)
            {
                try
                {
                    call.Result = arounds.Length > 0 ? RunAround(arounds.Length - 1, instance, args) : CallOriginal(instance, args);
                }
                catch (TargetInvocationException e) when (e.InnerException != null)
                {
                    exception = e.InnerException;
                }
                catch (Exception e) when (arounds.Length > 0)
                {
                    exception = e;
                }
            }

            if (exception == null)
            {
                foreach (var postfix in postfixes)
                {
                    object ret = postfix.Invoke(call);
                    if (postfix.PassesThroughResult)
                        call.Result = ret;
                }
                foreach (var detour in detourPostfixes)
                    detour.Invoke(call);
            }

            if (finalizers.Length > 0)
            {
                call.Exception = exception;
                foreach (var finalizer in finalizers)
                {
                    object ret = finalizer.Invoke(call);
                    if (finalizer.ReturnsException)
                        call.Exception = (Exception)ret;
                }
                exception = call.Exception;
            }

            if (exception != null)
                ExceptionDispatchInfo.Capture(exception).Throw();
            return call.Result;
        }
    }

    sealed class CallState
    {
        public object Instance;
        public object[] Args;
        public MethodBase Original;
        public object Result;
        public bool RunOriginal;
        public Exception Exception;
        public Dictionary<Type, object> State;
    }

    // One prefix/postfix/finalizer, with its parameters resolved once using Harmony's injection names.
    sealed class PatchCall
    {
        enum Kind { Instance, Result, State, Args, OriginalMethod, RunOriginal, Exception, Field, Argument, Unknown }

        struct Binding
        {
            public Kind Kind;
            public int Index;
            public FieldInfo Field;
            public bool ByRef;
        }

        readonly MethodInfo method;
        readonly Binding[] bindings;
        public readonly bool UsesState;
        public readonly bool PassesThroughResult;
        public readonly bool ReturnsException;

        public PatchCall(MethodInfo method, MethodBase original, Type returnType)
        {
            this.method = method;
            var originalParams = original.GetParameters();
            var parameters = method.GetParameters();
            bindings = new Binding[parameters.Length];
            for (int i = 0; i < parameters.Length; i++)
            {
                var p = parameters[i];
                var b = new Binding { ByRef = p.ParameterType.IsByRef, Index = -1 };
                string name = p.Name;
                int? argIndex = HarmonyArgumentIndex(p, originalParams);
                if (argIndex.HasValue) { b.Kind = Kind.Argument; b.Index = argIndex.Value; }
                else if (name == "__instance") b.Kind = Kind.Instance;
                else if (name == "__result") b.Kind = Kind.Result;
                else if (name == "__state") { b.Kind = Kind.State; UsesState = true; }
                else if (name == "__args") b.Kind = Kind.Args;
                else if (name == "__originalMethod") b.Kind = Kind.OriginalMethod;
                else if (name == "__runOriginal") b.Kind = Kind.RunOriginal;
                else if (name == "__exception") b.Kind = Kind.Exception;
                else if (name.StartsWith("___"))
                {
                    b.Kind = Kind.Field;
                    b.Field = FindField(original.DeclaringType, name.Substring(3));
                    if (b.Field == null)
                        HookRegistry.Log.LogWarning(method.DeclaringType + "." + method.Name + ": no field '" + name.Substring(3) + "' on " + original.DeclaringType);
                }
                else if (name.StartsWith("__") && int.TryParse(name.Substring(2), out int n)) { b.Kind = Kind.Argument; b.Index = n; }
                else
                {
                    b.Index = Array.FindIndex(originalParams, op => op.Name == name);
                    b.Kind = b.Index >= 0 ? Kind.Argument : Kind.Unknown;
                    if (b.Index < 0)
                        HookRegistry.Log.LogWarning(method.DeclaringType + "." + method.Name + ": can't bind parameter '" + name + "'");
                }
                bindings[i] = b;
            }

            PassesThroughResult = returnType != typeof(void) && method.ReturnType == returnType
                && parameters.Length > 0 && parameters[0].ParameterType == returnType;
            ReturnsException = method.ReturnType == typeof(Exception);
        }

        public object Invoke(CallState call)
        {
            var values = new object[bindings.Length];
            for (int i = 0; i < bindings.Length; i++)
            {
                var b = bindings[i];
                switch (b.Kind)
                {
                    case Kind.Instance: values[i] = call.Instance; break;
                    case Kind.Result: values[i] = call.Result; break;
                    case Kind.State:
                        call.State.TryGetValue(method.DeclaringType, out values[i]);
                        break;
                    case Kind.Args: values[i] = call.Args; break;
                    case Kind.OriginalMethod: values[i] = call.Original; break;
                    case Kind.RunOriginal: values[i] = call.RunOriginal; break;
                    case Kind.Exception: values[i] = call.Exception; break;
                    case Kind.Field: values[i] = b.Field?.GetValue(b.Field.IsStatic ? null : call.Instance); break;
                    case Kind.Argument: values[i] = b.Index < call.Args.Length ? call.Args[b.Index] : null; break;
                }
                if (values[i] == null && b.Kind != Kind.Unknown)
                {
                    var type = method.GetParameters()[i].ParameterType;
                    if (type.IsByRef) type = type.GetElementType();
                    if (type.IsValueType && b.Kind != Kind.State) values[i] = Activator.CreateInstance(type);
                }
            }

            object ret;
            try
            {
                ret = method.Invoke(null, values);
            }
            catch (TargetInvocationException e) when (e.InnerException != null)
            {
                HookRegistry.Log.LogError("Patch " + method.DeclaringType + "." + method.Name + " threw: " + e.InnerException);
                return null;
            }

            for (int i = 0; i < bindings.Length; i++)
            {
                var b = bindings[i];
                if (b.Kind == Kind.State)
                {
                    // __state is shared between the prefix and postfix of the same patch class.
                    call.State[method.DeclaringType] = values[i];
                    continue;
                }
                if (!b.ByRef)
                    continue;
                switch (b.Kind)
                {
                    case Kind.Result: call.Result = values[i]; break;
                    case Kind.RunOriginal: call.RunOriginal = (bool)values[i]; break;
                    case Kind.Exception: call.Exception = (Exception)values[i]; break;
                    case Kind.Field:
                        if (b.Field != null && !b.Field.IsInitOnly) b.Field.SetValue(b.Field.IsStatic ? null : call.Instance, values[i]);
                        break;
                    case Kind.Argument:
                        if (b.Index < call.Args.Length) call.Args[b.Index] = values[i];
                        break;
                }
            }
            return ret;
        }

        static int? HarmonyArgumentIndex(ParameterInfo p, ParameterInfo[] originalParams)
        {
            foreach (var attr in p.GetCustomAttributes(false))
            {
                var type = attr.GetType();
                if (type.FullName != "HarmonyLib.HarmonyArgument")
                    continue;
                var originalName = type.GetProperty("OriginalName")?.GetValue(attr, null) as string;
                var index = type.GetProperty("Index")?.GetValue(attr, null) as int?;
                if (!string.IsNullOrEmpty(originalName))
                {
                    int found = Array.FindIndex(originalParams, op => op.Name == originalName);
                    if (found >= 0) return found;
                }
                if (index.HasValue && index.Value >= 0)
                    return index.Value;
            }
            return null;
        }

        static FieldInfo FindField(Type type, string name)
        {
            for (var t = type; t != null; t = t.BaseType)
            {
                var f = t.GetField(name, BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (f != null)
                    return f;
            }
            return null;
        }
    }
}
