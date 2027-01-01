using System;
using System.Collections.Generic;
using System.Linq;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

class SplashPatch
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
    // Harvest an existing operand (instruction or memberref) by predicate; reuse is safest for WinUI.
    static IMethod FindMethodOperand(Func<IMethod, bool> pred, string label)
    {
        foreach (var t in mod.GetTypes())
            foreach (var m in t.Methods)
            {
                if (!m.HasBody) continue;
                foreach (var i in m.Body.Instructions)
                    if (i.Operand is IMethod im && pred(im)) return im;
            }
        foreach (var mr in mod.GetMemberRefs())
            if (pred(mr)) return mr;
        throw new Exception("operand not found: " + label);
    }

    static bool NoBar = false;
    static bool NoOrient = false;
    static bool NoFont = false;
    static void PatchLaunchIntro()
    {
        var li = T("Shuffler.Controls.LaunchIntro");
        var ctor = li.FindConstructors().First();
        var ins = ctor.Body.Instructions;

        // 1) StackPanel Orientation = Horizontal (insert after newobj StackPanel + dup)
        var setOrientation = FindMethodOperand(im => im.Name == "set_Orientation" && im.DeclaringType.Name == "StackPanel", "set_Orientation");
        int spIdx = -1;
        for (int i = 0; i + 1 < ins.Count; i++)
            if (ins[i].OpCode == OpCodes.Newobj && ins[i].Operand is IMethod im && im.DeclaringType.Name == "StackPanel")
            { spIdx = i; break; }
        if (spIdx < 0) throw new Exception("StackPanel newobj not found");
        // Insert dup+ldc+callvirt trio after the first setter (stack=1 original remains intact).
        int insPos = spIdx + 4;
        if (!NoOrient)
        {
            bool already = false;
            for (int i = spIdx; i < Math.Min(ins.Count, spIdx + 14); i++)
                if (ins[i].Operand is IMethod imo && imo.Name == "set_Orientation") { already = true; break; }
            if (already) L("LaunchIntro already Horizontal - skipped");
            else
            {
                ins.Insert(insPos, Ins(OpCodes.Dup));
                ins.Insert(insPos + 1, Ins(OpCodes.Ldc_I4_1));
                ins.Insert(insPos + 2, Ins(OpCodes.Callvirt, setOrientation));
                L("LaunchIntro StackPanel -> Horizontal");
            }
        }
        else L("Orientation SKIPPED");

        // 2) Spacing 28 -> 18 (ldc.r8 before set_Spacing in ctor)
        for (int i = 0; i + 1 < ins.Count; i++)
        {
            if (ins[i + 1].Operand is IMethod im && im.Name == "set_Spacing" && ins[i].Operand is double d && Math.Abs(d - 28.0) < 0.001)
            {
                ins[i].Operand = 18.0;
                L("LaunchIntro Spacing 28 -> 18");
                break;
            }
        }

        bool barExists = false;
        for (int i = 0; i < ins.Count; i++)
            if (ins[i].OpCode == OpCodes.Newobj && ins[i].Operand is IMethod imb && imb.DeclaringType.Name == "ProgressBar") { barExists = true; break; }
        if (NoBar || barExists) { L("ProgressBar SKIPPED (nobar/already present)"); }
        else {
        // 3) ProgressBar (height 3, indeterminate, bottom) added to _root before ret
        var getChildren = FindMethodOperand(im => im.Name == "get_Children" && im.DeclaringType.Name == "Panel", "get_Children");
        var pbCtor = FindMethodOperand(im => im.Name == ".ctor" && im.DeclaringType.Name == "ProgressBar", "ProgressBar ctor");
        var setIndet = FindMethodOperand(im => im.Name == "set_IsIndeterminate" && im.DeclaringType.Name == "ProgressBar", "ProgressBar.set_IsIndeterminate");
        var setHeight = FindMethodOperand(im => im.Name == "set_Height" && im.DeclaringType.Name == "FrameworkElement", "set_Height");
        var setVAlign = FindMethodOperand(im => im.Name == "set_VerticalAlignment", "set_VerticalAlignment");
        var addChild = FindMethodOperand(im => im.Name == "Add" && im.DeclaringType.Name == "UIElementCollection", "UIElementCollection.Add");
        var rootField = li.Fields.First(f => f.Name == "_root");
        int retIdx = -1;
        for (int i = ins.Count - 1; i >= 0; i--) if (ins[i].OpCode == OpCodes.Ret) { retIdx = i; break; }
        if (retIdx < 0) throw new Exception("LaunchIntro ret not found");
        var block = new List<Instruction> {
            Ins(OpCodes.Ldarg_0),
            Ins(OpCodes.Ldfld, rootField),
            Ins(OpCodes.Callvirt, getChildren),
            Ins(OpCodes.Newobj, pbCtor),
            Ins(OpCodes.Dup),
            Ins(OpCodes.Ldc_I4_1),
            Ins(OpCodes.Callvirt, setIndet),
            Ins(OpCodes.Dup),
            Ins(OpCodes.Ldc_R8, 3.0),
            Ins(OpCodes.Callvirt, setHeight),
            Ins(OpCodes.Dup),
            Ins(OpCodes.Ldc_I4_2), // Bottom
            Ins(OpCodes.Callvirt, setVAlign),
            Ins(OpCodes.Callvirt, addChild),
        };
        for (int k = 0; k < block.Count; k++) ins.Insert(retIdx + k, block[k]);
        L("LaunchIntro bottom progress bar added");
        }

        // 4) Layout proportions
        var layout = li.Methods.First(x => x.Name == "Layout");
        var lins = layout.Body.Instructions;
        foreach (var i in lins)
        {
            if (i.Operand is double d)
            {
                if (Math.Abs(d - 0.24) < 0.001) { i.Operand = 0.11; L("Layout factor 0.24 -> 0.11"); }
                else if (Math.Abs(d - 96.0) < 0.001) { i.Operand = 56.0; L("Layout clamp min 96 -> 56"); }
                else if (Math.Abs(d - 200.0) < 0.001) { i.Operand = 84.0; L("Layout clamp max 200 -> 84"); }
                else if (Math.Abs(d - 0.2) < 0.001) { i.Operand = 0.62; L("Layout wordmark ratio 0.2 -> 0.62"); }
            }
        }
    }

    static void PatchWordmarkFont()
    {
        var wm = T("Shuffler.Controls.ShufflerWordmark");
        var build = wm.Methods.First(x => x.Name == "Build");
        var ins = build.Body.Instructions;
        int idx = -1;
        for (int i = 0; i < ins.Count; i++)
        {
            var s0 = ins[i].Operand as string;
            if (s0 != null && s0.Contains("BBH-Bartle")) { L("Wordmark font already BBH Bartle - skipped"); return; }
            if (s0 == "DisplayFont") { idx = i; break; }
        }
        if (idx < 0) throw new Exception("DisplayFont ldstr not found");
        // Sequence around idx: dup; call get_Current; callvirt get_Resources; ldstr DisplayFont; callvirt get_Item; castclass FontFamily; callvirt set_FontFamily
        var ffCtor = FindMethodOperand(im => im.Name == ".ctor" && im.DeclaringType.Name == "FontFamily" && im.MethodSig != null && im.MethodSig.Params.Count == 1, "FontFamily(string) ctor");
        int start = idx - 2; // call get_Current
        int end = idx + 2;   // castclass FontFamily
        // remove start..end inclusive, insert ldstr + newobj
        for (int i = end; i >= start; i--) ins.RemoveAt(i);
        ins.Insert(start, Ins(OpCodes.Ldstr, "ms-appx:///Assets/Fonts/BBH-Bartle.ttf#BBH Bartle"));
        ins.Insert(start + 1, Ins(OpCodes.Newobj, ffCtor));
        L("Wordmark font -> BBH Bartle (DisplayFont resource replaced)");
    }

    static void Main(string[] args)
    {
        string dir = args.Length > 0 ? args[0] : ".";
        string suffix = args.Length > 1 ? args[1] : ".splash";
        NoBar = args.Any(a => a == "nobar");
        NoOrient = args.Any(a => a == "noorient");
        NoFont = args.Any(a => a == "nofont");
        mod = ModuleDefMD.Load(System.IO.Path.Combine(dir, "shuffler.dll"));
        PatchLaunchIntro();
        if (!NoFont) PatchWordmarkFont(); else L("Wordmark font SKIPPED");
        var opts = new dnlib.DotNet.Writer.ModuleWriterOptions(mod);
        opts.MetadataOptions.Flags |= dnlib.DotNet.Writer.MetadataFlags.KeepOldMaxStack;
        mod.Write(System.IO.Path.Combine(dir, "shuffler.dll" + suffix), opts);
        L("WROTE shuffler.dll" + suffix);
    }
}
