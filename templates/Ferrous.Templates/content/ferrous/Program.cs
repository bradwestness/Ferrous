using Ferrous;
using Ferrous.Results;

namespace FerrousApp;

[Newtype(typeof(string))]
public readonly partial struct GreetingName
{
    private static bool TryValidate(string value, out string error)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            error = "Name must not be empty.";
            return false;
        }

        error = string.Empty;
        return true;
    }
}

internal static class Program
{
    private static int Main(string[] args)
    {
        string raw = args.Length > 0 ? args[0] : "Ferrous";
        Result<GreetingName, string> parsed = GreetingName.TryCreate(raw);

        return parsed.Match(
            onOk: static name =>
            {
                Console.WriteLine($"Hello, {name.Value}!");
                return 0;
            },
            onErr: static err =>
            {
                Console.Error.WriteLine($"error: {err}");
                return 1;
            });
    }
}
