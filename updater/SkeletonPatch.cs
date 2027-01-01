using System;
using System.Collections.Generic;
using System.Linq;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

// Smooth pulsing skeleton/loader animation across the whole app:
// - DetailsUi.Pulse(target): shared repeating opacity storyboard (returned for stop control)
// - DetailsUi.Skeleton(): pulses the returned skeleton panel
// - Rail.ShowSkeleton/SetItems: pulse skeleton panel, stop when items set
// - SearchResultsView.Show: pulse skeleton repeater while loading, stop otherwise
// - DownloadsPage.Poster: pulse poster placeholder border
// - ShufflerMark.Restart/Stop: restore smooth loader pulse (logo mark breathing)
class SkeletonPatch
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
    static TypeRef FindTypeRef(string fullName)
    {
        foreach (var tr in mod.GetTypeRefs()) if (tr.FullName == fullName) return tr;
        throw new Exception("TYPEREF NOT FOUND " + fullName);
    }
    static void Bump(MethodDef m, int add)
    {
        m.Body.MaxStack = (ushort)(m.Body.MaxStack + add);
    }

    static MethodDef pulseMethod;
    static MethodDef AddPulseMethod(TypeDef detailsUi)
    {
        var existing = detailsUi.Methods.FirstOrDefault(x => x.Name == "Pulse");
        if (existing != null) { pulseMethod = existing; return existing; }

        var storyboardRef = FindTypeRef("Microsoft.UI.Xaml.Media.Animation.Storyboard");
        var uiElementRef = FindTypeRef("Microsoft.UI.Xaml.UIElement");
        var durationRef = FindTypeRef("Microsoft.UI.Xaml.Duration");
        var timeSpanRef = FindTypeRef("System.TimeSpan");

        var m = new MethodDefUser("Pulse",
            MethodSig.CreateStatic(new ClassSig(storyboardRef), new ClassSig(uiElementRef)),
            MethodImplAttributes.IL | MethodImplAttributes.Managed,
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig);
        detailsUi.Methods.Add(m);
        var body = new CilBody();
        m.Body = body;

        var sbCtor = FindOperand(im => im.Name == ".ctor" && im.DeclaringType.Name == "Storyboard", "Storyboard..ctor");
        var daCtor = FindOperand(im => im.Name == ".ctor" && im.DeclaringType.Name == "DoubleAnimation" && im.MethodSig != null && im.MethodSig.Params.Count == 0, "DoubleAnimation..ctor");
        var setFrom = FindOperand(im => im.Name == "set_From" && im.DeclaringType.Name == "DoubleAnimation", "DoubleAnimation.set_From");
        var setTo = FindOperand(im => im.Name == "set_To" && im.DeclaringType.Name == "DoubleAnimation", "DoubleAnimation.set_To");
        var setDuration = FindOperand(im => im.Name == "set_Duration" && im.DeclaringType.Name == "Timeline", "Timeline.set_Duration");
        var durCtor = FindOperand(im => im.Name == "op_Implicit" && im.DeclaringType.Name == "Duration", "Duration.op_Implicit(TimeSpan)");
        var fromMs = FindOperand(im => im.Name == "FromMilliseconds" && im.DeclaringType.FullName == "System.TimeSpan" && im.MethodSig != null && im.MethodSig.Params.Count == 1 && im.MethodSig.Params[0].FullName == "System.Double", "TimeSpan.FromMilliseconds(double)");
        var nullableCtor = FindOperand(im => im.Name == ".ctor" && im.DeclaringType.FullName == "System.Nullable`1<System.Double>", "Nullable<Double>..ctor");
        var setAuto = FindOperand(im => im.Name == "set_AutoReverse", "set_AutoReverse");
        var setRepeat = FindOperand(im => im.Name == "set_RepeatBehavior", "set_RepeatBehavior");
        // RepeatBehavior.Forever: get_Forever static call or ldsfld
        IMethod getForever = null;
        try { getForever = FindOperand(im => im.Name == "get_Forever" && im.DeclaringType.Name == "RepeatBehavior", "RepeatBehavior.get_Forever"); } catch { }
        IField foreverField = null;
        if (getForever == null)
        {
            foreach (var t in mod.GetTypes())
                foreach (var mm in t.Methods)
                {
                    if (!mm.HasBody) continue;
                    foreach (var ii in mm.Body.Instructions)
                        if (ii.Operand is IField f && f.Name == "Forever") { foreverField = f; break; }
                    if (foreverField != null) break;
                }
            if (foreverField == null)
                foreach (var mr in mod.GetMemberRefs())
                    if (mr.Name == "Forever") { foreverField = (IField)mr; break; }
        }
        var setTarget = FindOperand(im => im.Name == "SetTarget" && im.DeclaringType.Name == "Storyboard", "Storyboard.SetTarget");
        var setTargetProp = FindOperand(im => im.Name == "SetTargetProperty" && im.DeclaringType.Name == "Storyboard", "Storyboard.SetTargetProperty");
        var getChildren = FindOperand(im => im.Name == "get_Children" && im.DeclaringType.Name == "Storyboard", "Storyboard.get_Children");
        var addChild = FindOperand(im => im.Name == "Add" && im.DeclaringType.Name == "TimelineCollection", "TimelineCollection.Add");
        var begin = FindOperand(im => im.Name == "Begin" && im.DeclaringType.Name == "Storyboard" && im.MethodSig != null && im.MethodSig.Params.Count == 0, "Storyboard.Begin()");

        var sbLocal = new Local(new ClassSig(storyboardRef));
        var animLocal = new Local(FindTypeRef("Microsoft.UI.Xaml.Media.Animation.DoubleAnimation") != null
            ? (TypeSig)new ClassSig(FindTypeRef("Microsoft.UI.Xaml.Media.Animation.DoubleAnimation"))
            : mod.CorLibTypes.Object);
        body.Variables.Add(sbLocal);
        body.Variables.Add(animLocal);

        var ins = body.Instructions;
        ins.Add(Ins(OpCodes.Newobj, sbCtor));
        ins.Add(Ins(OpCodes.Stloc, sbLocal));
        ins.Add(Ins(OpCodes.Newobj, daCtor));
        ins.Add(Ins(OpCodes.Stloc, animLocal));
        // anim.From = 0.45 (Nullable<double>)
        ins.Add(Ins(OpCodes.Ldloc, animLocal));
        ins.Add(Ins(OpCodes.Ldc_R8, 0.45));
        ins.Add(Ins(OpCodes.Newobj, nullableCtor));
        ins.Add(Ins(OpCodes.Callvirt, setFrom));
        // anim.To = 1.0 (Nullable<double>)
        ins.Add(Ins(OpCodes.Ldloc, animLocal));
        ins.Add(Ins(OpCodes.Ldc_R8, 1.0));
        ins.Add(Ins(OpCodes.Newobj, nullableCtor));
        ins.Add(Ins(OpCodes.Callvirt, setTo));
        // anim.Duration = 900ms
        ins.Add(Ins(OpCodes.Ldloc, animLocal));
        ins.Add(Ins(OpCodes.Ldc_R8, 900.0));
        ins.Add(Ins(OpCodes.Call, fromMs));
        ins.Add(Ins(OpCodes.Call, durCtor));
        ins.Add(Ins(OpCodes.Callvirt, setDuration));
        // anim.AutoReverse = true
        ins.Add(Ins(OpCodes.Ldloc, animLocal));
        ins.Add(Ins(OpCodes.Ldc_I4_1));
        ins.Add(Ins(OpCodes.Callvirt, setAuto));
        // anim.RepeatBehavior = Forever
        ins.Add(Ins(OpCodes.Ldloc, animLocal));
        if (getForever != null) ins.Add(Ins(OpCodes.Call, getForever));
        else if (foreverField != null) ins.Add(Ins(OpCodes.Ldsfld, foreverField));
        else throw new Exception("RepeatBehavior.Forever not found");
        ins.Add(Ins(OpCodes.Callvirt, setRepeat));
        // Storyboard.SetTarget(anim, target)
        ins.Add(Ins(OpCodes.Ldloc, animLocal));
        ins.Add(Ins(OpCodes.Ldarg_0));
        ins.Add(Ins(OpCodes.Call, setTarget));
        // Storyboard.SetTargetProperty(anim, "Opacity")
        ins.Add(Ins(OpCodes.Ldloc, animLocal));
        ins.Add(Ins(OpCodes.Ldstr, "Opacity"));
        ins.Add(Ins(OpCodes.Call, setTargetProp));
        // sb.Children.Add(anim)
        ins.Add(Ins(OpCodes.Ldloc, sbLocal));
        ins.Add(Ins(OpCodes.Callvirt, getChildren));
        ins.Add(Ins(OpCodes.Ldloc, animLocal));
        ins.Add(Ins(OpCodes.Callvirt, addChild));
        // sb.Begin(); return sb;
        ins.Add(Ins(OpCodes.Ldloc, sbLocal));
        ins.Add(Ins(OpCodes.Callvirt, begin));
        ins.Add(Ins(OpCodes.Ldloc, sbLocal));
        ins.Add(Ins(OpCodes.Ret));
        body.InitLocals = true;
        body.MaxStack = 4;
        pulseMethod = m;
        L("DetailsUi.Pulse added");
        return m;
    }

    static void PatchDetailsSkeleton()
    {
        var du = T("Shuffler.Controls.DetailsUi");
        AddPulseMethod(du);
        var skel = du.Methods.First(x => x.Name == "Skeleton");
        var ins = skel.Body.Instructions;
        if (ins.Any(x => x.Operand is IMethod im && im.Name == "Pulse")) { L("DetailsUi.Skeleton already pulses"); return; }
        int retIdx = -1;
        for (int i = ins.Count - 1; i >= 0; i--) if (ins[i].OpCode == OpCodes.Ret) { retIdx = i; break; }
        // before final ldloc.0; ret -> find ldloc.0 just before ret
        int insertAt = retIdx - 1;
        var block = new List<Instruction> {
            Ins(OpCodes.Ldloc_0),
            Ins(OpCodes.Dup),
            Ins(OpCodes.Call, pulseMethod),
            Ins(OpCodes.Pop),
            Ins(OpCodes.Pop),
        };
        for (int k = 0; k < block.Count; k++) ins.Insert(insertAt + k, block[k]);
        Bump(skel, 3);
        L("DetailsUi.Skeleton pulse inserted");
    }

    static FieldDef AddStoryboardField(TypeDef t, string name)
    {
        var ex = t.Fields.FirstOrDefault(f => f.Name == name);
        if (ex != null) return ex;
        var f = new FieldDefUser(name, new FieldSig(new ClassSig(FindTypeRef("Microsoft.UI.Xaml.Media.Animation.Storyboard"))));
        t.Fields.Add(f);
        return f;
    }

    static void PatchRail()
    {
        var rail = T("Shuffler.Controls.Rail");
        var field = AddStoryboardField(rail, "_skeletonPulse");
        var setItems = rail.Methods.First(x => x.Name == "SetItems");
        var showSkel = rail.Methods.First(x => x.Name == "ShowSkeleton");
        var stopBegin = FindOperand(im => im.Name == "Stop" && im.DeclaringType.Name == "Storyboard", "Storyboard.Stop");

        // SetItems: prepend stop pulse
        var sins = setItems.Body.Instructions;
        if (!sins.Any(x => x.Operand is IField f && f.Name == "_skeletonPulse"))
        {
            var first = sins[0];
            var stopBlock = new List<Instruction> {
                Ins(OpCodes.Ldarg_0),
                Ins(OpCodes.Ldfld, field),
                Ins(OpCodes.Brfalse_S, first),
                Ins(OpCodes.Ldarg_0),
                Ins(OpCodes.Ldfld, field),
                Ins(OpCodes.Callvirt, stopBegin),
            };
            for (int k = 0; k < stopBlock.Count; k++) sins.Insert(k, stopBlock[k]);
            Bump(setItems, 2);
            L("Rail.SetItems pulse-stop prepended");
        }

        // ShowSkeleton: append pulse start before ret
        var ins = showSkel.Body.Instructions;
        if (!ins.Any(x => x.Operand is IMethod im && im.Name == "Pulse"))
        {
            int retIdx = -1;
            for (int i = ins.Count - 1; i >= 0; i--) if (ins[i].OpCode == OpCodes.Ret) { retIdx = i; break; }
            var skelField = rail.Fields.First(f => f.Name == "Skeleton");
            var block = new List<Instruction> {
                Ins(OpCodes.Ldarg_0),
                Ins(OpCodes.Ldarg_0),
                Ins(OpCodes.Ldfld, skelField),
                Ins(OpCodes.Call, pulseMethod),
                Ins(OpCodes.Stfld, field),
            };
            for (int k = 0; k < block.Count; k++) ins.Insert(retIdx + k, block[k]);
            Bump(showSkel, 3);
            L("Rail.ShowSkeleton pulse appended");
        }
    }

    static void PatchSearchResults()
    {
        var srv = T("Shuffler.Controls.SearchResultsView");
        var field = AddStoryboardField(srv, "_skeletonPulse");
        var show = srv.Methods.First(x => x.Name == "Show");
        var ins = show.Body.Instructions;
        if (ins.Any(x => x.Operand is IMethod im && im.Name == "Pulse")) { L("SearchResultsView already pulses"); return; }
        var stopBegin = FindOperand(im => im.Name == "Stop" && im.DeclaringType.Name == "Storyboard", "Storyboard.Stop");
        var skelField = srv.Fields.First(f => f.Name == "Skeleton");

        // Prepend stop at method start
        var first = ins[0];
        var stopBlock = new List<Instruction> {
            Ins(OpCodes.Ldarg_0),
            Ins(OpCodes.Ldfld, field),
            Ins(OpCodes.Brfalse_S, first),
            Ins(OpCodes.Ldarg_0),
            Ins(OpCodes.Ldfld, field),
            Ins(OpCodes.Callvirt, stopBegin),
        };
        for (int k = 0; k < stopBlock.Count; k++) ins.Insert(k, stopBlock[k]);

        // Append start-if-arg2 before final ret
        int retIdx = -1;
        for (int i = ins.Count - 1; i >= 0; i--) if (ins[i].OpCode == OpCodes.Ret) { retIdx = i; break; }
        var retIns = ins[retIdx];
        var block = new List<Instruction> {
            Ins(OpCodes.Ldarg_2),
            Ins(OpCodes.Brfalse_S, retIns),
            Ins(OpCodes.Ldarg_0),
            Ins(OpCodes.Ldarg_0),
            Ins(OpCodes.Ldfld, skelField),
            Ins(OpCodes.Call, pulseMethod),
            Ins(OpCodes.Stfld, field),
        };
        for (int k = 0; k < block.Count; k++) ins.Insert(retIdx + k, block[k]);
        Bump(show, 3);
        L("SearchResultsView pulse wired");
    }

    static void PatchDownloadsPoster()
    {
        var dl = T("Shuffler.Pages.DownloadsPage");
        var poster = dl.Methods.First(x => x.Name == "Poster");
        var ins = poster.Body.Instructions;
        if (ins.Any(x => x.Operand is IMethod im && im.Name == "Pulse")) { L("Downloads Poster already pulses"); return; }
        int retIdx = -1;
        for (int i = ins.Count - 1; i >= 0; i--) if (ins[i].OpCode == OpCodes.Ret) { retIdx = i; break; }
        // stack at ret has border (ldloc.0 result): dup, call Pulse, pop  -> then original ldloc.0? No: insert BEFORE the ldloc.0 that feeds ret
        int insertAt = retIdx - 1; // ldloc.0
        var block = new List<Instruction> {
            Ins(OpCodes.Ldloc_0),
            Ins(OpCodes.Dup),
            Ins(OpCodes.Call, pulseMethod),
            Ins(OpCodes.Pop),
            Ins(OpCodes.Pop),
        };
        // block: push border, dup, Pulse(pops one, pushes sb), pop sb, pop border copy -> stack empty, then original ldloc.0 pushes border for ret
        for (int k = 0; k < block.Count; k++) ins.Insert(insertAt + k, block[k]);
        Bump(poster, 3);
        L("Downloads Poster pulse inserted");
    }

    static void PatchShufflerMark()
    {
        var mark = T("Shuffler.Controls.ShufflerMark");
        var restart = mark.Methods.First(x => x.Name == "Restart");
        var stop = mark.Methods.First(x => x.Name == "Stop");
        var getMotion = mark.Methods.First(x => x.Name == "get_Motion");
        var getIsLoaded = FindOperand(im => im.Name == "get_IsLoaded", "get_IsLoaded");
        var setOpacity = FindOperand(im => im.Name == "set_Opacity" && im.DeclaringType.Name == "UIElement", "UIElement.set_Opacity");
        var runningField = mark.Fields.First(f => f.Name == "_running");

        // Restart: if (Motion == Loader && IsLoaded) { Stop(); _running = Pulse(this); }
        {
            var ins = restart.Body.Instructions;
            ins.Clear();
            var ret = Ins(OpCodes.Ret);
            ins.Add(Ins(OpCodes.Ldarg_0));
            ins.Add(Ins(OpCodes.Call, getMotion));
            ins.Add(Ins(OpCodes.Ldc_I4_1)); // ShufflerMarkMotion.Loader = 1 (verify: None=0, Loader=1, Splash=2)
            ins.Add(Ins(OpCodes.Bne_Un_S, ret));
            ins.Add(Ins(OpCodes.Ldarg_0));
            ins.Add(Ins(OpCodes.Callvirt, getIsLoaded));
            ins.Add(Ins(OpCodes.Brfalse_S, ret));
            ins.Add(Ins(OpCodes.Ldarg_0));
            ins.Add(Ins(OpCodes.Call, stop));
            ins.Add(Ins(OpCodes.Ldarg_0));
            ins.Add(Ins(OpCodes.Ldarg_0));
            ins.Add(Ins(OpCodes.Call, pulseMethod));
            ins.Add(Ins(OpCodes.Stfld, runningField));
            ins.Add(ret);
            restart.Body.Variables.Clear(); restart.Body.InitLocals = false; restart.Body.MaxStack = 4;
            L("ShufflerMark.Restart pulse");
        }
        // Stop: if (_running != null) { _running.Stop(); _running = null; } Opacity = 1;
        {
            var stopBegin = FindOperand(im => im.Name == "Stop" && im.DeclaringType.Name == "Storyboard", "Storyboard.Stop");
            var ins = stop.Body.Instructions;
            ins.Clear();
            var done = Ins(OpCodes.Nop);
            ins.Add(Ins(OpCodes.Ldarg_0));
            ins.Add(Ins(OpCodes.Ldfld, runningField));
            ins.Add(Ins(OpCodes.Brfalse_S, done));
            ins.Add(Ins(OpCodes.Ldarg_0));
            ins.Add(Ins(OpCodes.Ldfld, runningField));
            ins.Add(Ins(OpCodes.Callvirt, stopBegin));
            ins.Add(Ins(OpCodes.Ldarg_0));
            ins.Add(Ins(OpCodes.Ldnull));
            ins.Add(Ins(OpCodes.Stfld, runningField));
            ins.Add(done);
            ins.Add(Ins(OpCodes.Ldarg_0));
            ins.Add(Ins(OpCodes.Ldc_R8, 1.0));
            ins.Add(Ins(OpCodes.Callvirt, setOpacity));
            ins.Add(Ins(OpCodes.Ret));
            stop.Body.Variables.Clear(); stop.Body.InitLocals = false; stop.Body.MaxStack = 3;
            L("ShufflerMark.Stop pulse-stop");
        }
    }

    static void Main(string[] args)
    {
        string dir = args.Length > 0 ? args[0] : ".";
        string suffix = args.Length > 1 ? args[1] : ".skel";
        mod = ModuleDefMD.Load(System.IO.Path.Combine(dir, "shuffler.dll"));
        PatchDetailsSkeleton();
        PatchRail();
        PatchSearchResults();
        PatchDownloadsPoster();
        PatchShufflerMark();
        mod.Write(System.IO.Path.Combine(dir, "shuffler.dll" + suffix));
        L("WROTE shuffler.dll" + suffix);
    }
}
