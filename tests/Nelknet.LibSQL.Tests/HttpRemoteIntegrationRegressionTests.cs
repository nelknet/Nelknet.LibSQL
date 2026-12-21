using System.Text.Json;
using Nelknet.LibSQL.Data.Http;
using Nelknet.LibSQL.Data;

namespace Nelknet.LibSQL.Tests;

public sealed class HttpRemoteIntegrationRegressionTests
{
    [Fact]
    public async Task Dispose_OpenStream_ServerAcknowledgesClose()
    {
        var url = Environment.GetEnvironmentVariable("LIBSQL_TEST_URL");
        if (string.IsNullOrWhiteSpace(url))
            return;

        using var handler = new CloseObserver();
        using var http = new HttpClient(handler);
        var token = Environment.GetEnvironmentVariable("LIBSQL_TEST_TOKEN") ?? string.Empty;
        using (var client = new LibSQLHttpClient(url, token, http))
        {
            Assert.True(await client.TestConnectionAsync());
        }

        var body = await handler.Response.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var json = JsonDocument.Parse(body);
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("baton").ValueKind);
        var result = Assert.Single(json.RootElement.GetProperty("results").EnumerateArray());
        Assert.Equal("close", result.GetProperty("response").GetProperty("type").GetString());
    }

    private sealed class CloseObserver() : DelegatingHandler(new HttpClientHandler())
    {
        internal TaskCompletionSource<string> Response { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            if (json.RootElement.GetProperty("requests")[0].GetProperty("type").GetString() == "close")
                Response.TrySetResult(await response.Content.ReadAsStringAsync(cancellationToken));
            return response;
        }
    }

    [Fact]
    public async Task BeginInsertRollback_DoesNotPersistRow()
    {
        var testUrl = Environment.GetEnvironmentVariable("LIBSQL_TEST_URL");
        if (string.IsNullOrWhiteSpace(testUrl))
        {
            return;
        }

        var testToken = Environment.GetEnvironmentVariable("LIBSQL_TEST_TOKEN");
        var connectionString = string.IsNullOrEmpty(testToken)
            ? $"Data Source={testUrl}"
            : $"Data Source={testUrl};Auth Token={testToken}";

        var tableName = "http_rollback_" + Guid.NewGuid().ToString("N");
        var marker = Guid.NewGuid().ToString("N");

        await using (var connection = new LibSQLConnection(connectionString))
        {
            await connection.OpenAsync();

            await using (var setup = connection.CreateCommand())
            {
                setup.CommandText = $"CREATE TABLE {tableName} (id INTEGER PRIMARY KEY, name TEXT NOT NULL)";
                await setup.ExecuteNonQueryAsync();
            }

            await using var transaction = await connection.BeginTransactionAsync();
            await using (var insert = connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = $"INSERT INTO {tableName} (name) VALUES (@name)";
                insert.Parameters.AddWithValue("@name", marker);
                await insert.ExecuteNonQueryAsync();
            }

            await transaction.RollbackAsync();
        }

        long persistedRows;
        await using (var connection = new LibSQLConnection(connectionString))
        {
            await connection.OpenAsync();

            await using (var select = connection.CreateCommand())
            {
                select.CommandText = $"SELECT COUNT(*) FROM {tableName} WHERE name = @name";
                select.Parameters.AddWithValue("@name", marker);
                persistedRows = Assert.IsType<long>(await select.ExecuteScalarAsync());
            }

            await using var drop = connection.CreateCommand();
            drop.CommandText = $"DROP TABLE {tableName}";
            await drop.ExecuteNonQueryAsync();
        }

        Assert.Equal(0, persistedRows);
    }
}
