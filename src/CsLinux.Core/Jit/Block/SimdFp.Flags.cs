using System.Numerics;
using System.Runtime.CompilerServices;

namespace CsLinux.Jit.Block;

/// <summary>
/// FPSR's cumulative exception flags of the operations <see cref="SimdFp"/> computes with the host's
/// arithmetic. .NET does not show the host's own flags, so they come from the operands and the
/// result: an operation is inexact where the exact value is not the result. The flags are sticky and
/// nearly every program soon has the inexact one, so that is worked out only while it is not set.
/// </summary>
internal static unsafe partial class SimdFp
{
    /// <summary>FPSR's invalid operation, division by zero, overflow, underflow and inexact.</summary>
    private const uint Ioc = 1, Dzc = 2, Ofc = 4, Ufc = 8, Ixc = 16;

    private static void Raise(Ctx* c, uint flags) => *(uint*)(c->V - 16) |= flags;

    private static bool WantsInexact(Ctx* c) => (*(uint*)(c->V - 16) & Ixc) == 0;

    /// <summary>The least normal number: a smaller exact value that is not the result underflows.</summary>
    private static double MinNormal(int es) => es switch { 8 => 2.2250738585072014E-308, 4 => 1.1754943508222875E-38, _ => 6.103515625E-05 };

    /// <summary>A magnitude, M * 2^E.</summary>
    private readonly record struct Exact(UInt128 M, int E)
    {
        public static Exact Of(double v)
        {
            ulong b = BitConverter.DoubleToUInt64Bits(v);
            int e = (int)(b >> 52 & 0x7ff);
            ulong f = b & 0xfffffffffffff;
            return e == 0 ? new(f, -1074) : new(f | 1UL << 52, e - 1075);
        }

        /// <summary>The product of two of at most 53 bits.</summary>
        public static Exact operator *(Exact a, Exact b) => new(a.M * b.M, a.E + b.E);

        /// <summary>Below, equal to or above other: -1, 0 or 1.</summary>
        public int Compare(Exact other)
        {
            if (M == 0 || other.M == 0) return M == other.M ? 0 : M == 0 ? -1 : 1;
            int a = 128 - (int)UInt128.LeadingZeroCount(M), b = 128 - (int)UInt128.LeadingZeroCount(other.M);
            if (a + E != b + other.E) return a + E < b + other.E ? -1 : 1;
            return (M << (128 - a)).CompareTo(other.M << (128 - b));
        }
    }

    /// <summary>The flags of a finite operation whose exact magnitude is this: inexact, and underflow (tested before rounding, as Arm does).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Rounded(Ctx* c, Exact exact, double result, int es)
    {
        if (exact.Compare(Exact.Of(result)) == 0) return;
        Raise(c, exact.Compare(Exact.Of(MinNormal(es))) < 0 ? Ixc | Ufc : Ixc);
    }

    /// <summary>The flags of x + y = r, none a NaN.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AddFlags(Ctx* c, double x, double y, double r, int es)
    {
        if (double.IsNaN(r)) { Raise(c, Ioc); return; } // inf - inf
        if (double.IsInfinity(x) || double.IsInfinity(y)) return;
        if (double.IsInfinity(r)) { Raise(c, Ofc | Ixc); return; }
        // A sum that is subnormal is exact.
        if (!WantsInexact(c)) return;
        if (Math.Abs(x) < Math.Abs(y)) (x, y) = (y, x);
        // What the rounding lost, in the operation's precision (both differences are exact).
        if (es == 8 ? y - (r - x) != 0 : (float)y - ((float)r - (float)x) != 0) Raise(c, Ixc);
    }

    /// <summary>The flags of x * y = r, none a NaN.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void MulFlags(Ctx* c, double x, double y, double r, int es)
    {
        if (double.IsNaN(r)) { Raise(c, Ioc); return; } // 0 * inf
        if (double.IsInfinity(x) || double.IsInfinity(y) || x == 0 || y == 0) return;
        if (double.IsInfinity(r)) { Raise(c, Ofc | Ixc); return; }
        bool small = Math.Abs(r) <= MinNormal(es);
        if (!small && !WantsInexact(c)) return;
        if (es == 4)
        {
            // Exact in a double.
            double p = x * y;
            if (p != r) Raise(c, Math.Abs(p) < MinNormal(4) ? Ixc | Ufc : Ixc);
        }
        else if (Math.Abs(r) > 1e-270)
        {
            if (Math.FusedMultiplyAdd(x, y, -r) != 0) Raise(c, Ixc);
        }
        else
        {
            Rounded(c, Exact.Of(x) * Exact.Of(y), r, 8);
        }
    }

    /// <summary>The flags of x / y = r, none a NaN.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DivFlags(Ctx* c, double x, double y, double r, int es)
    {
        if (double.IsNaN(r)) { Raise(c, Ioc); return; } // 0 / 0, inf / inf
        if (double.IsInfinity(x) || double.IsInfinity(y) || x == 0) return;
        if (y == 0) { Raise(c, Dzc); return; }
        if (double.IsInfinity(r)) { Raise(c, Ofc | Ixc); return; }
        bool small = Math.Abs(r) <= MinNormal(es);
        if (!small && !WantsInexact(c)) return;
        // Against r * y, which is exact; x is below the least normal number's product with y where the quotient is below it.
        Exact ex = Exact.Of(x), ey = Exact.Of(y);
        if (ex.Compare(Exact.Of(r) * ey) == 0) return;
        Raise(c, small && ex.Compare(Exact.Of(MinNormal(es)) * ey) < 0 ? Ixc | Ufc : Ixc);
    }

    /// <summary>The flags of the square root r of x &gt;= 0.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SqrtFlags(Ctx* c, double x, double r)
    {
        if (double.IsInfinity(x) || !WantsInexact(c)) return;
        Exact er = Exact.Of(r);
        if (Exact.Of(x).Compare(er * er) != 0) Raise(c, Ixc);
    }

    /// <summary>The flags of n * m + a = r, fused, none a NaN.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void MulAddFlags(Ctx* c, double n, double m, double a, double r, int es)
    {
        if (double.IsNaN(r)) { Raise(c, Ioc); return; }
        if (double.IsInfinity(n) || double.IsInfinity(m) || double.IsInfinity(a)) return;
        if (double.IsInfinity(r)) { Raise(c, Ofc | Ixc); return; }
        if (n == 0 || m == 0) return; // a, or a zero
        bool small = Math.Abs(r) <= MinNormal(es);
        if (!small && !WantsInexact(c)) return;
        if (es == 4)
        {
            // The product is exact in a double, and so is the sum with what its rounding lost.
            double p = n * m, s = p + a;
            double lost = Math.Abs(p) >= Math.Abs(a) ? a - (s - p) : p - (s - a);
            if (lost == 0 && s == r) return;
            double t = Math.Abs(s), least = MinNormal(4);
            Raise(c, t < least || t == least && lost != 0 && double.IsNegative(lost) != double.IsNegative(s) ? Ixc | Ufc : Ixc);
            return;
        }
        // As integers of one exponent.
        var (em, ea) = (Exact.Of(n) * Exact.Of(m), Exact.Of(a));
        if (!small && a != 0 && Math.Abs(em.E - ea.E) > 400)
        {
            // Nothing of the smaller one reaches the larger one's bits: never exact.
            Raise(c, Ixc);
            return;
        }
        int e = Math.Min(em.E, a == 0 ? em.E : ea.E);
        BigInteger sum = (BigInteger)em.M << (em.E - e);
        if (double.IsNegative(n) != double.IsNegative(m)) sum = -sum;
        if (a != 0) sum += (double.IsNegative(a) ? -(BigInteger)ea.M : (BigInteger)ea.M) << (ea.E - e);
        Exact er = Exact.Of(r);
        BigInteger result = double.IsNegative(r) ? -(BigInteger)er.M : (BigInteger)er.M;
        int low = Math.Min(e, er.E);
        if (sum << (e - low) == result << (er.E - low)) return;
        // Below 2^-1022.
        Raise(c, !sum.IsZero && (long)BigInteger.Abs(sum).GetBitLength() + e <= -1022 ? Ixc | Ufc : Ixc);
    }

    /// <summary>The flags of x (no NaN) made the narrower r of es bytes.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void NarrowFlags(Ctx* c, double x, double r, int es)
    {
        if (double.IsInfinity(x) || x == r) return;
        Raise(c, double.IsInfinity(r) ? Ofc | Ixc : Math.Abs(x) < MinNormal(es) ? Ixc | Ufc : Ixc);
    }

    /// <summary>The flags of an integer of this magnitude as a number of es bytes: it fits or not.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void IntegerFlags(Ctx* c, ulong magnitude, int es)
    {
        if (magnitude != 0 && 64 - BitOperations.LeadingZeroCount(magnitude) - BitOperations.TrailingZeroCount(magnitude) > (es == 8 ? 53 : 24)) Raise(c, Ixc);
    }
}
