#:project ../src/FpgaLoader.Transports.Usb/FpgaLoader.Transports.Usb.csproj
#:property PublishAot=false

using System.Buffers.Binary;
using FpgaLoader.Abstractions.Transports;
using FpgaLoader.Jtag;
using FpgaLoader.Transports.Usb;

// FPL-024 bench regression. Exclusive access to a previously identified single
// GW2A TAP only. Never send a configuration, reset-design or memory instruction.
if (args is not ["--bypass", "FactoryAIOT Pro"])
    throw new ArgumentException("Explicit --bypass and the bench probe serial are required.");

var opened = UsbDeviceEnumerator.OpenUsbDevice(0x0403, 0x6010, 0, args[1]);
if (opened.IsFailure) throw new IOException(opened.Error!.Message);
await using var adapter = new FtdiMpsseUsbTransport(opened.Value!);
if (!adapter.AdapterManagedClock) throw new InvalidOperationException("Expected a clock-uncontrolled Sipeed debugger.");
var init = await adapter.InitializeAsync(null, default);
if (init.IsFailure) throw new IOException(init.Error!.Message);

async Task<byte[]> Run(JtagBatch batch)
{
    var result = await adapter.ExecuteBatchAsync(batch, default);
    if (result.IsFailure) throw new IOException(result.Error!.Message);
    return result.Value!.TdoBuffer;
}

var id = new JtagBatchBuilder(adapter.CurrentState).ResetToIdle();
id.ShiftDr(32, [], true);
if (BinaryPrimitives.ReadUInt32LittleEndian(await Run(id.Build())) != 0x81B)
    throw new InvalidOperationException("Unexpected IDCODE.");

var start = new JtagBatchBuilder(adapter.CurrentState);
start.ShiftIr(8, [0xff]);
start.MoveTo(TapState.ShiftDr);
await Run(start.Build());
int failures = 0;
try
{
    foreach (uint requested in new uint[] { 1_000_000, 6_000_000 })
    {
        var clock = await adapter.SetClockHzAsync(requested, default);
        if (clock.Error?.Code != "jtag_clock_uncontrolled")
            throw new InvalidOperationException("The debugger must not claim a programmed rate.");
        Console.WriteLine($"Rejected {requested} Hz. Running BYPASS with adapter timing.");
        foreach (int n in new[] { 64, 512, 1024, 4096, 16384, 65535, 65536, 65537 })
        {
            // A one-bit BYPASS delays TDI by one TCK. The high bit of 0x80
            // followed by seven LSB-first bits from 0x55 must yield 0xAB.
            var data = new byte[n + 1];
            Array.Fill(data, (byte)0x55);
            data[n - 1] = 0x80;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var actual = await Run(new JtagBatch([
                new(JtagOpKind.ShiftBits, TapState.ShiftDr, n * 8, 0, 0, false, false),
                new(JtagOpKind.ShiftBits, TapState.ShiftDr, 8, n, 0, true, false)
            ], data, 1));
            Console.WriteLine($"{n} bytes, round trip {watch.Elapsed.TotalMilliseconds:F2} ms, expected AB got {actual[0]:X2}");
            if (actual[0] != 0xAB) failures++;
        }
    }
}
finally
{
    var reset = await adapter.ResetToIdleAsync(default);
    if (reset.IsFailure) throw new IOException(reset.Error!.Message);
}
return failures == 0 ? 0 : 1;
