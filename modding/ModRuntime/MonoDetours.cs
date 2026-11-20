using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx.Logging;

namespace IOSPort.Mods
{
    // MonoDetour (the hooking library ModMenu and other Silksong mods use instead of Harmony) applies its hooks
    // as MonoMod ILHooks, which need runtime code generation. The build rewrites com.github.MonoDetour so that
    // MonoDetourHook.Apply/Undo/IsApplied come here (Rewrites.PatchMonoDetour). Prefix and Postfix hooks then run
    // from the woven hook points, next to Harmony patches. ILHooks edit a method's IL and are skipped.
    public static class MonoDetours
    {
        internal static readonly ManualLogSource Source = Logger.CreateLogSource("MonoDetour");
        static readonly ConditionalWeakTable<object, DetourCall> applied = new ConditionalWeakTable<object, DetourCall>();
        static readonly HashSet<string> skippedReported = new HashSet<string>();

        public static void Apply(object hook)
        {
            if (applied.TryGetValue(hook, out _))
                return;
            var type = hook.GetType();
            var target = (MethodBase)type.GetProperty("Target").GetValue(hook, null);
            var manipulator = (MethodBase)type.GetProperty("Manipulator").GetValue(hook, null);
            var manipulatorDelegate = (Delegate)type.GetProperty("ManipulatorDelegate").GetValue(hook, null);
            string kind = ((Type)type.GetProperty("ApplierType").GetValue(hook, null)).Name;
            string name = manipulator.DeclaringType + "." + manipulator.Name;

            if (kind != "PrefixDetour" && kind != "PostfixDetour")
            {
                if (skippedReported.Add(name + target))
                    Source.LogWarning("Skipping " + kind.Replace("Detour", "") + " " + name + " on " + HookRegistry.Describe(target) + ": IL rewriting isn't possible on iOS.");
                return;
            }
            var call = DetourCall.Create(hook, target, manipulator as MethodInfo, manipulatorDelegate, kind == "PrefixDetour");
            if (call != null && HookRegistry.AddDetour(target, call))
                applied.Add(hook, call);
        }

        public static void Undo(object hook)
        {
            if (!applied.TryGetValue(hook, out var call))
                return;
            applied.Remove(hook);
            HookRegistry.RemoveDetour(call);
        }

        public static bool IsApplied(object hook) => applied.TryGetValue(hook, out _);

        // Replacement for MonoDetourLogger.DefaultLog (which writes to the console, invisible on a phone).
        public static void Log(int channel, string message)
        {
            // MonoDetourLogger.LogChannel: Info 2, IL 4, Warning 8, Error 16
            Source.Log(channel >= 16 ? LogLevel.Error : channel >= 8 ? LogLevel.Warning : channel >= 4 ? LogLevel.Debug : LogLevel.Info, message);
        }

        internal static void Report(DetourCall call, Exception e)
        {
            Source.LogError("Hook " + call.Name + " threw (it's been turned off): " + e);
            Undo(call.Hook);
        }
    }

    // One MonoDetour Prefix/Postfix. Its signature is (self, ref arg1, ..., ref returnValue): self only for instance
    // methods; returnValue for postfixes, and for control-flow prefixes (which return ReturnFlow), on non-void methods.
    sealed class DetourCall
    {
        public readonly object Hook;
        public readonly string Name;
        public readonly bool IsPrefix;
        public int Id;
        readonly MethodInfo method;
        readonly object target;
        readonly bool hasSelf, passesResult, controlFlow;
        readonly MethodInfo wrapSelf;

        DetourCall(object hook, MethodInfo method, object target, bool isPrefix, bool hasSelf, bool controlFlow, bool passesResult, MethodInfo wrapSelf)
        {
            Hook = hook;
            Name = method.DeclaringType + "." + method.Name;
            IsPrefix = isPrefix;
            this.method = method;
            this.target = target;
            this.hasSelf = hasSelf;
            this.controlFlow = controlFlow;
            this.passesResult = passesResult;
            this.wrapSelf = wrapSelf;
        }

        public static DetourCall Create(object hook, MethodBase original, MethodInfo manipulator, Delegate manipulatorDelegate, bool isPrefix)
        {
            var method = manipulatorDelegate?.Method ?? manipulator;
            if (method == null)
                return null;
            var returnType = original is MethodInfo mi ? mi.ReturnType : typeof(void);
            bool hasSelf = !original.IsStatic;
            bool controlFlow = method.ReturnType.FullName == "MonoDetour.DetourTypes.ReturnFlow";
            bool passesResult = returnType != typeof(void) && (!isPrefix || controlFlow);
            int expected = (hasSelf ? 1 : 0) + original.GetParameters().Length + (passesResult ? 1 : 0);
            var parameters = method.GetParameters();
            if (parameters.Length != expected)
            {
                MonoDetours.Source.LogWarning(method.DeclaringType + "." + method.Name + " doesn't match " + HookRegistry.Describe(original) + " (" + parameters.Length + " parameters, expected " + expected + "); not applied.");
                return null;
            }

            // Hooks on coroutines can take a generated "speakable" wrapper around the enumerator.
            MethodInfo wrapSelf = null;
            if (hasSelf && !parameters[0].ParameterType.IsAssignableFrom(original.DeclaringType))
                wrapSelf = parameters[0].ParameterType.GetMethod("GetOrCreate", BindingFlags.Static | BindingFlags.Public);
            return new DetourCall(hook, method, manipulatorDelegate?.Target, isPrefix, hasSelf, controlFlow, passesResult, wrapSelf);
        }

        // Returns MonoDetour's ReturnFlow: 0 None, 1 SkipOriginal, 2 HardReturn.
        public int Invoke(CallState call)
        {
            int offset = hasSelf ? 1 : 0;
            var values = new object[offset + call.Args.Length + (passesResult ? 1 : 0)];
            if (hasSelf)
                values[0] = wrapSelf != null ? wrapSelf.Invoke(null, new[] { call.Instance }) : call.Instance;
            Array.Copy(call.Args, 0, values, offset, call.Args.Length);
            if (passesResult)
                values[values.Length - 1] = call.Result;

            object ret;
            try
            {
                ret = method.Invoke(target, values);
            }
            catch (TargetInvocationException e) when (e.InnerException != null)
            {
                MonoDetours.Report(this, e.InnerException);
                return 0;
            }

            Array.Copy(values, offset, call.Args, 0, call.Args.Length);
            if (passesResult)
                call.Result = values[values.Length - 1];
            return controlFlow && ret != null ? Convert.ToInt32(ret) : 0;
        }
    }
}
