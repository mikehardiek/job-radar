namespace JobRadar.Tests.Data;

public class SqlFixtureTests
{
    [Theory]
    [InlineData(null, @"(localdb)\MSSQLLocalDB")]
    [InlineData("", @"(localdb)\MSSQLLocalDB")]
    [InlineData(@"(localdb)\Other", @"(localdb)\Other")]
    [InlineData(@"(LocalDB)\Other", @"(LocalDB)\Other")]
    [InlineData("localhost", @"(localdb)\MSSQLLocalDB")]
    [InlineData(@".\SQLEXPRESS", @"(localdb)\MSSQLLocalDB")]
    [InlineData("(localdb)", @"(localdb)\MSSQLLocalDB")]
    [InlineData(@"tcp:db.example.test,1433;x=(localdb)\y", @"(localdb)\MSSQLLocalDB")]
    public void Only_a_localdb_override_is_honoured(string? overrideValue, string expected)
        => Assert.Equal(expected, SqlFixture.ResolveServer(overrideValue));
}
