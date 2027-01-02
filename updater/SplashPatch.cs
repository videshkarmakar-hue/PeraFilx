using System;
using System.Collections.Generic;
using System.Linq;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

// PeraFlix splash redesign to the provided HTML spec:
//  - centered horizontal lockup: rounded brand-mark tile (68x68, radial red glow,
//    white10% border) containing the orb logo + "PeraFlix" wordmark in Anton SC
//  - bottom3px progress track with a red "swoosh" fill (width12%->36%->12%,
//    translateX0->120%->850%,2.4s ease loop) replacing the WinUI ProgressBar
class SplashPatch
{
    const string AntonUri = "ms-appx:///Assets/Fonts/AntonSC-Regular.ttf#Anton SC";
    const string TrackMarker = "#14FFFFFF";   // idempotency anchor for the new progress bar
    const string TileMarker = "#1AFFFFFF";    // idempotency anchor for the brand-mark tile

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
    static TypeRef TR(string fullName)
    {
        var t = mod.GetTypeRefs().FirstOrDefault(x => x.FullName == fullName);
        if (t != null) return t;
        int dot = fullName.LastIndexOf('.');
        string ns = fullName.Substring(0, dot), name = fullName.Substring(dot + 1);
        var sib = mod.GetTypeRefs().FirstOrDefault(x => x.FullName.StartsWith(ns + ".") && x.ResolutionScope != null)
               ?? mod.GetTypeRefs().FirstOrDefault(x => x.ResolutionScope != null);
        if (sib == null) throw new Exception("no scope source for typeref " + fullName);
        var nr = new TypeRefUser(mod, ns, name, sib.ResolutionScope);
        L("created typeref " + fullName);
        return nr;
    }
    // Find an existing memberref/instruction operand by predicate (never creates).
    static IMethod FindExisting(Func<IMethod, bool> pred, string label)
    {
        foreach (var mr in mod.GetMemberRefs())
            if (pred(mr)) return mr;
        foreach (var t in mod.GetTypes())
            foreach (var m in t.Methods)
            {
                if (!m.HasBody) continue;
                foreach (var i in m.Body.Instructions)
                    if (i.Operand is IMethod im && pred(im)) return im;
            }
        throw new Exception("existing operand not found: " + label);
    }
    static bool SigMatches(MethodSig a, MethodSig b)
    {
        if (a == null || b == null) return false;
        if (a.Params.Count != b.Params.Count) return false;
        if (a.RetType == null || b.RetType == null) return false;
        if (a.RetType.FullName != b.RetType.FullName) return false;
        for (int i = 0; i < a.Params.Count; i++)
            if (a.Params[i].FullName != b.Params[i].FullName) return false;
        return true;
    }
    static IMethod MR(string name, string declTypeName, MethodSig sig)
    {
        foreach (var mr in mod.GetMemberRefs())
            if (mr.Name == name && mr.DeclaringType != null && mr.DeclaringType.Name == declTypeName
                && SigMatches(mr.MethodSig, sig)) return mr;
        var tr = mod.GetTypeRefs().FirstOrDefault(x => x.Name == declTypeName);
        if (tr == null) throw new Exception("typeref for memberref not found: " + declTypeName);
        var nr = new MemberRefUser(mod, name, sig, tr);
        L("created memberref " + declTypeName + "::" + name + " (" + sig + ")");
        return nr;
    }
    static IField FindZeroTimeSpan()
    {
        foreach (var t in mod.GetTypes())
            foreach (var m in t.Methods)
            {
                if (!m.HasBody) continue;
                foreach (var i in m.Body.Instructions)
                    if (i.OpCode == OpCodes.Ldsfld && i.Operand is IField f
                        && f.Name == "Zero" && f.DeclaringType.FullName == "System.TimeSpan") return f;
            }
        throw new Exception("TimeSpan.Zero fieldref not found");
    }
    static IMethod FromSeconds()
    {
        var tsSig = new ValueTypeSig(TR("System.TimeSpan"));
        return MR("FromSeconds", "TimeSpan", MethodSig.CreateStatic(tsSig, mod.CorLibTypes.Double));
    }
    static Instruction LdargS(int idx) { return new Instruction(OpCodes.Ldarg_S, new Parameter(idx)); }

    // ---------- Swoosh(target, widthMode): v0->v1->v2 keyframes over2.4s ----------
    static MethodDef GetSwoosh(TypeDef li)
    {
        var ex = li.Methods.FirstOrDefault(x => x.Name == "Swoosh");
        if (ex != null) return ex;

        var kf = new ClassSig(TR("Microsoft.UI.Xaml.Media.Animation.DoubleAnimationUsingKeyFrames"));
        var dep = new ClassSig(TR("Microsoft.UI.Xaml.DependencyObject"));
        var m = new MethodDefUser("Swoosh",
            MethodSig.CreateStatic(kf, dep, mod.CorLibTypes.Boolean),
            MethodImplAttributes.IL | MethodImplAttributes.Managed,
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig);
        li.Methods.Add(m);

        var body = new CilBody();
        m.Body = body;
        body.MaxStack = 8;
        body.InitLocals = true;
        var a = new Local(kf);
        var v0 = new Local(mod.CorLibTypes.Double);
        var v1 = new Local(mod.CorLibTypes.Double);
        var v2 = new Local(mod.CorLibTypes.Double);
        body.Variables.Add(a); body.Variables.Add(v0); body.Variables.Add(v1); body.Variables.Add(v2);

        var kfCtor = FindMethodOperand(im => im.Name == ".ctor" && im.DeclaringType.Name == "DoubleAnimationUsingKeyFrames", "DAUKF..ctor");
        var getKeyFrames = FindMethodOperand(im => im.Name == "get_KeyFrames" && im.DeclaringType.Name == "DoubleAnimationUsingKeyFrames", "get_KeyFrames");
        var discCtor = FindMethodOperand(im => im.Name == ".ctor" && im.DeclaringType.Name == "DiscreteDoubleKeyFrame", "Discrete..ctor");
        var splineCtor = FindMethodOperand(im => im.Name == ".ctor" && im.DeclaringType.Name == "SplineDoubleKeyFrame", "Spline..ctor");
        var ksCtor = FindMethodOperand(im => im.Name == ".ctor" && im.DeclaringType.Name == "KeySpline", "KeySpline..ctor");
        var setValue = FindMethodOperand(im => im.Name == "set_Value" && im.DeclaringType.Name == "DoubleKeyFrame", "set_Value");
        var setKeyTime = FindMethodOperand(im => im.Name == "set_KeyTime" && im.DeclaringType.Name == "DoubleKeyFrame", "set_KeyTime");
        var setKeySpline = FindMethodOperand(im => im.Name == "set_KeySpline" && im.DeclaringType.Name == "SplineDoubleKeyFrame", "set_KeySpline");
        var setCp1 = FindMethodOperand(im => im.Name == "set_ControlPoint1" && im.DeclaringType.Name == "KeySpline", "set_ControlPoint1");
        var setCp2 = FindMethodOperand(im => im.Name == "set_ControlPoint2" && im.DeclaringType.Name == "KeySpline", "set_ControlPoint2");
        var fromTime = FindMethodOperand(im => im.Name == "FromTimeSpan" && im.DeclaringType.Name == "KeyTime", "KeyTime.FromTimeSpan");
        var kfAdd = FindMethodOperand(im => im.Name == "Add" && im.DeclaringType.Name == "DoubleKeyFrameCollection", "DKFC.Add");
        var pointCtor = FindMethodOperand(im => im.Name == ".ctor" && im.DeclaringType.FullName == "Windows.Foundation.Point" && im.MethodSig.Params.Count == 2, "Point..ctor");
        var setTarget = FindMethodOperand(im => im.Name == "SetTarget" && im.DeclaringType.Name == "Storyboard", "Storyboard.SetTarget");
        var setTargetProp = FindMethodOperand(im => im.Name == "SetTargetProperty" && im.DeclaringType.Name == "Storyboard", "Storyboard.SetTargetProperty");
        var zero = FindZeroTimeSpan();
        var fromSec = FromSeconds();

        var ins = body.Instructions;
        var ldA = Ins(OpCodes.Ldloc, a);

        // pick values: widthMode ? (164,491,164) : (0,589,1394)
        ins.Add(Ins(OpCodes.Ldarg_1));
        var elseLbl = Ins(OpCodes.Nop);
        var joinLbl = Ins(OpCodes.Nop);
        ins.Add(Ins(OpCodes.Brfalse_S, elseLbl));
        ins.Add(Ins(OpCodes.Ldc_R8, 164.0)); ins.Add(Ins(OpCodes.Stloc, v0));
        ins.Add(Ins(OpCodes.Ldc_R8, 491.0)); ins.Add(Ins(OpCodes.Stloc, v1));
        ins.Add(Ins(OpCodes.Ldc_R8, 164.0)); ins.Add(Ins(OpCodes.Stloc, v2));
        ins.Add(Ins(OpCodes.Br_S, joinLbl));
        ins.Add(elseLbl);
        ins.Add(Ins(OpCodes.Ldc_R8, 0.0)); ins.Add(Ins(OpCodes.Stloc, v0));
        ins.Add(Ins(OpCodes.Ldc_R8, 589.0)); ins.Add(Ins(OpCodes.Stloc, v1));
        ins.Add(Ins(OpCodes.Ldc_R8, 1394.0)); ins.Add(Ins(OpCodes.Stloc, v2));
        ins.Add(joinLbl);

        // frame0: discrete v0 @0
        ins.Add(Ins(OpCodes.Newobj, kfCtor)); ins.Add(Ins(OpCodes.Stloc, a));
        ins.Add(ldA); ins.Add(Ins(OpCodes.Callvirt, getKeyFrames));
        ins.Add(Ins(OpCodes.Newobj, discCtor));
        ins.Add(Ins(OpCodes.Dup)); ins.Add(Ins(OpCodes.Ldloc, v0)); ins.Add(Ins(OpCodes.Callvirt, setValue));
        ins.Add(Ins(OpCodes.Dup)); ins.Add(Ins(OpCodes.Ldsfld, zero));
        ins.Add(Ins(OpCodes.Call, fromTime)); ins.Add(Ins(OpCodes.Callvirt, setKeyTime));
        ins.Add(Ins(OpCodes.Callvirt, kfAdd));
        // frame1: spline v1 @1.2s
        ins.Add(ldA); ins.Add(Ins(OpCodes.Callvirt, getKeyFrames));
        ins.Add(Ins(OpCodes.Newobj, splineCtor));
        ins.Add(Ins(OpCodes.Dup)); ins.Add(Ins(OpCodes.Ldloc, v1)); ins.Add(Ins(OpCodes.Callvirt, setValue));
        ins.Add(Ins(OpCodes.Dup)); ins.Add(Ins(OpCodes.Ldc_R8, 1.2));
        ins.Add(Ins(OpCodes.Call, fromSec));
        ins.Add(Ins(OpCodes.Call, fromTime)); ins.Add(Ins(OpCodes.Callvirt, setKeyTime));
        ins.Add(Ins(OpCodes.Dup)); ins.Add(Ins(OpCodes.Newobj, ksCtor));
        ins.Add(Ins(OpCodes.Dup)); ins.Add(Ins(OpCodes.Ldc_R8, 0.4)); ins.Add(Ins(OpCodes.Ldc_R8, 0.0));
        ins.Add(Ins(OpCodes.Newobj, pointCtor)); ins.Add(Ins(OpCodes.Callvirt, setCp1));
        ins.Add(Ins(OpCodes.Dup)); ins.Add(Ins(OpCodes.Ldc_R8, 0.2)); ins.Add(Ins(OpCodes.Ldc_R8, 1.0));
        ins.Add(Ins(OpCodes.Newobj, pointCtor)); ins.Add(Ins(OpCodes.Callvirt, setCp2));
        ins.Add(Ins(OpCodes.Callvirt, setKeySpline));
        ins.Add(Ins(OpCodes.Callvirt, kfAdd));
        // frame2: spline v2 @2.4s
        ins.Add(ldA); ins.Add(Ins(OpCodes.Callvirt, getKeyFrames));
        ins.Add(Ins(OpCodes.Newobj, splineCtor));
        ins.Add(Ins(OpCodes.Dup)); ins.Add(Ins(OpCodes.Ldloc, v2)); ins.Add(Ins(OpCodes.Callvirt, setValue));
        ins.Add(Ins(OpCodes.Dup)); ins.Add(Ins(OpCodes.Ldc_R8, 2.4));
        ins.Add(Ins(OpCodes.Call, fromSec));
        ins.Add(Ins(OpCodes.Call, fromTime)); ins.Add(Ins(OpCodes.Callvirt, setKeyTime));
        ins.Add(Ins(OpCodes.Dup)); ins.Add(Ins(OpCodes.Newobj, ksCtor));
        ins.Add(Ins(OpCodes.Dup)); ins.Add(Ins(OpCodes.Ldc_R8, 0.4)); ins.Add(Ins(OpCodes.Ldc_R8, 0.0));
        ins.Add(Ins(OpCodes.Newobj, pointCtor)); ins.Add(Ins(OpCodes.Callvirt, setCp1));
        ins.Add(Ins(OpCodes.Dup)); ins.Add(Ins(OpCodes.Ldc_R8, 0.2)); ins.Add(Ins(OpCodes.Ldc_R8, 1.0));
        ins.Add(Ins(OpCodes.Newobj, pointCtor)); ins.Add(Ins(OpCodes.Callvirt, setCp2));
        ins.Add(Ins(OpCodes.Callvirt, setKeySpline));
        ins.Add(Ins(OpCodes.Callvirt, kfAdd));
        // bind target + property (widthMode ? "Width" : "X")
        ins.Add(ldA); ins.Add(Ins(OpCodes.Ldarg_0)); ins.Add(Ins(OpCodes.Call, setTarget));
        ins.Add(ldA);
        ins.Add(Ins(OpCodes.Ldarg_1));
        var wLbl = Ins(OpCodes.Nop); var xLbl = Ins(OpCodes.Nop);
        ins.Add(Ins(OpCodes.Brfalse_S, xLbl));
        ins.Add(Ins(OpCodes.Ldstr, "Width"));
        ins.Add(Ins(OpCodes.Br_S, wLbl));
        ins.Add(xLbl);
        ins.Add(Ins(OpCodes.Ldstr, "X"));
        ins.Add(wLbl);
        ins.Add(Ins(OpCodes.Call, setTargetProp));
        ins.Add(ldA); ins.Add(Ins(OpCodes.Ret));

        L("Swoosh helper added");
        return m;
    }

    // ---------- LaunchIntro ctor ----------
    static void PatchLaunchIntro(TypeDef li)
    {
        var ctor = li.FindConstructors().First();
        var ins = ctor.Body.Instructions;

        // harvest shared operands once
        var rootField = li.Fields.First(f => f.Name == "_root");
        var markField = li.Fields.First(f => f.Name == "_mark");
        var borderCtor = FindMethodOperand(im => im.Name == ".ctor" && im.DeclaringType.Name == "Border", "Border..ctor");
        var imageCtor = FindMethodOperand(im => im.Name == ".ctor" && im.DeclaringType.Name == "Image", "Image..ctor");
        var bmpCtor = FindMethodOperand(im => im.Name == ".ctor" && im.DeclaringType.Name == "BitmapImage" && im.MethodSig.Params.Count == 1, "BitmapImage(Uri)");
        var uriCtor = FindMethodOperand(im => im.Name == ".ctor" && im.DeclaringType.FullName == "System.Uri" && im.MethodSig.Params.Count == 1, "Uri(string)");
        var setChild = MR("set_Child", "Border", MethodSig.CreateInstance(mod.CorLibTypes.Void, new ClassSig(TR("Microsoft.UI.Xaml.UIElement"))));
        var setImageSource = FindMethodOperand(im => im.Name == "set_Source" && im.DeclaringType.Name == "Image", "Image.set_Source");
        var setHeight = FindMethodOperand(im => im.Name == "set_Height" && im.DeclaringType.Name == "FrameworkElement", "set_Height");
        var setWidth = FindMethodOperand(im => im.Name == "set_Width" && im.DeclaringType.Name == "FrameworkElement", "set_Width");
        var setVAlign = FindMethodOperand(im => im.Name == "set_VerticalAlignment", "set_VerticalAlignment");
        var setHAlign = FindMethodOperand(im => im.Name == "set_HorizontalAlignment", "set_HorizontalAlignment");
        var setBackground = FindMethodOperand(im => im.Name == "set_Background" && im.DeclaringType.Name == "Panel", "Panel.set_Background");
        var setBorderBrush = MR("set_BorderBrush", "Border", MethodSig.CreateInstance(mod.CorLibTypes.Void, new ClassSig(TR("Microsoft.UI.Xaml.Media.Brush"))));
        var setCornerRadius = MR("set_CornerRadius", "Border", MethodSig.CreateInstance(mod.CorLibTypes.Void, new ValueTypeSig(TR("Microsoft.UI.Xaml.CornerRadius"))));
        var crCtor = FindMethodOperand(im => im.Name == ".ctor" && im.DeclaringType.FullName == "Microsoft.UI.Xaml.CornerRadius" && im.MethodSig.Params.Count == 1, "CornerRadius(1)");
        var cr4Ctor = FindMethodOperand(im => im.Name == ".ctor" && im.DeclaringType.FullName == "Microsoft.UI.Xaml.CornerRadius" && im.MethodSig.Params.Count == 4, "CornerRadius(4)");
        var thCtor = FindMethodOperand(im => im.Name == ".ctor" && im.DeclaringType.FullName == "Microsoft.UI.Xaml.Thickness" && im.MethodSig.Params.Count == 1, "Thickness(1)");
        var rgCtor = FindMethodOperand(im => im.Name == ".ctor" && im.DeclaringType.Name == "RadialGradientBrush", "RadialGradientBrush..ctor");
        var setCenter = MR("set_Center", "RadialGradientBrush", MethodSig.CreateInstance(mod.CorLibTypes.Void, new ValueTypeSig(TR("Windows.Foundation.Point"))));
        // RadialGradientBrush is NOT a GradientBrush in WinUI: its GradientStops are an
        // IObservableVector<GradientStop>, added via ICollection<GradientStop>::Add
        // (same pattern the app's own ShuffleReveal..ctor uses).
        var getStops = FindExisting(im => im.Name == "get_GradientStops" && im.DeclaringType.Name == "RadialGradientBrush", "RadialGradientBrush.get_GradientStops");
        var gsAdd = FindExisting(im => im.Name == "Add" && im.DeclaringType != null
                    && im.DeclaringType.FullName.Contains("ICollection")
                    && im.DeclaringType.FullName.Contains("GradientStop"), "ICollection<GradientStop>.Add");
        // Border is NOT a Panel in WinUI: it declares its own Background/Child.
        var setBorderBg = FindExisting(im => im.Name == "set_Background" && im.DeclaringType != null
                          && im.DeclaringType.Name == "Border", "Border.set_Background");
        var gsCtor = FindMethodOperand(im => im.Name == ".ctor" && im.DeclaringType.Name == "GradientStop" && im.MethodSig.Params.Count == 0, "GradientStop()");
        var setColor = MR("set_Color", "GradientStop", MethodSig.CreateInstance(mod.CorLibTypes.Void, new ValueTypeSig(TR("Windows.UI.Color"))));
        var setOffset = MR("set_Offset", "GradientStop", MethodSig.CreateInstance(mod.CorLibTypes.Void, mod.CorLibTypes.Double));
        var ttCtor = FindMethodOperand(im => im.Name == ".ctor" && im.DeclaringType.Name == "TranslateTransform", "TranslateTransform..ctor");
        var setRenderT = FindMethodOperand(im => im.Name == "set_RenderTransform", "set_RenderTransform");
        var sbCtor = FindMethodOperand(im => im.Name == ".ctor" && im.DeclaringType.Name == "Storyboard", "Storyboard..ctor");
        var sbChildren = FindMethodOperand(im => im.Name == "get_Children" && im.DeclaringType.Name == "Storyboard", "Storyboard.get_Children");
        var tlAdd = FindMethodOperand(im => im.Name == "Add" && im.DeclaringType.Name == "TimelineCollection", "TimelineCollection.Add");
        var uiAdd = FindMethodOperand(im => im.Name == "Add" && im.DeclaringType.Name == "UIElementCollection", "UIElementCollection.Add");
        var getChildren = FindMethodOperand(im => im.Name == "get_Children" && im.DeclaringType.Name == "Panel", "Panel.get_Children");
        var getForever = FindMethodOperand(im => im.Name == "get_Forever" && im.DeclaringType.Name == "RepeatBehavior", "RepeatBehavior.Forever");
        var setRepeat = FindMethodOperand(im => im.Name == "set_RepeatBehavior", "set_RepeatBehavior");
        var sbBegin = FindMethodOperand(im => im.Name == "Begin" && im.DeclaringType.Name == "Storyboard", "Storyboard.Begin");
        var pointCtor = FindMethodOperand(im => im.Name == ".ctor" && im.DeclaringType.FullName == "Windows.Foundation.Point" && im.MethodSig.Params.Count == 2, "Point..ctor");
        var colorOf = li.Methods.First(x => x.Name == "ColorOf");
        var brushFn = li.Methods.First(x => x.Name == "Brush");
        var setOrientation = FindMethodOperand(im => im.Name == "set_Orientation" && im.DeclaringType.Name == "StackPanel", "set_Orientation");

        // locals: V_1 tile, V_2 track, V_3 fill, V_4 translate, V_5 storyboard
        var borderSig = new ClassSig(TR("Microsoft.UI.Xaml.Controls.Border"));
        var tileLoc = new Local(borderSig);
        var trackLoc = new Local(borderSig);
        var fillLoc = new Local(borderSig);
        var ttLocal = new Local(new ClassSig(TR("Microsoft.UI.Xaml.Media.TranslateTransform")));
        var sbLocal = new Local(new ClassSig(TR("Microsoft.UI.Xaml.Media.Animation.Storyboard")));
        ctor.Body.Variables.Add(tileLoc);
        ctor.Body.Variables.Add(trackLoc);
        ctor.Body.Variables.Add(fillLoc);
        ctor.Body.Variables.Add(ttLocal);
        ctor.Body.Variables.Add(sbLocal);

        // ----1) brand-mark tile (replaces _mark in the lockup) ----
        bool tileDone = ins.Any(x => x.Operand as string == TileMarker);
        if (NoTile) L("Brand-mark tile SKIPPED (notile)");
        else if (tileDone) L("Brand-mark tile already present - skipped");
        else
        {
            int sp = -1;
            for (int i = 0; i + 1 < ins.Count; i++)
                if (ins[i].OpCode == OpCodes.Newobj && ins[i].Operand is IMethod im && im.DeclaringType.Name == "StackPanel") { sp = i; break; }
            if (sp < 0) throw new Exception("StackPanel newobj not found");

            var t = new List<Instruction>();
            // Border tile:68x68, radius20, white10% ring, radial glow, orb image
            t.Add(Ins(OpCodes.Newobj, borderCtor));
            t.Add(Ins(OpCodes.Dup)); t.Add(Ins(OpCodes.Ldc_R8, 68.0)); t.Add(Ins(OpCodes.Callvirt, setWidth));
            t.Add(Ins(OpCodes.Dup)); t.Add(Ins(OpCodes.Ldc_R8, 68.0)); t.Add(Ins(OpCodes.Callvirt, setHeight));
            t.Add(Ins(OpCodes.Dup)); t.Add(Ins(OpCodes.Ldc_R8, 20.0));
            t.Add(Ins(OpCodes.Newobj, crCtor)); t.Add(Ins(OpCodes.Callvirt, setCornerRadius));
            t.Add(Ins(OpCodes.Dup)); t.Add(Ins(OpCodes.Ldstr, TileMarker));
            t.Add(Ins(OpCodes.Call, brushFn)); t.Add(Ins(OpCodes.Callvirt, setBorderBrush));
            t.Add(Ins(OpCodes.Dup)); t.Add(Ins(OpCodes.Ldc_R8, 1.0));
            t.Add(Ins(OpCodes.Newobj, thCtor)); t.Add(Ins(OpCodes.Callvirt, MR("set_BorderThickness", "Border", MethodSig.CreateInstance(mod.CorLibTypes.Void, new ValueTypeSig(TR("Microsoft.UI.Xaml.Thickness"))))));
            // radial glow background: rgba(215,38,61,.24)@0 -> #1B1B1B@.75
            // (RadialGradientBrush.get_GradientStops -> IObservableVector, Add via ICollection<GradientStop>)
            t.Add(Ins(OpCodes.Dup)); t.Add(Ins(OpCodes.Newobj, rgCtor));
            t.Add(Ins(OpCodes.Dup));
            t.Add(Ins(OpCodes.Ldc_R8, 0.55)); t.Add(Ins(OpCodes.Ldc_R8, 0.6));
            t.Add(Ins(OpCodes.Newobj, pointCtor)); t.Add(Ins(OpCodes.Callvirt, setCenter));
            t.Add(Ins(OpCodes.Dup)); t.Add(Ins(OpCodes.Callvirt, getStops));
            t.Add(Ins(OpCodes.Dup));
            t.Add(Ins(OpCodes.Newobj, gsCtor));
            t.Add(Ins(OpCodes.Dup));
            t.Add(Ins(OpCodes.Ldstr, "#3DD7263D")); t.Add(Ins(OpCodes.Call, colorOf)); t.Add(Ins(OpCodes.Callvirt, setColor));
            t.Add(Ins(OpCodes.Dup)); t.Add(Ins(OpCodes.Ldc_R8, 0.0)); t.Add(Ins(OpCodes.Callvirt, setOffset));
            t.Add(Ins(OpCodes.Callvirt, gsAdd));
            t.Add(Ins(OpCodes.Newobj, gsCtor));
            t.Add(Ins(OpCodes.Dup));
            t.Add(Ins(OpCodes.Ldstr, "#FF1B1B1B")); t.Add(Ins(OpCodes.Call, colorOf)); t.Add(Ins(OpCodes.Callvirt, setColor));
            t.Add(Ins(OpCodes.Dup)); t.Add(Ins(OpCodes.Ldc_R8, 0.75)); t.Add(Ins(OpCodes.Callvirt, setOffset));
            t.Add(Ins(OpCodes.Callvirt, gsAdd));
            t.Add(Ins(OpCodes.Callvirt, setBorderBg));
            // orb logo image
            t.Add(Ins(OpCodes.Dup)); t.Add(Ins(OpCodes.Newobj, imageCtor));
            t.Add(Ins(OpCodes.Dup));
            t.Add(Ins(OpCodes.Ldstr, "ms-appx:///Assets/app_logo.png"));
            t.Add(Ins(OpCodes.Newobj, uriCtor)); t.Add(Ins(OpCodes.Newobj, bmpCtor));
            t.Add(Ins(OpCodes.Callvirt, setImageSource));
            t.Add(Ins(OpCodes.Callvirt, setChild));
            t.Add(Ins(OpCodes.Stloc, tileLoc));
            for (int k = 0; k < t.Count; k++) ins.Insert(sp + k, t[k]);
            L("Brand-mark tile inserted (" + t.Count + " instrs)");

            // swap the lockup child: ldarg.0; ldfld _mark -> ldloc tile
            int mi = -1;
            for (int i = 0; i < ins.Count; i++)
                if (ins[i].OpCode == OpCodes.Ldfld && ins[i].Operand is IField mf && mf.Name == "_mark"
                    && i > 0 && ins[i - 1].OpCode == OpCodes.Ldarg_0) { mi = i; break; }
            if (mi < 0) throw new Exception("lockup _mark load not found");
            ins.RemoveAt(mi);          // ldfld _mark
            ins[mi - 1] = Ins(OpCodes.Ldloc, tileLoc); // ldarg.0 -> ldloc tile
            L("Lockup child: ShufflerMark -> brand-mark tile");
        }

        // ----2) StackPanel Orientation = Horizontal (idempotent) ----
        if (Dbg)
        {
            var ap2 = mod.GetMemberRefs().FirstOrDefault(m => m.Name == "AppendAllText" && m.DeclaringType != null
                      && m.DeclaringType.FullName == "System.IO.File" && m.MethodSig.Params.Count == 2);
            var markerIns = new List<Instruction>
            {
                Ins(OpCodes.Ldstr, DbgPath),
                Ins(OpCodes.Ldstr, "CTOR ENTER\n")
            };
            if (ap2 != null) markerIns.Add(Ins(OpCodes.Call, ap2));
            else
            {
                markerIns.Add(Ins(OpCodes.Call, FindExisting(m => m.Name == "get_UTF8" && m.DeclaringType != null
                    && m.DeclaringType.FullName == "System.Text.Encoding", "Encoding.get_UTF8")));
                markerIns.Add(Ins(OpCodes.Call, FindExisting(m => m.Name == "AppendAllText" && m.DeclaringType != null
                    && m.DeclaringType.FullName == "System.IO.File" && m.MethodSig.Params.Count == 3, "File.AppendAllText(3)")));
            }
            for (int k = 0; k < markerIns.Count; k++) ins.Insert(k, markerIns[k]);
            L("DBG ctor-entry marker inserted");
        }
        int spIdx = -1;
        for (int i = 0; i + 1 < ins.Count; i++)
            if (ins[i].OpCode == OpCodes.Newobj && ins[i].Operand is IMethod im2 && im2.DeclaringType.Name == "StackPanel") { spIdx = i; break; }
        bool orientDone = false;
        for (int i = spIdx; i >= 0 && i < Math.Min(ins.Count, spIdx + 16); i++)
            if (ins[i].Operand is IMethod imo && imo.Name == "set_Orientation") { orientDone = true; break; }
        if (orientDone) L("LaunchIntro already Horizontal - skipped");
        else
        {
            int insPos = spIdx + 4;
            ins.Insert(insPos, Ins(OpCodes.Dup));
            ins.Insert(insPos + 1, Ins(OpCodes.Ldc_I4_1));
            ins.Insert(insPos + 2, Ins(OpCodes.Callvirt, setOrientation));
            L("LaunchIntro StackPanel -> Horizontal");
        }

        // ----3) Spacing28 ->18 ----
        for (int i = 0; i + 1 < ins.Count; i++)
        {
            if (ins[i + 1].Operand is IMethod im3 && im3.Name == "set_Spacing" && ins[i].Operand is double d && Math.Abs(d - 28.0) < 0.001)
            {
                ins[i].Operand = 18.0;
                L("LaunchIntro Spacing28 ->18");
                break;
            }
        }

        // ----4) Wordmark base colour -> #FFFFFF ----
        for (int i = 0; i < ins.Count; i++)
            if (ins[i].Operand as string == "#F5F5F5") { ins[i].Operand = "#FFFFFF"; L("Wordmark colour -> #FFFFFF"); break; }

        // ----5) Progress: track + fill + swoosh storyboard (replaces ProgressBar) ----
        bool barDone = ins.Any(x => x.Operand as string == TrackMarker);
        if (NoBar) L("Progress bar SKIPPED (nobar)");
        else if (barDone) L("Swoosh progress bar already present - skipped");
        else
        {
            // remove the old ProgressBar block if present
            int pb = -1;
            for (int i = 0; i < ins.Count; i++)
                if (ins[i].OpCode == OpCodes.Newobj && ins[i].Operand is IMethod imb && imb.DeclaringType.Name == "ProgressBar") { pb = i; break; }
            if (pb >= 0)
            {
                int start = -1;
                for (int i = pb; i >= 2; i--)
                    if (ins[i].OpCode == OpCodes.Ldfld && ins[i].Operand is IField rf && rf.Name == "_root"
                        && ins[i - 1].OpCode == OpCodes.Ldarg_0) { start = i - 1; break; }
                int end = -1;
                for (int i = pb; i < ins.Count; i++)
                    if (ins[i].OpCode == OpCodes.Callvirt && ins[i].Operand is IMethod am
                        && am.Name == "Add" && am.DeclaringType.Name == "UIElementCollection") { end = i; break; }
                if (start >= 0 && end > start)
                {
                    for (int i = end; i >= start; i--) ins.RemoveAt(i);
                    L("old ProgressBar block removed");
                }
                else L("WARN ProgressBar bounds not found - left in place");
            }

            var swoosh = GetSwoosh(li);
            var fromSec = FromSeconds();
            var b = new List<Instruction>();
            int sbStartIdx = -1;

            // track: full-width3px, bottom, subtle white8%
            b.Add(Ins(OpCodes.Newobj, borderCtor));
            b.Add(Ins(OpCodes.Dup)); b.Add(Ins(OpCodes.Ldc_R8, 3.0)); b.Add(Ins(OpCodes.Callvirt, setHeight));
            b.Add(Ins(OpCodes.Dup)); b.Add(Ins(OpCodes.Ldc_I4_2)); b.Add(Ins(OpCodes.Callvirt, setVAlign));
            b.Add(Ins(OpCodes.Dup)); b.Add(Ins(OpCodes.Ldstr, TrackMarker));
            b.Add(Ins(OpCodes.Call, brushFn)); b.Add(Ins(OpCodes.Callvirt, setBorderBg));
            b.Add(Ins(OpCodes.Stloc, trackLoc));
            // fill: red pill, left-aligned, translate transform
            b.Add(Ins(OpCodes.Newobj, borderCtor));
            b.Add(Ins(OpCodes.Dup)); b.Add(Ins(OpCodes.Ldc_R8, 164.0)); b.Add(Ins(OpCodes.Callvirt, setWidth));
            b.Add(Ins(OpCodes.Dup)); b.Add(Ins(OpCodes.Ldc_R8, 3.0)); b.Add(Ins(OpCodes.Callvirt, setHeight));
            b.Add(Ins(OpCodes.Dup)); b.Add(Ins(OpCodes.Ldc_I4_0)); b.Add(Ins(OpCodes.Callvirt, setHAlign));
            b.Add(Ins(OpCodes.Dup)); b.Add(Ins(OpCodes.Ldstr, "#D7263D"));
            b.Add(Ins(OpCodes.Call, brushFn)); b.Add(Ins(OpCodes.Callvirt, setBorderBg));
            b.Add(Ins(OpCodes.Dup)); b.Add(Ins(OpCodes.Newobj, ttCtor)); b.Add(Ins(OpCodes.Stloc, ttLocal));
            b.Add(Ins(OpCodes.Ldloc, ttLocal)); b.Add(Ins(OpCodes.Callvirt, setRenderT));
            b.Add(Ins(OpCodes.Dup));
            b.Add(Ins(OpCodes.Ldc_R8, 0.0)); b.Add(Ins(OpCodes.Ldc_R8, 999.0));
            b.Add(Ins(OpCodes.Ldc_R8, 999.0)); b.Add(Ins(OpCodes.Ldc_R8, 0.0));
            b.Add(Ins(OpCodes.Newobj, cr4Ctor)); b.Add(Ins(OpCodes.Callvirt, setCornerRadius));
            b.Add(Ins(OpCodes.Stloc, fillLoc));
            // attach: root(Grid) -> track; track(Border).Child = fill (Border is not a Panel)
            b.Add(Ins(OpCodes.Ldarg_0)); b.Add(Ins(OpCodes.Ldfld, rootField));
            b.Add(Ins(OpCodes.Callvirt, getChildren));
            b.Add(Ins(OpCodes.Ldloc, trackLoc));
            b.Add(Ins(OpCodes.Callvirt, uiAdd));
            b.Add(Ins(OpCodes.Ldloc, trackLoc));
            b.Add(Ins(OpCodes.Ldloc, fillLoc));
            b.Add(Ins(OpCodes.Callvirt, setChild));
            // storyboard: Width + X, forever -> extracted to StartSwoosh(fill, tt) so that any
            // failure there (incl. JIT of that method) surfaces as a catchable exception at
            // the call site; a failure inside the ctor itself can never be caught.
            if (NoStory) L("Storyboard SKIPPED (nostory)");
            else
            {
            sbStartIdx = b.Count;
            var sbl = new List<Instruction>();
            var sbN = new Local(new ClassSig(TR("Microsoft.UI.Xaml.Media.Animation.Storyboard")));
            sbl.Add(Ins(OpCodes.Newobj, sbCtor)); sbl.Add(Ins(OpCodes.Stloc, sbN));
            sbl.Add(Ins(OpCodes.Ldloc, sbN)); sbl.Add(Ins(OpCodes.Callvirt, sbChildren));
            sbl.Add(Ins(OpCodes.Ldarg_0)); sbl.Add(Ins(OpCodes.Ldc_I4_1)); // widthMode = true (Width)
            sbl.Add(Ins(OpCodes.Call, swoosh)); sbl.Add(Ins(OpCodes.Callvirt, tlAdd));
            sbl.Add(Ins(OpCodes.Ldloc, sbN)); sbl.Add(Ins(OpCodes.Callvirt, sbChildren));
            sbl.Add(Ins(OpCodes.Ldarg_1)); sbl.Add(Ins(OpCodes.Ldc_I4_0)); // widthMode = false (X)
            sbl.Add(Ins(OpCodes.Call, swoosh)); sbl.Add(Ins(OpCodes.Callvirt, tlAdd));
            sbl.Add(Ins(OpCodes.Ldloc, sbN)); sbl.Add(Ins(OpCodes.Call, getForever));
            sbl.Add(Ins(OpCodes.Callvirt, setRepeat));
            if (NoBegin) L("Storyboard.Begin SKIPPED (nobegin)");
            else
            {
            sbl.Add(Ins(OpCodes.Ldloc, sbN)); sbl.Add(Ins(OpCodes.Callvirt, sbBegin));
            }
            sbl.Add(Ins(OpCodes.Ret));

            var startM = new MethodDefUser("StartSwoosh",
                MethodSig.CreateStatic(mod.CorLibTypes.Void,
                    new ClassSig(TR("Microsoft.UI.Xaml.Controls.Border")),
                    new ClassSig(TR("Microsoft.UI.Xaml.Media.TranslateTransform"))),
                MethodImplAttributes.IL | MethodImplAttributes.Managed,
                MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig);
            li.Methods.Add(startM);
            var sbBody = new CilBody();
            sbBody.MaxStack = 8;
            sbBody.InitLocals = true;
            sbBody.Variables.Add(sbN);
            foreach (var si in sbl) sbBody.Instructions.Add(si);
            startM.Body = sbBody;
            L("StartSwoosh method added (" + sbl.Count + " instrs)");

            if (NoCall) L("StartSwoosh CALL SKIPPED (nocall)");
            else
            {
            b.Add(Ins(OpCodes.Ldloc, fillLoc));
            b.Add(Ins(OpCodes.Ldloc, ttLocal));
            b.Add(Ins(OpCodes.Call, startM));
            }

            int retIdx = -1;
            for (int i = ins.Count - 1; i >= 0; i--) if (ins[i].OpCode == OpCodes.Ret) { retIdx = i; break; }
            if (retIdx < 0) throw new Exception("LaunchIntro ret not found");

            if (DbgH && sbStartIdx >= 0 && sbStartIdx < b.Count)
            {
                // wrap the StartSwoosh call in try/catch and dump ex.ToString() before rethrowing
                var head = b.GetRange(0, sbStartIdx);
                var tryPart = b.GetRange(sbStartIdx, b.Count - sbStartIdx);
                // normal flow must jump over the handler: leave (NOT br - br out of a try is illegal IL)
                tryPart.Add(Ins(OpCodes.Leave, ins[retIdx]));
                var exLocal = new Local(new ClassSig(TR("System.Exception")));
                ctor.Body.Variables.Add(exLocal);
                var toString = FindExisting(im => im.Name == "ToString" && im.DeclaringType != null && im.DeclaringType.FullName == "System.Object", "Object.ToString");
                IMethod append;
                var f2 = mod.GetMemberRefs().FirstOrDefault(m => m.Name == "AppendAllText" && m.DeclaringType != null
                         && m.DeclaringType.FullName == "System.IO.File" && m.MethodSig.Params.Count == 2);
                if (f2 != null) append = f2;
                else append = FindExisting(m => m.Name == "AppendAllText" && m.DeclaringType != null
                              && m.DeclaringType.FullName == "System.IO.File" && m.MethodSig.Params.Count == 3, "File.AppendAllText(3)");
                var h2 = new List<Instruction>();
                h2.Add(Ins(OpCodes.Stloc, exLocal));
                h2.Add(Ins(OpCodes.Ldstr, DbgPath));
                h2.Add(Ins(OpCodes.Ldloc, exLocal));
                h2.Add(Ins(OpCodes.Callvirt, toString));
                if (append.MethodSig.Params.Count == 3) h2.Add(Ins(OpCodes.Call, FindExisting(m => m.Name == "get_UTF8" && m.DeclaringType != null && m.DeclaringType.FullName == "System.Text.Encoding", "Encoding.get_UTF8")));
                h2.Add(Ins(OpCodes.Call, append));
                h2.Add(Ins(OpCodes.Rethrow));

                var final = new List<Instruction>();
                final.AddRange(head); final.AddRange(tryPart); final.AddRange(h2);
                for (int k = 0; k < final.Count; k++) ins.Insert(retIdx + k, final[k]);
                int tryStart = retIdx + sbStartIdx;
                int tryEnd = retIdx + sbStartIdx + tryPart.Count;
                int hEnd = retIdx + final.Count;
                ctor.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
                {
                    TryStart = ins[tryStart], TryEnd = ins[tryEnd],
                    HandlerStart = ins[tryEnd], HandlerEnd = ins[hEnd],
                    CatchType = TR("System.Exception")
                });
                L("DBG try/catch around StartSwoosh call (" + tryPart.Count + " instrs)");
            }
            else
            {
                for (int k = 0; k < b.Count; k++) ins.Insert(retIdx + k, b[k]);
            }
            if (ctor.Body.MaxStack < 16) ctor.Body.MaxStack = 16;
            L("Swoosh track+fill+call inserted (" + b.Count + " instrs)");
            }
        }

        // ----6) Layout proportions (previous redesign values, idempotent) ----
        var layout = li.Methods.First(x => x.Name == "Layout");
        foreach (var i in layout.Body.Instructions)
        {
            if (i.Operand is double d)
            {
                if (Math.Abs(d - 0.24) < 0.001) { i.Operand = 0.11; L("Layout factor0.24 ->0.11"); }
                else if (Math.Abs(d - 96.0) < 0.001) { i.Operand = 56.0; L("Layout clamp min96 ->56"); }
                else if (Math.Abs(d - 200.0) < 0.001) { i.Operand = 84.0; L("Layout clamp max200 ->84"); }
                else if (Math.Abs(d - 0.2) < 0.001) { i.Operand = 0.62; L("Layout wordmark ratio0.2 ->0.62"); }
            }
        }
    }

    // Play(): drop _mark.PlaySplash (the mark is no longer in the visual tree).
    static void PatchPlay(TypeDef li)
    {
        var play = li.Methods.First(x => x.Name == "Play");
        var ins = play.Body.Instructions;
        int ci = -1;
        for (int i = 0; i < ins.Count; i++)
            if (ins[i].Operand is IMethod pm && pm.Name == "PlaySplash") { ci = i; break; }
        if (ci < 0) { L("PlaySplash call already removed"); return; }
        int start = ci;
        if (start >= 3 && ins[start - 3].OpCode == OpCodes.Ldarg_0
            && ins[start - 2].OpCode == OpCodes.Ldfld && ins[start - 1].OpCode == OpCodes.Ldnull) start -= 3;
        for (int i = ci; i >= start; i--) ins.RemoveAt(i);
        L("PlaySplash call removed (mark not in tree)");
    }

    // Wordmark: Anton SC font + Regular weight.
    static void PatchWordmarkFont()
    {
        var wm = T("Shuffler.Controls.ShufflerWordmark");
        var build = wm.Methods.First(x => x.Name == "Build");
        var ins = build.Body.Instructions;

        int idx = -1, bbh = -1;
        for (int i = 0; i < ins.Count; i++)
        {
            var s0 = ins[i].Operand as string;
            if (s0 != null && s0.Contains("AntonSC")) { idx = -2; break; }
            if (s0 != null && s0.Contains("BBH-Bartle")) bbh = i;
            if (s0 == "DisplayFont" && idx < 0) idx = i;
        }
        if (idx == -2) L("Wordmark font already Anton SC - skipped");
        else if (bbh >= 0) { ins[bbh].Operand = AntonUri; L("Wordmark font BBH Bartle -> Anton SC"); }
        else if (idx >= 0)
        {
            var ffCtor = FindMethodOperand(im => im.Name == ".ctor" && im.DeclaringType.Name == "FontFamily" && im.MethodSig != null && im.MethodSig.Params.Count == 1, "FontFamily(string) ctor");
            int start = idx - 2, end = idx + 2;
            for (int i = end; i >= start; i--) ins.RemoveAt(i);
            ins.Insert(start, Ins(OpCodes.Ldstr, AntonUri));
            ins.Insert(start + 1, Ins(OpCodes.Newobj, ffCtor));
            L("Wordmark font DisplayFont -> Anton SC");
        }
        else throw new Exception("wordmark font anchor not found");

        var normal = FindMethodOperand(im => im.Name == "get_Normal" && im.DeclaringType.Name == "FontWeights", "FontWeights.get_Normal");
        foreach (var i in ins)
            if (i.Operand is IMethod fm && fm.Name == "get_Bold" && fm.DeclaringType.Name == "FontWeights")
            { i.Operand = normal; L("Wordmark weight Bold -> Normal"); break; }

        // spec: font-size 52 (Viewbox keeps it visually fitted; value recorded for parity)
        for (int i = 0; i < ins.Count; i++)
            if (ins[i].Operand is double fs && Math.Abs(fs - 88.0) < 0.001
                && i + 1 < ins.Count && ins[i + 1].Operand is IMethod sm && sm.Name == "set_FontSize")
            { ins[i].Operand = 52.0; L("Wordmark FontSize 88 -> 52"); break; }

        // spec: letter-spacing 0.02em -> CharacterSpacing 20 (thousandths of an em)
        try
        {
            var setCs = FindMethodOperand(im => im.Name == "set_CharacterSpacing" && im.DeclaringType.Name == "TextBlock", "TextBlock.set_CharacterSpacing");
            int csIdx = -1;
            for (int i = 0; i < ins.Count; i++)
                if (ins[i].Operand is IMethod cm && cm.Name == "set_CharacterSpacing") { csIdx = i; break; }
            if (csIdx >= 0) { ins[csIdx - 1].Operand = 20; L("Wordmark CharacterSpacing set to 20"); }
            else
            {
                // insert right after set_FontWeight (dup; call get_Normal; callvirt set_FontWeight)
                int wi = -1;
                for (int i = 0; i < ins.Count; i++)
                    if (ins[i].Operand is IMethod wm2 && wm2.Name == "set_FontWeight") { wi = i; break; }
                if (wi > 0)
                {
                    ins.Insert(wi + 1, Ins(OpCodes.Dup));
                    ins.Insert(wi + 2, Ins(OpCodes.Ldc_I4, 20));
                    ins.Insert(wi + 3, Ins(OpCodes.Callvirt, setCs));
                    L("Wordmark CharacterSpacing inserted (20)");
                }
            }
        }
        catch (Exception e) { L("CharacterSpacing skipped: " + e.Message); }
    }

    static bool NoBar = false, NoOrient = false, NoFont = false, NoTile = false, NoStory = false, NoBegin = false, NoCall = false;
    static bool Dbg = false, DbgH = false;
    const string DbgPath = @"C:\Users\vides\AppData\Local\Temp\opencode\perafilx_work\splash_dbg.txt";
    static void Main(string[] args)
    {
        string dir = args.Length > 0 ? args[0] : ".";
        string suffix = args.Length > 1 ? args[1] : ".splash";
        NoBar = args.Any(a => a == "nobar");
        NoOrient = args.Any(a => a == "noorient");
        NoFont = args.Any(a => a == "nofont");
        NoTile = args.Any(a => a == "notile");
        NoStory = args.Any(a => a == "nostory");
        NoBegin = args.Any(a => a == "nobegin");
        NoCall = args.Any(a => a == "nocall");
        Dbg = args.Any(a => a == "dbg");
        DbgH = args.Any(a => a == "dbgh");
        mod = ModuleDefMD.Load(System.IO.Path.Combine(dir, "shuffler.dll"));
        var li = T("Shuffler.Controls.LaunchIntro");
        PatchLaunchIntro(li);
        PatchPlay(li);
        if (!NoFont) PatchWordmarkFont(); else L("Wordmark font SKIPPED");
        var opts = new dnlib.DotNet.Writer.ModuleWriterOptions(mod);
        opts.MetadataOptions.Flags |= dnlib.DotNet.Writer.MetadataFlags.KeepOldMaxStack;
        mod.Write(System.IO.Path.Combine(dir, "shuffler.dll" + suffix), opts);
        L("WROTE shuffler.dll" + suffix);
    }
}
