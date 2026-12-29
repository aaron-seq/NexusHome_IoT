using System.Reflection;
using Xunit.Sdk;

namespace NexusHome.IoT.Tests.Integration;

/// <summary>
/// Repeats a theory on SQL Server. Skipped unless
/// <c>TEST_SQLSERVER_CONNECTION</c> is set, as it is in CI.
/// </summary>
public sealed class SqlServerDataAttribute : DataAttribute
{
    public static readonly string? Connection = Environment.GetEnvironmentVariable("TEST_SQLSERVER_CONNECTION");

    public SqlServerDataAttribute()
    {
        if (string.IsNullOrEmpty(Connection))
        {
            Skip = "TEST_SQLSERVER_CONNECTION is not set.";
        }
    }

    public override IEnumerable<object[]> GetData(MethodInfo testMethod) => [["SqlServer"]];
}
