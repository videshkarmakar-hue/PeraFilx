using System;
using System.Collections.Generic;
using System.Linq;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

class ThemeUpdatePatch
{
    static ModuleDef mod;
    static string dir2 = ".";
    static List<string> log = new List<string>();
    static void L(string s) { Console.WriteLine(s); log.Add(s); }

    static TypeDef T(string fullName)
    {
        var t = mod.GetTypes().FirstOrDefault(x => x.FullName == fullName);
        if (t == null) throw new Exception("TYPE NOT FOUND " + fullName);
        return t;
    }
    static MethodDef M(string typeName, string methodName)
    {
        var t = T(typeName);
        var m = t.Methods.FirstOrDefault(x => x.Name == methodName);
        if (m == null) throw new Exception("METHOD NOT FOUND " + typeName + "::" + methodName);
        return m;
    }
    static TypeRef FindTypeRef(string fullName)
    {
        foreach (var tr in mod.GetTypeRefs()) if (tr.FullName == fullName) return tr;
        throw new Exception("TYPEREF NOT FOUND " + fullName);
    }
    static Instruction Ins(OpCode op, object operand = null)
    {
        return operand == null ? Instruction.Create(op) : new Instruction(op, operand);
    }
    static Instruction Clone(Instruction i, Dictionary<Instruction, Instruction> map)
    {
        object operand = i.Operand;
        var ti = operand as Instruction;
        Instruction c;
        if (ti != null && map.TryGetValue(ti, out var mapped)) operand = mapped;
        else if (operand is Instruction[] arr)
        {
            var na = new Instruction[arr.Length];
            for (int k = 0; k < arr.Length; k++) na[k] = map.TryGetValue(arr[k], out var mm) ? mm : arr[k];
            operand = na;
        }
        c = new Instruction(i.OpCode, operand);
        c.SequencePoint = i.SequencePoint;
        map[i] = c;
        return c;
    }
    static List<Instruction> CloneBlock(IEnumerable<Instruction> src)
    {
        var map = new Dictionary<Instruction, Instruction>();
        var list = src.ToList();
        // pre-create so branch targets resolve
        foreach (var i in list) { var c = new Instruction(i.OpCode); c.SequencePoint = i.SequencePoint; map[i] = c; }
        for (int k = 0; k < list.Count; k++)
        {
            var i = list[k]; var c = map[i];
            object operand = i.Operand;
            if (operand is Instruction ti && map.TryGetValue(ti, out var mm)) operand = mm;
            else if (operand is Instruction[] arr)
            {
                var na = new Instruction[arr.Length];
                for (int j = 0; j < arr.Length; j++) na[j] = map.TryGetValue(arr[j], out var m2) ? m2 : arr[j];
                operand = na;
            }
            c.Operand = operand;
        }
        return list.Select(i => map[i]).ToList();
    }
    static int ShortInt(Instruction i)
    {
        if (i.OpCode == OpCodes.Ldc_I4 || i.OpCode == OpCodes.Ldc_I4_S)
        {
            try { return Convert.ToInt32(i.Operand); } catch { }
        }
        if (i.Operand is int n) return n;
        if (i.OpCode == OpCodes.Ldc_I4_0) return 0;
        if (i.OpCode == OpCodes.Ldc_I4_1) return 1;
        if (i.OpCode == OpCodes.Ldc_I4_2) return 2;
        if (i.OpCode == OpCodes.Ldc_I4_3) return 3;
        if (i.OpCode == OpCodes.Ldc_I4_4) return 4;
        if (i.OpCode == OpCodes.Ldc_I4_5) return 5;
        if (i.OpCode == OpCodes.Ldc_I4_6) return 6;
        if (i.OpCode == OpCodes.Ldc_I4_7) return 7;
        if (i.OpCode == OpCodes.Ldc_I4_8) return 8;
        if (i.OpCode == OpCodes.Ldc_I4_M1) return -1;
        throw new Exception("Not an int instr: " + i);
    }
    static void SetLdcI4(Instruction ins, int v)
    {
        ins.OpCode = OpCodes.Ldc_I4;
        ins.Operand = v;
    }

    static void BodyRet(MethodDef m, string value)
    {
        m.Body.Instructions.Clear();
        m.Body.Instructions.Add(Ins(OpCodes.Ldstr, value));
        m.Body.Instructions.Add(Ins(OpCodes.Ret));
        m.Body.Variables.Clear(); m.Body.InitLocals = false; m.Body.MaxStack = 1;
    }

    // ---------- Core: ThemeStudio palette ----------
    static void PatchCore(string dir, string suffix, string version)
    {
        mod = ModuleDefMD.Load(System.IO.Path.Combine(dir, "Shuffler.Core.dll"));
        var map = new Dictionary<string, string> {
            { "#38E07B", "#D7263D" }, { "#38e07b", "#D7263D" },
            { "#122118", "#FFFFFF" },
            { "#121212", "#1B1B1B" }, { "#1E1E1E", "#212121" }, { "#2D2D2D", "#2A2A2A" },
            { "#0F0F0F", "#141414" }, { "#161616", "#1B1B1B" },
            { "#000000", "#1B1B1B" }, { "#0E0E0E", "#212121" }, { "#1A1A1A", "#2A2A2A" }, { "#050505", "#141414" },
            { "#0D1117", "#1B1B1B" }, { "#161B22", "#212121" }, { "#242C38", "#2A2A2A" }, { "#0A0E13", "#141414" }, { "#111720", "#1B1B1B" },
            { "#15110F", "#1B1B1B" }, { "#211B18", "#212121" }, { "#332A25", "#2A2A2A" }, { "#110E0C", "#141414" }, { "#1A1512", "#1B1B1B" },
            { "#4FC3F7", "#D7263D" }, { "#3DDCC4", "#D7263D" }, { "#FFC83D", "#D7263D" }, { "#FF8A3D", "#D7263D" },
            { "#FF7AA2", "#D7263D" }, { "#8C9EFF", "#D7263D" }, { "#D6D6D6", "#D7263D" },
        };
        int n = 0;
        var ts = T("Shuffler.Core.Presentation.ThemeStudio");
        foreach (var meth in ts.Methods)
        {
            if (!meth.HasBody) continue;
            foreach (var i in meth.Body.Instructions)
                if (i.Operand is string s && map.TryGetValue(s, out var r)) { i.Operand = r; n++; }
        }
        foreach (var f in ts.Fields)
            if (f.HasConstant && f.Constant.Value is string s && map.TryGetValue(s, out var r)) { f.Constant.Value = r; n++; }
        L("Core ThemeStudio palette strings replaced: " + n);

        // Force dark theme mode
        try { BodyRet(M("Shuffler.Core.Settings.AppSettings", "get_ThemeMode"), "dark"); L("Core ThemeMode forced dark"); }
        catch (Exception ex) { L("ThemeMode patch skipped: " + ex.Message); }

        if (!string.IsNullOrEmpty(version))
        {
            try { mod.Assembly.Version = new Version(version); L("Core assembly version -> " + version); } catch (Exception ex) { L("Core asm ver: " + ex.Message); }
        }
        mod.Write(System.IO.Path.Combine(dir, "Shuffler.Core.dll" + suffix));
        L("WROTE Shuffler.Core.dll" + suffix);
    }

    // ---------- Shuffler: Accent statics (Violet -> red shades, DarkBackground -> #1B1B1B) ----------
    static void ReplaceColorSeq(List<Instruction> ins, int a, int r, int g, int b, int nr, int ng, int nb, string label)
    {
        for (int i = 0; i + 3 < ins.Count; i++)
        {
            try
            {
                if (ShortInt(ins[i]) == a && ShortInt(ins[i + 1]) == r && ShortInt(ins[i + 2]) == g && ShortInt(ins[i + 3]) == b)
                {
                    SetLdcI4(ins[i + 1], nr); SetLdcI4(ins[i + 2], ng); SetLdcI4(ins[i + 3], nb);
                    L("Accent color " + label + " (" + r + "," + g + "," + b + ") -> (" + nr + "," + ng + "," + nb + ")");
                    return;
                }
            }
            catch { }
        }
        L("WARN color seq not found: " + label);
    }

    static void PatchAccentStatics()
    {
        var t = T("Shuffler.Theme.Accent");
        var cctor = t.Methods.FirstOrDefault(x => x.Name == ".cctor");
        if (cctor == null || !cctor.HasBody) { L("Accent cctor not found"); return; }
        var ins = cctor.Body.Instructions.ToList();
        ReplaceColorSeq(ins, 255, 56, 224, 123, 215, 38, 61, "Green");
        ReplaceColorSeq(ins, 255, 42, 181, 102, 183, 28, 49, "GreenDark");
        ReplaceColorSeq(ins, 255, 79, 232, 144, 232, 74, 95, "GreenLight");
        ReplaceColorSeq(ins, 255, 31, 138, 78, 160, 22, 42, "GreenDarker");
        ReplaceColorSeq(ins, 255, 176, 38, 255, 215, 38, 61, "Violet");
        ReplaceColorSeq(ins, 255, 122, 26, 170, 183, 28, 49, "VioletDark");
        ReplaceColorSeq(ins, 255, 217, 130, 255, 232, 74, 95, "VioletLight");
        ReplaceColorSeq(ins, 255, 90, 19, 128, 160, 22, 42, "VioletDarker");
        ReplaceColorSeq(ins, 255, 18, 18, 18, 27, 27, 27, "DarkBackground");
    }

    static void PatchBrandAvatar()
    {
        var t = mod.GetTypes().FirstOrDefault(x => x.FullName == "Shuffler.Controls.BrandAvatar");
        if (t == null) return;
        foreach (var meth in t.Methods)
        {
            if (!meth.HasBody) continue;
            var ins = meth.Body.Instructions.ToList();
            ReplaceColorSeq(ins, 255, 56, 224, 123, 215, 38, 61, "BrandAvatar green1");
            ReplaceColorSeq(ins, 255, 18, 33, 24, 27, 27, 27, "BrandAvatar darkgreen");
            ReplaceColorSeq(ins, 255, 176, 38, 255, 215, 38, 61, "BrandAvatar violet");
        }
    }

    // Remove ToBase early-return "if Same(_base, Green) return color;" -> Pop the bool, fall through to remap.
    static void PatchToBase()
    {
        var t = T("Shuffler.Theme.Accent");
        var m = t.Methods.FirstOrDefault(x => x.Name == "ToBase");
        if (m == null || !m.HasBody) { L("ToBase not found"); return; }
        var ins = m.Body.Instructions;
        for (int i = 0; i + 1 < ins.Count; i++)
        {
            if (ins[i].Operand is IMethod im && im.Name == "Same" &&
                (ins[i + 1].OpCode == OpCodes.Brtrue_S || ins[i + 1].OpCode == OpCodes.Brtrue))
            {
                ins[i + 1].OpCode = OpCodes.Pop;
                ins[i + 1].Operand = null;
                L("ToBase early-return removed");
                return;
            }
        }
        L("WARN ToBase pattern not found");
    }

    // Call SupporterService.ApplyLook() at end of MainWindow.ApplyTheme (startup theme application).
    static void PatchApplyTheme()
    {
        var mw = T("Shuffler.MainWindow");
        var m = mw.Methods.FirstOrDefault(x => x.Name == "ApplyTheme");
        if (m == null || !m.HasBody) { L("ApplyTheme not found"); return; }
        var ins = m.Body.Instructions;
        if (ins.Any(x => x.Operand is IMethod im && im.Name == "ApplyLook")) { L("ApplyTheme already calls ApplyLook"); return; }
        IMethod getSupporter = null;
        foreach (var t in mod.GetTypes()) foreach (var mm in t.Methods)
            if (mm.Name == "get_Supporter") { getSupporter = mm; break; }
        if (getSupporter == null) foreach (var mr in mod.GetMemberRefs()) if (mr.Name == "get_Supporter") { getSupporter = mr; break; }
        var suppType = T("Shuffler.Services.SupporterService");
        var applyLook = suppType.Methods.First(x => x.Name == "ApplyLook");
        if (getSupporter == null) throw new Exception("get_Supporter not found");
        int retIdx = -1;
        for (int i = ins.Count - 1; i >= 0; i--) if (ins[i].OpCode == OpCodes.Ret) { retIdx = i; break; }
        if (retIdx < 0) throw new Exception("ApplyTheme ret not found");
        ins.Insert(retIdx, Ins(OpCodes.Call, getSupporter));
        ins.Insert(retIdx + 1, Ins(OpCodes.Callvirt, applyLook));
        L("ApplyTheme -> ApplyLook appended");
    }

    // Force every accent-derived framework brush onto the PeraFlix red (no system/green accent leaks).
    static void PatchIsGreenish()
    {
        var t = T("Shuffler.Theme.Accent");
        var m = t.Methods.FirstOrDefault(x => x.Name == "IsGreenish");
        if (m == null || !m.HasBody) { L("IsGreenish not found"); return; }
        m.Body.Instructions.Clear();
        m.Body.Instructions.Add(Ins(OpCodes.Ldc_I4_1));
        m.Body.Instructions.Add(Ins(OpCodes.Ret));
        m.Body.Variables.Clear(); m.Body.InitLocals = false; m.Body.MaxStack = 1;
        L("IsGreenish -> true (all accent brushes remap to Secondary)");
    }

    // ---------- ApplyLook rewrite ----------
    static void PatchApplyLook()
    {
        var supp = T("Shuffler.Services.SupporterService");
        var m = supp.Methods.First(x => x.Name == "ApplyLook");
        var accent = T("Shuffler.Theme.Accent");
        var configure = accent.Methods.First(x => x.Name == "Configure");
        var configureAnime = accent.Methods.First(x => x.Name == "ConfigureAnime");
        var tsRef = FindTypeRef("Shuffler.Core.Presentation.ThemeStudio");
        IField greenField = null, classicField = null;
        // Preferred: import Green/Classic field refs directly from Shuffler.Core.dll in the same folder
        // (always present; produces correctly-scoped MemberRefs). Fallback: pristine shuffler binary.
        try
        {
            var corePath = System.IO.Path.Combine(dir2, "Shuffler.Core.dll");
            if (System.IO.File.Exists(corePath))
            {
                var coreMod = ModuleDefMD.Load(corePath);
                var tsDef = coreMod.GetTypes().First(x => x.FullName == "Shuffler.Core.Presentation.ThemeStudio");
                greenField = mod.Import(tsDef.Fields.First(f => f.Name == "Green"));
                classicField = mod.Import(tsDef.Fields.First(f => f.Name == "Classic"));
                L("ApplyLook field refs imported from Shuffler.Core.dll");
            }
        }
        catch (Exception ex) { L("Core field import failed: " + ex.Message); greenField = null; classicField = null; }
        // Import the original field refs from the pristine binary (correct sigs guaranteed).
        string[] cand = new string[] {
            System.IO.Path.Combine(dir2, "..", "backup_original", "shuffler.dll"),
            @"C:\Users\vides\AppData\Local\Temp\opencode\perafilx_work\backup_original\shuffler.dll",
        };
        foreach (var p in cand)
        {
            if (greenField != null && classicField != null) break;
            try
            {
                if (!System.IO.File.Exists(p)) continue;
                var bmod = ModuleDefMD.Load(p);
                var bt = bmod.GetTypes().First(x => x.FullName == "Shuffler.Services.SupporterService");
                var bm = bt.Methods.First(x => x.Name == "ApplyLook");
                foreach (var bi in bm.Body.Instructions)
                {
                    if (bi.Operand is IField bf && bf.Name == "Green") greenField = mod.Import(bf);
                    if (bi.Operand is IField bf2 && bf2.Name == "Classic") classicField = mod.Import(bf2);
                }
                if (greenField != null && classicField != null) { L("ApplyLook field refs imported from pristine binary"); break; }
            }
            catch (Exception ex) { L("field import attempt failed: " + ex.Message); }
        }
        if (greenField == null) greenField = (IField)new MemberRefUser(mod, "Green", new FieldSig(new ValueTypeSig(tsRef)), tsRef);
        if (classicField == null) classicField = (IField)new MemberRefUser(mod, "Classic", new FieldSig(new ClassSig(tsRef)), tsRef);
        var ins = m.Body.Instructions;
        ins.Clear();
        // NOTE: no ConfigureAnime(null) call - Purple* statics already initialise from the (now red) Violet values.
        ins.Add(Ins(OpCodes.Ldsfld, greenField));
        ins.Add(Ins(OpCodes.Ldsfld, classicField));
        ins.Add(Ins(OpCodes.Call, configure));
        // Force focused-control accent brushes to Secondary (system accent must not leak as a 3rd colour).
        if (false) try
        {
            var brushHelper = accent.Methods.First(x => x.Name == "Brush");
            IMethod fromArgb = null, setColor = null;
            foreach (var mr in mod.GetMemberRefs())
            {
                if (fromArgb == null && mr.Name == "FromArgb" && mr.DeclaringType.FullName == "Windows.UI.Color") fromArgb = mr;
                if (setColor == null && mr.Name == "set_Color" && mr.DeclaringType.Name == "SolidColorBrush") setColor = mr;
            }
            if (fromArgb != null && setColor != null)
            {
                foreach (var key in new string[] { "TextControlBorderBrushFocused", "FocusStrokeColorOuterBrush", "AccentTextFillColorPrimaryBrush", "TextControlBorderBrushPointerOver" })
                {
                    ins.Add(Ins(OpCodes.Ldstr, key));
                    ins.Add(Ins(OpCodes.Call, brushHelper));
                    ins.Add(Ins(OpCodes.Ldc_I4, 255));
                    ins.Add(Ins(OpCodes.Ldc_I4, 215));
                    ins.Add(Ins(OpCodes.Ldc_I4, 38));
                    ins.Add(Ins(OpCodes.Ldc_I4, 61));
                    ins.Add(Ins(OpCodes.Call, fromArgb));
                    ins.Add(Ins(OpCodes.Callvirt, setColor));
                }
                L("ApplyLook focus brushes forced to Secondary");
            }
            else L("WARN FromArgb/set_Color not found: " + (fromArgb != null) + "/" + (setColor != null));
        }
        catch (Exception ex) { L("focus brush patch skipped: " + ex.Message); }
        ins.Add(Ins(OpCodes.Ret));
        m.Body.Variables.Clear(); m.Body.InitLocals = false; m.Body.MaxStack = 8;
        L("ApplyLook -> forced PeraFlix theme (D7263D / 1B1B1B)");
    }

    // ---------- String colour scrub ----------
    static void PatchColorStrings()
    {
        var map = new Dictionary<string, string> {
            { "#38E07B", "#D7263D" }, { "#38e07b", "#D7263D" },
            { "#9938E07B", "#99D7263D" }, { "#9938e07b", "#99D7263D" },
            { "#0B0D0C", "#1B1B1B" }, { "#000000", "#1B1B1B" },
        };
        int n = 0;
        foreach (var t in mod.GetTypes())
            foreach (var meth in t.Methods)
            {
                if (!meth.HasBody) continue;
                foreach (var i in meth.Body.Instructions)
                    if (i.Operand is string s && map.TryGetValue(s, out var r)) { i.Operand = r; n++; }
            }
        L("Color strings replaced: " + n);
    }

    // ---------- Settings Registry: add appUpdate entry (category 7) ----------
    static void PatchRegistry()
    {
        var sp = T("Shuffler.Pages.SettingsPage");
        var cctor = sp.Methods.First(x => x.Name == ".cctor");
        var list = cctor.Body.Instructions;
        int newArrIdx = -1;
        for (int i = 0; i < list.Count; i++)
            if (list[i].OpCode == OpCodes.Newarr && list[i].Operand is IType it && it.FullName.Contains("Entry")) { newArrIdx = i; break; }
        if (newArrIdx < 0) throw new Exception("Registry newarr not found");
        int stsfldIdx = -1;
        for (int i = newArrIdx; i < list.Count; i++)
            if (list[i].OpCode == OpCodes.Stsfld && list[i].Operand is IField f && f.Name == "Registry") { stsfldIdx = i; break; }
        if (stsfldIdx < 0) throw new Exception("Registry stsfld not found");

        var blocks = new List<List<Instruction>>();
        int start = newArrIdx + 1;
        for (int i = newArrIdx + 1; i <= stsfldIdx; i++)
        {
            bool isEntryCtor = i < stsfldIdx && list[i].OpCode == OpCodes.Newobj &&
                list[i].Operand is IMethod cm2 && cm2.DeclaringType.Name == "Entry";
            if (!isEntryCtor) continue;
            int end = i + 1;
            var b = list.Skip(start).Take(end - start + 1).ToList();
            blocks.Add(b);
            start = end + 1;
        }
        bool already = blocks.Any(b => b.Any(x => x.Operand as string == "appUpdate"));
        if (already) { L("Registry appUpdate already present"); return; }
        var srcBlock = blocks.FirstOrDefault(b => b.Any(x => x.Operand as string == "notifications"));
        if (srcBlock == null) srcBlock = blocks[blocks.Count - 1];
        var clone = CloneBlock(srcBlock);
        // first ldstr = key
        foreach (var i in clone) if (i.Operand as string == "notifications") { i.Operand = "appUpdate"; break; }
        // keywords (after key): notification->update, alert->version
        int kwDone = 0;
        foreach (var i in clone)
        {
            if (i.Operand as string == "notification") { i.Operand = "update"; kwDone++; }
            else if (i.Operand as string == "alert") { i.Operand = "version"; kwDone++; }
        }
        // category ldc is two instructions before the G(glyph) call: [ldc category][ldc glyphId][call G][newobj Entry]
        for (int i = 2; i < clone.Count; i++)
        {
            if (clone[i].Operand is IMethod im && im.Name == "G")
            {
                try { SetLdcI4(clone[i - 2], 7); } catch { }
                break;
            }
        }
        blocks.Add(clone);
        var prefix = new List<Instruction>();
        prefix.Add(Ins(OpCodes.Ldc_I4, blocks.Count));
        prefix.Add(Ins(OpCodes.Newarr, list[newArrIdx].Operand));
        for (int k = 0; k < blocks.Count; k++)
        {
            var b = blocks[k];
            SetLdcI4(b[1], k);
            prefix.AddRange(b);
        }
        var rest = list.Skip(stsfldIdx).ToList();
        list.Clear();
        foreach (var i in prefix) list.Add(i);
        foreach (var i in rest) list.Add(i);
        L("Registry: appUpdate entry added (total " + blocks.Count + ")");
    }

    // ---------- BuildCategories: add category 7 tuple ----------
    static void PatchBuildCategories()
    {
        var m = M("Shuffler.Pages.SettingsPage", "BuildCategories");
        var list = m.Body.Instructions;
        // already patched?
        if (list.Any(x => x.Operand as string == "updateSection")) { L("BuildCategories already has Update"); return; }
        int newArrIdx = -1;
        for (int i = 0; i < list.Count; i++)
            if (list[i].OpCode == OpCodes.Newarr && list[i].Operand is IType it2 && it2.FullName.StartsWith("System.ValueTuple`3")) { newArrIdx = i; break; }
        if (newArrIdx < 0) throw new Exception("BuildCategories newarr not found");
        int afterIdx = -1;
        for (int i = newArrIdx + 1; i < list.Count; i++)
            if (list[i].OpCode == OpCodes.Ldarg_0 && i + 1 < list.Count && list[i + 1].OpCode == OpCodes.Ldfld &&
                ((IField)list[i + 1].Operand).Name == "Categories") { afterIdx = i; break; }
        if (afterIdx < 0) throw new Exception("BuildCategories Categories.Children not found");

        var blocks = new List<List<Instruction>>();
        List<Instruction> cur = null;
        for (int i = newArrIdx + 1; i < afterIdx; i++)
        {
            var ins = list[i];
            if (ins.OpCode == OpCodes.Dup && cur == null) { cur = new List<Instruction> { ins }; continue; }
            if (cur == null) throw new Exception("Unexpected ins in BuildCategories: " + ins);
            cur.Add(ins);
            if (ins.OpCode == OpCodes.Stelem && cur.Any(x => x.OpCode == OpCodes.Newobj &&
                x.Operand is IMethod cm2 && cm2.DeclaringType.Name.StartsWith("ValueTuple")))
            { blocks.Add(cur); cur = null; }
        }
        // clone General block (contains generalSection)
        var src = blocks.FirstOrDefault(b => b.Any(x => x.Operand as string == "generalSection")) ?? blocks[blocks.Count - 1];
        var clone = CloneBlock(src);
        foreach (var i in clone) if (i.Operand as string == "generalSection") i.Operand = "updateSection";
        // category ldc inside clone: tuple ctor first int arg; find ldc.i4.6 -> 7
        foreach (var i in clone) { try { if (ShortInt(i) == 6) { SetLdcI4(i, 7); break; } } catch { } }
        blocks.Add(clone);
        // array size: instruction before newarr is ldc.i4 N
        SetLdcI4(list[newArrIdx - 1], blocks.Count);
        // renumber stelem indices: b[1] is ldc.i4.<index>
        for (int k = 0; k < blocks.Count; k++) SetLdcI4(blocks[k][1], k);
        var prefix = list.Take(newArrIdx + 1).ToList();
        var rest = list.Skip(afterIdx).ToList();
        // retarget branches in rest into removed prefix -> first rest instr
        var removed = new HashSet<Instruction>(list.Skip(newArrIdx + 1).Take(afterIdx - (newArrIdx + 1)));
        foreach (var i in rest)
        {
            if (i.Operand is Instruction t && removed.Contains(t)) i.Operand = rest[0];
        }
        list.Clear();
        foreach (var i in prefix) list.Add(i);
        foreach (var b in blocks) foreach (var i in b) list.Add(i);
        foreach (var i in rest) list.Add(i);
        L("BuildCategories: Update category added (total " + blocks.Count + ")");
    }

    // ---------- Support() -> Update section + LaunchUpdater ----------
    static IMethod FindBcl(string typeFullName, string name, int paramCount)
    {
        foreach (var mr in mod.GetMemberRefs())
            if (mr.Name == name && mr.DeclaringType.FullName == typeFullName && mr.MethodSig != null && mr.MethodSig.Params.Count == paramCount)
                return mr;
        return null;
    }
    static IMethod BclMethod(string typeFullName, string name, TypeSig ret, params TypeSig[] ps)
    {
        var f = FindBcl(typeFullName, name, ps.Length);
        if (f != null) return f;
        var tr = FindTypeRef(typeFullName);
        return new MemberRefUser(mod, name, MethodSig.CreateStatic(ret, ps), tr);
    }
    // Path.Combine(AppContext.BaseDirectory, fileName)
    static List<Instruction> UpdaterPathIns(string fileName)
    {
        var getBase = BclMethod("System.AppContext", "get_BaseDirectory", mod.CorLibTypes.String);
        var combine = BclMethod("System.IO.Path", "Combine", mod.CorLibTypes.String, mod.CorLibTypes.String, mod.CorLibTypes.String);
        return new List<Instruction> {
            Ins(OpCodes.Call, getBase),
            Ins(OpCodes.Ldstr, fileName),
            Ins(OpCodes.Call, combine),
        };
    }

    static MethodDef AddLaunchUpdater(TypeDef sp, IMethod assetMethod)
    {
        var existing = sp.Methods.FirstOrDefault(x => x.Name == "LaunchUpdater");
        if (existing != null) return existing;
        var m = new MethodDefUser("LaunchUpdater",
            MethodSig.CreateInstance(mod.CorLibTypes.Void),
            MethodImplAttributes.IL | MethodImplAttributes.Managed,
            MethodAttributes.Private | MethodAttributes.HideBySig);
        sp.Methods.Add(m);
        var body = new CilBody();
        m.Body = body;
        foreach (var i in UpdaterPathIns("PeraFilxUpdater.exe")) body.Instructions.Add(i);
        // Process.Start(string)
        IMethod startMethod = null;
        foreach (var mr in mod.GetMemberRefs())
            if (mr.Name == "Start" && mr.DeclaringType.FullName == "System.Diagnostics.Process" && mr.MethodSig != null && mr.MethodSig.Params.Count == 1 && mr.MethodSig.Params[0].FullName == "System.String")
            { startMethod = mr; break; }
        if (startMethod == null)
        {
            var procRef = FindTypeRef("System.Diagnostics.Process");
            startMethod = new MemberRefUser(mod, "Start",
                MethodSig.CreateStatic(mod.CorLibTypes.Boolean/*placeholder replaced below*/, mod.CorLibTypes.String), procRef);
            // fix return type to Process
            ((MethodSig)startMethod.MethodSig).RetType = new ClassSig(procRef);
        }
        body.Instructions.Add(Ins(OpCodes.Call, startMethod));
        body.Instructions.Add(Ins(OpCodes.Pop));
        var ret = Ins(OpCodes.Ret);
        body.Instructions.Add(ret);
        body.Variables.Clear(); body.InitLocals = false; body.MaxStack = 4;
        // No EH handler (handler-free pattern verified in the startup gate).
        // Guard with File.Exists via a string local inserted before Start.
        var pathLocal2 = new Local(mod.CorLibTypes.String);
        body.Variables.Add(pathLocal2);
        body.InitLocals = true;
        // current layout: [0..2]=path ins, [3]=Call Start, [4]=Pop, [5]=Ret
        body.Instructions.Insert(3, Ins(OpCodes.Stloc, pathLocal2));
        body.Instructions.Insert(4, Ins(OpCodes.Ldloc, pathLocal2));
        body.Instructions.Insert(5, Ins(OpCodes.Call, BclMethod("System.IO.File", "Exists", mod.CorLibTypes.Boolean, mod.CorLibTypes.String)));
        body.Instructions.Insert(6, Ins(OpCodes.Brfalse_S, ret));
        body.Instructions.Insert(7, Ins(OpCodes.Ldloc, pathLocal2));
        L("LaunchUpdater method added");
        return m;
    }

    static void PatchSupport()
    {
        var sp = T("Shuffler.Pages.SettingsPage");
        var support = sp.Methods.First(x => x.Name == "Support");
        var old = support.Body.Instructions.ToList();
        if (old.Any(x => x.Operand as string == "updateSection")) { L("Support already Update section"); return; }
        // harvest operands from module (Support() body was previously redirected, so search globally)
        IMethod getItem = null, getChildren = null, addChild = null, actionCtor = null;
        foreach (var mr in mod.GetMemberRefs())
        {
            if (getItem == null && mr.Name == "get_Item" && mr.DeclaringType.Name == "Localizer") getItem = mr;
            if (getChildren == null && mr.Name == "get_Children" && mr.DeclaringType.Name == "Panel") getChildren = mr;
            if (addChild == null && mr.Name == "Add" && mr.DeclaringType.Name == "UIElementCollection") addChild = mr;
            if (actionCtor == null && mr.Name == ".ctor" && mr.DeclaringType.FullName == "System.Action") actionCtor = mr;
        }
        if (getItem == null || getChildren == null || addChild == null || actionCtor == null)
            throw new Exception("harvest failed getItem=" + (getItem != null) + " getChildren=" + (getChildren != null) + " add=" + (addChild != null) + " action=" + (actionCtor != null));
        IField bodyField = sp.Fields.First(x => x.Name == "Body");
        var gCall = sp.Methods.First(x => x.Name == "G");
        // AppPaths.Asset
        IMethod assetMethod = null;
        var appPaths = T("Shuffler.AppPaths");
        assetMethod = appPaths.Methods.First(x => x.Name == "Asset");
        var launch = AddLaunchUpdater(sp, assetMethod);
        var heading = sp.Methods.First(x => x.Name == "Heading");
        var navRow = sp.Methods.First(x => x.Name == "NavRow");
        List<Instruction> footer = null; // minimalist section: no footer

        var ins = support.Body.Instructions;
        ins.Clear();
        // Heading(localizer["updateSection"])
        ins.Add(Ins(OpCodes.Ldarg_0));
        ins.Add(Ins(OpCodes.Call, GetLocalizerMethod(sp, old)));
        ins.Add(Ins(OpCodes.Ldstr, "updateSection"));
        ins.Add(Ins(OpCodes.Callvirt, getItem));
        ins.Add(Ins(OpCodes.Ldc_I4_0));
        ins.Add(Ins(OpCodes.Call, heading));
        // Body.Children.Add(NavRow(G(57598), localizer["appUpdate"], localizer["appUpdateDesc"], delegate LaunchUpdater, false))
        ins.Add(Ins(OpCodes.Ldarg_0));
        ins.Add(Ins(OpCodes.Ldfld, bodyField));
        ins.Add(Ins(OpCodes.Callvirt, getChildren));
        ins.Add(Ins(OpCodes.Ldarg_0));
        ins.Add(Ins(OpCodes.Ldc_I4, 57598));
        ins.Add(Ins(OpCodes.Call, gCall));
        ins.Add(Ins(OpCodes.Call, GetLocalizerMethod(sp, old)));
        ins.Add(Ins(OpCodes.Ldstr, "appUpdate"));
        ins.Add(Ins(OpCodes.Callvirt, getItem));
        ins.Add(Ins(OpCodes.Call, GetLocalizerMethod(sp, old)));
        ins.Add(Ins(OpCodes.Ldstr, "appUpdateDesc"));
        ins.Add(Ins(OpCodes.Callvirt, getItem));
        ins.Add(Ins(OpCodes.Ldarg_0));
        ins.Add(Ins(OpCodes.Ldftn, launch));
        ins.Add(Ins(OpCodes.Newobj, actionCtor));
        ins.Add(Ins(OpCodes.Ldc_I4_0));
        ins.Add(Ins(OpCodes.Call, navRow));
        ins.Add(Ins(OpCodes.Callvirt, addChild));
        if (footer != null) foreach (var f in footer) ins.Add(f);
        ins.Add(Ins(OpCodes.Ret));
        support.Body.Variables.Clear(); support.Body.InitLocals = false; support.Body.MaxStack = 8;
        L("Support() -> Update section");
    }

    static IMethod GetLocalizerMethod(TypeDef sp, List<Instruction> old)
    {
        var m = old.Select(i => i.Operand as IMethod).FirstOrDefault(x => x != null && x.Name == "get_Localizer");
        if (m != null) return m;
        foreach (var t in mod.GetTypes())
            foreach (var mm in t.Methods)
                if (mm.Name == "get_Localizer") return mm;
        foreach (var mr in mod.GetMemberRefs())
            if (mr.Name == "get_Localizer") return mr;
        throw new Exception("get_Localizer not found");
    }

    // ---------- MainWindow startup gate ----------
    static bool NoGate = false;
    static void PatchMainGate()
    {
        if (NoGate) { L("MainWindow gate SKIPPED (nogate)"); return; }
        var mw = T("Shuffler.MainWindow");
        var ctor = mw.FindConstructors().First();
        var insList = ctor.Body.Instructions;
        if (insList.Any(x => x.Operand as string == "--gate")) { L("MainWindow gate already present"); return; }
        int retIdx = -1;
        for (int i = insList.Count - 1; i >= 0; i--) if (insList[i].OpCode == OpCodes.Ret) { retIdx = i; break; }
        if (retIdx < 0) throw new Exception("MainWindow ret not found");
        // harvest AppPaths.Asset operand from ctor (SetIcon call)
        IMethod asset = null;
        foreach (var i in insList) if (i.Operand is IMethod im && im.Name == "Asset" && im.DeclaringType.Name == "AppPaths") { asset = im; break; }
        if (asset == null) { L("WARN Asset not found in MainWindow ctor"); return; }
        // Process.Start(string,string), WaitForExit, get_ExitCode
        IMethod pStart2 = null, pWait = null, pExitCode = null;
        foreach (var mr in mod.GetMemberRefs())
        {
            if (mr.DeclaringType.FullName != "System.Diagnostics.Process") continue;
            if (mr.Name == "Start" && mr.MethodSig != null && mr.MethodSig.Params.Count == 2) pStart2 = mr;
            if (mr.Name == "WaitForExit" && mr.MethodSig != null && mr.MethodSig.Params.Count == 0) pWait = mr;
            if (mr.Name == "get_ExitCode") pExitCode = mr;
        }
        TypeRef procRef = FindTypeRef("System.Diagnostics.Process");
        if (pStart2 == null) { pStart2 = new MemberRefUser(mod, "Start", MethodSig.CreateStatic(new ClassSig(procRef), mod.CorLibTypes.String, mod.CorLibTypes.String), procRef); }
        if (pWait == null) { pWait = new MemberRefUser(mod, "WaitForExit", MethodSig.CreateInstance(mod.CorLibTypes.Void), procRef); }
        if (pExitCode == null) { pExitCode = new MemberRefUser(mod, "get_ExitCode", MethodSig.CreateInstance(mod.CorLibTypes.Int32), procRef); }
        IMethod envExit = null;
        foreach (var mr in mod.GetMemberRefs())
            if (mr.Name == "Exit" && mr.DeclaringType.FullName == "System.Environment") { envExit = mr; break; }
        if (envExit == null)
        {
            var envRef = FindTypeRef("System.Environment");
            envExit = new MemberRefUser(mod, "Exit", MethodSig.CreateStatic(mod.CorLibTypes.Void, mod.CorLibTypes.Int32), envRef);
        }
        // new local for Process
        int localIdx = ctor.Body.Variables.Count;
        var procLocal = new Local(new ClassSig(procRef));
        ctor.Body.Variables.Add(procLocal);
        ctor.Body.InitLocals = true;
        var origRet = insList[retIdx];
        var skip = Ins(OpCodes.Nop);
        var block = new List<Instruction> {
            Ins(OpCodes.Ldc_I4_1),
        };
        block.Clear();
        var pathLocal = new Local(mod.CorLibTypes.String);
        ctor.Body.Variables.Add(pathLocal);
        block.AddRange(UpdaterPathIns("PeraFilxUpdater.exe"));
        block.Add(Ins(OpCodes.Stloc, pathLocal));
        block.Add(Ins(OpCodes.Ldloc, pathLocal));
        block.Add(Ins(OpCodes.Call, BclMethod("System.IO.File", "Exists", mod.CorLibTypes.Boolean, mod.CorLibTypes.String)));
        block.Add(Ins(OpCodes.Brfalse_S, skip));
        block.Add(Ins(OpCodes.Ldloc, pathLocal));
        block.Add(Ins(OpCodes.Ldstr, "--gate"));
        block.Add(Ins(OpCodes.Call, pStart2));
        block.Add(Ins(OpCodes.Stloc, procLocal));
        block.Add(Ins(OpCodes.Ldloc, procLocal));
        block.Add(Ins(OpCodes.Callvirt, pWait));
        block.Add(Ins(OpCodes.Ldloc, procLocal));
        block.Add(Ins(OpCodes.Callvirt, pExitCode));
        block.Add(Ins(OpCodes.Ldc_I4_3));
        block.Add(Ins(OpCodes.Bne_Un_S, skip));
        block.Add(Ins(OpCodes.Ldc_I4_0));
        block.Add(Ins(OpCodes.Call, envExit));
        block.Add(skip);
        int insertPos = retIdx;
        for (int k = 0; k < block.Count; k++) insList.Insert(insertPos + k, block[k]);
        L("MainWindow gate inserted (local " + localIdx + ")");
    }

    static void PatchShuffler(string dir, string suffix, string version)
    {
        mod = ModuleDefMD.Load(System.IO.Path.Combine(dir, "shuffler.dll"));
        PatchAccentStatics();
        PatchToBase();
        PatchIsGreenish();
        PatchBrandAvatar();
        PatchColorStrings();
        PatchApplyLook();
        PatchApplyTheme();
        PatchRegistry();
        PatchBuildCategories();
        PatchSupport();
        PatchMainGate();
        if (!string.IsNullOrEmpty(version))
        {
            try { mod.Assembly.Version = new Version(version); L("shuffler assembly version -> " + version); } catch (Exception ex) { L("asm ver: " + ex.Message); }
        }
        mod.Write(System.IO.Path.Combine(dir, "shuffler.dll" + suffix));
        L("WROTE shuffler.dll" + suffix);
    }

    static void Main(string[] args)
    {
        string dir = args.Length > 0 ? args[0] : ".";
        dir2 = dir;
        string suffix = args.Length > 1 ? args[1] : ".themeupd";
        string version = args.Length > 2 ? args[2] : "";
        NoGate = args.Any(a => a == "nogate");
        PatchCore(dir, suffix, version);
        PatchShuffler(dir, suffix, version);
    }
}


