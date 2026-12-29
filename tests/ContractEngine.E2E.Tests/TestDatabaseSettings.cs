using Xunit;

// Each E2E test class spawns its own Kestrel subprocess against the shared test DB;
// serialize test collections so concurrent subprocess startups never contend on migrations/CPU.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace ContractEngine.E2E.Tests;

internal static class TestDatabaseSettings
{
    internal static string Port =>
        Environment.GetEnvironmentVariable("TEST_DATABASE_PORT") ?? "5445";

    internal static string TestConnectionString =>
        $"Host=localhost;Port={Port};Database=contract_engine_test;Username=contract_engine;Password=localdev";
}
