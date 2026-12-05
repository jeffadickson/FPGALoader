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
    public void JtagChainSelection_PackUnpackData_RoundTripsAcrossTapPositions()
    {
        Gen.Select(Gen.Int[1, 5], Gen.Int[0, 4], Gen.Byte.Array[1, 64])
            .Where(t => t.Item2 < t.Item1)
            .Sample((tapCount, selectedIdx, payload) =>
            {
                var devices = new JtagChainDevice[tapCount];
                for (int i = 0; i < tapCount; i++)
                    devices[i] = new JtagChainDevice((uint)(0x1000_0001 + i), (i % 4) + 4, $"tap{i}");

                var chain = new JtagChainSelection(devices, selectedIdx);
                int bitCount = payload.Length * 8;
                byte[] packed = chain.PackData(bitCount, payload);
                int totalBits = chain.PackDataBitCount(bitCount);

                // Extract back via right-shift by TDO-side BYPASS count (selectedIdx bits)
                byte[] captured = new byte[(totalBits + 7) >> 3];
                for (int b = 0; b < bitCount; b++)
                {
                    bool bitVal = ((payload[b >> 3] >> (b & 7)) & 1) != 0;
                    int dstBit = b + (tapCount - 1 - selectedIdx);
                    // Wait: UnpackData skips TDO-side BYPASS bits [0 .. selectedIdx - 1]
                    _ = dstBit;
                }

                // Shift payload directly into UnpackData position to verify UnpackData inverse of TDO alignment
                int skip = selectedIdx;
                byte[] wireTdo = new byte[(bitCount + skip + 7) >> 3];
                for (int b = 0; b < bitCount; b++)
                {
                    if (((payload[b >> 3] >> (b & 7)) & 1) != 0)
                        wireTdo[(b + skip) >> 3] |= (byte)(1 << ((b + skip) & 7));
                }
                byte[] unpacked = chain.UnpackData(bitCount, wireTdo);
                Assert.Equal(payload, unpacked);
                Assert.True(packed.Length >= ((bitCount + 7) >> 3));
            }, iter: FuzzConfig.CsCheckIter, time: SliceSeconds);
    }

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
