using System;
using NebulaeModel.Networking;
using UnityEngine;

namespace NebulaeModel.Packets.Authority;

/// <summary>
/// Compact pose and scalar quantization helpers (zero spatial LOD / zero frequency loss).
/// </summary>
internal static class CompactMath
{
    private const float QuatScale = 16383f; // 15-bit signed range [-16383, +16383]
    private const float InvSqrt2 = 0.7071067811865475244f; // 1 / sqrt(2)

    /// <summary>
    /// Packs a unit quaternion into 6 bytes using Smallest-Three encoding:
    /// 2-bit max-component index + 3 x 15-bit signed components (~0.0025 deg accuracy vs 16B).
    /// </summary>
    public static void EncodeQuat48(float x, float y, float z, float w, out ushort lo, out uint hi)
    {
        var lenSq = x * x + y * y + z * z + w * w;
        if (lenSq <= 1e-12f || float.IsNaN(lenSq) || float.IsInfinity(lenSq))
        {
            EncodeNormalized(0f, 0f, 0f, 1f, out lo, out hi);
            return;
        }
        var inv = 1f / (float)Math.Sqrt(lenSq);
        EncodeNormalized(x * inv, y * inv, z * inv, w * inv, out lo, out hi);
    }

    private static void EncodeNormalized(float x, float y, float z, float w, out ushort lo, out uint hi)
    {
        var ax = Math.Abs(x); var ay = Math.Abs(y); var az = Math.Abs(z); var aw = Math.Abs(w);
        var maxIdx = 0; var maxAbs = ax;
        if (ay > maxAbs) { maxAbs = ay; maxIdx = 1; }
        if (az > maxAbs) { maxAbs = az; maxIdx = 2; }
        if (aw > maxAbs) { maxAbs = aw; maxIdx = 3; }

        float a, b, c, sign;
        switch (maxIdx)
        {
            case 0: sign = x < 0 ? -1f : 1f; a = y * sign; b = z * sign; c = w * sign; break;
            case 1: sign = y < 0 ? -1f : 1f; a = x * sign; b = z * sign; c = w * sign; break;
            case 2: sign = z < 0 ? -1f : 1f; a = x * sign; b = y * sign; c = w * sign; break;
            default: sign = w < 0 ? -1f : 1f; a = x * sign; b = y * sign; c = z * sign; break;
        }

        // Pack 47 bits: [maxIdx:2][qa:15][qb:15][qc:15] inside 48 bits (lo:16 + hi:32).
        var qa = Quantize15(a);
        var qb = Quantize15(b);
        var qc = Quantize15(c);
        var bits = ((ulong)(uint)maxIdx << 45) | ((ulong)(uint)qa << 30) | ((ulong)(uint)qb << 15) | (ulong)(uint)qc;
        lo = (ushort)(bits & 0xFFFFUL);
        hi = (uint)(bits >> 16);
    }

    public static void DecodeQuat48(ushort lo, uint hi, out float x, out float y, out float z, out float w)
    {
        var bits = ((ulong)hi << 16) | lo;
        var maxIdx = (int)((bits >> 45) & 0x3UL);
        var a = Dequantize15((int)((bits >> 30) & 0x7FFFUL));
        var b = Dequantize15((int)((bits >> 15) & 0x7FFFUL));
        var c = Dequantize15((int)(bits & 0x7FFFUL));
        var rem = 1f - (a * a + b * b + c * c);
        var d = rem > 0f ? (float)Math.Sqrt(rem) : 0f;
        float sx, sy, sz, sw;
        switch (maxIdx)
        {
            case 0: sx = d; sy = a; sz = b; sw = c; break;
            case 1: sx = a; sy = d; sz = b; sw = c; break;
            case 2: sx = a; sy = b; sz = d; sw = c; break;
            default: sx = a; sy = b; sz = c; sw = d; break;
        }
        // A corrupt payload can name three components whose squares exceed one (each field can
        // reach 1/sqrt(2), so the sum reaches 1.5). Dropping the fourth component then leaves a
        // non-unit quaternion. Renormalize the reconstructed vector; when it is degenerate fall
        // back to identity so the receiver always gets a usable, unit-length rotation.
        var normSq = sx * sx + sy * sy + sz * sz + sw * sw;
        if (!(normSq > 1e-12f) || float.IsNaN(normSq) || float.IsInfinity(normSq))
        {
            x = 0f; y = 0f; z = 0f; w = 1f;
            return;
        }
        var inv = 1f / (float)Math.Sqrt(normSq);
        x = sx * inv; y = sy * inv; z = sz * inv; w = sw * inv;
    }

    private static int Quantize15(float v)
    {
        var n = v / InvSqrt2;
        if (n > 1f) n = 1f;
        else if (n < -1f) n = -1f;
        return ((int)Math.Round(n * QuatScale)) & 0x7FFF;
    }

    private static float Dequantize15(int raw)
    {
        // Sign-extend 15-bit two's complement.
        if ((raw & 0x4000) != 0) raw |= unchecked((int)0xFFFF8000);
        return (raw / QuatScale) * InvSqrt2;
    }

    /// <summary>
    /// IEEE 754 binary16 (half precision) encode for small visual floats.
    /// Finite values beyond the half range saturate to the largest finite half (±65504) instead of
    /// turning into ±Infinity, so a host state that passed IsValid can never become a record the
    /// client rejects. Only an actual infinity encodes as Infinity.
    /// </summary>
    public static ushort EncodeHalf(float value)
    {
        if (float.IsNaN(value)) return 0x7E00;
        var bits = WireBits.FromSingle(value);
        var sign = (bits >> 16) & 0x8000;
        var exp = (int)((bits >> 23) & 0xFF);
        var mant = bits & 0x7FFFFF;
        if (exp == 0xFF) return (ushort)(sign | 0x7C00); // infinity; NaN was handled above
        var halfExp = exp - 127 + 15;
        if (halfExp >= 31) return (ushort)(sign | 0x7BFF); // finite overflow -> ±65504
        if (halfExp <= 0)
        {
            if (halfExp < -10) return (ushort)sign; // below half's precision -> signed zero
            // Subnormal half: restore the implicit one and round to nearest even.
            mant |= 0x800000;
            var shift = 14 - halfExp;
            var result = mant >> shift;
            var remainder = mant & ((1 << shift) - 1);
            var halfway = 1 << (shift - 1);
            if (remainder > halfway || (remainder == halfway && (result & 1) != 0)) result++;
            return (ushort)(sign | result);
        }
        // Normal half: round to nearest even on the 13 dropped mantissa bits.
        var halfMant = mant >> 13;
        var rest = mant & 0x1FFF;
        if (rest > 0x1000 || (rest == 0x1000 && (halfMant & 1) != 0))
        {
            halfMant++;
            if (halfMant == 0x400)
            {
                halfMant = 0;
                halfExp++;
                if (halfExp >= 31) return (ushort)(sign | 0x7BFF);
            }
        }
        return (ushort)(sign | (halfExp << 10) | halfMant);
    }

    public static float DecodeHalf(ushort h)
    {
        var sign = (h & 0x8000) << 16;
        var exp = (h >> 10) & 0x1F;
        var mant = h & 0x3FF;
        if (exp == 0)
        {
            if (mant == 0) return WireBits.ToSingle(sign);
            while ((mant & 0x400) == 0) { mant <<= 1; exp--; }
            exp++; mant &= ~0x400;
        }
        else if (exp == 31)
        {
            return WireBits.ToSingle(sign | 0x7F800000 | (mant << 13));
        }
        exp = exp - 15 + 127;
        return WireBits.ToSingle(sign | (exp << 23) | (mant << 13));
    }
}
