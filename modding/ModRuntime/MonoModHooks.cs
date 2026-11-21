using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using BepInEx.Logging;

namespace IOSPort.Mods
{
    // MonoMod.RuntimeDetour.Hook ("new Hook(method, (orig, self, ...) => ...)") detours the method with generated
    // code, which iOS doesn't allow. The build rewrites MonoMod.RuntimeDetour so that Hook's constructor,
    // Apply/Undo/Dispose and IsApplied come here (Rewrites.PatchMonoModHook). The hook then runs from the woven
    // hook point in place of the original, and its orig delegate calls the next hook or the original.
    public static class MonoModHooks
    {
        internal static readonly ManualLogSource Source = Logger.CreateLogSource("MonoMod");
        static readonly ConditionalWeakTable<object, AroundCall> applied = new ConditionalWeakTable<object, AroundCall>();

        // Replaces the body of Hook(MethodBase from, MethodInfo to, object target, ref HookConfig config).
        public static void Create(object hook, bool manualApply)
        {
            if (!manualApply)
                Apply(hook);
        }

        public static void Apply(object hook)
        {
            if (applied.TryGetValue(hook, out _))
                return;
            var type = hook.GetType();
            var from = (MethodBase)type.GetField("Method").GetValue(hook);
            var to = (MethodInfo)type.GetField("Target").GetValue(hook);
            object target = type.GetField("DelegateTarget").GetValue(hook);
            var call = AroundCall.Create(hook, from, to, target);
            if (call != null && HookRegistry.AddAround(from, call))
                applied.Add(hook, call);
        }

        public static void Undo(object hook)
        {
            if (!applied.TryGetValue(hook, out var call))
                return;
            applied.Remove(hook);
            HookRegistry.RemoveAround(call);
        }

        public static bool IsApplied(object hook) => applied.TryGetValue(hook, out _);
    }

    // One MonoMod Hook: to(orig, [self], args...) runs instead of the original method.
    sealed class AroundCall
    {
        public readonly object Hook;
        public readonly string Name;
        public int Id;
        readonly MethodInfo method;
        readonly object target;
        readonly bool hasSelf;
        readonly Type origType;

        AroundCall(object hook, MethodInfo method, object target, bool hasSelf, Type origType)
        {
            Hook = hook;
            Name = method.DeclaringType + "." + method.Name;
            this.method = method;
            this.target = target;
            this.hasSelf = hasSelf;
            this.origType = origType;
        }

        public static AroundCall Create(object hook, MethodBase original, MethodInfo method, object target)
        {
            bool hasSelf = !original.IsStatic;
            var parameters = method.GetParameters();
            int expected = 1 + (hasSelf ? 1 : 0) + original.GetParameters().Length;
            string problem =
                parameters.Length != expected ? "has " + parameters.Length + " parameters, expected " + expected :
                !typeof(Delegate).IsAssignableFrom(parameters[0].ParameterType) ? "doesn't take orig first" :
                parameters.Any(p => p.ParameterType.IsByRef) || original.GetParameters().Any(p => p.ParameterType.IsByRef) ? "has ref/out parameters, which aren't supported on iPhone" :
                null;
            if (problem != null)
            {
                MonoModHooks.Source.LogWarning("Hook " + method.DeclaringType + "." + method.Name + " on " + HookRegistry.Describe(original) + " " + problem + "; not applied.");
                return null;
            }
            return new AroundCall(hook, method, target, hasSelf, parameters[0].ParameterType);
        }

        // next runs whatever this hook wraps (inner hooks, then the original) with the given instance and arguments.
        public object Invoke(object instance, object[] args, Func<object, object[], object> next)
        {
            Func<object[], object> orig = all => hasSelf ? next(all[0], all.Skip(1).ToArray()) : next(null, all);
            var values = new object[1 + (hasSelf ? 1 : 0) + args.Length];
            values[0] = Orig.Create(origType, orig);
            if (hasSelf)
                values[1] = instance;
            Array.Copy(args, 0, values, hasSelf ? 2 : 1, args.Length);
            try
            {
                return method.Invoke(target, values);
            }
            catch (TargetInvocationException e) when (e.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(e.InnerException).Throw();
                throw;
            }
        }
    }

    // Builds a delegate of any Func/Action-shaped type that forwards to a Func<object[], object>, without generating
    // code: Delegate.CreateDelegate on a generic method instantiated for that delegate's parameter types.
    sealed class Orig
    {
        readonly Func<object[], object> next;
        Orig(Func<object[], object> next) => this.next = next;

        static readonly Dictionary<Type, MethodInfo> methods = new Dictionary<Type, MethodInfo>();

        public static Delegate Create(Type delegateType, Func<object[], object> next)
        {
            MethodInfo method;
            lock (methods)
            {
                if (!methods.TryGetValue(delegateType, out method))
                {
                    var invoke = delegateType.GetMethod("Invoke");
                    var types = invoke.GetParameters().Select(p => p.ParameterType).ToList();
                    bool isVoid = invoke.ReturnType == typeof(void);
                    if (!isVoid)
                        types.Add(invoke.ReturnType);
                    var open = typeof(Orig).GetMethods(BindingFlags.Instance | BindingFlags.Public)
                        .First(m => m.Name == (isVoid ? "A" : "F") && m.GetGenericArguments().Length == types.Count);
                    method = types.Count == 0 ? open : open.MakeGenericMethod(types.ToArray());
                    methods[delegateType] = method;
                }
            }
            return Delegate.CreateDelegate(delegateType, new Orig(next), method);
        }

        public void A() => next(new object[0]);
        public void A<T1>(T1 a1) => next(new object[] { a1 });
        public void A<T1, T2>(T1 a1, T2 a2) => next(new object[] { a1, a2 });
        public void A<T1, T2, T3>(T1 a1, T2 a2, T3 a3) => next(new object[] { a1, a2, a3 });
        public void A<T1, T2, T3, T4>(T1 a1, T2 a2, T3 a3, T4 a4) => next(new object[] { a1, a2, a3, a4 });
        public void A<T1, T2, T3, T4, T5>(T1 a1, T2 a2, T3 a3, T4 a4, T5 a5) => next(new object[] { a1, a2, a3, a4, a5 });
        public void A<T1, T2, T3, T4, T5, T6>(T1 a1, T2 a2, T3 a3, T4 a4, T5 a5, T6 a6) => next(new object[] { a1, a2, a3, a4, a5, a6 });
        public void A<T1, T2, T3, T4, T5, T6, T7>(T1 a1, T2 a2, T3 a3, T4 a4, T5 a5, T6 a6, T7 a7) => next(new object[] { a1, a2, a3, a4, a5, a6, a7 });
        public void A<T1, T2, T3, T4, T5, T6, T7, T8>(T1 a1, T2 a2, T3 a3, T4 a4, T5 a5, T6 a6, T7 a7, T8 a8) => next(new object[] { a1, a2, a3, a4, a5, a6, a7, a8 });

        public R F<R>() => (R)next(new object[0]);
        public R F<T1, R>(T1 a1) => (R)next(new object[] { a1 });
        public R F<T1, T2, R>(T1 a1, T2 a2) => (R)next(new object[] { a1, a2 });
        public R F<T1, T2, T3, R>(T1 a1, T2 a2, T3 a3) => (R)next(new object[] { a1, a2, a3 });
        public R F<T1, T2, T3, T4, R>(T1 a1, T2 a2, T3 a3, T4 a4) => (R)next(new object[] { a1, a2, a3, a4 });
        public R F<T1, T2, T3, T4, T5, R>(T1 a1, T2 a2, T3 a3, T4 a4, T5 a5) => (R)next(new object[] { a1, a2, a3, a4, a5 });
        public R F<T1, T2, T3, T4, T5, T6, R>(T1 a1, T2 a2, T3 a3, T4 a4, T5 a5, T6 a6) => (R)next(new object[] { a1, a2, a3, a4, a5, a6 });
        public R F<T1, T2, T3, T4, T5, T6, T7, R>(T1 a1, T2 a2, T3 a3, T4 a4, T5 a5, T6 a6, T7 a7) => (R)next(new object[] { a1, a2, a3, a4, a5, a6, a7 });
        public R F<T1, T2, T3, T4, T5, T6, T7, T8, R>(T1 a1, T2 a2, T3 a3, T4 a4, T5 a5, T6 a6, T7 a7, T8 a8) => (R)next(new object[] { a1, a2, a3, a4, a5, a6, a7, a8 });
    }
}
