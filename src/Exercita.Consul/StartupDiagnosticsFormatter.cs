namespace Exercita.Consul;

public static class StartupDiagnosticsFormatter
{
    private const int MaxErrorLength = 240;

    public static string SummarizePostgreSqlPool(int maximum, int minimum, int idleSeconds, int pruningSeconds, int timeoutSeconds, bool pooling) =>
        $"MaximumPoolSize={maximum}, MinimumPoolSize={minimum}, IdleLifetimeSeconds={idleSeconds}, PruningIntervalSeconds={pruningSeconds}, ConnectionTimeoutSeconds={timeoutSeconds}, Pooling={pooling}";

    public static string SecretPresence(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "<empty>" : "<configured>";

    public static string SummarizePrefixes(IEnumerable<string>? values)
    {
        if (values == null)
        {
            return "<none>";
        }

        var items = values.Where(static item => !string.IsNullOrWhiteSpace(item)).ToArray();
        return items.Length == 0 ? "<none>" : string.Join(",", items);
    }

    public static string SummarizeValue(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? "<empty>" : value;
    }

    public static string SummarizeError(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            return "<none>";
        }

        return error.Length <= MaxErrorLength ? error : $"{error[..MaxErrorLength]}...";
    }

    public static void WriteBootstrap(string message)
    {
        Console.WriteLine($"[BOOT] {message}");
    }
}
