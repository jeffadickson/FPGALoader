using System.Diagnostics;
using System.Threading.Channels;
using FpgaLoader.Abstractions;
using FpgaLoader.Abstractions.Commands;
using FpgaLoader.Abstractions.Simd;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Catalog;
using FpgaLoader.Formats;
using FpgaLoader.Jtag;
using FpgaLoader.Memory;
using FpgaLoader.Transports.Simulated;
using FpgaLoader.Transports.Usb;

namespace FpgaLoader.Core.Tests;

public sealed class GitBitstreamAndSimdTests : IDisposable
{
    private readonly string tempDir;

    public GitBitstreamAndSimdTests()
    {
        tempDir = Path.Combine(Path.GetTempPath(), $"fpgaloader-core-r1-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
    }

    public void Dispose()
    {
        if (!Directory.Exists(tempDir))
            return;
        foreach (string file in Directory.EnumerateFiles(tempDir, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(tempDir, recursive: true);
    }

    [Theory]
    [InlineData("")]
    [InlineData("notgit:HEAD:top.fs")]
    [InlineData("git:--upload-pack=evil:top.fs")]
    [InlineData("git:HEAD:--flag")]
    [InlineData("git:HEAD:../outside.fs")]
    [InlineData("git:HEAD:/etc/passwd")]
    [InlineData("git:https://github.com/org/repo.git:top.fs")]
    [InlineData("git:HEAD:")]
    [InlineData("git::top.fs")]
    public void ParseGitSpec_RejectsDangerousOrMalformedInputs(string spec)
    {
        var res = GitBitstreamSource.ParseGitSpec(spec);
        Assert.True(res.IsFailure, $"Expected rejection for '{spec}'.");
    }

    [Fact]
    public async Task GitBitstreamSource_ReadsCommittedBlobWithoutModifyingWorkingTree()
    {
        static void RunGit(string cwd, params string[] args)
        {
            var psi = new ProcessStartInfo("git")
            {
                WorkingDirectory = cwd,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (string a in args) psi.ArgumentList.Add(a);
            using var proc = Process.Start(psi)!;
            string err = proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            Assert.True(proc.ExitCode == 0, $"git {string.Join(' ', args)} failed: {err}");
        }

        RunGit(tempDir, "init");
        RunGit(tempDir, "config", "user.email", "ci@example.com");
        RunGit(tempDir, "config", "user.name", "CI");

        string sub = Path.Combine(tempDir, "builds");
        Directory.CreateDirectory(sub);
        string binPath = Path.Combine(sub, "top.bin");
        byte[] v1Payload = [0xAA, 0x99, 0x55, 0x66, 0x01, 0x02, 0x03, 0x04];
        await File.WriteAllBytesAsync(binPath, v1Payload);
        RunGit(tempDir, "add", "builds/top.bin");
        RunGit(tempDir, "commit", "-m", "v1 bitstream");

        // Overwrite working tree and commit v2
        byte[] v2Payload = [0x11, 0x22, 0x33, 0x44];
        await File.WriteAllBytesAsync(binPath, v2Payload);
        RunGit(tempDir, "add", "builds/top.bin");
        RunGit(tempDir, "commit", "-m", "v2 bitstream");

        // Uncommitted local garbage in working tree should not affect git:HEAD~1:builds/top.bin
        await File.WriteAllBytesAsync(binPath, [0xFF]);

        var parsed = await ImageFormatRegistry.ParseFileAsync(
            "git:HEAD~1:builds/top.bin",
            gitWorkingDirectory: tempDir,
            restrictGitRootToWorkingDir: true);

        Assert.True(parsed.IsSuccess, parsed.Error?.Message);
        Assert.Equal(v1Payload, parsed.Value!.ToContiguousBytes());
        Assert.Equal("HEAD~1", parsed.Value.Metadata["git_rev"]);
        Assert.Equal("builds/top.bin", parsed.Value.Metadata["git_path"]);
        Assert.True(parsed.Value.Metadata.ContainsKey("git_commit"));
        Assert.Equal(new byte[] { 0xFF }, await File.ReadAllBytesAsync(binPath));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(15)]
    [InlineData(32)]
    [InlineData(64)]
    [InlineData(257)]
    [InlineData(4099)]
    public void BitstreamSimd_ReverseAndChecksum16_MatchScalarReferenceAcrossWidths(int length)
    {
        byte[] input = new byte[length];
        for (int i = 0; i < length; i++)
            input[i] = (byte)((i * 37 + 13) & 0xFF);

        byte[] dst = new byte[length];
        BitstreamSimd.ReverseBits(input, dst);

        ushort expectedSum = 0;
        for (int i = 0; i < length; i++)
        {
            byte v = input[i];
            byte rev = (byte)(((v * 0x0802u & 0x22110u) | (v * 0x8020u & 0x88440u)) * 0x10101u >> 16);
            Assert.Equal(rev, dst[i]);
            expectedSum = unchecked((ushort)(expectedSum + v));
        }

        Assert.Equal(expectedSum, BitstreamSimd.Checksum16(input));
    }

    [Fact]
    public async Task SpiFlashEngine_PreservesBoundaryData_NonBpStatusBits_AndStreamsThroughChannel()
    {
        var flash = new SimulatedSpiFlash(sizeBytes: 64 * 1024);
        // Pre-seed byte at sector offset 0x0FF0 (inside first 4K sector [0..4096) before unaligned write @ 0x1000..?)
        // Sector [4096..8192): put sentinel 0xA5 at 0x1000..0x1020 and write new payload at 0x1020..0x1040
        byte[] preSeed = Enumerable.Repeat((byte)0xA5, 32).ToArray();
        var engine = new SpiFlashEngine(flash, HardwareCatalog.Default);
        var geom = (await engine.DetectAsync(CancellationToken.None)).Value!;

        var seedRes = await engine.WriteAndVerifyAsync(geom, 0x1000, preSeed, bulkErase: false, unprotectFirst: false, verify: true, progress: null, CancellationToken.None);
        Assert.True(seedRes.IsSuccess, seedRes.Error?.Message);

        byte[] patch = Enumerable.Range(0, 32).Select(i => (byte)(i + 1)).ToArray();
        var patchRes = await engine.WriteAndVerifyAsync(geom, 0x1020, patch, bulkErase: false, unprotectFirst: false, verify: true, progress: null, CancellationToken.None);
        Assert.True(patchRes.IsSuccess, patchRes.Error?.Message);

        // Stream via Bounded Channel and assert preserved 0xA5 prefix + patched suffix
        var ch = Channel.CreateBounded<(byte[] Buffer, int Length)>(4);
        var producer = engine.StreamReadToChannelAsync(geom, 0x1000, 64, ch.Writer, null, CancellationToken.None);
        using var ms = new MemoryStream();
        await foreach (var (buffer, length) in ch.Reader.ReadAllAsync())
        {
            try
            {
                ms.Write(buffer, 0, length);
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        var prodRes = await producer;
        Assert.True(prodRes.IsSuccess, prodRes.Error?.Message);

        byte[] readBack = ms.ToArray();
        Assert.Equal(preSeed, readBack[..32]);
        Assert.Equal(patch, readBack[32..]);

        // SetProtectionAsync(true) then (false) updates BP bits properly
        Assert.True((await engine.SetProtectionAsync(geom, protect: true, CancellationToken.None)).IsSuccess);
        var protectedGeom = (await engine.DetectAsync(CancellationToken.None)).Value!;
        Assert.Equal(0x1C, protectedGeom.StatusRegister & 0x1C);
        Assert.True((await engine.SetProtectionAsync(geom, protect: false, CancellationToken.None)).IsSuccess);
        var unprotectedGeom = (await engine.DetectAsync(CancellationToken.None)).Value!;
        Assert.Equal(0x00, unprotectedGeom.StatusRegister & 0x1C);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    [InlineData(64)]
    [InlineData(256)]
    [InlineData(520)]
    public void BitstreamSimd_RemainingPrimitives_MatchScalarAcrossSizes(int byteLen)
    {
        byte[] erased = Enumerable.Repeat((byte)0xFF, byteLen).ToArray();
        Assert.True(BitstreamSimd.IsAllErased(erased));
        if (byteLen > 0)
        {
            byte[] dirty = [.. erased];
            dirty[byteLen - 1] = 0xFE;
            Assert.False(BitstreamSimd.IsAllErased(dirty));
            Assert.Equal(byteLen - 1, BitstreamSimd.IndexOfFirstMismatch(erased, dirty));
            Assert.True(BitstreamSimd.VerifyMaskedBytes(dirty, erased, new byte[byteLen], out _)); // zero mask ignores diff
            Assert.False(BitstreamSimd.VerifyMaskedBytes(dirty, erased, [], out int mismatchIdx));
            Assert.Equal(byteLen - 1, mismatchIdx);
        }
        else
        {
            Assert.Equal(-1, BitstreamSimd.IndexOfFirstMismatch(erased, erased));
            Assert.True(BitstreamSimd.VerifyMaskedBytes(erased, erased, [], out _));
        }

        // TryPackAsciiBits valid + invalid char + invalid length
        char[] ascii = new char[Math.Max(8, byteLen * 8)];
        for (int i = 0; i < ascii.Length; i++)
            ascii[i] = (i & 1) == 0 ? '1' : '0';
        byte[] packed = new byte[ascii.Length / 8];
        Assert.True(BitstreamSimd.TryPackAsciiBits(ascii, packed, out _));
        Assert.All(packed, b => Assert.Equal(0xAA, b));

        ascii[^1] = 'X';
        Assert.False(BitstreamSimd.TryPackAsciiBits(ascii, packed, out int badIdx));
        Assert.Equal(ascii.Length - 1, badIdx);
        Assert.Throws<ArgumentException>(() => BitstreamSimd.TryPackAsciiBits("0101", new byte[1], out _));
    }

    [Fact]
    public async Task Ch347Transport_UsesCmdBitOpRead_0xD2_WhenCapturingTdo()
    {
        var mockUsb = new RecordingUsbIo();
        var ch347 = new Ch347JtagTransport(mockUsb);
        var b = new JtagBatchBuilder(TapState.TestLogicReset);
        b.ShiftDr(32, new byte[] { 0x01, 0x02, 0x03, 0x04 }, captureTdo: true);
        var res = await ch347.ExecuteBatchAsync(b.Build(), CancellationToken.None);
        Assert.True(res.IsSuccess, res.Error?.Message);

        // TMS state-move uses write-only 0xD1; bulk Shift-DR readback uses 0xD4 and bit-level tail readback uses 0xD2.
        Assert.Contains(mockUsb.Writes, pkt => pkt.Length > 0 && pkt[0] == 0xD1);
        Assert.Contains(mockUsb.Writes, pkt => pkt.Length > 0 && pkt[0] == 0xD4);
        Assert.Contains(mockUsb.Writes, pkt => pkt.Length > 0 && pkt[0] == 0xD2);
    }

    private sealed class RecordingUsbIo : IUsbEndpointIo
    {
        public List<byte[]> Writes { get; } = [];
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public ValueTask<CommandResult<int>> BulkWriteAsync(byte endpoint, ReadOnlyMemory<byte> data, int timeoutMs, CancellationToken ct)
        {
            Writes.Add(data.ToArray());
            return ValueTask.FromResult(CommandResult<int>.Ok(data.Length));
        }
        public ValueTask<CommandResult<byte[]>> BulkReadAsync(byte endpoint, int maxBytes, int timeoutMs, CancellationToken ct)
        {
            // Return zeroed response large enough for header+payload
            return ValueTask.FromResult(CommandResult<byte[]>.Ok(new byte[Math.Min(64, maxBytes)]));
        }
        public ValueTask<CommandResult<int>> ControlTransferAsync(byte bmRequestType, byte bRequest, ushort wValue, ushort wIndex, Memory<byte> data, int timeoutMs, CancellationToken ct) =>
            ValueTask.FromResult(CommandResult<int>.Ok(data.Length));
    }
}
