using System.Text;

namespace CsLinux.Jit;

// The wasm modules the guest CPU's JIT (kwemu) hands its host: a port of go-linux's
// internal/jit/wasm.go (MIT, Copyright (c) Masaaki Goshima). The bytes come from the guest
// kernel's memory, so they are treated as hostile: only a small subset of wasm is accepted, the
// one kwemu emits for a host without SIMD or shared memory: one function (x, cpu, irqp, jl i64)
// -> i64, importing a 64-bit memory and, where the host offers it, the kernel's function table
// (64-bit indices), with integer locals and integer, memory and structured control
// instructions, and calls through that table of functions of its own type (call_indirect, and
// return_call_indirect: kwemu's chaining). Everything else is refused, and the guest CPU then
// interprets that block.

/// <summary>A value type: i32 or i64 (None: a block without a result, or an unknown operand in unreachable code).</summary>
internal enum ValType : byte { None = 0, I32 = 0x7f, I64 = 0x7e }

/// <summary>A module was refused.</summary>
internal sealed class JitRefusedException(string message) : Exception("jit: module refused: " + message);

/// <summary>One decoded instruction.</summary>
internal struct Inst
{
    public byte Op;
    /// <summary>
    /// The constant of i32.const (zero-extended) and i64.const, the local of local.*, the depth
    /// of br and br_if, the offset of a load or store, and the result type of block, loop and if.
    /// </summary>
    public ulong Imm;
    /// <summary>For block, loop, if and else, the index of the matching end; for if, Else is the index of its else (or its end).</summary>
    public int End, Else;
    /// <summary>For br_table, the depths of its targets, the default last.</summary>
    public uint[]? Table;
}

/// <summary>A parsed and validated module's function.</summary>
/// <summary>
/// A growing array of instructions, kept from one module to the next: a region's thousands of
/// instructions would otherwise take arrays of the large object heap, and those bring on full
/// collections.
/// </summary>
internal sealed class InstBuffer
{
    public Inst[] Items = new Inst[256];
    public int Count;

    public ref Inst this[int i] => ref Items[i];

    public void Add(in Inst inst)
    {
        if (Count == Items.Length) Array.Resize(ref Items, Items.Length * 2);
        Items[Count++] = inst;
    }
}

internal sealed class JitFunc
{
    public required ValType[] Locals;
    public required ArraySegment<Inst> Code;
    public required int MaxHeight;
    public required ulong MinMemoryBytes;
    /// <summary>The module imports the kernel's function table (env.table) and may call through it.</summary>
    public bool UsesTable;
}

internal static class Op
{
    public const byte Unreachable = 0x00, Nop = 0x01, Block = 0x02, Loop = 0x03, If = 0x04, Else = 0x05, End = 0x0b,
        Br = 0x0c, BrIf = 0x0d, BrTable = 0x0e, Return = 0x0f, CallIndirect = 0x11, ReturnCallIndirect = 0x13, Drop = 0x1a, Select = 0x1b,
        LocalGet = 0x20, LocalSet = 0x21, LocalTee = 0x22;
    public const byte I32Load = 0x28, I64Load = 0x29, I32Load8S = 0x2c, I32Load8U = 0x2d, I32Load16S = 0x2e, I32Load16U = 0x2f,
        I64Load8S = 0x30, I64Load8U = 0x31, I64Load16S = 0x32, I64Load16U = 0x33, I64Load32S = 0x34, I64Load32U = 0x35,
        I32Store = 0x36, I64Store = 0x37, I32Store8 = 0x3a, I32Store16 = 0x3b, I64Store8 = 0x3c, I64Store16 = 0x3d, I64Store32 = 0x3e;
    public const byte I32Const = 0x41, I64Const = 0x42;
    public const byte I32Eqz = 0x45, I32Eq = 0x46, I32Ne = 0x47, I32LtS = 0x48, I32LtU = 0x49, I32GtS = 0x4a, I32GtU = 0x4b,
        I32LeS = 0x4c, I32LeU = 0x4d, I32GeS = 0x4e, I32GeU = 0x4f,
        I64Eqz = 0x50, I64Eq = 0x51, I64Ne = 0x52, I64LtS = 0x53, I64LtU = 0x54, I64GtS = 0x55, I64GtU = 0x56,
        I64LeS = 0x57, I64LeU = 0x58, I64GeS = 0x59, I64GeU = 0x5a;
    public const byte I32Clz = 0x67, I32Ctz = 0x68, I32Popcnt = 0x69, I32Add = 0x6a, I32Sub = 0x6b, I32Mul = 0x6c,
        I32DivS = 0x6d, I32DivU = 0x6e, I32RemS = 0x6f, I32RemU = 0x70, I32And = 0x71, I32Or = 0x72, I32Xor = 0x73,
        I32Shl = 0x74, I32ShrS = 0x75, I32ShrU = 0x76, I32Rotl = 0x77, I32Rotr = 0x78;
    public const byte I64Clz = 0x79, I64Ctz = 0x7a, I64Popcnt = 0x7b, I64Add = 0x7c, I64Sub = 0x7d, I64Mul = 0x7e,
        I64DivS = 0x7f, I64DivU = 0x80, I64RemS = 0x81, I64RemU = 0x82, I64And = 0x83, I64Or = 0x84, I64Xor = 0x85,
        I64Shl = 0x86, I64ShrS = 0x87, I64ShrU = 0x88, I64Rotl = 0x89, I64Rotr = 0x8a;
    public const byte I32WrapI64 = 0xa7, I64ExtendI32S = 0xac, I64ExtendI32U = 0xad,
        I32Extend8S = 0xc0, I32Extend16S = 0xc1, I64Extend8S = 0xc2, I64Extend16S = 0xc3, I64Extend32S = 0xc4;

    /// <summary>The access size of a load or store, whether it loads, and the value's type.</summary>
    public static bool MemAccess(byte op, out ulong size, out bool load, out ValType t)
    {
        (size, load, t) = op switch
        {
            I32Load => (4UL, true, ValType.I32),
            I64Load => (8UL, true, ValType.I64),
            I32Load8S or I32Load8U => (1UL, true, ValType.I32),
            I32Load16S or I32Load16U => (2UL, true, ValType.I32),
            I64Load8S or I64Load8U => (1UL, true, ValType.I64),
            I64Load16S or I64Load16U => (2UL, true, ValType.I64),
            I64Load32S or I64Load32U => (4UL, true, ValType.I64),
            I32Store => (4UL, false, ValType.I32),
            I64Store => (8UL, false, ValType.I64),
            I32Store8 => (1UL, false, ValType.I32),
            I32Store16 => (2UL, false, ValType.I32),
            I64Store8 => (1UL, false, ValType.I64),
            I64Store16 => (2UL, false, ValType.I64),
            I64Store32 => (4UL, false, ValType.I64),
            _ => (0UL, false, ValType.None),
        };
        return size != 0;
    }

    /// <summary>The operand and result types of a numeric opcode (b is None for a unary one).</summary>
    public static bool NumericSig(byte op, out ValType a, out ValType b, out ValType res)
    {
        (a, b, res) = op switch
        {
            I32Eqz => (ValType.I32, ValType.None, ValType.I32),
            >= I32Eq and <= I32GeU => (ValType.I32, ValType.I32, ValType.I32),
            I64Eqz => (ValType.I64, ValType.None, ValType.I32),
            >= I64Eq and <= I64GeU => (ValType.I64, ValType.I64, ValType.I32),
            >= I32Clz and <= I32Popcnt => (ValType.I32, ValType.None, ValType.I32),
            >= I32Add and <= I32Rotr => (ValType.I32, ValType.I32, ValType.I32),
            >= I64Clz and <= I64Popcnt => (ValType.I64, ValType.None, ValType.I64),
            >= I64Add and <= I64Rotr => (ValType.I64, ValType.I64, ValType.I64),
            I32WrapI64 => (ValType.I64, ValType.None, ValType.I32),
            I64ExtendI32S or I64ExtendI32U => (ValType.I32, ValType.None, ValType.I64),
            I32Extend8S or I32Extend16S => (ValType.I32, ValType.None, ValType.I32),
            >= I64Extend8S and <= I64Extend32S => (ValType.I64, ValType.None, ValType.I64),
            _ => (ValType.None, ValType.None, ValType.None),
        };
        return a != ValType.None;
    }
}

internal static class JitModule
{
    /// <summary>The largest module accepted (kwemu's emit buffer is 32 KiB).</summary>
    public const int MaxModuleBytes = 64 << 10;
    public const int MaxLocals = 1024;
    public const int MaxStackHeight = 1024;
    public const int MaxControlDepth = 1024;
    /// <summary>The function's parameters: x, cpu, irqp and jl, all i64.</summary>
    public const int NumParams = 4;
    private const int MaxTypes = 8;

    private sealed class Reader(byte[] b, int start, int end)
    {
        public int Pos = start;
        public readonly int End = end;

        public static JitRefusedException Fail(string message) => new(message);

        public byte Byte() => Pos < End ? b[Pos++] : throw Fail($"unexpected end at byte {Pos}");

        public (int Start, int Length) Bytes(uint n)
        {
            if (n > (uint)(End - Pos)) throw Fail($"unexpected end at byte {Pos}");
            int s = Pos;
            Pos += (int)n;
            return (s, (int)n);
        }

        public ReadOnlySpan<byte> Span((int Start, int Length) r) => b.AsSpan(r.Start, r.Length);

        /// <summary>An unsigned LEB128 number of at most <paramref name="bits"/> bits, refusing set bits beyond them.</summary>
        public ulong Uleb(int bits)
        {
            ulong v = 0;
            int shift = 0;
            while (true)
            {
                byte c = Byte();
                if (shift + 7 > bits && ((c & 0x80) != 0 || (ulong)c >> (bits - shift) != 0)) throw Fail("malformed unsigned LEB128");
                v |= (ulong)(c & 0x7f) << shift;
                if ((c & 0x80) == 0) return v;
                shift += 7;
            }
        }

        /// <summary>A signed LEB128 number of <paramref name="bits"/> bits, refusing a last byte whose unused bits are not the sign's.</summary>
        public long Sleb(int bits)
        {
            long v = 0;
            int shift = 0;
            while (true)
            {
                byte c = Byte();
                if (shift + 7 >= bits)
                {
                    if ((c & 0x80) != 0) throw Fail("malformed signed LEB128");
                    int rest = (sbyte)(byte)(c << 1) >> (bits - shift);
                    if (rest != 0 && rest != -1) throw Fail("malformed signed LEB128");
                }
                v |= (long)(c & 0x7f) << shift;
                shift += 7;
                if ((c & 0x80) == 0)
                {
                    if (shift < 64 && (c & 0x40) != 0) v |= -1L << shift;
                    return v;
                }
            }
        }

        public uint U32() => (uint)Uleb(32);

        public string Name()
        {
            var r = Bytes(U32());
            try
            {
                return new UTF8Encoding(false, true).GetString(Span(r));
            }
            catch (DecoderFallbackException)
            {
                throw Fail("name is not UTF-8");
            }
        }
    }

    /// <summary>
    /// Decodes and validates a module. <paramref name="memoryBytes"/> is the size of the memory it
    /// imports: a module that needs more is refused, as instantiating it would fail.
    /// </summary>
    /// <param name="code">
    /// Where the instructions go, and the function's code stays until the buffer is used again; a
    /// new one if not given.
    /// </param>
    public static JitFunc Parse(byte[] module, ulong memoryBytes, InstBuffer? code = null)
    {
        code ??= new InstBuffer();
        code.Count = 0;
        if (module.Length > MaxModuleBytes) throw new JitRefusedException($"module of {module.Length} bytes, above {MaxModuleBytes}");
        var r = new Reader(module, 0, module.Length);
        if (!r.Span(r.Bytes(4)).SequenceEqual("\0asm"u8)) throw new JitRefusedException("no wasm magic");
        if (!r.Span(r.Bytes(4)).SequenceEqual(new byte[] { 1, 0, 0, 0 })) throw new JitRefusedException("wasm version");
        bool[] sigs = [];
        ulong minMemory = 0;
        bool table = false;
        JitFunc? f = null;
        foreach (byte id in new byte[] { 1, 2, 3, 7, 10 })
        {
            byte got = r.Byte();
            if (got != id) throw new JitRefusedException($"section {got} where section {id} is expected");
            var body = r.Bytes(r.U32());
            var s = new Reader(module, body.Start, body.Start + body.Length);
            switch (id)
            {
                case 1:
                    sigs = ParseTypes(s);
                    break;
                case 2:
                    minMemory = ParseImports(s, out table);
                    break;
                case 3:
                    if (s.U32() != 1) throw new JitRefusedException("not one function");
                    uint t = s.U32();
                    if (t >= sigs.Length || !sigs[t]) throw new JitRefusedException($"function of type {t}, which is not (i64, i64, i64, i64) -> i64");
                    break;
                case 7:
                    ParseExports(s);
                    break;
                case 10:
                    if (s.U32() != 1) throw new JitRefusedException("not one function body");
                    var section = s.Bytes(s.U32());
                    f = ParseBody(new Reader(module, section.Start, section.Start + section.Length), minMemory, table ? sigs : null, code);
                    break;
            }
            if (s.Pos != s.End) throw new JitRefusedException($"{s.End - s.Pos} bytes left in section {id}");
        }
        if (r.Pos != r.End) throw new JitRefusedException("bytes after the code section");
        if (minMemory > memoryBytes) throw new JitRefusedException($"module needs {minMemory} bytes of memory, the memory has {memoryBytes}");
        return f!;
    }

    /// <summary>For each function type, whether it is the function's signature (x, cpu, irqp, jl i64) -> i64.</summary>
    private static bool[] ParseTypes(Reader s)
    {
        uint n = s.U32();
        if (n == 0 || n > MaxTypes) throw new JitRefusedException($"{n} types");
        var sigs = new bool[n];
        for (int i = 0; i < n; i++)
        {
            if (s.Byte() != 0x60) throw new JitRefusedException("type is not a function");
            uint pn = s.U32();
            if (pn > 16) throw new JitRefusedException($"{pn} parameters");
            bool match = pn == NumParams;
            for (int k = 0; k < pn; k++)
            {
                var t = (ValType)s.Byte();
                if (t is not (ValType.I32 or ValType.I64)) throw new JitRefusedException("parameter type");
                match &= t == ValType.I64;
            }
            uint rn = s.U32();
            if (rn > 1) throw new JitRefusedException($"{rn} results");
            match &= rn == 1;
            for (int k = 0; k < rn; k++)
            {
                var t = (ValType)s.Byte();
                if (t is not (ValType.I32 or ValType.I64)) throw new JitRefusedException("result type");
                match &= t == ValType.I64;
            }
            sigs[i] = match;
        }
        return sigs;
    }

    /// <summary>
    /// Accepts env.memory, a 64-bit memory without a maximum, not shared, then optionally env.table,
    /// a table of functions with 64-bit indices and no maximum, and nothing else; returns the
    /// memory's minimum size.
    /// </summary>
    private static ulong ParseImports(Reader s, out bool table)
    {
        uint n = s.U32();
        if (n is not (1 or 2)) throw new JitRefusedException($"{n} imports");
        if (s.Name() != "env" || s.Name() != "memory") throw new JitRefusedException("an import other than env.memory first");
        if (s.Byte() != 0x02) throw new JitRefusedException("an import that is not a memory");
        if (s.Byte() != 0x04) throw new JitRefusedException("memory limits flags");
        ulong pages = s.Uleb(64);
        if (pages > 1UL << 32) throw new JitRefusedException($"memory of {pages} pages");
        table = n == 2;
        if (table)
        {
            if (s.Name() != "env" || s.Name() != "table") throw new JitRefusedException("an import other than env.table second");
            if (s.Byte() != 0x01) throw new JitRefusedException("an import that is not a table");
            if (s.Byte() != 0x70) throw new JitRefusedException("a table of other than functions");
            if (s.Byte() != 0x04) throw new JitRefusedException("table limits flags");
            s.Uleb(64);
        }
        return pages << 16;
    }

    private static void ParseExports(Reader s)
    {
        if (s.U32() != 1) throw new JitRefusedException("not one export");
        if (s.Name() != "f") throw new JitRefusedException("an export other than f");
        if (s.Byte() != 0x00) throw new JitRefusedException("an export that is not a function");
        if (s.U32() != 0) throw new JitRefusedException("an export of another function");
    }

    private struct Control
    {
        public byte Op;
        public ValType Result;
        public int Height;
        public bool Unreachable;
        /// <summary>What a branch to it carries: nothing for a loop, the result otherwise.</summary>
        public readonly ValType LabelType => Op == Loop ? ValType.None : Result;
        private const byte Loop = 0x03;
    }

    private static ValType BlockType(Reader r) => r.Byte() switch
    {
        0x40 => ValType.None,
        0x7f => ValType.I32,
        0x7e => ValType.I64,
        var c => throw new JitRefusedException($"block type 0x{c:x2}"),
    };

    /// <summary>Decodes and validates the function body.</summary>
    /// <param name="sigs">The module's types, where it imports the function table; else null.</param>
    private static JitFunc ParseBody(Reader r, ulong minMemory, bool[]? sigs, InstBuffer code)
    {
        var locals = new List<ValType> { ValType.I64, ValType.I64, ValType.I64, ValType.I64 };
        uint groups = r.U32();
        for (uint g = 0; g < groups; g++)
        {
            uint n = r.U32();
            var t = (ValType)r.Byte();
            if (t is not (ValType.I32 or ValType.I64)) throw new JitRefusedException("local type");
            if (n + (ulong)locals.Count > MaxLocals) throw new JitRefusedException($"more than {MaxLocals} locals");
            for (uint k = 0; k < n; k++) locals.Add(t);
        }
        var vals = new List<ValType>();
        var ctrls = new List<Control> { new() { Op = Op.Block, Result = ValType.I64 } };
        var open = new List<(int At, int ElseAt)> { (-1, -1) };
        int maxH = 0;

        void Push(ValType t)
        {
            vals.Add(t);
            if (vals.Count > maxH) maxH = vals.Count;
            if (vals.Count > MaxStackHeight) throw new JitRefusedException($"operand stack above {MaxStackHeight}");
        }
        ValType Pop(ValType want)
        {
            var c = ctrls[^1];
            if (vals.Count == c.Height)
            {
                if (c.Unreachable) return want;
                throw new JitRefusedException("operand stack underflow");
            }
            var t = vals[^1];
            vals.RemoveAt(vals.Count - 1);
            if (want != ValType.None && t != ValType.None && t != want) throw new JitRefusedException($"operand of type {t} where {want} is expected");
            return t == ValType.None ? want : t;
        }
        void Unreachable()
        {
            var c = ctrls[^1];
            vals.RemoveRange(c.Height, vals.Count - c.Height);
            c.Unreachable = true;
            ctrls[^1] = c;
        }
        Control Label(ulong d) => d < (ulong)ctrls.Count ? ctrls[ctrls.Count - 1 - (int)d] : throw new JitRefusedException($"branch depth {d} of {ctrls.Count}");
        void EndBlock(Control c)
        {
            if (c.Result != ValType.None) Pop(c.Result);
            if (vals.Count != c.Height) throw new JitRefusedException($"{vals.Count - c.Height} values left at the end of a block");
        }

        while (true)
        {
            if (r.Pos >= r.End) throw new JitRefusedException("body ends inside a block");
            byte op = r.Byte();
            var inst = new Inst { Op = op };
            int at = code.Count;
            switch (op)
            {
                case Op.Unreachable:
                    Unreachable();
                    break;
                case Op.Nop:
                    break;
                case Op.Block or Op.Loop or Op.If:
                {
                    var t = BlockType(r);
                    inst.Imm = (ulong)t;
                    if (op == Op.If) Pop(ValType.I32);
                    if (ctrls.Count >= MaxControlDepth) throw new JitRefusedException($"blocks nested deeper than {MaxControlDepth}");
                    ctrls.Add(new Control { Op = op, Result = t, Height = vals.Count });
                    open.Add((at, -1));
                    break;
                }
                case Op.Else:
                {
                    var c = ctrls[^1];
                    if (c.Op != Op.If) throw new JitRefusedException("else outside an if");
                    EndBlock(c);
                    vals.RemoveRange(c.Height, vals.Count - c.Height);
                    c.Op = Op.Else;
                    c.Unreachable = false;
                    ctrls[^1] = c;
                    open[^1] = (open[^1].At, at);
                    break;
                }
                case Op.End:
                {
                    var c = ctrls[^1];
                    if (c.Op == Op.If && c.Result != ValType.None) throw new JitRefusedException("if with a result and no else");
                    EndBlock(c);
                    ctrls.RemoveAt(ctrls.Count - 1);
                    var ob = open[^1];
                    open.RemoveAt(open.Count - 1);
                    if (ob.At >= 0)
                    {
                        var b = code[ob.At];
                        b.End = at;
                        b.Else = at;
                        if (ob.ElseAt >= 0)
                        {
                            b.Else = ob.ElseAt;
                            var e = code[ob.ElseAt];
                            e.End = at;
                            code[ob.ElseAt] = e;
                        }
                        code[ob.At] = b;
                    }
                    vals.RemoveRange(c.Height, vals.Count - c.Height);
                    if (ctrls.Count == 0)
                    {
                        // The function's end: it must be the last byte.
                        code.Add(inst);
                        if (r.Pos != r.End) throw new JitRefusedException("bytes after the function's end");
                        return new JitFunc { Locals = [.. locals], Code = new ArraySegment<Inst>(code.Items, 0, code.Count), MaxHeight = maxH, MinMemoryBytes = minMemory, UsesTable = sigs != null };
                    }
                    if (c.Result != ValType.None) Push(c.Result);
                    break;
                }
                case Op.Br:
                {
                    uint d = r.U32();
                    inst.Imm = d;
                    var t = Label(d).LabelType;
                    if (t != ValType.None) Pop(t);
                    Unreachable();
                    break;
                }
                case Op.BrIf:
                {
                    uint d = r.U32();
                    inst.Imm = d;
                    Pop(ValType.I32);
                    var t = Label(d).LabelType;
                    if (t != ValType.None) Push(Pop(t));
                    break;
                }
                case Op.BrTable:
                {
                    uint n = r.U32();
                    if (n > (uint)(r.End - r.Pos)) throw new JitRefusedException($"br_table of {n} targets");
                    var table = new uint[n + 1];
                    for (int k = 0; k <= n; k++) table[k] = r.U32();
                    inst.Table = table;
                    Pop(ValType.I32);
                    var def = Label(table[n]).LabelType;
                    for (int k = 0; k < n; k++)
                        if (Label(table[k]).LabelType != def) throw new JitRefusedException("br_table targets of different types");
                    if (def != ValType.None) Pop(def);
                    Unreachable();
                    break;
                }
                case Op.Return:
                    Pop(ValType.I64);
                    Unreachable();
                    break;
                case Op.CallIndirect or Op.ReturnCallIndirect:
                {
                    // Only of the function's own type, (i64, i64, i64, i64) -> i64, through the
                    // kernel's table (table 0, 64-bit indices).
                    if (sigs == null) throw new JitRefusedException("a call through a table the module does not import");
                    uint t = r.U32();
                    if (t >= sigs.Length || !sigs[t]) throw new JitRefusedException($"a call of type {t}, which is not (i64, i64, i64, i64) -> i64");
                    if (r.U32() != 0) throw new JitRefusedException("a call through a table other than 0");
                    Pop(ValType.I64);
                    for (int k = 0; k < NumParams; k++) Pop(ValType.I64);
                    if (op == Op.CallIndirect) Push(ValType.I64);
                    else Unreachable();
                    break;
                }
                case Op.Drop:
                    Pop(ValType.None);
                    break;
                case Op.Select:
                {
                    Pop(ValType.I32);
                    var t1 = Pop(ValType.None);
                    var t2 = Pop(t1);
                    Push(t1 == ValType.None ? t2 : t1);
                    break;
                }
                case Op.LocalGet or Op.LocalSet or Op.LocalTee:
                {
                    uint i = r.U32();
                    inst.Imm = i;
                    if (i >= locals.Count) throw new JitRefusedException($"local {i} of {locals.Count}");
                    var t = locals[(int)i];
                    if (op == Op.LocalGet) Push(t);
                    else if (op == Op.LocalSet) Pop(t);
                    else Push(Pop(t));
                    break;
                }
                case Op.I32Const:
                    inst.Imm = (uint)(int)r.Sleb(32);
                    Push(ValType.I32);
                    break;
                case Op.I64Const:
                    inst.Imm = (ulong)r.Sleb(64);
                    Push(ValType.I64);
                    break;
                default:
                    if (Op.MemAccess(op, out ulong size, out bool load, out var vt))
                    {
                        uint align = r.U32();
                        // Bit 6 of the alignment field would name a memory (multi-memory); the
                        // alignment may not exceed the access's natural one.
                        if (align >= 64 || 1UL << (int)align > size) throw new JitRefusedException($"alignment 2^{align} for an access of {size} bytes");
                        inst.Imm = r.Uleb(64);
                        if (load)
                        {
                            Pop(ValType.I64);
                            Push(vt);
                        }
                        else
                        {
                            Pop(vt);
                            Pop(ValType.I64);
                        }
                        break;
                    }
                    if (!Op.NumericSig(op, out var a, out var bt, out var res)) throw new JitRefusedException($"opcode 0x{op:x2} is not accepted");
                    if (bt != ValType.None) Pop(bt);
                    Pop(a);
                    Push(res);
                    break;
            }
            code.Add(inst);
        }
    }
}
