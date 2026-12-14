using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Wasm2Cs.Runtime;

namespace CsLinux.Jit;


/// <summary>
/// Compiles a validated <see cref="JitFunc"/> to IL (a <see cref="DynamicMethod"/>), which the .NET
/// JIT compiles to native code on its first call. In place of go-linux's arm64 code generator.
/// </summary>
/// <remarks>
/// <para>
/// The compiler keeps a model of the operand stack. A <c>local.get</c> or a constant is not
/// loaded until an instruction uses it, and a result stays on the IL evaluation stack for the
/// instructions after it, so straight-line code becomes IL much as a C# compiler would emit it.
/// Before a branch (and at each block's start and end) the values move to IL locals, one per
/// height and type, so every branch leaves an empty evaluation stack and a block's result is in
/// the local of its height. Few IL instructions and basic blocks keep a big region under the sizes
/// at which .NET stops optimizing a method (MinOpts).
/// </para>
/// <para>
/// Each memory access is tested against the memory's size (fixed once the machine runs). With the
/// guard region after a machine's memory, an address below the memory's end is enough, and a
/// wasm local used as an address is checked, and its host address computed, once until it changes
/// or control reaches a label: kwemu's code reads and writes the guest CPU's registers at offsets
/// of one address. Each loop iteration counts down a budget, and at its end the code asks whether
/// the machine still runs, so that a machine that stops unwinds even a loop that never ends.
/// </para>
/// <para>
/// .NET's JIT compiles a method past some sizes without optimizing it (MinOpts), and such code
/// runs slower than the guest CPU's interpreter, which is compiled ahead of time; a region whose IL
/// gets that big is refused, and the guest CPU interprets it.
/// </para>
/// </remarks>
internal static class JitCompiler
{
    /// <summary>Loop iterations between two checks of whether the machine still runs.</summary>
    internal const int LoopBudget = 1 << 16;

    /// <summary>IL sizes under .NET's MinOpts limits, with a margin: IL instructions take about 3 bytes each here.</summary>
    internal const int MaxIlBytes = 57_000, MaxIlInstructions = 19_000, MaxBlocks = 1_800, MaxIlLocals = 1_900;

    /// <summary>
    /// A compiled function's parameters: those of kwemu's stubs, (x, cpu, irqp, jl) -> i64, after
    /// the object it is bound to (a <see cref="JitCode"/>), so that the kernel's table calls it as
    /// it calls any of its functions.
    /// </summary>
    private static readonly Type[] s_params = [typeof(object), typeof(long), typeof(long), typeof(long), typeof(long)];

    private static MethodInfo M([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods | DynamicallyAccessedMemberTypes.NonPublicMethods)] Type t, string name, params Type[] args)
        => t.GetMethod(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, args, null)
           ?? throw new MissingMethodException(t.Name, name);

    private static readonly MethodInfo s_yield = M(typeof(JitCode), nameof(JitCode.Yield), typeof(object));
    private static readonly MethodInfo s_unreachable = M(typeof(JitOps), nameof(JitOps.Unreachable));
    private static readonly MethodInfo s_opaque = M(typeof(JitOps), nameof(JitOps.Opaque), typeof(nint));
    private static readonly MethodInfo s_outOfBounds = M(typeof(JitOps), nameof(JitOps.OutOfBounds));
    private static readonly MethodInfo s_tableIndex = M(typeof(JitOps), nameof(JitOps.TableIndex), typeof(long));
    private static readonly FieldInfo s_kernelTable = typeof(JitCode).GetField(nameof(JitCode.KernelTable), BindingFlags.NonPublic | BindingFlags.Instance)!;
    private static readonly MethodInfo s_callee = typeof(Table).GetMethod(nameof(Table.Callee), [typeof(uint), typeof(int)])!;
    private static readonly FieldInfo s_entryFn = typeof(TableEntry).GetField(nameof(TableEntry.Fn))!;
    private static readonly FieldInfo s_entryInstance = typeof(TableEntry).GetField(nameof(TableEntry.Instance))!;
    private static readonly Type[] s_calleeParams = [typeof(object), typeof(long), typeof(long), typeof(long), typeof(long)];

    /// <summary>The type of the functions compiled code calls through the kernel's table: its own.</summary>
    private static readonly int s_tableType = TypeRegistry.Get("llll_l");

    /// <summary>An <see cref="ILGenerator"/> that counts the instructions it emits.</summary>
    private sealed class Il(ILGenerator inner)
    {
        public readonly ILGenerator Inner = inner;
        public int Count;
        public int ILOffset => Inner.ILOffset;
        public Label DefineLabel() => Inner.DefineLabel();
        public void MarkLabel(Label l) => Inner.MarkLabel(l);
        public LocalBuilder DeclareLocal(Type t) => Inner.DeclareLocal(t);
        public void Emit(OpCode op) { Count++; Inner.Emit(op); }
        public void Emit(OpCode op, int v) { Count++; Inner.Emit(op, v); }
        public void Emit(OpCode op, long v) { Count++; Inner.Emit(op, v); }
        public void Emit(OpCode op, short v) { Count++; Inner.Emit(op, v); }
        public void Emit(OpCode op, sbyte v) { Count++; Inner.Emit(op, v); }
        public void Emit(OpCode op, byte v) { Count++; Inner.Emit(op, v); }
        public void Emit(OpCode op, Label l) { Count++; Inner.Emit(op, l); }
        public void Emit(OpCode op, Label[] l) { Count++; Inner.Emit(op, l); }
        public void Emit(OpCode op, LocalBuilder l) { Count++; Inner.Emit(op, l); }
        public void Emit(OpCode op, MethodInfo m) { Count++; Inner.Emit(op, m); }
        public void Emit(OpCode op, Type t) { Count++; Inner.Emit(op, t); }
        public void Emit(OpCode op, FieldInfo f) { Count++; Inner.Emit(op, f); }
        public void EmitCalli(Type ret, Type[] args) { Count++; Inner.EmitCalli(OpCodes.Calli, CallingConventions.Standard, ret, args, null); }
    }

    private struct Ctl
    {
        public byte Op;
        public ValType Result;
        public int Height;
        public Label End, Else, Start;
        public int EndAt, ElseAt;
        public bool Dead;
        public readonly ValType LabelType => Op == Jit.Op.Loop ? ValType.None : Result;
    }

    /// <summary>Where a value of the operand stack is.</summary>
    private enum Kind : byte
    {
        /// <summary>In the IL local of its height and type.</summary>
        Slot,
        /// <summary>Not loaded yet: the value of a wasm local, which no instruction has set since.</summary>
        Local,
        /// <summary>Not loaded yet: a constant.</summary>
        Const,
        /// <summary>On the IL evaluation stack, in the order of the operand stack.</summary>
        Stack,
    }

    private struct Value
    {
        public ValType Type;
        public Kind Kind;
        public int Local;
        public long Const;
    }

    private sealed class Emitter(Il il, LocalBuilder[] locals)
    {
        public readonly Il IL = il;
        public readonly List<Value> Values = [];
        private readonly Dictionary<(int, ValType), LocalBuilder> _slots = [];

        public int Height => Values.Count;
        public int Slots => _slots.Count;
        public Value Top => Values[^1];

        public LocalBuilder Slot(int h, ValType t)
        {
            if (!_slots.TryGetValue((h, t), out var l)) _slots[(h, t)] = l = IL.DeclareLocal(t == ValType.I32 ? typeof(int) : typeof(long));
            return l;
        }

        /// <summary>Loads a value that is not on the evaluation stack.</summary>
        public void Load(int h)
        {
            var v = Values[h];
            switch (v.Kind)
            {
                case Kind.Slot: IL.Emit(OpCodes.Ldloc, Slot(h, v.Type)); break;
                case Kind.Local: IL.Emit(OpCodes.Ldloc, locals[v.Local]); break;
                case Kind.Const when v.Type == ValType.I32: EmitI4(IL, (int)v.Const); break;
                case Kind.Const: EmitI8(IL, v.Const); break;
                default: throw new InvalidOperationException("a value on the evaluation stack loaded again");
            }
        }

        /// <summary>Moves a value that is not on the evaluation stack into its slot.</summary>
        public void ToSlot(int h)
        {
            var v = Values[h];
            if (v.Kind == Kind.Slot) return;
            Load(h);
            IL.Emit(OpCodes.Stloc, Slot(h, v.Type));
            Values[h] = v with { Kind = Kind.Slot };
        }

        /// <summary>Stores into their slots the values on the evaluation stack at or above height <paramref name="from"/>.</summary>
        public void SpillStack(int from = 0)
        {
            for (int h = Height - 1; h >= from; h--)
            {
                var v = Values[h];
                if (v.Kind != Kind.Stack) continue;
                IL.Emit(OpCodes.Stloc, Slot(h, v.Type));
                Values[h] = v with { Kind = Kind.Slot };
            }
        }

        /// <summary>Empties the evaluation stack and loads every wasm local still pending: before control flow.</summary>
        public void Flush()
        {
            SpillStack();
            for (int h = 0; h < Height; h++)
                if (Values[h].Kind == Kind.Local) ToSlot(h);
        }

        /// <summary>Puts the top <paramref name="n"/> values on the evaluation stack, in order.</summary>
        public void Operands(int n)
        {
            int first = Height - n;
            int p = first;
            while (p < Height && Values[p].Kind == Kind.Stack) p++;
            // A value on the evaluation stack above one that is not cannot stay there.
            SpillStack(p);
            for (int h = p; h < Height; h++) Load(h);
        }

        public void Pop(int n) => Values.RemoveRange(Height - n, n);

        /// <summary>Pushes the result an instruction left on the evaluation stack.</summary>
        public void PushStack(ValType t) => Values.Add(new Value { Type = t, Kind = Kind.Stack });

        /// <summary>Before wasm local <paramref name="local"/> changes: the values pending on it are loaded.</summary>
        public void Detach(int local)
        {
            for (int h = 0; h < Height; h++)
                if (Values[h].Kind == Kind.Local && Values[h].Local == local) ToSlot(h);
        }

        /// <summary>Drops the values above height <paramref name="h"/>: only after a flush or dead code.</summary>
        public void Truncate(int h) => Values.RemoveRange(h, Height - h);
    }

    [RequiresDynamicCode("compiles to IL")]
    /// <param name="guardBytes">
    /// Inaccessible address space right after the memory, which ends the process when touched: an
    /// address below the memory's end whose access ends in it needs no other check. 0 checks the
    /// whole extent of each access.
    /// </param>
    /// <param name="memoryBase">Where the memory is: it never moves, and the code has its address built in.</param>
    public static DynamicMethod Compile(JitFunc f, ulong memoryBytes, ulong guardBytes, nint memoryBase, string name)
    {
        // Accesses whose offset reaches past this are checked in full: the guard covers any smaller one.
        // With a guard of 4 GiB after a memory of at most 4 GiB, base + (uint)address + offset
        // stays in the memory or its guard: an address is cut to 32 bits instead of checked, as the
        // kernel's own translated code does (kwemu's addresses are into the guest's RAM, which is
        // below 4 GiB); an access that strays faults in the guard, as one of the kernel's would.
        bool wrapAll = guardBytes >= 4UL << 30 && memoryBytes <= 4UL << 30;
        guardBytes = Math.Min(guardBytes, 1UL << 30);
        var dm = new DynamicMethod(name, typeof(long), s_params, typeof(JitCompiler).Module, skipVisibility: true);
        // At most 16 KiB to start: it doubles to the 64 KiB a method's IL may take, below the large object heap.
        var il = new Il(dm.GetILGenerator(Math.Min(f.Code.Count * 8 + 64, 16 << 10)));
        // Called with no object first, the method only returns: JitCode.Prepare has .NET compile it
        // that way, off the guest's thread. The table always passes its object.
        var body = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brtrue, body);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(body);
        var locals = new LocalBuilder[f.Locals.Length];
        for (int i = 0; i < f.Locals.Length; i++) locals[i] = il.DeclareLocal(f.Locals[i] == ValType.I32 ? typeof(int) : typeof(long));
        for (int i = 0; i < JitModule.NumParams; i++)
        {
            il.Emit(OpCodes.Ldarg, (short)(1 + i));
            il.Emit(OpCodes.Stloc, locals[i]);
        }
        var budget = il.DeclareLocal(typeof(int));
        il.Emit(OpCodes.Ldc_I4, LoopBudget);
        il.Emit(OpCodes.Stloc, budget);

        var e = new Emitter(il, locals);
        // The access at the address on the evaluation stack: the offset, then the load or store.
        void EmitAccess(byte op, ulong offset, ulong size, bool load, ValType vt, int ah)
        {
            if (offset != 0)
            {
                EmitI4(il, (int)offset);
                il.Emit(OpCodes.Add);
            }
            if (load)
            {
                if (size > 1) il.Emit(OpCodes.Unaligned, (byte)1);
                EmitLoad(il, op);
                e.Pop(1);
                e.PushStack(vt);
            }
            else
            {
                e.Load(ah + 1);
                // An i64 stored narrower is cut first: unaligned. prefixes the store itself.
                if (op is Op.I64Store8 or Op.I64Store16 or Op.I64Store32) il.Emit(OpCodes.Conv_I4);
                if (size > 1) il.Emit(OpCodes.Unaligned, (byte)1);
                EmitStore(il, op);
                e.Pop(2);
            }
        }
        // The memory's address, in a local the JIT cannot fold into each access's displacement: a
        // constant per access is a 64-bit immediate the register allocator keeps spilling.
        var baseLocal = il.DeclareLocal(typeof(nint));
        il.Emit(OpCodes.Ldc_I8, (long)memoryBase);
        il.Emit(OpCodes.Conv_I);
        il.Emit(OpCodes.Call, s_opaque);
        il.Emit(OpCodes.Stloc, baseLocal);
        void EmitBase() => il.Emit(OpCodes.Ldloc, baseLocal);
        // What straight-line code knows of wasm locals used as addresses: the largest address proven
        // in bounds, and whether the host address is in the local's pointer.
        var checkedTo = new Dictionary<int, long>();
        var pointerReady = new HashSet<int>();
        var pointers = new Dictionary<int, LocalBuilder>();
        var oob = il.DefineLabel();
        bool usesOob = false;
        void Forget()
        {
            checkedTo.Clear();
            pointerReady.Clear();
        }
        // Basic blocks, as .NET's JIT counts them, roughly: it stops optimizing past MaxBlocks.
        int blocks = 1;
        void Mark(Label l)
        {
            blocks++;
            il.MarkLabel(l);
            Forget();
        }
        // addr (on the evaluation stack) > limit: out of bounds.
        void EmitCheck(long limit, bool stackBelow)
        {
            EmitI8(il, limit);
            if (!stackBelow)
            {
                il.Emit(OpCodes.Bgt_Un, oob);
                blocks++;
                usesOob = true;
                return;
            }
            // A branch out takes the evaluation stack along: a trap of its own.
            var inBounds = il.DefineLabel();
            il.Emit(OpCodes.Ble_Un, inBounds);
            il.Emit(OpCodes.Call, s_outOfBounds);
            il.Emit(OpCodes.Throw);
            il.MarkLabel(inBounds);
            blocks += 2;
        }
        var ctls = new List<Ctl> { new() { Op = Op.Block, Result = ValType.I64, Height = 0, End = il.DefineLabel(), EndAt = f.Code.Count - 1, ElseAt = f.Code.Count - 1 } };

        // The block's result, if any, into the slot of its height: what a block's end and a branch to it agree on.
        void ResultToSlot(int height, ValType t)
        {
            if (t == ValType.None) return;
            int top = e.Height - 1;
            var v = e.Values[top];
            if (top == height && v.Kind == Kind.Slot) return;
            e.Load(top);
            il.Emit(OpCodes.Stloc, e.Slot(height, t));
        }

        // A branch to ctls[^1 - depth], with an empty evaluation stack.
        void Branch(int depth)
        {
            var c = ctls[ctls.Count - 1 - depth];
            if (c.Op == Op.Loop)
            {
                il.Emit(OpCodes.Br, c.Start);
                return;
            }
            ResultToSlot(c.Height, c.LabelType);
            il.Emit(OpCodes.Br, c.End);
            blocks++;
        }

        LocalBuilder? entry = null;
        var code = f.Code;
        for (int i = 0; i < code.Count; i++)
        {
            var inst = code[i];
            byte op = inst.Op;
            bool deadAfter = false;
            switch (op)
            {
                case Op.Nop:
                    break;
                case Op.Unreachable:
                    il.Emit(OpCodes.Call, s_unreachable);
                    il.Emit(OpCodes.Throw);
                    deadAfter = true;
                    break;
                case Op.Block:
                    e.Flush();
                    ctls.Add(new Ctl { Op = op, Result = (ValType)inst.Imm, Height = e.Height, End = il.DefineLabel(), EndAt = inst.End, ElseAt = inst.End });
                    break;
                case Op.Loop:
                {
                    e.Flush();
                    var start = il.DefineLabel();
                    Mark(start);
                    // if (--budget == 0) { Yield(self); budget = LoopBudget; }
                    var go = il.DefineLabel();
                    il.Emit(OpCodes.Ldloc, budget);
                    il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(OpCodes.Sub);
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Stloc, budget);
                    il.Emit(OpCodes.Brtrue, go);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Call, s_yield);
                    il.Emit(OpCodes.Ldc_I4, LoopBudget);
                    il.Emit(OpCodes.Stloc, budget);
                    il.MarkLabel(go);
                    blocks += 2;
                    ctls.Add(new Ctl { Op = op, Result = (ValType)inst.Imm, Height = e.Height, Start = start, End = il.DefineLabel(), EndAt = inst.End, ElseAt = inst.End });
                    break;
                }
                case Op.If:
                {
                    e.Flush();
                    e.Load(e.Height - 1);
                    e.Pop(1);
                    var els = il.DefineLabel();
                    il.Emit(OpCodes.Brfalse, els);
                    blocks++;
                    ctls.Add(new Ctl { Op = op, Result = (ValType)inst.Imm, Height = e.Height, End = il.DefineLabel(), Else = els, EndAt = inst.End, ElseAt = inst.Else });
                    break;
                }
                case Op.Else:
                {
                    var c = ctls[^1];
                    if (!c.Dead)
                    {
                        e.Flush();
                        ResultToSlot(c.Height, c.Result);
                        il.Emit(OpCodes.Br, c.End);
                    }
                    Mark(c.Else);
                    e.Truncate(c.Height);
                    c.Op = Op.Else;
                    c.Dead = false;
                    c.ElseAt = c.EndAt;
                    ctls[^1] = c;
                    break;
                }
                case Op.End:
                {
                    var c = ctls[^1];
                    ctls.RemoveAt(ctls.Count - 1);
                    if (!c.Dead)
                    {
                        e.Flush();
                        ResultToSlot(c.Height, c.Result);
                    }
                    if (c.Op == Op.If) il.MarkLabel(c.Else);
                    Mark(c.End);
                    e.Truncate(c.Height);
                    if (c.Result != ValType.None) e.Values.Add(new Value { Type = c.Result, Kind = Kind.Slot });
                    if (ctls.Count == 0)
                    {
                        il.Emit(OpCodes.Ldloc, e.Slot(0, ValType.I64));
                        il.Emit(OpCodes.Ret);
                    }
                    break;
                }
                case Op.Br:
                    e.Flush();
                    Branch((int)inst.Imm);
                    deadAfter = true;
                    break;
                case Op.BrIf:
                {
                    e.Flush();
                    e.Load(e.Height - 1);
                    e.Pop(1);
                    var skip = il.DefineLabel();
                    il.Emit(OpCodes.Brfalse, skip);
                    Branch((int)inst.Imm);
                    il.MarkLabel(skip);
                    blocks += 2;
                    break;
                }
                case Op.BrTable:
                {
                    e.Flush();
                    e.Load(e.Height - 1);
                    e.Pop(1);
                    var table = inst.Table!;
                    var targets = new Label[table.Length];
                    for (int k = 0; k < targets.Length; k++) targets[k] = il.DefineLabel();
                    il.Emit(OpCodes.Switch, targets[..^1]);
                    il.Emit(OpCodes.Br, targets[^1]);
                    for (int k = 0; k < targets.Length; k++)
                    {
                        Mark(targets[k]);
                        Branch((int)table[k]);
                    }
                    deadAfter = true;
                    break;
                }
                case Op.Return:
                    e.Flush();
                    e.Load(e.Height - 1);
                    il.Emit(OpCodes.Ret);
                    deadAfter = true;
                    break;
                case Op.CallIndirect or Op.ReturnCallIndirect:
                {
                    // The entry of the kernel's table the index names, checked as the kernel's
                    // own call_indirect checks it, then its function called as the table calls
                    // its functions, with its instance first. return_call_indirect (kwemu's
                    // chaining into the code of the block a region leaves for) is a tail call:
                    // a chain of regions does not grow the stack.
                    e.SpillStack();
                    int h0 = e.Height - JitModule.NumParams - 1;
                    entry ??= il.DeclareLocal(typeof(TableEntry).MakeByRefType());
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Castclass, typeof(JitCode));
                    il.Emit(OpCodes.Ldfld, s_kernelTable);
                    e.Load(h0 + JitModule.NumParams);
                    il.Emit(OpCodes.Call, s_tableIndex);
                    EmitI4(il, s_tableType);
                    il.Emit(OpCodes.Callvirt, s_callee);
                    il.Emit(OpCodes.Stloc, entry);
                    il.Emit(OpCodes.Ldloc, entry);
                    il.Emit(OpCodes.Ldfld, s_entryInstance);
                    for (int k = 0; k < JitModule.NumParams; k++) e.Load(h0 + k);
                    il.Emit(OpCodes.Ldloc, entry);
                    il.Emit(OpCodes.Ldfld, s_entryFn);
                    if (op == Op.ReturnCallIndirect) il.Emit(OpCodes.Tailcall);
                    il.EmitCalli(typeof(long), s_calleeParams);
                    e.Pop(JitModule.NumParams + 1);
                    if (op == Op.ReturnCallIndirect)
                    {
                        il.Emit(OpCodes.Ret);
                        deadAfter = true;
                    }
                    else e.PushStack(ValType.I64);
                    break;
                }
                case Op.Drop:
                    if (e.Top.Kind == Kind.Stack) il.Emit(OpCodes.Pop);
                    e.Pop(1);
                    break;
                case Op.Select:
                {
                    // b ^ ((a ^ b) & -(c != 0)): no branch, and no call the JIT might not inline in a big method.
                    var t = e.Values[e.Height - 2].Type;
                    int h = e.Height - 3;
                    e.SpillStack(h);
                    e.Load(h + 1);
                    e.Load(h);
                    e.Load(h + 1);
                    il.Emit(OpCodes.Xor);
                    e.Load(h + 2);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Cgt_Un);
                    if (t == ValType.I64) il.Emit(OpCodes.Conv_I8);
                    il.Emit(OpCodes.Neg);
                    il.Emit(OpCodes.And);
                    il.Emit(OpCodes.Xor);
                    e.Pop(3);
                    e.PushStack(t);
                    break;
                }
                case Op.LocalGet:
                    e.Values.Add(new Value { Type = f.Locals[inst.Imm], Kind = Kind.Local, Local = (int)inst.Imm });
                    break;
                case Op.LocalSet:
                case Op.LocalTee:
                {
                    int x = (int)inst.Imm;
                    var v = e.Top;
                    if (v.Kind == Kind.Local && v.Local == x)
                    {
                        if (op == Op.LocalSet) e.Pop(1);
                        break;
                    }
                    if (v.Kind != Kind.Stack) e.Load(e.Height - 1);
                    e.Pop(1);
                    // What is pending on the local's old value is loaded first; the new one stays on the evaluation stack meanwhile.
                    e.Detach(x);
                    il.Emit(OpCodes.Stloc, locals[x]);
                    checkedTo.Remove(x);
                    pointerReady.Remove(x);
                    if (op == Op.LocalTee) e.Values.Add(new Value { Type = v.Type, Kind = Kind.Local, Local = x });
                    break;
                }
                case Op.I32Const:
                    e.Values.Add(new Value { Type = ValType.I32, Kind = Kind.Const, Const = (int)(uint)inst.Imm });
                    break;
                case Op.I64Const:
                    e.Values.Add(new Value { Type = ValType.I64, Kind = Kind.Const, Const = (long)inst.Imm });
                    break;
                default:
                    if (Op.MemAccess(op, out ulong size, out bool load, out var vt))
                    {
                        ulong offset = inst.Imm;
                        if (offset > memoryBytes || size > memoryBytes - offset) throw new JitRefusedException("an access past the memory's end");
                        // The largest address that passes: one in the memory whose access ends at most in
                        // the guard region after it, or else one whose access ends in the memory.
                        long limit = offset + size <= guardBytes ? (long)(memoryBytes - 1) : (long)(memoryBytes - offset - size);
                        int n = load ? 1 : 2;
                        int ah = e.Height - n;
                        if (wrapAll && offset + size <= memoryBytes && (load || e.Values[ah + 1].Kind != Kind.Stack))
                        {
                            var a = e.Values[ah];
                            if (a.Kind == Kind.Local)
                            {
                                int l = a.Local;
                                if (!pointerReady.Contains(l))
                                {
                                    if (!pointers.TryGetValue(l, out var pl)) pointers[l] = pl = il.DeclareLocal(typeof(nint));
                                    il.Emit(OpCodes.Ldloc, locals[l]);
                                    il.Emit(OpCodes.Conv_U4);
                                    il.Emit(OpCodes.Conv_U);
                                    EmitBase();
                                    il.Emit(OpCodes.Add);
                                    il.Emit(OpCodes.Stloc, pl);
                                    pointerReady.Add(l);
                                }
                                il.Emit(OpCodes.Ldloc, pointers[l]);
                            }
                            else
                            {
                                // On the evaluation stack (its top: a stored value is not there), or loadable.
                                if (a.Kind != Kind.Stack) e.Load(ah);
                                il.Emit(OpCodes.Conv_U4);
                                il.Emit(OpCodes.Conv_U);
                                EmitBase();
                                il.Emit(OpCodes.Add);
                            }
                            EmitAccess(op, offset, size, load, vt, ah);
                            break;
                        }
                        // An address must be below what it is stored to on the evaluation stack.
                        e.SpillStack(ah);
                        var av = e.Values[ah];
                        bool stackBelow = false;
                        for (int h = 0; h < ah; h++) stackBelow |= e.Values[h].Kind == Kind.Stack;
                        if (av.Kind == Kind.Local)
                        {
                            // A local's address is checked, and its host address computed, once until it changes or a label.
                            int l = av.Local;
                            if (!checkedTo.TryGetValue(l, out long proven) || proven > limit)
                            {
                                il.Emit(OpCodes.Ldloc, locals[l]);
                                EmitCheck(limit, stackBelow);
                                checkedTo[l] = limit;
                            }
                            if (!pointerReady.Contains(l))
                            {
                                if (!pointers.TryGetValue(l, out var pl)) pointers[l] = pl = il.DeclareLocal(typeof(nint));
                                EmitBase();
                                il.Emit(OpCodes.Ldloc, locals[l]);
                                il.Emit(OpCodes.Conv_I);
                                il.Emit(OpCodes.Add);
                                il.Emit(OpCodes.Stloc, pl);
                                pointerReady.Add(l);
                            }
                            il.Emit(OpCodes.Ldloc, pointers[l]);
                        }
                        else
                        {
                            e.ToSlot(ah);
                            e.Load(ah);
                            EmitCheck(limit, stackBelow);
                            EmitBase();
                            e.Load(ah);
                            il.Emit(OpCodes.Conv_I);
                            il.Emit(OpCodes.Add);
                        }
                        EmitAccess(op, offset, size, load, vt, ah);
                        break;
                    }
                    Op.NumericSig(op, out _, out var bt, out var res);
                    int arity = bt == ValType.None ? 1 : 2;
                    e.Operands(arity);
                    EmitNumeric(il, op, bt == ValType.I64);
                    e.Pop(arity);
                    e.PushStack(res);
                    break;
            }
            if (deadAfter)
            {
                // The rest of the block is never reached: on to its else or end.
                var c = ctls[^1];
                c.Dead = true;
                ctls[^1] = c;
                i = (c.Op == Op.If ? c.ElseAt : c.EndAt) - 1;
            }
        }
        if (usesOob)
        {
            il.MarkLabel(oob);
            il.Emit(OpCodes.Call, s_outOfBounds);
            il.Emit(OpCodes.Throw);
        }
        // Past these sizes .NET's JIT compiles a method without optimizing it (MinOpts: over 60000
        // bytes of IL, 20000 instructions, 2000 basic blocks or 2000 locals), and such code runs
        // slower than the guest CPU's interpreter: the guest CPU interprets the region instead.
        if (il.ILOffset > MaxIlBytes || il.Count > MaxIlInstructions || blocks > MaxBlocks || locals.Length + e.Slots + pointers.Count > MaxIlLocals)
            throw new JitRefusedException($"too big to be optimized: {il.ILOffset} bytes and {il.Count} instructions of IL, about {blocks} blocks");
        return dm;
    }

    /// <summary>An int32 constant in its shortest form.</summary>
    private static void EmitI4(Il il, int v)
    {
        switch (v)
        {
            case -1: il.Emit(OpCodes.Ldc_I4_M1); return;
            case 0: il.Emit(OpCodes.Ldc_I4_0); return;
            case 1: il.Emit(OpCodes.Ldc_I4_1); return;
            case 2: il.Emit(OpCodes.Ldc_I4_2); return;
            case 3: il.Emit(OpCodes.Ldc_I4_3); return;
            case 4: il.Emit(OpCodes.Ldc_I4_4); return;
            case 5: il.Emit(OpCodes.Ldc_I4_5); return;
            case 6: il.Emit(OpCodes.Ldc_I4_6); return;
            case 7: il.Emit(OpCodes.Ldc_I4_7); return;
            case 8: il.Emit(OpCodes.Ldc_I4_8); return;
        }
        if (v is >= sbyte.MinValue and <= sbyte.MaxValue) il.Emit(OpCodes.Ldc_I4_S, (sbyte)v);
        else il.Emit(OpCodes.Ldc_I4, v);
    }

    /// <summary>An int64 constant: one instruction, as instructions are what limits a method's size most here.</summary>
    private static void EmitI8(Il il, long v) => il.Emit(OpCodes.Ldc_I8, v);

    private static void EmitLoad(Il il, byte op)
    {
        switch (op)
        {
            case Op.I32Load: il.Emit(OpCodes.Ldind_I4); break;
            case Op.I64Load: il.Emit(OpCodes.Ldind_I8); break;
            case Op.I32Load8S: il.Emit(OpCodes.Ldind_I1); break;
            case Op.I32Load8U: il.Emit(OpCodes.Ldind_U1); break;
            case Op.I32Load16S: il.Emit(OpCodes.Ldind_I2); break;
            case Op.I32Load16U: il.Emit(OpCodes.Ldind_U2); break;
            case Op.I64Load8S: il.Emit(OpCodes.Ldind_I1); il.Emit(OpCodes.Conv_I8); break;
            case Op.I64Load8U: il.Emit(OpCodes.Ldind_U1); il.Emit(OpCodes.Conv_U8); break;
            case Op.I64Load16S: il.Emit(OpCodes.Ldind_I2); il.Emit(OpCodes.Conv_I8); break;
            case Op.I64Load16U: il.Emit(OpCodes.Ldind_U2); il.Emit(OpCodes.Conv_U8); break;
            case Op.I64Load32S: il.Emit(OpCodes.Ldind_I4); il.Emit(OpCodes.Conv_I8); break;
            case Op.I64Load32U: il.Emit(OpCodes.Ldind_U4); il.Emit(OpCodes.Conv_U8); break;
        }
    }

    private static void EmitStore(Il il, byte op)
    {
        switch (op)
        {
            case Op.I32Store: il.Emit(OpCodes.Stind_I4); break;
            case Op.I64Store: il.Emit(OpCodes.Stind_I8); break;
            case Op.I32Store8: il.Emit(OpCodes.Stind_I1); break;
            case Op.I32Store16: il.Emit(OpCodes.Stind_I2); break;
            case Op.I64Store8: il.Emit(OpCodes.Stind_I1); break;
            case Op.I64Store16: il.Emit(OpCodes.Stind_I2); break;
            case Op.I64Store32: il.Emit(OpCodes.Stind_I4); break;
        }
    }

    private static readonly MethodInfo s_clz32 = M(typeof(BitOperations), nameof(BitOperations.LeadingZeroCount), typeof(uint));
    private static readonly MethodInfo s_ctz32 = M(typeof(BitOperations), nameof(BitOperations.TrailingZeroCount), typeof(uint));
    private static readonly MethodInfo s_pop32 = M(typeof(BitOperations), nameof(BitOperations.PopCount), typeof(uint));
    private static readonly MethodInfo s_rotl32 = M(typeof(BitOperations), nameof(BitOperations.RotateLeft), typeof(uint), typeof(int));
    private static readonly MethodInfo s_rotr32 = M(typeof(BitOperations), nameof(BitOperations.RotateRight), typeof(uint), typeof(int));
    private static readonly MethodInfo s_clz64 = M(typeof(BitOperations), nameof(BitOperations.LeadingZeroCount), typeof(ulong));
    private static readonly MethodInfo s_ctz64 = M(typeof(BitOperations), nameof(BitOperations.TrailingZeroCount), typeof(ulong));
    private static readonly MethodInfo s_pop64 = M(typeof(BitOperations), nameof(BitOperations.PopCount), typeof(ulong));
    private static readonly MethodInfo s_rotl64 = M(typeof(BitOperations), nameof(BitOperations.RotateLeft), typeof(ulong), typeof(int));
    private static readonly MethodInfo s_rotr64 = M(typeof(BitOperations), nameof(BitOperations.RotateRight), typeof(ulong), typeof(int));

    private static void EmitNumeric(Il il, byte op, bool is64)
    {
        void Not() { il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); }
        void Shift(OpCode code)
        {
            if (is64) il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Ldc_I4_S, (sbyte)(is64 ? 63 : 31));
            il.Emit(OpCodes.And);
            il.Emit(code);
        }
        void Rotate(MethodInfo m)
        {
            if (is64) il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Call, m);
        }
        void Call(string name, Type t) => il.Emit(OpCodes.Call, M(typeof(JitOps), name, t, t));
        switch (op)
        {
            case Op.I32Eqz: il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); break;
            case Op.I64Eqz: il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Conv_I8); il.Emit(OpCodes.Ceq); break;
            case Op.I32Clz: il.Emit(OpCodes.Call, s_clz32); break;
            case Op.I32Ctz: il.Emit(OpCodes.Call, s_ctz32); break;
            case Op.I32Popcnt: il.Emit(OpCodes.Call, s_pop32); break;
            case Op.I64Clz: il.Emit(OpCodes.Call, s_clz64); il.Emit(OpCodes.Conv_I8); break;
            case Op.I64Ctz: il.Emit(OpCodes.Call, s_ctz64); il.Emit(OpCodes.Conv_I8); break;
            case Op.I64Popcnt: il.Emit(OpCodes.Call, s_pop64); il.Emit(OpCodes.Conv_I8); break;
            case Op.I32WrapI64: il.Emit(OpCodes.Conv_I4); break;
            case Op.I64ExtendI32S: il.Emit(OpCodes.Conv_I8); break;
            case Op.I64ExtendI32U: il.Emit(OpCodes.Conv_U8); break;
            case Op.I32Extend8S: il.Emit(OpCodes.Conv_I1); break;
            case Op.I32Extend16S: il.Emit(OpCodes.Conv_I2); break;
            case Op.I64Extend8S: il.Emit(OpCodes.Conv_I1); il.Emit(OpCodes.Conv_I8); break;
            case Op.I64Extend16S: il.Emit(OpCodes.Conv_I2); il.Emit(OpCodes.Conv_I8); break;
            case Op.I64Extend32S: il.Emit(OpCodes.Conv_I4); il.Emit(OpCodes.Conv_I8); break;
            case Op.I32Eq or Op.I64Eq: il.Emit(OpCodes.Ceq); break;
            case Op.I32Ne or Op.I64Ne: il.Emit(OpCodes.Ceq); Not(); break;
            case Op.I32LtS or Op.I64LtS: il.Emit(OpCodes.Clt); break;
            case Op.I32LtU or Op.I64LtU: il.Emit(OpCodes.Clt_Un); break;
            case Op.I32GtS or Op.I64GtS: il.Emit(OpCodes.Cgt); break;
            case Op.I32GtU or Op.I64GtU: il.Emit(OpCodes.Cgt_Un); break;
            case Op.I32LeS or Op.I64LeS: il.Emit(OpCodes.Cgt); Not(); break;
            case Op.I32LeU or Op.I64LeU: il.Emit(OpCodes.Cgt_Un); Not(); break;
            case Op.I32GeS or Op.I64GeS: il.Emit(OpCodes.Clt); Not(); break;
            case Op.I32GeU or Op.I64GeU: il.Emit(OpCodes.Clt_Un); Not(); break;
            case Op.I32Add or Op.I64Add: il.Emit(OpCodes.Add); break;
            case Op.I32Sub or Op.I64Sub: il.Emit(OpCodes.Sub); break;
            case Op.I32Mul or Op.I64Mul: il.Emit(OpCodes.Mul); break;
            case Op.I32And or Op.I64And: il.Emit(OpCodes.And); break;
            case Op.I32Or or Op.I64Or: il.Emit(OpCodes.Or); break;
            case Op.I32Xor or Op.I64Xor: il.Emit(OpCodes.Xor); break;
            case Op.I32Shl or Op.I64Shl: Shift(OpCodes.Shl); break;
            case Op.I32ShrS or Op.I64ShrS: Shift(OpCodes.Shr); break;
            case Op.I32ShrU or Op.I64ShrU: Shift(OpCodes.Shr_Un); break;
            case Op.I32Rotl: Rotate(s_rotl32); break;
            case Op.I32Rotr: Rotate(s_rotr32); break;
            case Op.I64Rotl: Rotate(s_rotl64); break;
            case Op.I64Rotr: Rotate(s_rotr64); break;
            case Op.I32DivS: Call(nameof(JitOps.I32DivS), typeof(int)); break;
            case Op.I32DivU: Call(nameof(JitOps.I32DivU), typeof(int)); break;
            case Op.I32RemS: Call(nameof(JitOps.I32RemS), typeof(int)); break;
            case Op.I32RemU: Call(nameof(JitOps.I32RemU), typeof(int)); break;
            case Op.I64DivS: Call(nameof(JitOps.I64DivS), typeof(long)); break;
            case Op.I64DivU: Call(nameof(JitOps.I64DivU), typeof(long)); break;
            case Op.I64RemS: Call(nameof(JitOps.I64RemS), typeof(long)); break;
            case Op.I64RemU: Call(nameof(JitOps.I64RemU), typeof(long)); break;
            default: throw new JitRefusedException($"opcode 0x{op:x2}");
        }
    }
}

/// <summary>What compiled code calls: wasm's integer division, and its traps.</summary>
internal static class JitOps
{
    public static Exception Unreachable() => new WasmTrap(WasmTrap.Unreachable);

    public static Exception OutOfBounds() => new WasmTrap(WasmTrap.MemoryOutOfBounds);

    /// <summary>A 64-bit table index as <see cref="Table.Callee"/> takes it: one past 32 bits names no entry.</summary>
    public static uint TableIndex(long index) => (ulong)index > uint.MaxValue ? uint.MaxValue : (uint)index;

    /// <summary>Its argument, which the JIT cannot see through.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static nint Opaque(nint value) => value;

    private static WasmTrap DivideByZero() => new(WasmTrap.IntegerDivideByZero);

    public static int I32DivS(int a, int b)
    {
        if (b == 0) throw DivideByZero();
        if (a == int.MinValue && b == -1) throw new WasmTrap(WasmTrap.IntegerOverflow);
        return a / b;
    }

    public static int I32DivU(int a, int b) => b == 0 ? throw DivideByZero() : (int)((uint)a / (uint)b);
    public static int I32RemS(int a, int b) => b == 0 ? throw DivideByZero() : b == -1 ? 0 : a % b;
    public static int I32RemU(int a, int b) => b == 0 ? throw DivideByZero() : (int)((uint)a % (uint)b);

    public static long I64DivS(long a, long b)
    {
        if (b == 0) throw DivideByZero();
        if (a == long.MinValue && b == -1) throw new WasmTrap(WasmTrap.IntegerOverflow);
        return a / b;
    }

    public static long I64DivU(long a, long b) => b == 0 ? throw DivideByZero() : (long)((ulong)a / (ulong)b);
    public static long I64RemS(long a, long b) => b == 0 ? throw DivideByZero() : b == -1 ? 0 : a % b;
    public static long I64RemU(long a, long b) => b == 0 ? throw DivideByZero() : (long)((ulong)a % (ulong)b);
}
