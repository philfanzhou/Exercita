namespace Exercita.Service.Tests;

/// <summary>Runs only when <see cref="Variable"/> points at an owned PostgreSQL admin connection.</summary>
public sealed class PostgresFactAttribute : FactAttribute
{
    // Historical name from the retired StorageReferences suite, kept so existing setups still work.
    public const string Variable = "HOMEWORK_REFERENCE_TEST_CONNECTION";

    public PostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
            Skip = $"Set {Variable} to an owned PostgreSQL 15 instance.";
    }
}
