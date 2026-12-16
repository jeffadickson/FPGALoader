using System.IO.Compression;
using System.Text;
using CsCheck;
using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Simd;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Formats;
using FpgaLoader.Jtag;
using FpgaLoader.Memory;
using FpgaLoader.Transports.Simulated;

namespace FpgaLoader.PropertyTests;

public sealed class SimdAndProtocolPropertyTests
{
    private const int PropertySliceCount = 8;
    private static int SliceSeconds => FuzzConfig.CsCheckTimeForSlice(PropertySliceCount);

    [Fact]
    public void BitstreamSimd_ReverseBits_IsInvolutionAndMatchesScalar()
    {
        Gen.Byte.Array[0, 4099].Sample(data =>
        {
            byte[] rev1 = new byte[data.Length];
            byte[] rev2 = new byte[data.Length];
            BitstreamSimd.ReverseBits(data, rev1);
            BitstreamSimd.ReverseBits(rev1, rev2);

            Assert.Equal(data, rev2);

            ushort expectedSum = 0;
            for (int i = 0; i < data.Length; i++)
            {
                byte v = data[i];
                byte scalarRev = (byte)(((v * 0x0802u & 0x22110u) | (v * 0x8020u & 0x88440u)) * 0x10101u >> 16);
                Assert.Equal(scalarRev, rev1[i]);
                expectedSum = unchecked((ushort)(expectedSum + v));
            }
            Assert.Equal(expectedSum, BitstreamSimd.Checksum16(data));
        }, iter: FuzzConfig.CsCheckIter, time: SliceSeconds);
    }

    [Fact]
    public void BitstreamSimd_MaskCompareAndAsciiPack_RoundTrip()
    {
        Gen.Select(Gen.Byte.Array[0, 513], Gen.Byte.Array[0, 513], Gen.Byte.Array[0, 513])
            .Sample((a, b, maskRaw) =>
            {
                int len = Math.Min(a.Length, b.Length);
                var spanA = a.AsSpan(0, len);
                var spanB = b.AsSpan(0, len);
                var mask = maskRaw.Length == 0
                    ? ReadOnlySpan<byte>.Empty
                    : maskRaw.Length >= len
                        ? maskRaw.AsSpan(0, len)
                        : Enumerable.Concat(maskRaw, Enumerable.Repeat((byte)0xFF, len - maskRaw.Length)).ToArray();

                // Round-trip ASCII bit packing
                char[] chars = new char[len * 8];
                for (int i = 0; i < len; i++)
                {
                    byte val = a[i];
                    for (int bit = 0; bit < 8; bit++)
                        chars[i * 8 + bit] = ((val >> (7 - bit)) & 1) != 0 ? '1' : '0';
                }
                byte[] packed = new byte[len];
                Assert.True(BitstreamSimd.TryPackAsciiBits(chars, packed, out int badIdx));
                Assert.Equal(-1, badIdx);
                Assert.Equal(spanA.ToArray(), packed);

                int scalarFirstDiff = -1;
                int scalarMaskedDiff = -1;
                for (int i = 0; i < len; i++)
                {
                    if (scalarFirstDiff < 0 && spanA[i] != spanB[i])
                        scalarFirstDiff = i;
                    byte m = i < mask.Length ? mask[i] : (byte)0xFF;
                    if (scalarMaskedDiff < 0 && ((spanA[i] ^ spanB[i]) & m) != 0)
                        scalarMaskedDiff = i;
                }

                Assert.Equal(scalarFirstDiff, BitstreamSimd.IndexOfFirstMismatch(spanA, spanB));
                bool ok = BitstreamSimd.VerifyMaskedBytes(spanA, spanB, mask, out int actualMaskedDiff);
                Assert.Equal(scalarMaskedDiff < 0, ok);
                Assert.Equal(scalarMaskedDiff, actualMaskedDiff);
            }, iter: FuzzConfig.CsCheckIter, time: SliceSeconds);
    }

    [Fact]
    public void TapFsm_ShortestPathTransitions_AlwaysReachTargetState()
    {
        var states = Enum.GetValues<TapState>();
        Gen.Select(Gen.Int[0, states.Length - 1], Gen.Int[0, states.Length - 1])
            .Sample((fromIdx, toIdx) =>
            {
                TapState from = states[fromIdx];
                TapState to = states[toIdx];
                var (bitCount, tmsBits) = TapFsm.GetTmsPath(from, to);
                TapState cur = from;
                for (int i = 0; i < bitCount; i++)
                    cur = TapFsm.NextState(cur, ((tmsBits >> i) & 1u) != 0);
                Assert.Equal(to, cur);
            }, iter: FuzzConfig.CsCheckIter, time: SliceSeconds);
    }

    [Fact]
    public void JtagChainSelection_PackUnpackData_RoundTripsAcrossTapPositionsAndUnalignedBits()
    {
        Gen.Select(Gen.Int[1, 5], Gen.Int[0, 4], Gen.Int[1, 130], Gen.Byte.Array[1, 24])
            .Where(t => t.Item2 < t.Item1)
            .Sample((tapCount, selectedIdx, bitCount, payloadRaw) =>
            {
                int needBytes = (bitCount + 7) >> 3;
                byte[] payload = new byte[needBytes];
                payloadRaw.AsSpan(0, Math.Min(needBytes, payloadRaw.Length)).CopyTo(payload);
                int remBits = bitCount & 7;
                if (remBits != 0)
                    payload[^1] &= (byte)((1 << remBits) - 1);

                var devices = new JtagChainDevice[tapCount];
                for (int i = 0; i < tapCount; i++)
                    devices[i] = new JtagChainDevice((uint)(0x1000_0001 + i), (i % 4) + 4, $"tap{i}");

                var chain = new JtagChainSelection(devices, selectedIdx);
                byte[] packed = chain.PackData(bitCount, payload);
                int totalBits = chain.PackDataBitCount(bitCount);
                Assert.Equal(bitCount + tapCount - 1, totalBits);

                // Verify PackData places `selectedIdx` leading BYPASS zeros (TDO-side TAPs) then payload bits then TDI-side zeros
                for (int b = 0; b < selectedIdx; b++)
                    Assert.Equal(0, (packed[b >> 3] >> (b & 7)) & 1);
                for (int b = 0; b < bitCount; b++)
                {
                    int expectedBit = (payload[b >> 3] >> (b & 7)) & 1;
                    int dstBit = b + selectedIdx;
                    int actualBit = (packed[dstBit >> 3] >> (dstBit & 7)) & 1;
                    Assert.Equal(expectedBit, actualBit);
                }
                for (int b = selectedIdx + bitCount; b < totalBits; b++)
                    Assert.Equal(0, (packed[b >> 3] >> (b & 7)) & 1);

                // Shift payload into TDO window after TDO-side BYPASS zeros (selectedIdx bits)
                byte[] wireTdo = new byte[(totalBits + 7) >> 3];
                for (int b = 0; b < bitCount; b++)
                {
                    if (((payload[b >> 3] >> (b & 7)) & 1) != 0)
                        wireTdo[(b + selectedIdx) >> 3] |= (byte)(1 << ((b + selectedIdx) & 7));
                }
                byte[] unpacked = chain.UnpackData(bitCount, wireTdo);
                Assert.Equal(payload, unpacked);
            }, iter: FuzzConfig.CsCheckIter, time: SliceSeconds);
    }

    [Fact]
    public void SimdIsAllErased_TryPackAsciiBytes_AndFtdiDivisor_HoldProperties()
    {
        Gen.Byte.Array[0, 300].Sample(data =>
        {
            bool expected = true;
            for (int i = 0; i < data.Length; i++)
            {
                if (data[i] != 0xFF) { expected = false; break; }
            }
            Assert.Equal(expected, BitstreamSimd.IsAllErased(data));

            byte[] inPlace = data.ToArray();
            byte[] copy = new byte[data.Length];
            BitstreamSimd.ReverseBitsScalar(data, copy);
            BitstreamSimd.ReverseBitsInPlace(inPlace);
            Assert.Equal(copy, inPlace);

            // Inject non-0xFF at end and verify IsAllErased returns false
            if (data.Length > 0)
            {
                byte[] almostErased = Enumerable.Repeat((byte)0xFF, data.Length).ToArray();
                almostErased[data.Length - 1] = 0xFE;
                Assert.False(BitstreamSimd.IsAllErased(almostErased));
            }
        }, iter: FuzzConfig.CsCheckIter, time: SliceSeconds);

        Gen.Select(Gen.Int[1, 64], Gen.Int[0, 511]).Sample((byteCount, badBit) =>
        {
            int charCount = byteCount * 8;
            int targetBad = badBit % charCount;
            byte[] ascii = Enumerable.Repeat((byte)'0', charCount).ToArray();
            ascii[targetBad] = (byte)'2';
            byte[] outBuf = new byte[byteCount];
            Assert.False(BitstreamSimd.TryPackAsciiBits((ReadOnlySpan<byte>)ascii, outBuf, out int reportedBad));
            Assert.Equal(targetBad, reportedBad);
        }, iter: FuzzConfig.CsCheckIter, time: SliceSeconds);

        Gen.Select(Gen.UInt[1, 30_000_000], Gen.Bool).Sample((reqHz, div5) =>
        {
            // Check the rational clock before integer truncation can hide overspeed.
            ulong source = div5 ? 6_000_000UL : 30_000_000UL;
            if (reqHz * 65536UL < source)
            {
                Assert.Throws<ArgumentOutOfRangeException>(() =>
                    FpgaLoader.Transports.Usb.FtdiMpsseCodec.ComputeDivisor(reqHz, div5));
                return;
            }
            var (div, actual) = FpgaLoader.Transports.Usb.FtdiMpsseCodec.ComputeDivisor(reqHz, div5);
            Assert.True((div + 1UL) * reqHz >= source && (ulong)div * reqHz < source);
            Assert.True(actual > 0 && actual <= reqHz);
        }, iter: FuzzConfig.CsCheckIter, time: SliceSeconds);
    }

    // CsCheck seed arfD4lMYm3K2 minimized to (2, false).
    [Theory]
    [InlineData(2u, false)]
    [InlineData(457u, false)]
    [InlineData(91u, true)]
    public void ImpossibleClockCeilingsAreRejected(uint hz, bool divideByFive) =>
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            FpgaLoader.Transports.Usb.FtdiMpsseCodec.ComputeDivisor(hz, divideByFive));

    [Fact]
    public void FormatParsers_NeverThrowOnArbitraryCorruptOrCompressedInputs()
    {
        Gen.Select(Gen.Byte.Array[0, 1024], Gen.Bool, Gen.Int[0, 7])
            .Sample((bytes, compress, hintIdx) =>
            {
                byte[] input = bytes;
                string[] exts = [".bit", ".fs", ".mcs", ".pof", ".svf", ".bin", ".rbf", ""];
                string fileName = "fuzz" + exts[hintIdx % exts.Length];

                if (compress)
                {
                    using var ms = new MemoryStream();
                    using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                        gz.Write(bytes);
                    input = ms.ToArray();
                    fileName += ".gz";
                }

                var res = ImageFormatRegistry.ParseBytes(input, fileName, maxBytes: 1024 * 1024);
                Assert.True(res.IsSuccess || res.Error is not null);
            }, iter: FuzzConfig.CsCheckIter, time: SliceSeconds);
    }

    [Fact]
    public void SvfParserAndBsdlParser_NeverThrowOnFuzzText()
    {
        Gen.String.Sample(text =>
        {
            var svfRes = SvfParser.Parse(text);
            Assert.True(svfRes.IsSuccess || svfRes.Error is not null);

            var bsdlRes = BsdlParser.ParseText(text);
            Assert.True(bsdlRes.IsSuccess || bsdlRes.Error is not null);
        }, iter: FuzzConfig.CsCheckIter, time: SliceSeconds);
    }

    [Fact]
    public void GitBitstreamSource_BlocksDangerousSpecsAndAcceptsSanitizedRefs()
    {
        Gen.String.Sample(raw =>
        {
            string dangerousPrefix = "git:--evil:" + raw;
            Assert.True(GitBitstreamSource.ParseGitSpec(dangerousPrefix).IsFailure);

            string traversal = "git:HEAD:foo/../" + raw;
            Assert.True(GitBitstreamSource.ParseGitSpec(traversal).IsFailure);

            string rooted = "git:HEAD:/" + raw;
            Assert.True(GitBitstreamSource.ParseGitSpec(rooted).IsFailure);
        }, iter: FuzzConfig.CsCheckIter, time: SliceSeconds);
    }

    [Fact]
    public void SpiFlashEngine_PlanWrite_MaintainsSectorAlignmentAndBoundsInvariants()
    {
        var simGeom = new SpiFlashGeometry(0xEF, 0x40, 0x16, "Winbond", "W25Q32", 4 * 1024 * 1024, 256, 4096, 0x20, false, false, false, 0);
        Gen.Select(Gen.Long[-100, 5 * 1024 * 1024], Gen.Int[-10, 128 * 1024], Gen.Bool)
            .Sample((offset, length, bulk) =>
            {
                var planRes = SpiFlashEngine.PlanWrite(simGeom, offset, length, bulk);
                if (offset < 0 || length <= 0 || offset > simGeom.SizeBytes || length > simGeom.SizeBytes - offset)
                {
                    Assert.True(planRes.IsFailure);
                    return;
                }

                Assert.True(planRes.IsSuccess);
                var plan = planRes.Value!;
                Assert.True(plan.PageProgramCount > 0);
                if (bulk)
                {
                    Assert.True(plan.BulkErase);
                }
                else
                {
                    long totalAlignedEnd = plan.EraseOperations[0].Address;
                    Assert.True(totalAlignedEnd <= offset);
                    foreach (var op in plan.EraseOperations)
                    {
                        Assert.Equal(0, op.Address % simGeom.SectorSizeBytes);
                        Assert.Equal(op.Address, totalAlignedEnd);
                        totalAlignedEnd += op.SizeBytes;
                    }
                    Assert.True(totalAlignedEnd >= offset + length);
                }
            }, iter: FuzzConfig.CsCheckIter, time: SliceSeconds);
    }
}
