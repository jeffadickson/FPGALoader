using FpgaLoader.Cli.Compat;

using var cts = new CancellationTokenSource();
ConsoleCancelEventHandler handler = (_, e) =>
{
    e.Cancel = true;
    try
    {
        cts.Cancel();
    }
    catch (ObjectDisposedException)
    {
    }
};
Console.CancelKeyPress += handler;
try
{
    return await CompatArgTranslator.RunAsync(args, cancellationToken: cts.Token).ConfigureAwait(false);
}
finally
{
    Console.CancelKeyPress -= handler;
}
