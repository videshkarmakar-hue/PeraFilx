using System;
using System.Collections.Generic;
using System.Linq;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

// Adds a separated "Developer Credits" item to Sidebar BottomItems (above Settings)
// which launches PeraFilxUpdater.exe --credits.
class CreditsPatch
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
            if (mr.Name == name && mr.DeclaringType.FullName == typeFullName && mr.MethodSig != null && mr.MethodSig.Params.Count == paramCount)
                return mr;
        return null;
    }
    static TypeRef FindTypeRef(string fullName)
    {
        foreach (var tr in mod.GetTypeRefs()) if (tr.FullName == fullName) return tr;
        throw new Exception("TYPEREF NOT FOUND " + fullName);
    }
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

    static MethodDef AddLaunchCredits(TypeDef sb)
    {
        var existing = sb.Methods.FirstOrDefault(x => x.Name == "LaunchCredits");
        if (existing != null) return existing;
        var m = new MethodDefUser("LaunchCredits",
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
        body.Instructions.Add(Ins(OpCodes.Ldstr, "--credits"));
        body.Instructions.Add(Ins(OpCodes.Call, start2));
        body.Instructions.Add(Ins(OpCodes.Pop));
        body.Instructions.Add(ret);
        body.InitLocals = true;
        body.MaxStack = 4;
        L("LaunchCredits method added");
        return m;
    }

    static void PatchSidebar()
    {
        var sb = T("Shuffler.Controls.Sidebar");
        var build = sb.Methods.First(x => x.Name == "Build");
        var ins = build.Body.Instructions;
        if (ins.Any(x => x.Operand as string == "developerCredits"))
        {
            L("Sidebar Developer Credits already present");
            return;
        }
        var launch = AddLaunchCredits(sb);

        var getChildren = FindOperandIn(sb, im => im.Name == "get_Children" && im.DeclaringType.Name == "Panel", "Panel.get_Children");
        var getItem = FindOperandIn(sb, im => im.Name == "get_Item" && im.DeclaringType.Name == "Localizer", "Localizer.get_Item");
        var getButton = FindOperandIn(sb, im => im.Name == "get_Button", "Item.get_Button");
        var addChild = FindOperandIn(sb, im => im.Name == "Add" && im.DeclaringType.Name == "UIElementCollection", "UIElementCollection.Add");
        var actionCtor = FindOperandIn(sb, im => im.Name == ".ctor" && im.DeclaringType.FullName == "System.Action", "Action..ctor");
        IMethod getEngineering = null;
        try { getEngineering = T("Shuffler.Theme.Icons").Methods.First(x => x.Name == "get_Engineering"); }
        catch { }
        if (getEngineering == null)
            foreach (var t in mod.GetTypes())
                foreach (var mm in t.Methods)
                {
                    if (!mm.HasBody) continue;
                    foreach (var ii in mm.Body.Instructions)
                        if (ii.Operand is IMethod im && im.Name == "get_Engineering") { getEngineering = im; break; }
                    if (getEngineering != null) break;
                }
        if (getEngineering == null)
            foreach (var mr in mod.GetMemberRefs())
                if (mr.Name == "get_Engineering") { getEngineering = mr; break; }
        if (getEngineering == null) throw new Exception("get_Engineering not found");

        var addMethod = sb.Methods.First(x => x.Name == "Add");
        var bottomField = sb.Fields.First(f => f.Name == "BottomItems");

        // Find _settings assignment statement start: stfld _settings, walk back to ldarg.0 before Tabs ldsfld.
        int stIdx = -1;
        for (int i = 0; i < ins.Count; i++)
            if (ins[i].OpCode == OpCodes.Stfld && ins[i].Operand is IField f && f.Name == "_settings") { stIdx = i; break; }
        if (stIdx < 0) throw new Exception("_settings stfld not found");
        int start = -1;
        for (int i = stIdx; i >= 0; i--)
        {
            if (ins[i].Operand is IField f && f.Name == "Tabs")
            {
                start = i - 1; // ldarg.0
                break;
            }
        }
        if (start < 0) throw new Exception("_settings statement start not found");

        var block = new List<Instruction> {
            Ins(OpCodes.Ldarg_0),
            Ins(OpCodes.Ldfld, bottomField),
            Ins(OpCodes.Callvirt, getChildren),
            Ins(OpCodes.Ldarg_0),
            Ins(OpCodes.Call, getEngineering),
            Ins(OpCodes.Ldloc_0), // localizer local in Build
            Ins(OpCodes.Ldstr, "developerCredits"),
            Ins(OpCodes.Callvirt, getItem),
            Ins(OpCodes.Ldarg_0),
            Ins(OpCodes.Ldftn, launch),
            Ins(OpCodes.Newobj, actionCtor),
            Ins(OpCodes.Ldstr, "/credits"),
            Ins(OpCodes.Ldnull),
            Ins(OpCodes.Call, addMethod),
            Ins(OpCodes.Callvirt, getButton),
            Ins(OpCodes.Callvirt, addChild),
        };
        for (int k = 0; k < block.Count; k++) ins.Insert(start + k, block[k]);
        L("Sidebar Developer Credits inserted at " + start);
    }

    static void Main(string[] args)
    {
        string dir = args.Length > 0 ? args[0] : ".";
        string suffix = args.Length > 1 ? args[1] : ".credits";
        mod = ModuleDefMD.Load(System.IO.Path.Combine(dir, "shuffler.dll"));
        PatchSidebar();
        mod.Write(System.IO.Path.Combine(dir, "shuffler.dll" + suffix));
        L("WROTE shuffler.dll" + suffix);
    }
}
