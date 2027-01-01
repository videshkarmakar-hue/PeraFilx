using System;
using System.Collections.Generic;
using System.Linq;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

// Removes the injected "Developer Credit" / "About PeraFlix" bottom sidebar items
// (originally added by CreditsPatch/AboutPatch) plus their LaunchCredits/LaunchAbout
// launchers from Shuffler.Controls.Sidebar. Idempotent: safe on binaries that never
// had them, and on binaries where only one of the two was applied.
class RemoveCreditsAboutPatch
{
    static ModuleDef mod;
    static void L(string s) { Console.WriteLine(s); }

    // Removes the 16-instruction block that ends with UIElementCollection.Add and
    // contains the given localizer key (ldstr key).
    static void RemoveBlock(MethodDef build, string key)
    {
        var ins = build.Body.Instructions;
        int k = -1;
        for (int i = 0; i < ins.Count; i++)
            if (ins[i].OpCode == OpCodes.Ldstr && (ins[i].Operand as string) == key) { k = i; break; }
        if (k < 0) { L("Sidebar block '" + key + "' not present (already removed)"); return; }

        // Block start: walking back from the key, the first Ldfld BottomItems must be
        // preceded by the Ldarg_0 that loads the sidebar instance.
        int start = -1;
        for (int i = k; i >= 0; i--)
        {
            if (ins[i].OpCode == OpCodes.Ldfld && ins[i].Operand is IField ff && ff.Name == "BottomItems")
            {
                if (i > 0 && ins[i - 1].OpCode == OpCodes.Ldarg_0) start = i - 1;
                break;
            }
        }
        if (start < 0) { L("WARN block start for '" + key + "' not located - skipped"); return; }

        // Block end: the Callvirt UIElementCollection.Add that consumes the built item.
        int end = -1;
        for (int i = k; i < ins.Count; i++)
            if (ins[i].OpCode == OpCodes.Callvirt && ins[i].Operand is IMethod im
                && im.Name == "Add" && im.DeclaringType.Name == "UIElementCollection") { end = i; break; }
        if (end < 0) { L("WARN block end for '" + key + "' not located - skipped"); return; }

        L("Removing sidebar block '" + key + "' instructions [" + start + ".." + end + "]");
        for (int i = end; i >= start; i--) ins.RemoveAt(i);
    }

    static void Main(string[] args)
    {
        string dir = args.Length > 0 ? args[0] : ".";
        string suffix = args.Length > 1 ? args[1] : ".nocredits";
        mod = ModuleDefMD.Load(System.IO.Path.Combine(dir, "shuffler.dll"));

        var sb = mod.GetTypes().FirstOrDefault(x => x.FullName == "Shuffler.Controls.Sidebar");
        if (sb == null) throw new Exception("TYPE NOT FOUND Shuffler.Controls.Sidebar");
        var build = sb.Methods.FirstOrDefault(x => x.Name == "Build");
        if (build == null || !build.HasBody) throw new Exception("Sidebar.Build not found");

        RemoveBlock(build, "developerCredits");
        RemoveBlock(build, "aboutPeraFlix");

        foreach (var mn in new[] { "LaunchCredits", "LaunchAbout" })
        {
            var m = sb.Methods.FirstOrDefault(x => x.Name == mn);
            if (m != null) { sb.Methods.Remove(m); L("Removed method " + mn); }
            else L("Method " + mn + " not present (already removed)");
        }

        mod.Write(System.IO.Path.Combine(dir, "shuffler.dll" + suffix));
        L("WROTE shuffler.dll" + suffix);
    }
}
