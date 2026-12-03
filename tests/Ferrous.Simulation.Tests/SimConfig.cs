using System.Globalization;

namespace Ferrous.Simulation.Tests;

internal static class SimConfig
{
    private static readonly int SeedMultiplier = ParseMultiplier();

    /// <summary>
    /// Scales a test's default CI seed budget by <c>FAULTLINE_SEED_MULTIPLIER</c> (default 1)
    /// so default CI stays fast (~80 ms) while on-demand fuzz runs can explore 10×–50× more seeds.
    /// </summary>
    public static int Seeds(int defaultCount) => checked(defaultCount * SeedMultiplier);

    private static int ParseMultiplier()
    {
        string? raw = Environment.GetEnvironmentVariable("FAULTLINE_SEED_MULTIPLIER");
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int mult) && mult > 0
            ? mult
            : 1;
    }
}
