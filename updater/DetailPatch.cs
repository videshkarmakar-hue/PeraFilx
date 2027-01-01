using System;
using System.Collections.Generic;
using System.Linq;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

class DetailPatch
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
    static IMethod FindOperand(Func<IMethod, bool> pred, string label)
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
    static int ShortInt(Instruction i)
    {
        if (i.OpCode == OpCodes.Ldc_I4 || i.OpCode == OpCodes.Ldc_I4_S)
        {
            try { return Convert.ToInt32(i.Operand); } catch { }
        }
        if (i.OpCode == OpCodes.Ldc_I4_0) return 0;
        if (i.OpCode == OpCodes.Ldc_I4_1) return 1;
        if (i.OpCode == OpCodes.Ldc_I4_2) return 2;
        if (i.OpCode == OpCodes.Ldc_I4_3) return 3;
        throw new Exception("not int: " + i);
    }

    static void PatchDetailsHero()
    {
        var hero = T("Shuffler.Controls.DetailsHero");
        var setMeta = hero.Methods.First(x => x.Name == "SetMeta");
        int n = 0;
        foreach (var i in setMeta.Body.Instructions)
        {
            if (i.Operand as string == "WarningBrush") { i.Operand = "PrimaryBrush"; n++; }
            if (i.Operand as string == "InfoBrush") { i.Operand = "PrimaryBrush"; n++; }
        }
        L("SetMeta brush strings -> PrimaryBrush x" + n);

        var ins = setMeta.Body.Instructions.ToList();
        for (int i = 0; i + 2 < ins.Count; i++)
        {
            try
            {
                if (ShortInt(ins[i]) == 11 && ShortInt(ins[i + 1]) == 37 && ShortInt(ins[i + 2]) == 48)
                {
                    ins[i].OpCode = OpCodes.Ldc_I4; ins[i].Operand = 255;
                    ins[i + 1].OpCode = OpCodes.Ldc_I4; ins[i + 1].Operand = 255;
                    ins[i + 2].OpCode = OpCodes.Ldc_I4; ins[i + 2].Operand = 255;
                    L("InTheaters fg -> white at " + i);
                    break;
                }
            }
            catch { }
        }
        foreach (var i in ins)
            if (i.Operand is double d && Math.Abs(d - 8.0) < 0.001 && i.OpCode == OpCodes.Ldc_R8)
            {
                i.Operand = 20.0;
                L("InTheaters CornerRadius 8 -> 20");
                break;
            }

        var ctor = hero.FindConstructors().First();
        var cins = ctor.Body.Instructions;
        if (cins.Any(x => x.Operand as string != null && ((string)x.Operand).Contains("Boldonse")))
        {
            L("DetailsHero ctor already Boldonse - skipping ctor append");
            return;
        }
        var titleField = hero.Fields.First(f => f.Name == "TitleText");
        var readMoreField = hero.Fields.First(f => f.Name == "ReadMoreButton");
        var ffCtor = FindOperand(im => im.Name == ".ctor" && im.DeclaringType.Name == "FontFamily" && im.MethodSig != null && im.MethodSig.Params.Count == 1, "FontFamily(string)");
        var setFF = FindOperand(im => im.Name == "set_FontFamily" && im.DeclaringType.Name == "TextBlock", "TextBlock.set_FontFamily");
        var setFS = FindOperand(im => im.Name == "set_FontSize" && im.DeclaringType.Name == "TextBlock", "TextBlock.set_FontSize");
        var getCurrent = FindOperand(im => im.Name == "get_Current" && im.DeclaringType.Name == "Application", "Application.get_Current");
        var getResources = FindOperand(im => im.Name == "get_Resources" && im.DeclaringType.Name == "Application", "Application.get_Resources");
        var getItem = FindOperand(im => im.Name == "get_Item" && im.DeclaringType.Name == "ResourceDictionary", "ResourceDictionary.get_Item");
        var setFG = FindOperand(im => im.Name == "set_Foreground" && (im.DeclaringType.Name == "UIElement" || im.DeclaringType.Name == "Control"), "set_Foreground");
        object castBrush = null;
        for (int i = 0; i + 1 < setMeta.Body.Instructions.Count; i++)
        {
            if (setMeta.Body.Instructions[i].Operand is IMethod im && im.Name == "get_Item" &&
                setMeta.Body.Instructions[i + 1].OpCode == OpCodes.Castclass)
            { castBrush = setMeta.Body.Instructions[i + 1].Operand; break; }
        }
        if (castBrush == null) throw new Exception("castclass Brush not found");

        int retIdx = -1;
        for (int i = cins.Count - 1; i >= 0; i--) if (cins[i].OpCode == OpCodes.Ret) { retIdx = i; break; }
        var block = new List<Instruction> {
            Ins(OpCodes.Ldarg_0),
            Ins(OpCodes.Ldfld, titleField),
            Ins(OpCodes.Ldstr, "ms-appx:///Assets/Fonts/Boldonse.ttf#Boldonse"),
            Ins(OpCodes.Newobj, ffCtor),
            Ins(OpCodes.Callvirt, setFF),
            Ins(OpCodes.Ldarg_0),
            Ins(OpCodes.Ldfld, titleField),
            Ins(OpCodes.Ldc_R8, 32.0),
            Ins(OpCodes.Callvirt, setFS),
            Ins(OpCodes.Ldarg_0),
            Ins(OpCodes.Ldfld, readMoreField),
            Ins(OpCodes.Call, getCurrent),
            Ins(OpCodes.Callvirt, getResources),
            Ins(OpCodes.Ldstr, "PrimaryBrush"),
            Ins(OpCodes.Callvirt, getItem),
            Ins(OpCodes.Castclass, castBrush),
            Ins(OpCodes.Callvirt, setFG),
        };
        for (int k = 0; k < block.Count; k++) cins.Insert(retIdx + k, block[k]);
        L("DetailsHero ctor: Boldonse title 32 + red ReadMore");
    }

    static void RemoveWatchTogether(string pageType)
    {
        var page = T(pageType);
        int total = 0;
        foreach (var m in page.Methods)
        {
            if (!m.HasBody) continue;
            var ins = m.Body.Instructions;
            for (int i = 0; i < ins.Count; i++)
            {
                if (ins[i].Operand is IMethod im && im.Name == "WatchTogetherAction")
                {
                    int start = -1;
                    for (int j = i; j >= 0; j--)
                    {
                        if (ins[j].Operand is IMethod im2 && im2.Name == "get_Actions")
                        {
                            start = Math.Max(0, j - 2);
                            while (start < j && ins[start].OpCode != OpCodes.Ldarg_0 &&
                                   !(ins[start].Operand is IMethod imh && imh.Name == "get_Hero")) start++;
                            break;
                        }
                    }
                    int end = -1;
                    for (int j = i; j < ins.Count; j++)
                    {
                        if (ins[j].Operand is IMethod im3 && im3.Name == "Add" && im3.DeclaringType.Name == "UIElementCollection")
                        { end = j; break; }
                    }
                    if (start < 0 || end < 0) throw new Exception(pageType + "::" + m.Name + " range not found start=" + start + " end=" + end);
                    for (int j = start; j <= end; j++) { ins[j].OpCode = OpCodes.Nop; ins[j].Operand = null; }
                    L(pageType + "::" + m.Name + " WatchTogether statement nopped [" + start + ".." + end + "]");
                    total++;
                    break;
                }
            }
        }
        if (total == 0) L("WARN no WatchTogetherAction in " + pageType);
    }

    // Splash ProgressBar foreground -> PrimaryBrush (system accent otherwise leaks green).
    static void PatchProgressFg()
    {
        var li = T("Shuffler.Controls.LaunchIntro");
        var ctor = li.FindConstructors().First();
        var ins = ctor.Body.Instructions;
        int pbIdx = -1;
        for (int i = 0; i < ins.Count; i++)
            if (ins[i].OpCode == OpCodes.Newobj && ins[i].Operand is IMethod im && im.DeclaringType.Name == "ProgressBar")
            { pbIdx = i; break; }
        if (pbIdx < 0) { L("ProgressBar not found - skipped"); return; }
        // already foreground-patched?
        for (int i = pbIdx; i < ins.Count; i++)
            if (ins[i].Operand as string == "PrimaryBrush") { L("ProgressBar fg already set"); return; }
        int vaIdx = -1;
        for (int i = pbIdx; i < ins.Count; i++)
            if (ins[i].Operand is IMethod im && im.Name == "set_VerticalAlignment") { vaIdx = i; break; }
        if (vaIdx < 0) throw new Exception("ProgressBar set_VerticalAlignment not found");
        var getCurrent = FindOperand(im => im.Name == "get_Current" && im.DeclaringType.Name == "Application", "get_Current");
        var getResources = FindOperand(im => im.Name == "get_Resources" && im.DeclaringType.Name == "Application", "get_Resources");
        var getItem = FindOperand(im => im.Name == "get_Item" && im.DeclaringType.Name == "ResourceDictionary", "get_Item");
        var setFG = FindOperand(im => im.Name == "set_Foreground" && (im.DeclaringType.Name == "UIElement" || im.DeclaringType.Name == "Control"), "set_Foreground");
        var hero = T("Shuffler.Controls.DetailsHero");
        var setMeta = hero.Methods.First(x => x.Name == "SetMeta");
        object castBrush = null;
        for (int i = 0; i + 1 < setMeta.Body.Instructions.Count; i++)
            if (setMeta.Body.Instructions[i].Operand is IMethod im && im.Name == "get_Item" &&
                setMeta.Body.Instructions[i + 1].OpCode == OpCodes.Castclass)
            { castBrush = setMeta.Body.Instructions[i + 1].Operand; break; }
        var block = new List<Instruction> {
            Ins(OpCodes.Dup),
            Ins(OpCodes.Call, getCurrent),
            Ins(OpCodes.Callvirt, getResources),
            Ins(OpCodes.Ldstr, "PrimaryBrush"),
            Ins(OpCodes.Callvirt, getItem),
            Ins(OpCodes.Castclass, castBrush),
            Ins(OpCodes.Callvirt, setFG),
        };
        for (int k = 0; k < block.Count; k++) ins.Insert(vaIdx + 1 + k, block[k]);
        L("Splash ProgressBar fg -> PrimaryBrush");
    }

    static void Main(string[] args)
    {
        string dir = args.Length > 0 ? args[0] : ".";
        string suffix = args.Length > 1 ? args[1] : ".detail";
        mod = ModuleDefMD.Load(System.IO.Path.Combine(dir, "shuffler.dll"));
        PatchDetailsHero();
        if (!args.Any(a => a == "nofg")) PatchProgressFg(); else L("ProgressFg SKIPPED");
        RemoveWatchTogether("Shuffler.Pages.MovieDetailsPage");
        RemoveWatchTogether("Shuffler.Pages.SeriesDetailsPage");
        RemoveWatchTogether("Shuffler.Pages.AnimeDetailsPage");
        var opts = new dnlib.DotNet.Writer.ModuleWriterOptions(mod);
        opts.MetadataOptions.Flags |= dnlib.DotNet.Writer.MetadataFlags.KeepOldMaxStack;
        mod.Write(System.IO.Path.Combine(dir, "shuffler.dll" + suffix), opts);
        L("WROTE shuffler.dll" + suffix);
    }
}
