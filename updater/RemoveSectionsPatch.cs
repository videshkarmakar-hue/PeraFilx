using System;
using System.Collections.Generic;
using System.Linq;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

class RemoveSectionsPatch
{
    static ModuleDef mod;
    static void L(string s) { Console.WriteLine(s); }

    static TypeDef T(string fullName)
    {
        var t = mod.GetTypes().FirstOrDefault(x => x.FullName == fullName);
        if (t == null) throw new Exception("TYPE NOT FOUND " + fullName);
        return t;
    }
    static void NopRange(List<Instruction> ins, int start, int endInclusive, string label)
    {
        int count = 0;
        for (int i = start; i <= endInclusive && i < ins.Count; i++)
        {
            ins[i].OpCode = OpCodes.Nop;
            ins[i].Operand = null;
            count++;
        }
        L(label + ": nopped " + count + " instructions [" + start + ".." + endInclusive + "]");
    }

    static void PatchSidebar()
    {
        var sb = T("Shuffler.Controls.Sidebar");
        var build = sb.Methods.First(x => x.Name == "Build");
        var ins = build.Body.Instructions.ToList();
        var list = build.Body.Instructions;

        // --- a) peraflixTile/shufflerTitle statement ---
        int anchor = -1;
        for (int i = 0; i < ins.Count; i++)
        {
            var s = ins[i].Operand as string;
            if (s == "peraflixTitle" || s == "shufflerTitle") { anchor = i; break; }
        }
        if (anchor >= 0)
        {
            int start = -1;
            for (int i = anchor; i >= 2; i--)
            {
                if (ins[i].OpCode == OpCodes.Ldfld && ins[i].Operand is IField f && f.Name == "MoreItems"
                    && ins[i - 1].OpCode == OpCodes.Ldarg_0
                    && ins[i + 1].Operand is IMethod im && im.Name == "get_Children")
                { start = i - 1; break; }
            }
            int end = -1;
            for (int i = anchor; i < ins.Count; i++)
            {
                if (ins[i].Operand is IMethod im && im.Name == "Add" && im.DeclaringType.Name == "UIElementCollection")
                { end = i; break; }
            }
            if (start < 0 || end < 0) throw new Exception("peraflixTitle range not found start=" + start + " end=" + end);
            NopRange(list.ToList(), start, end, "Sidebar peraflixTitle");
        }
        else L("WARN peraflixTitle anchor not found (already removed?)");

        // refresh (NopRange operated on list copy references - same Instruction objects, list is same underlying? ToList() copies references, mutating objects affects list ✓)

        // --- b) feed/parties/lounge/friends tuple array + loop ---
        var cur = build.Body.Instructions.ToList();
        int newArr = -1;
        for (int i = 0; i < cur.Count; i++)
        {
            if (cur[i].OpCode == OpCodes.Newarr && cur[i].Operand is IType it &&
                it.FullName.StartsWith("System.ValueTuple`3") && it.FullName.Contains("System.Int32"))
            { newArr = i; break; }
        }
        if (newArr < 0) throw new Exception("social tuple newarr not found");
        int start2 = newArr - 1; // ldc.i4.4
        int end2 = -1;
        for (int i = newArr; i < cur.Count; i++)
        {
            if (cur[i].Operand is IMethod im && im.Name == "ShowWhenLiveAsync") { end2 = i; break; }
        }
        if (end2 < 0) throw new Exception("ShowWhenLiveAsync call not found");
        // Keep IL valid: jump loop index straight to array.Length (4) so the body never runs.
        // Find get_Length in the loop condition after the array init.
        int lenCall = -1;
        for (int i = newArr; i < cur.Count; i++)
            if (cur[i].OpCode == OpCodes.Ldlen ||
                (cur[i].Operand is IMethod im && im.Name == "get_Length")) { lenCall = i; break; }
        if (lenCall < 0) throw new Exception("loop get_Length not found");
        // loop condition: ldloc var; ldloc array; ldlen  -> var is at lenCall-2, array at lenCall-1
        object loopVar = (lenCall >= 2 ? cur[lenCall - 2].Operand : null);
        if (!(loopVar is Local)) throw new Exception("loop var operand is not Local: " + loopVar);
        if (loopVar == null) throw new Exception("loop var not found");
        bool doneInit = false;
        for (int i = end2 + 1; i < cur.Count && !doneInit; i++)
        {
            // init is before end2 actually (init precedes body); search whole method after newArr instead
            break;
        }
        for (int i = newArr; i < lenCall; i++)
        {
            if (cur[i].OpCode == OpCodes.Stloc && ReferenceEquals(cur[i].Operand, loopVar) ||
                (cur[i].Operand != null && cur[i].Operand.ToString() == loopVar.ToString() && (cur[i].OpCode == OpCodes.Stloc || cur[i].OpCode == OpCodes.Stloc_S)))
            {
                var prev = cur[i - 1];
                prev.OpCode = OpCodes.Ldc_I4;
                prev.Operand = 4;
                L("Sidebar social loop disabled (init=4) at instr " + (i - 1));
                doneInit = true;
                break;
            }
        }
        if (!doneInit) throw new Exception("loop init stloc not found");

        // --- c) OpenShuffler -> ret ---
        var open = sb.Methods.FirstOrDefault(x => x.Name == "OpenShuffler");
        if (open != null && open.HasBody)
        {
            open.Body.Instructions.Clear();
            open.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            open.Body.Variables.Clear(); open.Body.InitLocals = false; open.Body.MaxStack = 1;
            L("OpenShuffler -> ret");
        }
    }

    static void PatchNavigator()
    {
        var nav = T("Shuffler.Services.Navigator");
        var show = nav.Methods.First(x => x.Name == "Show");
        IMethod shellCtor = null;
        foreach (var i in show.Body.Instructions)
            if (i.OpCode == OpCodes.Newobj && i.Operand is IMethod im && im.DeclaringType.Name == "ShellPage")
            { shellCtor = im; break; }
        if (shellCtor == null) throw new Exception("ShellPage ctor not found in Navigator.Show");
        var blocked = new HashSet<string> { "FeedPage", "PartiesPage", "PartyRoomPage", "LoungePage", "FriendsPage", "PostPage", "SocialProfilePage", "ShufflerPage" };
        int n = 0;
        foreach (var i in show.Body.Instructions)
        {
            if (i.OpCode == OpCodes.Newobj && i.Operand is IMethod im && blocked.Contains(im.DeclaringType.Name))
            {
                i.Operand = shellCtor;
                n++;
            }
        }
        L("Navigator: redirected " + n + " page constructions to ShellPage (Home)");
    }

    static void Main(string[] args)
    {
        string dir = args.Length > 0 ? args[0] : ".";
        string suffix = args.Length > 1 ? args[1] : ".nosec";
        mod = ModuleDefMD.Load(System.IO.Path.Combine(dir, "shuffler.dll"));
        PatchSidebar();
        PatchNavigator();
        mod.Write(System.IO.Path.Combine(dir, "shuffler.dll" + suffix));
        L("WROTE shuffler.dll" + suffix);
    }
}
