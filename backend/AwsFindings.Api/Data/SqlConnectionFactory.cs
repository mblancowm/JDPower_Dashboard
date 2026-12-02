using Microsoft.Data.SqlClient;

namespace AwsFindings.Api.Data;

public sealed class SqlConnectionFactory(IConfiguration configuration)
{
    public SqlConnection Create()
    {
        var connectionString = configuration.GetConnectionString("AwsDashboardDb");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException("The AwsDashboardDb connection string is missing.");
        }

        return new SqlConnection(connectionString);
    }
}
