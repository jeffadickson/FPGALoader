using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace FpgaLoader.Abstractions.Simd;

/// <summary>
/// Portable hardware-accelerated SIMD bitstream and verification primitives built on
/// <see cref="Vector256{T}"/> / <see cref="Vector128{T}"/> with bit-exact scalar fallbacks.
/// </summary>
public static class BitstreamSimd
{
    private static readonly byte[] BitReverseTable = BuildBitReverseTable();

    private static readonly Vector128<byte> LowNibbleReverse128 = Vector128.Create(
        (byte)0x00, 0x08, 0x04, 0x0C, 0x02, 0x0A, 0x06, 0x0E,
        0x01, 0x09, 0x05, 0x0D, 0x03, 0x0B, 0x07, 0x0F);

    private static readonly Vector128<byte> HighNibbleFromLow128 = Vector128.Create(
        (byte)0x00, 0x80, 0x40, 0xC0, 0x20, 0xA0, 0x60, 0xE0,
        0x10, 0x90, 0x50, 0xD0, 0x30, 0xB0, 0x70, 0xF0);

    private static readonly Vector256<byte> LowNibbleReverse256 =
        Vector256.Create(LowNibbleReverse128, LowNibbleReverse128);

    private static readonly Vector256<byte> HighNibbleFromLow256 =
        Vector256.Create(HighNibbleFromLow128, HighNibbleFromLow128);

    private static readonly Vector128<ushort> MsbBitWeights128 =
        Vector128.Create((ushort)128, 64, 32, 16, 8, 4, 2, 1);

    /// <summary>Common vectorized search set matching valid ASCII binary characters (<c>'0'</c> and <c>'1'</c>).</summary>
    public static SearchValues<char> AsciiBinaryChars { get; } = SearchValues.Create("01");

    /// <summary>Reverses bit order in every byte from <paramref name="src"/> into <paramref name="dst"/> using SIMD nibble shuffles.</summary>
    public static void ReverseBits(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        if (dst.Length < src.Length)
            throw new ArgumentException("Destination span must be at least as long as source span.", nameof(dst));
        if (src.Overlaps(dst, out int elementOffset) && elementOffset != 0)
            throw new ArgumentException("Partially overlapping buffers are not supported.", nameof(dst));

        int len = src.Length;
        if (len == 0)
            return;

        ref byte srcRef = ref MemoryMarshal.GetReference(src);
        ref byte dstRef = ref MemoryMarshal.GetReference(dst);
        int i = 0;

        if (Avx2.IsSupported && len >= Vector256<byte>.Count)
        {
            var lowMask = Vector256.Create((byte)0x0F);
            int limit = len - Vector256<byte>.Count;
            for (; i <= limit; i += Vector256<byte>.Count)
            {
                var v = Vector256.LoadUnsafe(ref srcRef, (nuint)i);
                var lo = v & lowMask;
                var hi = Vector256.ShiftRightLogical(v, 4);
                var rev = Avx2.Shuffle(HighNibbleFromLow256, lo) | Avx2.Shuffle(LowNibbleReverse256, hi);
                rev.StoreUnsafe(ref dstRef, (nuint)i);
            }
        }
        else if (Vector256.IsHardwareAccelerated && len >= Vector256<byte>.Count)
        {
            var lowMask = Vector256.Create((byte)0x0F);
            int limit = len - Vector256<byte>.Count;
            for (; i <= limit; i += Vector256<byte>.Count)
            {
                var v = Vector256.LoadUnsafe(ref srcRef, (nuint)i);
                var lo = v & lowMask;
                var hi = Vector256.ShiftRightLogical(v, 4);
                var rev = Vector256.Shuffle(HighNibbleFromLow256, lo) | Vector256.Shuffle(LowNibbleReverse256, hi);
                rev.StoreUnsafe(ref dstRef, (nuint)i);
            }
        }

        if (Vector128.IsHardwareAccelerated && len - i >= Vector128<byte>.Count)
        {
            var lowMask = Vector128.Create((byte)0x0F);
            int limit = len - Vector128<byte>.Count;
            for (; i <= limit; i += Vector128<byte>.Count)
            {
                var v = Vector128.LoadUnsafe(ref srcRef, (nuint)i);
                var lo = v & lowMask;
                var hi = Vector128.ShiftRightLogical(v, 4);
                var rev = Vector128.Shuffle(HighNibbleFromLow128, lo) | Vector128.Shuffle(LowNibbleReverse128, hi);
                rev.StoreUnsafe(ref dstRef, (nuint)i);
            }
        }

        for (; i < len; i++)
            Unsafe.Add(ref dstRef, i) = BitReverseTable[Unsafe.Add(ref srcRef, i)];
    }

    /// <summary>Reverses bit order in every byte of <paramref name="buffer"/> in place.</summary>
    public static void ReverseBitsInPlace(Span<byte> buffer) => ReverseBits(buffer, buffer);

    /// <summary>Reference scalar bit-reversal used for baseline parity testing.</summary>
    public static void ReverseBitsScalar(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        if (dst.Length < src.Length)
            throw new ArgumentException("Destination span must be at least as long as source span.", nameof(dst));
        for (int i = 0; i < src.Length; i++)
            dst[i] = BitReverseTable[src[i]];
    }

    /// <summary>Returns <see langword="true"/> if every byte in <paramref name="data"/> equals <c>0xFF</c> (erased NOR flash).</summary>
    public static bool IsAllErased(ReadOnlySpan<byte> data) =>
        !data.ContainsAnyExcept((byte)0xFF);

    /// <summary>
    /// Returns the index of the first differing byte between <paramref name="expected"/> and <paramref name="actual"/>,
    /// or <c>-1</c> if both spans are identical.
    /// </summary>
    public static int IndexOfFirstMismatch(ReadOnlySpan<byte> expected, ReadOnlySpan<byte> actual)
    {
        int prefix = expected.CommonPrefixLength(actual);
        return prefix == expected.Length && prefix == actual.Length ? -1 : prefix;
    }

    /// <summary>
    /// Verifies <c>((actual ^ expected) &amp; mask) == 0</c> across <paramref name="actual"/>.
    /// An empty <paramref name="mask"/> treats all bits as compared (<c>0xFF</c>).
    /// </summary>
    public static bool VerifyMaskedBytes(
        ReadOnlySpan<byte> actual,
        ReadOnlySpan<byte> expected,
        ReadOnlySpan<byte> mask,
        out int firstMismatchByte)
    {
        if (actual.Length != expected.Length)
            throw new ArgumentException("Actual and expected spans must have equal length.", nameof(expected));
        if (mask.IsEmpty)
        {
            firstMismatchByte = IndexOfFirstMismatch(expected, actual);
            return firstMismatchByte < 0;
        }
        if (mask.Length < actual.Length)
            throw new ArgumentException("Mask span must be empty or at least as long as actual span.", nameof(mask));

        int len = actual.Length;
        ref byte actRef = ref MemoryMarshal.GetReference(actual);
        ref byte expRef = ref MemoryMarshal.GetReference(expected);
        ref byte mskRef = ref MemoryMarshal.GetReference(mask);
        int i = 0;

        if (Vector256.IsHardwareAccelerated && len >= Vector256<byte>.Count)
        {
            int limit = len - Vector256<byte>.Count;
            for (; i <= limit; i += Vector256<byte>.Count)
            {
                var diff = (Vector256.LoadUnsafe(ref actRef, (nuint)i) ^ Vector256.LoadUnsafe(ref expRef, (nuint)i))
                           & Vector256.LoadUnsafe(ref mskRef, (nuint)i);
                var isZero = Vector256.Equals(diff, Vector256<byte>.Zero);
                uint okMask = isZero.ExtractMostSignificantBits();
                if (okMask != uint.MaxValue)
                {
                    firstMismatchByte = i + BitOperations.TrailingZeroCount(~okMask);
                    return false;
                }
            }
        }

        if (Vector128.IsHardwareAccelerated && len - i >= Vector128<byte>.Count)
        {
            int limit = len - Vector128<byte>.Count;
            for (; i <= limit; i += Vector128<byte>.Count)
            {
                var diff = (Vector128.LoadUnsafe(ref actRef, (nuint)i) ^ Vector128.LoadUnsafe(ref expRef, (nuint)i))
                           & Vector128.LoadUnsafe(ref mskRef, (nuint)i);
                var isZero = Vector128.Equals(diff, Vector128<byte>.Zero);
                uint okMask = isZero.ExtractMostSignificantBits();
                if (okMask != 0xFFFFu)
                {
                    firstMismatchByte = i + BitOperations.TrailingZeroCount((ushort)~okMask);
                    return false;
                }
            }
        }

        for (; i < len; i++)
        {
            if (((Unsafe.Add(ref actRef, i) ^ Unsafe.Add(ref expRef, i)) & Unsafe.Add(ref mskRef, i)) != 0)
            {
                firstMismatchByte = i;
                return false;
            }
        }

        firstMismatchByte = -1;
        return true;
    }

    /// <summary>
    /// Validates that <paramref name="asciiBits"/> ASCII bytes contain only <c>'0'</c>/<c>'1'</c> (with length multiple of 8)
    /// and packs every 8 ASCII bytes MSB-first into <paramref name="output"/> without UTF-16 conversion.
    /// </summary>
    public static bool TryPackAsciiBits(
        ReadOnlySpan<byte> asciiBits,
        Span<byte> output,
        out int invalidIndex)
    {
        if ((asciiBits.Length & 7) != 0)
            throw new ArgumentException("ASCII bit string length must be a multiple of 8.", nameof(asciiBits));
        int expectedBytes = asciiBits.Length >> 3;
        if (output.Length < expectedBytes)
            throw new ArgumentException("Output span is too small.", nameof(output));

        invalidIndex = -1;
        if (asciiBits.IsEmpty)
            return true;

        ref byte srcRef = ref MemoryMarshal.GetReference(asciiBits);
        ref byte dstRef = ref MemoryMarshal.GetReference(output);
        int pos = 0;
        int bytePos = 0;

        if (Vector128.IsHardwareAccelerated && asciiBits.Length >= 16)
        {
            var zeroByte128 = Vector128.Create((byte)'0');
            var maskNotOne128 = Vector128.Create((byte)0xFE);

            if (Vector256.IsHardwareAccelerated && asciiBits.Length >= 32)
            {
                var zeroByte256 = Vector256.Create((byte)'0');
                var maskNotOne256 = Vector256.Create((byte)0xFE);
                int limit32 = asciiBits.Length - 32;
                for (; pos <= limit32; pos += 32, bytePos += 4)
                {
                    var chars = Vector256.LoadUnsafe(ref srcRef, (nuint)pos);
                    var bits = chars ^ zeroByte256;
                    if (!Vector256.EqualsAll(bits & maskNotOne256, Vector256<byte>.Zero))
                    {
                        for (int k = 0; k < 32; k++)
                        {
                            if (asciiBits[pos + k] is not ((byte)'0' or (byte)'1'))
                            {
                                invalidIndex = pos + k;
                                return false;
                            }
                        }
                    }

                    uint mask = Vector256.ShiftLeft(bits, 7).ExtractMostSignificantBits();
                    Unsafe.Add(ref dstRef, bytePos) = BitReverseTable[(byte)mask];
                    Unsafe.Add(ref dstRef, bytePos + 1) = BitReverseTable[(byte)(mask >> 8)];
                    Unsafe.Add(ref dstRef, bytePos + 2) = BitReverseTable[(byte)(mask >> 16)];
                    Unsafe.Add(ref dstRef, bytePos + 3) = BitReverseTable[(byte)(mask >> 24)];
                }
            }

            int limit16 = asciiBits.Length - 16;
            for (; pos <= limit16; pos += 16, bytePos += 2)
            {
                var chars = Vector128.LoadUnsafe(ref srcRef, (nuint)pos);
                var bits = chars ^ zeroByte128;
                if (!Vector128.EqualsAll(bits & maskNotOne128, Vector128<byte>.Zero))
                {
                    for (int k = 0; k < 16; k++)
                    {
                        if (asciiBits[pos + k] is not ((byte)'0' or (byte)'1'))
                        {
                            invalidIndex = pos + k;
                            return false;
                        }
                    }
                }

                uint mask = Vector128.ShiftLeft(bits, 7).ExtractMostSignificantBits();
                Unsafe.Add(ref dstRef, bytePos) = BitReverseTable[(byte)mask];
                Unsafe.Add(ref dstRef, bytePos + 1) = BitReverseTable[(byte)(mask >> 8)];
            }
        }

        for (; pos < asciiBits.Length; pos += 8, bytePos++)
        {
            byte val = 0;
            for (int b = 0; b < 8; b++)
            {
                byte ch = asciiBits[pos + b];
                if (ch is not ((byte)'0' or (byte)'1'))
                {
                    invalidIndex = pos + b;
                    return false;
                }
                val = (byte)((val << 1) | (ch - (byte)'0'));
            }
            Unsafe.Add(ref dstRef, bytePos) = val;
        }
        return true;
    }

    /// <summary>
    /// Validates that <paramref name="asciiBits"/> contains only <c>'0'</c>/<c>'1'</c> (with length multiple of 8)
    /// and packs every 8 ASCII characters MSB-first into <paramref name="output"/> using SIMD.
    /// </summary>
    public static bool TryPackAsciiBits(
        ReadOnlySpan<char> asciiBits,
        Span<byte> output,
        out int invalidIndex)
    {
        if ((asciiBits.Length & 7) != 0)
            throw new ArgumentException("ASCII bit string length must be a multiple of 8.", nameof(asciiBits));
        int expectedBytes = asciiBits.Length >> 3;
        if (output.Length < expectedBytes)
            throw new ArgumentException("Output span is too small.", nameof(output));

        invalidIndex = -1;
        if (asciiBits.IsEmpty)
            return true;

        ref ushort srcRef = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(asciiBits));
        ref byte dstRef = ref MemoryMarshal.GetReference(output);
        int charPos = 0;
        int bytePos = 0;

        if (Vector128.IsHardwareAccelerated && asciiBits.Length >= 8)
        {
            var zeroChar128 = Vector128.Create((ushort)'0');
            var maskNotOne128 = Vector128.Create(unchecked((ushort)~1));

            if (Vector256.IsHardwareAccelerated && asciiBits.Length >= 16)
            {
                var zeroChar256 = Vector256.Create((ushort)'0');
                var maskNotOne256 = Vector256.Create(unchecked((ushort)~1));
                int limit16 = asciiBits.Length - 16;
                for (; charPos <= limit16; charPos += 16, bytePos += 2)
                {
                    var chars = Vector256.LoadUnsafe(ref srcRef, (nuint)charPos);
                    var bits = chars ^ zeroChar256;
                    if (!Vector256.EqualsAll(bits & maskNotOne256, Vector256<ushort>.Zero))
                    {
                        for (int k = 0; k < 16; k++)
                        {
                            if (asciiBits[charPos + k] is not ('0' or '1'))
                            {
                                invalidIndex = charPos + k;
                                return false;
                            }
                        }
                    }

                    Unsafe.Add(ref dstRef, bytePos) = (byte)Vector128.Sum(bits.GetLower() * MsbBitWeights128);
                    Unsafe.Add(ref dstRef, bytePos + 1) = (byte)Vector128.Sum(bits.GetUpper() * MsbBitWeights128);
                }
            }

            int limit8 = asciiBits.Length - 8;
            for (; charPos <= limit8; charPos += 8, bytePos++)
            {
                var chars = Vector128.LoadUnsafe(ref srcRef, (nuint)charPos);
                var bits = chars ^ zeroChar128;
                if (!Vector128.EqualsAll(bits & maskNotOne128, Vector128<ushort>.Zero))
                {
                    for (int k = 0; k < 8; k++)
                    {
                        if (asciiBits[charPos + k] is not ('0' or '1'))
                        {
                            invalidIndex = charPos + k;
                            return false;
                        }
                    }
                }

                Unsafe.Add(ref dstRef, bytePos) = (byte)Vector128.Sum(bits * MsbBitWeights128);
            }
        }

        for (; charPos < asciiBits.Length; charPos += 8, bytePos++)
        {
            byte val = 0;
            for (int b = 0; b < 8; b++)
            {
                char ch = asciiBits[charPos + b];
                if (ch is not ('0' or '1'))
                {
                    invalidIndex = charPos + b;
                    return false;
                }
                val = (byte)((val << 1) | (ch - '0'));
            }
            Unsafe.Add(ref dstRef, bytePos) = val;
        }

        return true;
    }

    /// <summary>Computes an unsigned 16-bit byte sum checksum (<c>sum(bytes) mod 65536</c>) using SIMD widening.</summary>
    public static ushort Checksum16(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
            return 0;

        ref byte r = ref MemoryMarshal.GetReference(data);
        int len = data.Length;
        int i = 0;
        ulong total = 0;

        if (Avx2.IsSupported && len >= Vector256<byte>.Count)
        {
            var acc = Vector256<ulong>.Zero;
            int limit = len - Vector256<byte>.Count;
            for (; i <= limit; i += Vector256<byte>.Count)
            {
                var v = Vector256.LoadUnsafe(ref r, (nuint)i);
                acc += Avx2.SumAbsoluteDifferences(v, Vector256<byte>.Zero).AsUInt64();
            }
            total += Vector256.Sum(acc);
        }
        else if (Vector256.IsHardwareAccelerated && len >= Vector256<byte>.Count)
        {
            var acc = Vector256<uint>.Zero;
            int limit = len - Vector256<byte>.Count;
            for (; i <= limit; i += Vector256<byte>.Count)
            {
                var v = Vector256.LoadUnsafe(ref r, (nuint)i);
                var (wLo, wHi) = Vector256.Widen(v);
                var sum16 = wLo + wHi;
                var (dLo, dHi) = Vector256.Widen(sum16);
                acc += dLo + dHi;
            }
            total += Vector256.Sum(acc);
        }

        if (Vector128.IsHardwareAccelerated && len - i >= Vector128<byte>.Count)
        {
            var acc128 = Vector128<uint>.Zero;
            int limit = len - Vector128<byte>.Count;
            for (; i <= limit; i += Vector128<byte>.Count)
            {
                var v = Vector128.LoadUnsafe(ref r, (nuint)i);
                var (wLo, wHi) = Vector128.Widen(v);
                var sum16 = wLo + wHi;
                var (dLo, dHi) = Vector128.Widen(sum16);
                acc128 += dLo + dHi;
            }
            total += Vector128.Sum(acc128);
        }

        for (; i < len; i++)
            total += Unsafe.Add(ref r, i);

        return (ushort)total;
    }

    private static byte[] BuildBitReverseTable()
    {
        byte[] tbl = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            byte b = (byte)i, r = 0;
            for (int bit = 0; bit < 8; bit++)
            {
                r = (byte)((r << 1) | (b & 1));
                b >>= 1;
            }
            tbl[i] = r;
        }
        return tbl;
    }
}
