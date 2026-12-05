using System.Buffers.Binary;
using System.Text;
using FpgaLoader.Catalog;
using FpgaLoader.Formats;
using FpgaLoader.Memory;
using FpgaLoader.Transports.Simulated;
using Hedgehog;
using Hedgehog.Linq;
using HGen = Hedgehog.Linq.Gen;
using HRange = Hedgehog.Linq.Range;

namespace FpgaLoader.PropertyTests;

public sealed class HedgehogFormatAndMemoryTests
{
    private static IPropertyConfig Config =>
        PropertyConfig.withTests(FuzzConfig.HedgehogTests, PropertyConfig.Default);

    [Fact]
    public void IntelHexParser_ValidRecords_RoundTripAndRejectCorruptChecksums()
    {
        var gen =
            from basePage in HGen.Int32(HRange.Constant(0, 15))
            from payload in HGen.Byte(HRange.Constant((byte)0, (byte)255)).Array(HRange.Constant(1, 32))
            select (basePage, payload);

        var prop = from item in gen.ForAll()
                   select VerifyIntelHex(item.basePage, item.payload);
        prop.Check(Config);

        static bool VerifyIntelHex(int basePage, byte[] payload)
        {
            static string Line(int count, int addr, int type, ReadOnlySpan<byte> bytes)
            {
                int sum = (count & 0xFF) + ((addr >> 8) & 0xFF) + (addr & 0xFF) + (type & 0xFF);
                var sb = new StringBuilder();
                sb.Append($":{count:X2}{addr:X4}{type:X2}");
                foreach (byte b in bytes)
                {
                    sum += b;
                    sb.Append($"{b:X2}");
                }
                int csum = (-sum) & 0xFF;
                sb.Append($"{csum:X2}");
                return sb.ToString();
            }

            byte[] ela = [(byte)((basePage >> 8) & 0xFF), (byte)(basePage & 0xFF)];
            string valid = string.Join('\n',
            [
                Line(2, 0, 4, ela),
                Line(payload.Length, 0x0100, 0, payload),
                ":00000001FF"
            ]);

            var parsed = IntelHexParser.Parse(Encoding.ASCII.GetBytes(valid));
            if (!parsed.IsSuccess) return false;
            if (parsed.Value!.Segments.Count != 1) return false;
            uint expectedAddr = (uint)((basePage << 16) + 0x0100);
            if (parsed.Value.Segments[0].BaseAddress != expectedAddr) return false;
            if (!parsed.Value.Segments[0].Data.AsSpan().SequenceEqual(payload)) return false;

            string[] lines = valid.Split('\n');
            char last = lines[1][^1];
            lines[1] = lines[1][..^1] + (last == '0' ? '1' : '0');
            var broken = IntelHexParser.Parse(Encoding.ASCII.GetBytes(string.Join('\n', lines)));
            return broken.IsFailure;
        }
    }

    [Fact]
    public void XilinxAndLatticeBitParsers_ExtractPayloadRoundTrip()
    {
        var gen = HGen.Byte(HRange.Constant((byte)0, (byte)255)).Array(HRange.Constant(8, 128));

        var prop = from payload in gen.ForAll()
                   select VerifyBitstreams(payload);
        prop.Check(Config);

        static bool VerifyBitstreams(byte[] payload)
        {
            using var xMs = new MemoryStream();
            xMs.Write([0x00, 0x09, 0x0F, 0xF0, 0x0F, 0xF0, 0x0F, 0xF0, 0x0F, 0xF0, 0x00, 0x00, 0x01]);
            xMs.WriteByte((byte)'b');
            byte[] partBytes = "7a35tcsg324\0"u8.ToArray();
            Span<byte> len2 = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(len2, (ushort)partBytes.Length);
            xMs.Write(len2);
            xMs.Write(partBytes);
            byte[] xPayload = [0xFF, 0xFF, 0xAA, 0x99, 0x55, 0x66, .. payload];
            xMs.WriteByte((byte)'e');
            Span<byte> len4 = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(len4, (uint)xPayload.Length);
            xMs.Write(len4);
            xMs.Write(xPayload);

            var xParsed = XilinxBitParser.Parse(xMs.ToArray());
            if (!xParsed.IsSuccess || !xParsed.Value!.ToContiguousBytes().AsSpan().SequenceEqual(xPayload))
                return false;

            using var lMs = new MemoryStream();
            lMs.Write([0xFF, 0x00]);
            lMs.Write("Part: LFE5U-25F\0"u8);
            lMs.Write([0x00, 0xFF, 0xFF, 0xFF, 0xBD, 0xB3]);
            lMs.Write(payload);

            var lParsed = LatticeBitParser.Parse(lMs.ToArray());
            return lParsed.IsSuccess;
        }
    }

    [Fact]
    public void SpiFlash_UnalignedWritesPreserveAdjacentBytesInSector()
    {
        var gen =
            from offset in HGen.Int32(HRange.Constant(0, 4096 * 2 - 256))
            from data in HGen.Byte(HRange.Constant((byte)0, (byte)255)).Array(HRange.Constant(1, 256))
            select (offset, data);

        var prop = from item in gen.ForAll()
                   select VerifyFlashWrite(item.offset, item.data);
        prop.Check(Config);

        static bool VerifyFlashWrite(int offset, byte[] data)
        {
            var flash = new SimulatedSpiFlash(sizeBytes: 64 * 1024);
            var engine = new SpiFlashEngine(flash, HardwareCatalog.Default);
            var geom = engine.DetectAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult().Value!;

            byte[] sentinel = Enumerable.Repeat((byte)0xA5, 8192).ToArray();
            if (engine.WriteAndVerifyAsync(geom, 0, sentinel, false, false, false, null, CancellationToken.None).AsTask().GetAwaiter().GetResult().IsFailure)
                return false;

            var wr = engine.WriteAndVerifyAsync(geom, offset, data, false, false, true, null, CancellationToken.None).AsTask().GetAwaiter().GetResult();
            if (wr.IsFailure) return false;

            var rb = engine.ReadAsync(geom, 0, 8192, null, CancellationToken.None).AsTask().GetAwaiter().GetResult();
            if (rb.IsFailure) return false;
            byte[] all = rb.Value!;

            for (int i = 0; i < 8192; i++)
            {
                byte expected = (i >= offset && i < offset + data.Length) ? data[i - offset] : (byte)0xA5;
                if (all[i] != expected)
                    return false;
            }
            return true;
        }
    }
}
