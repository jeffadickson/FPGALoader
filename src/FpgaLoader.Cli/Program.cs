using FpgaLoader.Cli;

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
    return await ModernCli.RunAsync(args, cancellationToken: cts.Token).ConfigureAwait(false);
}
finally
{
    Console.CancelKeyPress -= handler;
}
