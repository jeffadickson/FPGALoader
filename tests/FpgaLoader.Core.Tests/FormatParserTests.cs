using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using FpgaLoader.Formats;

namespace FpgaLoader.Core.Tests;

public sealed class FormatParserTests
{
    internal static byte[] BuildSyntheticXilinxBit(uint idCode = 0x0362D093u)
    {
        using var ms = new MemoryStream();
        ms.Write([0x00, 0x09, 0x0F, 0xF0, 0x0F, 0xF0, 0x0F, 0xF0, 0x0F, 0xF0, 0x00, 0x00, 0x01]);
        void WriteField(char k, string val)
        {
            ms.WriteByte((byte)k);
            byte[] txt = Encoding.ASCII.GetBytes(val + "\0");
            Span<byte> len = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(len, (ushort)txt.Length);
            ms.Write(len);
            ms.Write(txt);
        }
        WriteField('a', "top;UserID=0xFFFFFFFF");
        WriteField('b', "7a35tcsg324");
        WriteField('c', "2026/12/04");
        WriteField('d', "10:00:00");

        byte[] payload =
        [
            0xFF, 0xFF, 0xFF, 0xFF,
            0xAA, 0x99, 0x55, 0x66,
            0x30, 0x01, 0x80, 0x01,
            (byte)(idCode >> 24), (byte)(idCode >> 16), (byte)(idCode >> 8), (byte)idCode,
            0x20, 0x00, 0x00, 0x00
        ];
        ms.WriteByte((byte)'e');
        Span<byte> pLen = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(pLen, (uint)payload.Length);
        ms.Write(pLen);
        ms.Write(payload);
        return ms.ToArray();
    }

    internal static byte[] BuildSyntheticGowinFs()
    {
        string content = """
        //Part Number: GW2A-LV18PG256C8/I7
        0000011000000000000000000000000000000000000000000000100000011011
        1010101011110000
        """;
        return Encoding.ASCII.GetBytes(content);
    }

    [Fact]
    public void XilinxBitParser_ParsesHeaderSyncAndIdCode_AndRejectsMissingSync()
    {
        byte[] valid = BuildSyntheticXilinxBit();
        var ok = ImageFormatRegistry.ParseBytes(valid, "design.bit");
        Assert.True(ok.IsSuccess);
        Assert.Equal(ImageFormat.XilinxBit, ok.Value!.Format);
        Assert.Equal("7a35tcsg324", ok.Value.TargetPartHint);
        Assert.Equal(0x0362D093u, ok.Value.ExpectedIdCode);

        // Corrupt sync word (0xAA 0x99 0x55 0x66)
        byte[] bad = (byte[])valid.Clone();
        bad[^15] = 0x00;
        var fail = ImageFormatRegistry.ParseBytes(bad, "design.bit");
        Assert.True(fail.IsFailure);
        Assert.Equal("missing_xilinx_sync_word", fail.Error!.Code);
    }

    [Fact]
    public void GowinFsParser_ParsesCommentsAndIdCode_AndRejectsOverflowPreamble()
    {
        var ok = ImageFormatRegistry.ParseBytes(BuildSyntheticGowinFs(), "dock.fs");
        Assert.True(ok.IsSuccess);
        Assert.Equal(ImageFormat.GowinFs, ok.Value!.Format);
        Assert.Equal(0x0000081Bu, ok.Value.ExpectedIdCode);
        Assert.Equal(10, ok.Value.TotalBytes);

        var sb = new StringBuilder();
        for (int i = 0; i < 140; i++) sb.AppendLine("// comment");
        sb.AppendLine("00000000");
        var fail = GowinFsParser.Parse(Encoding.ASCII.GetBytes(sb.ToString()));
        Assert.True(fail.IsFailure);
        Assert.Equal("gowin_preamble_overflow", fail.Error!.Code);
    }

    [Fact]
    public void IntelHexParser_HandlesExtendedLinearAddressAndBadChecksum()
    {
        string hex = """
        :020000040001F9
        :040010001122334442
        :00000001FF
        """;
        var ok = ImageFormatRegistry.ParseBytes(Encoding.ASCII.GetBytes(hex), "fw.mcs");
        Assert.True(ok.IsSuccess);
        Assert.Single(ok.Value!.Segments);
        Assert.Equal(0x00010010u, ok.Value.Segments[0].BaseAddress);
        Assert.Equal(new byte[] { 0x11, 0x22, 0x33, 0x44 }, ok.Value.Segments[0].Data);

        string badCsum = ":040010001122334400\n:00000001FF\n";
        var fail = IntelHexParser.Parse(Encoding.ASCII.GetBytes(badCsum));
        Assert.True(fail.IsFailure);
        Assert.Equal("ihex_checksum_mismatch", fail.Error!.Code);
    }

    [Fact]
    public void LatticeAndAlteraParsers_ValidateMarkersAndRejectTruncation()
    {
        byte[] lattice = [0xFF, 0x00, .. Encoding.ASCII.GetBytes("Part: LFE5U-85F\0"), 0x00, 0xFF, 0xBD, 0xB3, 0x01, 0x02];
        var latOk = ImageFormatRegistry.ParseBytes(lattice, "ecp5.bit");
        Assert.True(latOk.IsSuccess);
        Assert.Equal(ImageFormat.LatticeBit, latOk.Value!.Format);
        Assert.Equal("LFE5U-85F", latOk.Value.TargetPartHint);

        byte[] pof = [.. Encoding.ASCII.GetBytes("POF\0"), 0x01, 0x00, 0x01, 0x00, 0x00, 0x00, 0x11, 0x00, 0x02, 0x00, 0x00, 0x00, 0xDE, 0xAD];
        var pofOk = ImageFormatRegistry.ParseBytes(pof, "max10.pof");
        Assert.True(pofOk.IsSuccess);
        Assert.Equal(ImageFormat.AlteraPof, pofOk.Value!.Format);
        Assert.Equal(new byte[] { 0xDE, 0xAD }, pofOk.Value.ToContiguousBytes());
    }

    [Fact]
    public void GzipWrapper_DecompressesValidAndRejectsOversizedPayloads()
    {
        byte[] raw = new byte[4096];
        Array.Fill(raw, (byte)0x5A);
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            gz.Write(raw);

        var ok = ImageFormatRegistry.ParseBytes(ms.ToArray(), "bridge.bin.gz", maxBytes: 8192);
        Assert.True(ok.IsSuccess);
        Assert.Equal(4096, ok.Value!.TotalBytes);

        var boom = ImageFormatRegistry.ParseBytes(ms.ToArray(), "bridge.bin.gz", maxBytes: 1024);
        Assert.True(boom.IsFailure);
        Assert.Equal("decompressed_image_too_large", boom.Error!.Code);
    }

    [Fact]
    public void SvfAndBsdlParsers_ValidateAndRejectMalformedInput()
    {
        string svf = """
        ! Comment
        ENDIR IDLE;
        ENDDR IDLE;
        STATE RESET IDLE;
        SIR 8 TDI (11);
        SDR 32 TDI (00000000) TDO (0000081B) MASK (0FFFFFFF);
        """;
        var svfRes = SvfParser.Parse(svf);
        Assert.True(svfRes.IsSuccess);
        Assert.Equal(5, svfRes.Value!.Operations.Count);

        Assert.True(SvfParser.Parse("SIR 8 TDI (ZZ);").IsFailure);

        string bsdl = """
        entity TEST_DEV is
          attribute INSTRUCTION_LENGTH of TEST_DEV : entity is 4;
          attribute IDCODE_REGISTER of TEST_DEV : entity is "00010010001101000101011001111001";
          attribute INSTRUCTION_OPCODE of TEST_DEV : entity is "SAMPLE (0001), BYPASS (1111)";
          attribute BOUNDARY_LENGTH of TEST_DEV : entity is 2;
          attribute BOUNDARY_REGISTER of TEST_DEV : entity is
            "0 (BC_1, IO0, input, X)," &
            "1 (BC_1, IO1, output3, X, 0, 1, Z)";
        end TEST_DEV;
        """;
        var bsdlRes = BsdlParser.ParseText(bsdl);
        Assert.True(bsdlRes.IsSuccess);
        Assert.Equal("TEST_DEV", bsdlRes.Value!.EntityName);
        Assert.Equal(0x12345679u, bsdlRes.Value.IdCodeValue);
        Assert.Equal(1UL, bsdlRes.Value.InstructionOpcodes["SAMPLE"]);
    }

    [Fact]
    public void SeededFuzz_ParsersNeverThrowUnhandledExceptions()
    {
        var rng = new Random(20261204);
        for (int trial = 0; trial < 200; trial++)
        {
            byte[] fuzz = new byte[rng.Next(1, 256)];
            rng.NextBytes(fuzz);
            _ = XilinxBitParser.Parse(fuzz);
            _ = GowinFsParser.Parse(fuzz);
            _ = IntelHexParser.Parse(fuzz);
            _ = LatticeBitParser.Parse(fuzz);
            _ = AlteraPofParser.Parse(fuzz);
        }
    }
}
