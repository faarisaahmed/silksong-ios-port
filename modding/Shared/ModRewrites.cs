using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace IOSPort.Mods
{
    // Changes made to mod DLLs so they work on iOS. Shared by the build-time weaver (mods built into the app) and
    // the phone's mod loader (mods added in the Files app), which runs them on each DLL before loading it.
    public static class ModRewrites
    {
        //  - Assembly.Location is "" on iOS; send it to ModLoader.AssemblyLocation instead.
        //  - harmony.PatchAll() and Assembly.GetExecutingAssembly() work out the calling assembly from the
        //    call stack, which IL2CPP can't be relied on for; pass the mod's own assembly explicitly.
        public static int PatchMod(AssemblyDefinition mod)
        {
            var module = mod.MainModule;
            MethodReference replacement = null;
            int count = 0;
            var corlib = module.TypeSystem.CoreLibrary;
            var typeType = new TypeReference("System", "Type", module, corlib);
            var assemblyType = new TypeReference("System.Reflection", "Assembly", module, corlib);
            var getTypeFromHandle = new MethodReference("GetTypeFromHandle", typeType, typeType);
            getTypeFromHandle.Parameters.Add(new ParameterDefinition(new TypeReference("System", "RuntimeTypeHandle", module, corlib, true)));
            var getAssembly = new MethodReference("get_Assembly", assemblyType, typeType) { HasThis = true };
            var anchor = module.Types.FirstOrDefault(t => t.Name != "<Module>" && !t.HasGenericParameters);
            if (anchor == null)
                return 0;

            foreach (var type in module.GetTypes())
            {
                foreach (var method in type.Methods.Where(m => m.HasBody))
                {
                    var il = method.Body.GetILProcessor();
                    foreach (var ins in method.Body.Instructions.ToList())
                    {
                        if (ins.Operand is MethodReference call && (ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt))
                        {
                            bool patchAll = call.DeclaringType.FullName == "HarmonyLib.Harmony" && call.Name == "PatchAll" && call.Parameters.Count == 0;
                            bool executing = call.DeclaringType.FullName == "System.Reflection.Assembly" && call.Name == "GetExecutingAssembly";
                            if (patchAll || executing)
                            {
                                // ... typeof(SomeTypeInThisMod).Assembly. The call instruction itself becomes the
                                // ldtoken so branches that target it still land at the start of the sequence.
                                var originalCall = call;
                                ins.OpCode = OpCodes.Ldtoken;
                                ins.Operand = anchor;
                                var getType = il.Create(OpCodes.Call, getTypeFromHandle);
                                var toAssembly = il.Create(OpCodes.Callvirt, getAssembly);
                                il.InsertAfter(ins, getType);
                                il.InsertAfter(getType, toAssembly);
                                if (patchAll)
                                {
                                    var withAssembly = new MethodReference("PatchAll", module.TypeSystem.Void, originalCall.DeclaringType) { HasThis = true };
                                    withAssembly.Parameters.Add(new ParameterDefinition(assemblyType));
                                    il.InsertAfter(toAssembly, il.Create(OpCodes.Callvirt, withAssembly));
                                }
                                count++;
                                continue;
                            }
                        }

                        if ((ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Call) && ins.Operand is MethodReference mr
                            && (mr.Name == "get_Location" || mr.Name == "get_CodeBase")
                            && mr.DeclaringType.FullName == "System.Reflection.Assembly")
                        {
                            if (replacement == null)
                            {
                                var loader = new TypeReference("IOSPort.Mods", "ModLoader", module, Reference(module, "IOSPort.ModRuntime"));
                                replacement = new MethodReference("AssemblyLocation", module.TypeSystem.String, loader);
                                replacement.Parameters.Add(new ParameterDefinition(assemblyType));
                            }
                            ins.OpCode = OpCodes.Call;
                            ins.Operand = replacement;
                            count++;
                        }
                    }
                }
            }
            return count;
        }

        // AccessTools.FieldRefAccess / StaticFieldRefAccess build accessors with DynamicMethod at runtime.
        // When the class, field type and field name are spelled out in the call (the usual case), generate the
        // accessor ahead of time instead:
        //   FieldRefAccess<T,F>("name")          -> delegate to a generated `ref F Ref(T o) => ref o.name`
        //   FieldRefAccess<T,F>(obj, "name")     -> ldflda
        //   StaticFieldRefAccess<T,F>("name")    -> ldsflda
        public static int FieldRefs(ModuleDefinition module, List<string> unresolved)
        {
            TypeDefinition holder = null;
            int count = 0, next = 0;
            foreach (var type in module.GetTypes().ToList())
            {
                foreach (var method in type.Methods.Where(m => m.HasBody).ToList())
                {
                    var il = method.Body.GetILProcessor();
                    foreach (var ins in method.Body.Instructions.ToList())
                    {
                        if (ins.OpCode != OpCodes.Call || !(ins.Operand is GenericInstanceMethod gm)
                            || gm.ElementMethod.DeclaringType.FullName != "HarmonyLib.AccessTools"
                            || ins.Previous?.OpCode != OpCodes.Ldstr)
                            continue;
                        string name = gm.ElementMethod.Name;
                        var ps = gm.ElementMethod.Parameters;
                        bool delegateForm = name == "FieldRefAccess" && gm.GenericArguments.Count == 2 && ps.Count == 1 && ps[0].ParameterType.FullName == "System.String";
                        bool instanceForm = name == "FieldRefAccess" && gm.GenericArguments.Count == 2 && ps.Count == 2 && ps[1].ParameterType.FullName == "System.String";
                        bool staticForm = name == "StaticFieldRefAccess" && gm.GenericArguments.Count == 2 && ps.Count == 1 && ps[0].ParameterType.FullName == "System.String";
                        if (!delegateForm && !instanceForm && !staticForm)
                            continue;

                        var ldstr = ins.Previous;
                        string fieldName = (string)ldstr.Operand;
                        var owner = gm.GenericArguments[0];
                        FieldDefinition field = null;
                        try
                        {
                            for (var t = owner.Resolve(); t != null && field == null; t = t.BaseType?.Resolve())
                                field = t.Fields.FirstOrDefault(f => f.Name == fieldName);
                        }
                        catch (AssemblyResolutionException) { }
                        if (field == null || owner.IsValueType || owner is GenericInstanceType || field.IsStatic != staticForm)
                        {
                            unresolved.Add(owner.Name + "." + fieldName);
                            continue;
                        }
                        var fieldRef = module.ImportReference(field);

                        if (instanceForm || staticForm)
                        {
                            ldstr.OpCode = OpCodes.Nop;
                            ldstr.Operand = null;
                            ins.OpCode = staticForm ? OpCodes.Ldsflda : OpCodes.Ldflda;
                            ins.Operand = fieldRef;
                            count++;
                            continue;
                        }

                        if (holder == null)
                        {
                            holder = new TypeDefinition("IOSPortGenerated", "FieldRefs",
                                TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed, module.TypeSystem.Object);
                            module.Types.Add(holder);
                        }
                        var accessor = new MethodDefinition("Ref" + next++ + "_" + fieldName, MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
                            new ByReferenceType(module.ImportReference(gm.GenericArguments[1])));
                        accessor.Parameters.Add(new ParameterDefinition("instance", ParameterAttributes.None, module.ImportReference(owner)));
                        var body = accessor.Body.GetILProcessor();
                        body.Emit(OpCodes.Ldarg_0);
                        body.Emit(OpCodes.Ldflda, fieldRef);
                        body.Emit(OpCodes.Ret);
                        holder.Methods.Add(accessor);

                        // new AccessTools.FieldRef<T,F>(null, &accessor)
                        var delegateType = new GenericInstanceType(((GenericInstanceType)gm.ElementMethod.ReturnType).ElementType);
                        delegateType.GenericArguments.Add(gm.GenericArguments[0]);
                        delegateType.GenericArguments.Add(gm.GenericArguments[1]);
                        var ctor = new MethodReference(".ctor", module.TypeSystem.Void, delegateType) { HasThis = true };
                        ctor.Parameters.Add(new ParameterDefinition(module.TypeSystem.Object));
                        ctor.Parameters.Add(new ParameterDefinition(module.TypeSystem.IntPtr));
                        ldstr.OpCode = OpCodes.Ldnull;
                        ldstr.Operand = null;
                        ins.OpCode = OpCodes.Ldftn;
                        ins.Operand = accessor;
                        il.InsertAfter(ins, il.Create(OpCodes.Newobj, ctor));
                        count++;
                    }
                }
            }
            return count;
        }

        // Assembly.LoadFrom / LoadFile: a DLL from disk can't be loaded as it is on iOS. IOSPort.Mods.UserMods.LoadFrom
        // returns the copy the mod loader already loaded (SSMP and HKMP load their addons from their own folder this way).
        public static int RedirectAssemblyLoads(ModuleDefinition module)
        {
            TypeReference userMods = null;
            int count = 0;
            foreach (var type in module.GetTypes())
            {
                foreach (var method in type.Methods.Where(m => m.HasBody))
                {
                    foreach (var ins in method.Body.Instructions)
                    {
                        if (ins.OpCode != OpCodes.Call || !(ins.Operand is MethodReference mr) || mr.DeclaringType.FullName != "System.Reflection.Assembly"
                            || mr.HasThis || !(mr.Name == "LoadFrom" || mr.Name == "LoadFile") || mr.Parameters.Count != 1
                            || mr.Parameters[0].ParameterType.FullName != "System.String")
                            continue;
                        if (userMods == null)
                            userMods = new TypeReference("IOSPort.Mods", "UserMods", module, Reference(module, "IOSPort.ModRuntime"));
                        var redirected = new MethodReference("LoadFrom", mr.ReturnType, userMods);
                        redirected.Parameters.Add(new ParameterDefinition(mr.Parameters[0].ParameterType));
                        ins.Operand = redirected;
                        count++;
                    }
                }
            }
            return count;
        }

        // Assembly.GetManifestResourceStream / GetManifestResourceNames / GetManifestResourceInfo on a mod loaded on the
        // phone find nothing under IL2CPP; they go to IOSPort.Mods.ModResources, which has the mods' resources.
        public static int RedirectResources(ModuleDefinition module)
        {
            TypeReference resources = null;
            int count = 0;
            foreach (var type in module.GetTypes())
            {
                foreach (var method in type.Methods.Where(m => m.HasBody))
                {
                    foreach (var ins in method.Body.Instructions)
                    {
                        if ((ins.OpCode != OpCodes.Callvirt && ins.OpCode != OpCodes.Call) || !(ins.Operand is MethodReference mr)
                            || mr.DeclaringType.FullName != "System.Reflection.Assembly" || !mr.HasThis
                            || !(mr.Name == "GetManifestResourceStream" || mr.Name == "GetManifestResourceNames" || mr.Name == "GetManifestResourceInfo"))
                            continue;
                        if (resources == null)
                            resources = new TypeReference("IOSPort.Mods", "ModResources", module, Reference(module, "IOSPort.ModRuntime"));
                        // Same stack: the assembly becomes the first argument of a static method.
                        var redirected = new MethodReference(mr.Name, mr.ReturnType, resources);
                        redirected.Parameters.Add(new ParameterDefinition(mr.DeclaringType));
                        foreach (var p in mr.Parameters)
                            redirected.Parameters.Add(new ParameterDefinition(p.ParameterType));
                        ins.OpCode = OpCodes.Call;
                        ins.Operand = redirected;
                        count++;
                    }
                }
            }
            return count;
        }

        // Keyboard reads (Input.GetKey/GetKeyDown/GetKeyUp, anyKey, anyKeyDown) go to IOSPort.VirtualKeys in the
        // game's scripts, which also counts the keys on the touch controls' F-key bar.
        public static int RedirectKeys(ModuleDefinition module)
        {
            TypeReference keys = null;
            int count = 0;
            foreach (var type in module.GetTypes())
            {
                foreach (var method in type.Methods.Where(m => m.HasBody))
                {
                    foreach (var ins in method.Body.Instructions)
                    {
                        if (ins.OpCode != OpCodes.Call || !(ins.Operand is MethodReference mr) || mr.DeclaringType.FullName != "UnityEngine.Input"
                            || !(mr.Name == "GetKey" || mr.Name == "GetKeyDown" || mr.Name == "GetKeyUp" || mr.Name == "get_anyKey" || mr.Name == "get_anyKeyDown"))
                            continue;
                        if (keys == null)
                            keys = new TypeReference("IOSPort", "VirtualKeys", module, Reference(module, "Assembly-CSharp"));
                        var redirected = new MethodReference(mr.Name, mr.ReturnType, keys);
                        foreach (var p in mr.Parameters)
                            redirected.Parameters.Add(new ParameterDefinition(p.ParameterType));
                        ins.Operand = redirected;
                        count++;
                    }
                }
            }
            return count;
        }

        // Methods that return straight away on iOS:
        //  - MonoMod's SetMonoCorlibInternal (MonoMod.Utils, and copies of it in mods) sets a flag inside a newly
        //    generated assembly by writing a byte at Mono's struct offset. IL2CPP passes its "is this Mono" check, and
        //    the byte landed in the assembly list, so the next generated assembly (Harmony's FieldRefAccess, HKMP,
        //    Stitchwork) crashed the game. Mono only needs the flag for its access checks, which IL2CPP doesn't make.
        //  - Mods that grow the managed heap ahead of time by allocating a big array and dropping it (Stitchwork: a
        //    few hundred MB, against GC stutter on PC). IL2CPP keeps that memory rather than handing it back to iOS,
        //    which then closes the game sooner when memory runs short.
        static bool Skipped(TypeDefinition type, MethodDefinition method) =>
            method.Name == "SetMonoCorlibInternal" && type.Namespace.StartsWith("MonoMod")
            || type.FullName == "Stitchwork.Util.GCUtil" && method.Name == "PrewarmHeap";

        public static int SkipMethods(ModuleDefinition module)
        {
            int count = 0;
            foreach (var type in module.GetTypes())
            {
                foreach (var method in type.Methods.Where(m => m.HasBody && m.ReturnType.MetadataType == MetadataType.Void))
                {
                    if (!Skipped(type, method))
                        continue;
                    method.Body.Instructions.Clear();
                    method.Body.ExceptionHandlers.Clear();
                    method.Body.Variables.Clear();
                    method.Body.GetILProcessor().Emit(OpCodes.Ret);
                    count++;
                }
            }
            return count;
        }

        // MonoMod's CreateDelegate(MethodBase, Type, object) builds the delegate from the method's function pointer, which
        // IL2CPP can't give out (RuntimeMethodHandle.GetFunctionPointer), so a method MonoMod had just generated (Harmony's
        // FieldRefAccess, for one) couldn't be called. Delegate.CreateDelegate can make the same delegate.
        public static bool FixMonoModCreateDelegate(ModuleDefinition module)
        {
            var extensions = module.GetType("MonoMod.Utils.Extensions");
            var method = extensions?.Methods.FirstOrDefault(m => m.Name == "CreateDelegate" && m.Parameters.Count == 3
                && m.Parameters[0].ParameterType.FullName == "System.Reflection.MethodBase");
            if (method == null)
                return false;
            var corlib = module.TypeSystem.CoreLibrary;
            var typeType = new TypeReference("System", "Type", module, corlib);
            var methodInfo = new TypeReference("System.Reflection", "MethodInfo", module, corlib);
            var delegateType = new TypeReference("System", "Delegate", module, corlib);
            var open = new MethodReference("CreateDelegate", delegateType, delegateType);
            open.Parameters.Add(new ParameterDefinition(typeType));
            open.Parameters.Add(new ParameterDefinition(methodInfo));
            var closed = new MethodReference("CreateDelegate", delegateType, delegateType);
            closed.Parameters.Add(new ParameterDefinition(typeType));
            closed.Parameters.Add(new ParameterDefinition(module.TypeSystem.Object));
            closed.Parameters.Add(new ParameterDefinition(methodInfo));
            var body = method.Body;
            body.Instructions.Clear();
            body.ExceptionHandlers.Clear();
            body.Variables.Clear();
            var il = body.GetILProcessor();
            var withTarget = il.Create(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Brtrue_S, withTarget);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, methodInfo);
            il.Emit(OpCodes.Call, open);
            il.Emit(OpCodes.Ret);
            il.Append(withTarget);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, methodInfo);
            il.Emit(OpCodes.Call, closed);
            il.Emit(OpCodes.Ret);
            return true;
        }

        // AssetHelper finds the game's bundle files by their PC names, which the iPhone build doesn't use; its name and
        // path handling goes to IOSPort.Mods.AssetHelperBundles instead:
        //   AssetPaths.OSFolderName          -> "iOS" (the bundle folder is aa/iOS)
        //   AddressablesData.TryStrip        -> AssetHelperBundles.TryStrip (catalog key to name)
        //   AddressablesData.ToBundleKey, CustomCatalogBuilder.TryDeclareBundleDep: the name passed in is normalised first
        //   Path.Combine                     -> AssetHelperBundles.Combine (a name under the bundle folder opens the iPhone file)
        public static bool FixAssetHelper(ModuleDefinition module)
        {
            var paths = module.GetType("Silksong.AssetHelper.Core.AssetPaths");
            var data = module.GetType("Silksong.AssetHelper.Core.AddressablesData");
            if (paths == null || data == null)
                return false;
            var bundles = new TypeReference("IOSPort.Mods", "AssetHelperBundles", module, Reference(module, "IOSPort.ModRuntime"));
            var str = module.TypeSystem.String;

            var osFolder = paths.Methods.FirstOrDefault(m => m.Name == "get_OSFolderName");
            if (osFolder != null)
            {
                ClearBody(osFolder);
                var il = osFolder.Body.GetILProcessor();
                il.Emit(OpCodes.Ldstr, "iOS");
                il.Emit(OpCodes.Ret);
            }

            var tryStrip = data.Methods.FirstOrDefault(m => m.Name == "TryStrip" && m.Parameters.Count == 2);
            if (tryStrip != null)
            {
                var target = new MethodReference("TryStrip", module.TypeSystem.Boolean, bundles);
                target.Parameters.Add(new ParameterDefinition(str));
                target.Parameters.Add(new ParameterDefinition(new ByReferenceType(str)));
                ClearBody(tryStrip);
                var il = tryStrip.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Call, target);
                il.Emit(OpCodes.Ret);
            }

            var normalize = new MethodReference("Normalize", str, bundles);
            normalize.Parameters.Add(new ParameterDefinition(str));
            var builder = module.GetType("Silksong.AssetHelper.Plugin.CustomCatalogBuilder");
            foreach (var method in new[]
            {
                data.Methods.FirstOrDefault(m => m.Name == "ToBundleKey" && m.Parameters.Count == 1),
                builder?.Methods.FirstOrDefault(m => m.Name == "TryDeclareBundleDep" && m.Parameters.Count == 2),
            })
            {
                if (method == null)
                    continue;
                var il = method.Body.GetILProcessor();
                var first = method.Body.Instructions[0];
                var name = method.Parameters[0];
                il.InsertBefore(first, il.Create(OpCodes.Ldarg, name));
                il.InsertBefore(first, il.Create(OpCodes.Call, normalize));
                il.InsertBefore(first, il.Create(OpCodes.Starg, name));
            }

            foreach (var type in module.GetTypes())
                foreach (var method in type.Methods.Where(m => m.HasBody))
                    foreach (var ins in method.Body.Instructions)
                    {
                        if (ins.OpCode != OpCodes.Call || !(ins.Operand is MethodReference mr) || mr.DeclaringType.FullName != "System.IO.Path"
                            || mr.Name != "Combine" || (mr.Parameters.Count != 2 && mr.Parameters.Count != 3)
                            || mr.Parameters.Any(p => p.ParameterType.FullName != "System.String"))
                            continue;
                        var combine = new MethodReference("Combine", str, bundles);
                        foreach (var p in mr.Parameters)
                            combine.Parameters.Add(new ParameterDefinition(str));
                        ins.Operand = combine;
                    }
            return true;
        }

        // Stitchwork's sprite sheet copies are kept to what the iPhone's memory allows (IOSPort.Mods.SkinMemory):
        //   SpriteLoader.LoadCollection starts with SkinMemory.Note(collection)
        //   SpriteLoader.SnapshotCollections returns its list through SkinMemory.Filter
        public static bool FixStitchwork(ModuleDefinition module)
        {
            var loader = module.GetType("Stitchwork.Handlers.SpriteLoader");
            var load = loader?.Methods.FirstOrDefault(m => m.Name == "LoadCollection" && m.Parameters.Count == 1 && m.HasBody);
            var snapshot = loader?.Methods.FirstOrDefault(m => m.Name == "SnapshotCollections" && m.Parameters.Count == 0 && m.HasBody);
            if (load == null || snapshot == null)
                return false;
            var memory = new TypeReference("IOSPort.Mods", "SkinMemory", module, Reference(module, "IOSPort.ModRuntime"));
            var note = new MethodReference("Note", module.TypeSystem.Void, memory);
            note.Parameters.Add(new ParameterDefinition(module.TypeSystem.Object));
            var filter = new MethodReference("Filter", module.TypeSystem.Void, memory);
            filter.Parameters.Add(new ParameterDefinition(module.TypeSystem.Object));

            var done = new MethodReference("Done", module.TypeSystem.Void, memory);
            done.Parameters.Add(new ParameterDefinition(module.TypeSystem.Object));

            var il = load.Body.GetILProcessor();
            var first = load.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Call, note));
            // The sprites LoadCollection draws are let go of in batches as it goes (SkinMemory.FreeSprite).
            foreach (var call in load.Body.Instructions.Where(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference m
                && m.Name == "Destroy" && m.DeclaringType.FullName == "UnityEngine.Object" && m.Parameters.Count == 1).ToList())
            {
                var freeSprite = new MethodReference("FreeSprite", module.TypeSystem.Void, memory);
                freeSprite.Parameters.Add(new ParameterDefinition(((MethodReference)call.Operand).Parameters[0].ParameterType));
                call.Operand = freeSprite;
            }
            foreach (var ret in load.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList())
            {
                // ldarg.0; call Done; ret — the ret instruction stays the branch target, so it becomes the ldarg.0.
                ret.OpCode = OpCodes.Ldarg_0;
                il.InsertAfter(ret, il.Create(OpCodes.Ret));
                il.InsertAfter(ret, il.Create(OpCodes.Call, done));
            }

            il = snapshot.Body.GetILProcessor();
            foreach (var ret in snapshot.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList())
            {
                // dup; call Filter; ret — the ret instruction stays the branch target, so it becomes the dup.
                ret.OpCode = OpCodes.Dup;
                il.InsertAfter(ret, il.Create(OpCodes.Ret));
                il.InsertAfter(ret, il.Create(OpCodes.Call, filter));
            }
            return true;
        }

        static void ClearBody(MethodDefinition method)
        {
            method.Body.Instructions.Clear();
            method.Body.ExceptionHandlers.Clear();
            method.Body.Variables.Clear();
        }

        static AssemblyNameReference Reference(ModuleDefinition module, string name)
        {
            var existing = module.AssemblyReferences.FirstOrDefault(r => r.Name == name);
            if (existing != null)
                return existing;
            var added = new AssemblyNameReference(name, new Version(0, 0, 0, 0));
            module.AssemblyReferences.Add(added);
            return added;
        }
    }
}
