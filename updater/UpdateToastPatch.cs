using System;
using System.Collections.Generic;
using System.Linq;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

// Persistent "Update Available" indicator in the Sidebar BottomItems.
// Shows only while %LOCALAPPDATA%\PeraFlix\update-state\available.txt exists
// (written/cleared by PeraFilxUpdater.exe in --gate/--launch/--check/direct modes).
// Clicking it launches PeraFilxUpdater.exe --launch which auto-downloads,
// installs, rollback-verifies and relaunches PeraFlix. The indicator then
// disappears on next launch because the updater clears available.txt.
class UpdateToastPatch
{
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
    // BclMethod matches CreditsPatch: reuses an existing memberref if signature matches, else creates one.
    // Static methods must use MethodSig.CreateStatic (not CreateInstance).
    static IMethod BclMethod(string typeFullName, string name, TypeSig ret, params TypeSig[] ps)
    {
        var f = FindBcl(typeFullName, name, ps.Length);
        if (f != null) return f;
        var tr = FindTypeRef(typeFullName);
        return new MemberRefUser(mod, name, MethodSig.CreateStatic(ret, ps), tr);
    }
    static IMethod FindOperandIn(TypeDef scope, Func<IMethod, bool> pred, string label)
    {
        foreach (var m in scope.Methods)
        {
            if (!m.HasBody) continue;
            foreach (var i in m.Body.Instructions)
                if (i.Operand is IMethod im && pred(im)) return im;
        }
        throw new Exception("operand not found in " + scope.Name + ": " + label);
    }

    static MethodDef AddLaunchUpdate(TypeDef sb)
    {
        var existing = sb.Methods.FirstOrDefault(x => x.Name == "LaunchUpdate");
        if (existing != null) return existing;
        var m = new MethodDefUser("LaunchUpdate",
            MethodSig.CreateInstance(mod.CorLibTypes.Void),
            MethodImplAttributes.IL | MethodImplAttributes.Managed,
            MethodAttributes.Private | MethodAttributes.HideBySig);
        sb.Methods.Add(m);
        var body = new CilBody();
        m.Body = body;
        var getBase = BclMethod("System.AppContext", "get_BaseDirectory", mod.CorLibTypes.String);
        var combine = BclMethod("System.IO.Path", "Combine", mod.CorLibTypes.String, mod.CorLibTypes.String, mod.CorLibTypes.String);
        var exists = BclMethod("System.IO.File", "Exists", mod.CorLibTypes.Boolean, mod.CorLibTypes.String);
        var procRef = FindTypeRef("System.Diagnostics.Process");
        var start2 = BclMethod("System.Diagnostics.Process", "Start", new ClassSig(procRef), mod.CorLibTypes.String, mod.CorLibTypes.String);
        var local = new Local(mod.CorLibTypes.String);
        body.Variables.Add(local);
        var ret = Ins(OpCodes.Ret);
        body.Instructions.Add(Ins(OpCodes.Call, getBase));
        body.Instructions.Add(Ins(OpCodes.Ldstr, "PeraFilxUpdater.exe"));
        body.Instructions.Add(Ins(OpCodes.Call, combine));
        body.Instructions.Add(Ins(OpCodes.Stloc, local));
        body.Instructions.Add(Ins(OpCodes.Ldloc, local));
        body.Instructions.Add(Ins(OpCodes.Call, exists));
        body.Instructions.Add(Ins(OpCodes.Brfalse_S, ret));
        body.Instructions.Add(Ins(OpCodes.Ldloc, local));
        body.Instructions.Add(Ins(OpCodes.Ldstr, "--launch"));
        body.Instructions.Add(Ins(OpCodes.Call, start2));
        body.Instructions.Add(Ins(OpCodes.Pop));
        body.Instructions.Add(ret);
        body.InitLocals = true;
        body.MaxStack = 4;
        L("LaunchUpdate method added");
        return m;
    }

    static void PatchSidebar()
    {
        var sb = T("Shuffler.Controls.Sidebar");
        var build = sb.Methods.First(x => x.Name == "Build");
        var ins = build.Body.Instructions;
        // Idempotency: LaunchUpdate method already present.
        if (sb.Methods.Any(x => x.Name == "LaunchUpdate"))
        {
            L("Sidebar Update indicator already present");
            return;
        }
        var launch = AddLaunchUpdate(sb);

        var getChildren = FindOperandIn(sb, im => im.Name == "get_Children" && im.DeclaringType.Name == "Panel", "Panel.get_Children");
        var getItem = FindOperandIn(sb, im => im.Name == "get_Item" && im.DeclaringType.Name == "Localizer", "Localizer.get_Item");
        var getButton = FindOperandIn(sb, im => im.Name == "get_Button", "Item.get_Button");
        var addChild = FindOperandIn(sb, im => im.Name == "Add" && im.DeclaringType.Name == "UIElementCollection", "UIElementCollection.Add");
        var actionCtor = FindOperandIn(sb, im => im.Name == ".ctor" && im.DeclaringType.FullName == "System.Action", "Action..ctor");
        IMethod getSystemUpdateAlt = null;
        try { getSystemUpdateAlt = T("Shuffler.Theme.Icons").Methods.First(x => x.Name == "get_SystemUpdateAlt"); }
        catch { }
        if (getSystemUpdateAlt == null)
            foreach (var t in mod.GetTypes())
                foreach (var mm in t.Methods)
                {
                    if (!mm.HasBody) continue;
                    foreach (var ii in mm.Body.Instructions)
                        if (ii.Operand is IMethod im && im.Name == "get_SystemUpdateAlt") { getSystemUpdateAlt = im; break; }
                    if (getSystemUpdateAlt != null) break;
                }
        if (getSystemUpdateAlt == null)
            foreach (var mr in mod.GetMemberRefs())
                if (mr.Name == "get_SystemUpdateAlt") { getSystemUpdateAlt = mr; break; }
        if (getSystemUpdateAlt == null) throw new Exception("get_SystemUpdateAlt not found");

        var addMethod = sb.Methods.First(x => x.Name == "Add");
        var bottomField = sb.Fields.First(f => f.Name == "BottomItems");

        // Anchor: stfld _settings -> walk back to ldarg.0 preceding the Tabs ldsfld.
        int stIdx = -1;
        for (int i = 0; i < ins.Count; i++)
            if (ins[i].OpCode == OpCodes.Stfld && ins[i].Operand is IField f && f.Name == "_settings") { stIdx = i; break; }
        if (stIdx < 0) throw new Exception("_settings stfld not found");
        int start = -1;
        for (int i = stIdx; i >= 0; i--)
        {
            if (ins[i].Operand is IField fld && fld.Name == "Tabs")
            { start = i - 1; break; }
        }
        if (start < 0) throw new Exception("_settings statement start not found");

        var skip = Ins(OpCodes.Nop);
        // ---- build %LOCALAPPDATA%\PeraFlix\update-state\available.txt ----
        var getEnvVar = BclMethod("System.Environment", "GetEnvironmentVariable", mod.CorLibTypes.String, mod.CorLibTypes.String);
        var combine = BclMethod("System.IO.Path", "Combine", mod.CorLibTypes.String, mod.CorLibTypes.String, mod.CorLibTypes.String);
        var fileExists = BclMethod("System.IO.File", "Exists", mod.CorLibTypes.Boolean, mod.CorLibTypes.String);
        var block = new List<Instruction> {
            // path chain
            Ins(OpCodes.Ldstr, "LOCALAPPDATA"),
            Ins(OpCodes.Call, getEnvVar),
            Ins(OpCodes.Ldstr, "PeraFlix"),
            Ins(OpCodes.Call, combine),
            Ins(OpCodes.Ldstr, "update-state"),
            Ins(OpCodes.Call, combine),
            Ins(OpCodes.Ldstr, "available.txt"),
            Ins(OpCodes.Call, combine),
            Ins(OpCodes.Call, fileExists),
            Ins(OpCodes.Brfalse, skip),             // no state -> skip showing indicator
            // ---- add Sidebar row: BottomItems.Children.Add(this.Add(icon, "Update Available", Action(this,LaunchUpdate), "/update", null).Button) ----
            Ins(OpCodes.Ldarg_0),
            Ins(OpCodes.Ldfld, bottomField),
            Ins(OpCodes.Callvirt, getChildren),
            Ins(OpCodes.Ldarg_0),
            Ins(OpCodes.Call, getSystemUpdateAlt),
            Ins(OpCodes.Ldstr, "Update Available"),
            Ins(OpCodes.Ldarg_0),
            Ins(OpCodes.Ldftn, launch),
            Ins(OpCodes.Newobj, actionCtor),
            Ins(OpCodes.Ldstr, "/update"),
            Ins(OpCodes.Ldnull),
            Ins(OpCodes.Call, addMethod),
            Ins(OpCodes.Callvirt, getButton),
            Ins(OpCodes.Callvirt, addChild),
            skip,
        };
        for (int k = 0; k < block.Count; k++) ins.Insert(start + k, block[k]);
        L("Sidebar Update Available indicator inserted at " + start);
    }

    static void Main(string[] args)
    {
        string dir = args.Length > 0 ? args[0] : ".";
        string suffix = args.Length > 1 ? args[1] : ".updateindicator";
        mod = ModuleDefMD.Load(System.IO.Path.Combine(dir, "shuffler.dll"));
        PatchSidebar();
        mod.Write(System.IO.Path.Combine(dir, "shuffler.dll" + suffix));
        L("WROTE shuffler.dll" + suffix);
    }
}