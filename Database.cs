using Microsoft.Data.SqlClient;

// Opens connections to Azure SQL. Used by ManualSearch and TicketTools.
class Database(IConfiguration config, ILogger<Database> logger)
{
    // The free database pauses when idle and needs some time to wake up, so try a few times.
    public async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var text = config.GetConnectionString("ManualDb")
            ?? throw new InvalidOperationException("Missing setting: ConnectionStrings:ManualDb");

        for (var attempt = 1; ; attempt++)
        {
            var connection = new SqlConnection(text);
            try
            {
                await connection.OpenAsync(ct);
                return connection;
            }
            catch (SqlException ex) when (attempt < 6 && ex.Number is (40613 or 40197 or 40501))
            {
                await connection.DisposeAsync();
                logger.LogInformation("Database is waking up, attempt {Attempt}", attempt);
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }
    }
}