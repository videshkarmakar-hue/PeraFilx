using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

// HdHub streaming fix.
//
// HdHub (the Stremio addon that feeds the Watch tab) now requires a one-time
// captcha or Discord verification on its website. Requests with the old
// hardcoded config come back with placeholder entries only ("Reinstall
// Required" / "Auth Expired") that have no playable url, so StreamFrom drops
// them and the app shows "No sources found for this title".
//
// PeraFilxHdHubSetup.exe lets the user verify on the HdHub website once and
// saves the personal addon config path to
//   %LOCALAPPDATA%\PeraFlix\hdhub-config.txt
//
// This patcher:
//   Shuffler.Core.dll  - injects HdHubClient.PeraReadToken(fallback) and calls
//                        it right after reading _config in StreamsAsync, so
//                        every stream request uses the connected config (or
//                        the built-in default when not connected yet).
//   shuffler.dll       - adds a "Connect HdHub" row in the sidebar bottom
//                        items that launches PeraFilxHdHubSetup.exe.
//
// Both parts are idempotent.
class HdHubPatch
{
    const string TokenFile = "hdhub-config.txt";
    const string SetupExe = "PeraFilxHdHubSetup.exe";

    static ModuleDef mod;
    static void L(string s) { Console.WriteLine(s); }

    static TypeDef T(string fullName)
    {
        var t = mod.GetTypes().FirstOrDefault(x => x.FullName == fullName);
        if (t == null) throw new Exception("TYPE NOT FOUND " + fullName);
        return t;
    }
    static Instruction Ins(OpCode op, object operand = null)
    {
        return operand == null ? Instruction.Create(op) : new Instruction(op, operand);
    }
    static IMethod FindBcl(string typeFullName, string name, int paramCount)
    {
        foreach (var mr in mod.GetMemberRefs())
            if (mr.Name == name && mr.DeclaringType != null && mr.DeclaringType.FullName == typeFullName && mr.MethodSig != null && mr.MethodSig.Params.Count == paramCount)
                return mr;
        return null;
    }
    static TypeRef FindTypeRef(string fullName)
    {
        foreach (var tr in mod.GetTypeRefs()) if (tr.FullName == fullName) return tr;
        throw new Exception("TYPEREF NOT FOUND " + fullName);
    }
    static IMethod BclStatic(string typeFullName, string name, TypeSig ret, params TypeSig[] ps)
    {
        var f = FindBcl(typeFullName, name, ps.Length);
        if (f != null) return f;
        var tr = FindTypeRef(typeFullName);
        return new MemberRefUser(mod, name, MethodSig.CreateStatic(ret, ps), tr);
    }
    static IMethod BclInstance(string typeFullName, string name, TypeSig ret, params TypeSig[] ps)
    {
        var f = FindBcl(typeFullName, name, ps.Length);
        if (f != null) return f;
        var tr = FindTypeRef(typeFullName);
        return new MemberRefUser(mod, name, MethodSig.CreateInstance(ret, ps), tr);
    }
    static IMethod FindOperandIn(TypeDef scope, Func<IMethod, bool> pred, string label)
    {
        foreach (var m in scope.Methods)
        {
            if (!m.HasBody) continue;
            foreach (var i in m.Body.Instructions)
                if (i.Operand is IMethod) { var im = (IMethod)i.Operand; if (pred(im)) return im; }
        }
        throw new Exception("operand not found in " + scope.Name + ": " + label);
    }

    // ---------------- Shuffler.Core.dll ----------------
    static MethodDef AddReadToken(TypeDef hd)
    {
        var m = new MethodDefUser("PeraReadToken",
            MethodSig.CreateStatic(mod.CorLibTypes.String, mod.CorLibTypes.String),
            MethodImplAttributes.IL | MethodImplAttributes.Managed,
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig);
        hd.Methods.Add(m);

        var getEnv = BclStatic("System.Environment", "GetEnvironmentVariable", mod.CorLibTypes.String, mod.CorLibTypes.String);
        var combine = BclStatic("System.IO.Path", "Combine", mod.CorLibTypes.String, mod.CorLibTypes.String, mod.CorLibTypes.String);
        var exists = BclStatic("System.IO.File", "Exists", mod.CorLibTypes.Boolean, mod.CorLibTypes.String);
        var readAll = BclStatic("System.IO.File", "ReadAllText", mod.CorLibTypes.String, mod.CorLibTypes.String);
        var trim = BclInstance("System.String", "Trim", mod.CorLibTypes.String);
        var getLen = BclInstance("System.String", "get_Length", mod.CorLibTypes.Int32);

        var body = new CilBody();
        body.InitLocals = true;
        var dir = new Local(mod.CorLibTypes.String);
        var path = new Local(mod.CorLibTypes.String);
        var token = new Local(mod.CorLibTypes.String);
        body.Variables.Add(dir);
        body.Variables.Add(path);
        body.Variables.Add(token);
        m.Body = body;

        var lExitTry = new Instruction(OpCodes.Leave);
        var lAfter = Instruction.Create(OpCodes.Nop);
        var lFallback = Instruction.Create(OpCodes.Ldarg_0);
        var lRet = Instruction.Create(OpCodes.Ret);

        var handlerStart = Instruction.Create(OpCodes.Pop);
        var handlerLeave = Instruction.Create(OpCodes.Leave, lAfter);

        var firstTry = Ins(OpCodes.Ldstr, "LOCALAPPDATA");
        body.Instructions.Add(Ins(OpCodes.Ldnull));
        body.Instructions.Add(Ins(OpCodes.Stloc, token));
        body.Instructions.Add(firstTry);
        body.Instructions.Add(Ins(OpCodes.Call, getEnv));
        body.Instructions.Add(Ins(OpCodes.Stloc, dir));
        body.Instructions.Add(Ins(OpCodes.Ldloc, dir));
        body.Instructions.Add(Ins(OpCodes.Brfalse, lExitTry));
        body.Instructions.Add(Ins(OpCodes.Ldloc, dir));
        body.Instructions.Add(Ins(OpCodes.Ldstr, "PeraFlix"));
        body.Instructions.Add(Ins(OpCodes.Call, combine));
        body.Instructions.Add(Ins(OpCodes.Ldstr, TokenFile));
        body.Instructions.Add(Ins(OpCodes.Call, combine));
        body.Instructions.Add(Ins(OpCodes.Stloc, path));
        body.Instructions.Add(Ins(OpCodes.Ldloc, path));
        body.Instructions.Add(Ins(OpCodes.Call, exists));
        body.Instructions.Add(Ins(OpCodes.Brfalse, lExitTry));
        body.Instructions.Add(Ins(OpCodes.Ldloc, path));
        body.Instructions.Add(Ins(OpCodes.Call, readAll));
        body.Instructions.Add(Ins(OpCodes.Callvirt, trim));
        body.Instructions.Add(Ins(OpCodes.Stloc, token));
        lExitTry.Operand = lAfter;
        body.Instructions.Add(lExitTry);
        body.Instructions.Add(handlerStart);
        handlerLeave.Operand = lAfter;
        body.Instructions.Add(handlerLeave);
        body.Instructions.Add(lAfter);
        body.Instructions.Add(Ins(OpCodes.Ldloc, token));
        body.Instructions.Add(Ins(OpCodes.Brfalse, lFallback));
        body.Instructions.Add(Ins(OpCodes.Ldloc, token));
        body.Instructions.Add(Ins(OpCodes.Callvirt, getLen));
        body.Instructions.Add(Ins(OpCodes.Brfalse, lFallback));
        body.Instructions.Add(Ins(OpCodes.Ldloc, token));
        body.Instructions.Add(lRet);
        body.Instructions.Add(lFallback);
        body.Instructions.Add(lRet);

        var ex = new ExceptionHandler(ExceptionHandlerType.Catch);
        ex.TryStart = firstTry;
        ex.TryEnd = handlerStart;
        ex.HandlerStart = handlerStart;
        ex.HandlerEnd = lAfter;
        ex.CatchType = FindTypeRef("System.Exception");
        body.ExceptionHandlers.Add(ex);
        body.MaxStack = 4;
        body.UpdateInstructionOffsets();
        L("HdHubClient.PeraReadToken added");
        return m;
    }

    static void PatchCore(string dir)
    {
        mod = ModuleDefMD.Load(Path.Combine(dir, "Shuffler.Core.dll"));
        var hd = T("Shuffler.Core.Sources.HdHubClient");
        var read = hd.Methods.FirstOrDefault(x => x.Name == "PeraReadToken");
        if (read == null) read = AddReadToken(hd);

        var sm = hd.NestedTypes.FirstOrDefault(x => x.Name == "<StreamsAsync>d__9");
        if (sm == null) throw new Exception("<StreamsAsync>d__9 not found");
        var move = sm.Methods.First(x => x.Name == "MoveNext");
        var ins = move.Body.Instructions;
        bool patched = ins.Any(i => i.Operand is IMethod && ((IMethod)i.Operand).Name == "PeraReadToken");
        if (patched)
        {
            L("HdHubClient already uses PeraReadToken");
        }
        else
        {
            int idx = -1;
            for (int i = 0; i < ins.Count; i++)
            {
                if (ins[i].OpCode == OpCodes.Ldfld && ins[i].Operand is IField && ((IField)ins[i].Operand).Name == "_config")
                {
                    idx = i;
                    break;
                }
            }
            if (idx < 0) throw new Exception("ldfld _config not found in StreamsAsync");
            ins.Insert(idx + 1, Ins(OpCodes.Call, read));
            move.Body.UpdateInstructionOffsets();
            L("HdHubClient StreamsAsync patched at " + idx);
        }
        mod.Write(Path.Combine(dir, "Shuffler.Core.dll.hdhubsync"));
        L("WROTE Shuffler.Core.dll.hdhubsync");
    }

    // ---------------- shuffler.dll ----------------
    static MethodDef AddLaunchSetup(TypeDef sb)
    {
        var existing = sb.Methods.FirstOrDefault(x => x.Name == "LaunchHdHubSetup");
        if (existing != null) return existing;
        var m = new MethodDefUser("LaunchHdHubSetup",
            MethodSig.CreateInstance(mod.CorLibTypes.Void),
            MethodImplAttributes.IL | MethodImplAttributes.Managed,
            MethodAttributes.Private | MethodAttributes.HideBySig);
        sb.Methods.Add(m);
        var body = new CilBody();
        m.Body = body;
        body.InitLocals = true;
        var getBase = BclStatic("System.AppContext", "get_BaseDirectory", mod.CorLibTypes.String);
        var combine = BclStatic("System.IO.Path", "Combine", mod.CorLibTypes.String, mod.CorLibTypes.String, mod.CorLibTypes.String);
        var exists = BclStatic("System.IO.File", "Exists", mod.CorLibTypes.Boolean, mod.CorLibTypes.String);
        var procRef = FindTypeRef("System.Diagnostics.Process");
        var start2 = BclStatic("System.Diagnostics.Process", "Start", new ClassSig(procRef), mod.CorLibTypes.String, mod.CorLibTypes.String);
        var local = new Local(mod.CorLibTypes.String);
        body.Variables.Add(local);
        var ret = Ins(OpCodes.Ret);
        body.Instructions.Add(Ins(OpCodes.Call, getBase));
        body.Instructions.Add(Ins(OpCodes.Ldstr, SetupExe));
        body.Instructions.Add(Ins(OpCodes.Call, combine));
        body.Instructions.Add(Ins(OpCodes.Stloc, local));
        body.Instructions.Add(Ins(OpCodes.Ldloc, local));
        body.Instructions.Add(Ins(OpCodes.Brfalse_S, ret));
        body.Instructions.Add(Ins(OpCodes.Ldloc, local));
        body.Instructions.Add(Ins(OpCodes.Ldstr, ""));
        body.Instructions.Add(Ins(OpCodes.Call, start2));
        body.Instructions.Add(Ins(OpCodes.Pop));
        body.Instructions.Add(ret);
        body.MaxStack = 4;
        body.UpdateInstructionOffsets();
        L("Sidebar.LaunchHdHubSetup added");
        return m;
    }

    static void PatchApp(string dir)
    {
        mod = ModuleDefMD.Load(Path.Combine(dir, "shuffler.dll"));
        var sb = T("Shuffler.Controls.Sidebar");
        var build = sb.Methods.First(x => x.Name == "Build");
        var ins = build.Body.Instructions;
        if (sb.Methods.Any(x => x.Name == "LaunchHdHubSetup") || ins.Any(i => i.OpCode == OpCodes.Ldstr && (i.Operand as string) == "Connect HdHub"))
        {
            L("Sidebar Connect HdHub already present");
        }
        else
        {
            var launch = AddLaunchSetup(sb);
            var getChildren = FindOperandIn(sb, im => im.Name == "get_Children" && im.DeclaringType.Name == "Panel", "Panel.get_Children");
            var getButton = FindOperandIn(sb, im => im.Name == "get_Button", "Item.get_Button");
            var addChild = FindOperandIn(sb, im => im.Name == "Add" && im.DeclaringType.Name == "UIElementCollection", "UIElementCollection.Add");
            var actionCtor = FindOperandIn(sb, im => im.Name == ".ctor" && im.DeclaringType.FullName == "System.Action", "Action..ctor");
            var getKey = T("Shuffler.Theme.Icons").Methods.First(x => x.Name == "get_Key");
            var addMethod = sb.Methods.First(x => x.Name == "Add");
            var bottomField = sb.Fields.First(f => f.Name == "BottomItems");

            int stIdx = -1;
            for (int i = 0; i < ins.Count; i++)
                if (ins[i].OpCode == OpCodes.Stfld && ins[i].Operand is IField && ((IField)ins[i].Operand).Name == "_settings") { stIdx = i; break; }
            if (stIdx < 0) throw new Exception("stfld _settings not found");
            int insertAt = stIdx + 1;
            while (insertAt < ins.Count && !(ins[insertAt].OpCode == OpCodes.Ldarg_0)) insertAt++;
            if (insertAt >= ins.Count) throw new Exception("insert point after _settings not found");

            var block = new List<Instruction> {
                Ins(OpCodes.Ldarg_0),
                Ins(OpCodes.Ldfld, bottomField),
                Ins(OpCodes.Callvirt, getChildren),
                Ins(OpCodes.Ldarg_0),
                Ins(OpCodes.Call, getKey),
                Ins(OpCodes.Ldstr, "Connect HdHub"),
                Ins(OpCodes.Ldarg_0),
                Ins(OpCodes.Ldftn, launch),
                Ins(OpCodes.Newobj, actionCtor),
                Ins(OpCodes.Ldstr, "/hdhub"),
                Ins(OpCodes.Ldnull),
                Ins(OpCodes.Call, addMethod),
                Ins(OpCodes.Callvirt, getButton),
                Ins(OpCodes.Callvirt, addChild),
            };
            for (int k = 0; k < block.Count; k++) ins.Insert(insertAt + k, block[k]);
            build.Body.UpdateInstructionOffsets();
            L("Sidebar Connect HdHub row inserted at " + insertAt);
        }
        mod.Write(Path.Combine(dir, "shuffler.dll.hdhubsync"));
        L("WROTE shuffler.dll.hdhubsync");
    }

    static int Main(string[] args)
    {
        string dir = args.Length > 0 ? args[0] : ".";
        try
        {
            PatchCore(dir);
            PatchApp(dir);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("HdHubPatch FAILED: " + ex);
            return 1;
        }
    }
}

