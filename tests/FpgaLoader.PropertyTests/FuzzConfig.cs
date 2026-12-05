namespace FpgaLoader.PropertyTests;

internal static class FuzzConfig
{
    public static int TotalBudgetSeconds
    {
        get
        {
            string? raw = Environment.GetEnvironmentVariable("FPGALOADER_FUZZ_SECONDS");
            return int.TryParse(raw, out int seconds) && seconds > 0 ? seconds : 0;
        }
    }

    public static int CsCheckTimeForSlice(int totalProperties)
    {
        int budget = TotalBudgetSeconds;
        if (budget <= 0)
            return -1;
        return Math.Max(1, budget / Math.Max(1, totalProperties));
    }

    public static int CsCheckIter => TotalBudgetSeconds > 0 ? int.MaxValue : 250;

    public static int HedgehogTests => TotalBudgetSeconds > 0
        ? Math.Clamp(TotalBudgetSeconds * 40, 250, 250_000)
        : 100;
}
