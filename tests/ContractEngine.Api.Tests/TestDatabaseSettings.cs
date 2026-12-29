namespace ContractEngine.Api.Tests;

internal static class TestDatabaseSettings
{
    internal static string Port =>
        Environment.GetEnvironmentVariable("TEST_DATABASE_PORT") ?? "5445";

    internal static string TestConnectionString =>
        $"Host=localhost;Port={Port};Database=contract_engine_test;Username=contract_engine;Password=localdev";

    internal static string MaintenanceConnectionString =>
        $"Host=localhost;Port={Port};Database=postgres;Username=contract_engine;Password=localdev";
}
