using Amazon;
using Amazon.Runtime;
using Amazon.Runtime.Credentials;
using Amazon.RDS.Util;
using Npgsql;

namespace LoanReview.Api;

// How to reach PostgreSQL, read from environment variables (the platform sets them; none is secret):
// DATABASE_HOST, DATABASE_PORT, DATABASE_NAME, DATABASE_USER, DATABASE_CA_FILE, AWS_REGION.
// DATABASE_PASSWORD is for local runs and tests only; the platform never sets it.
public sealed record DatabaseSettings(
    string Host, int Port, string Name, string User, string? Password, string? CaFile, string? Region)
{
    public static DatabaseSettings FromConfiguration(IConfiguration config)
    {
        string Required(string key) =>
            config[key] is { Length: > 0 } value ? value : throw new InvalidOperationException($"{key} is required when DATABASE_HOST is set");

        var port = 5432;
        if (config["DATABASE_PORT"] is { Length: > 0 } p && !int.TryParse(p, out port))
            throw new InvalidOperationException("DATABASE_PORT must be a number");

        var password = config["DATABASE_PASSWORD"] is { Length: > 0 } pw ? pw : null;
        var caFile = config["DATABASE_CA_FILE"] is { Length: > 0 } ca ? ca : null;
        var region = config["AWS_REGION"] is { Length: > 0 } r ? r : null;

        // Signing in with an IAM token only works over TLS, and we only trust the server if we can check it.
        // So without a password, the certificate file and the region are both needed. Failing here, at start-up,
        // is right: this is a wrong setting, not a database that is merely not up yet.
        if (password is null && (caFile is null || region is null))
            throw new InvalidOperationException("DATABASE_CA_FILE and AWS_REGION are required unless DATABASE_PASSWORD is set");

        return new DatabaseSettings(Required("DATABASE_HOST"), port, Required("DATABASE_NAME"), Required("DATABASE_USER"),
            password, caFile, region);
    }

    // The connection string holds no password: the password comes from the provider set in CreateDataSource.
    public NpgsqlConnectionStringBuilder ConnectionString() => new()
    {
        Host = Host,
        Port = Port,
        Database = Name,
        Username = User,
        ApplicationName = "loan-review-api",
        // With a certificate file: TLS, the certificate must chain to that file AND match the host name.
        // Without one (local runs with a plain PostgreSQL): no TLS. FromConfiguration allows this only with a password.
        SslMode = CaFile is null ? SslMode.Disable : SslMode.VerifyFull,
        RootCertificate = CaFile,
        // A small pool: the database (db.t4g.micro) has few connections, and every pod has its own pool.
        MaxPoolSize = 5,
        MinPoolSize = 0,
        Timeout = 5,        // seconds to open a connection
        CommandTimeout = 10 // seconds for one statement
    };

    public NpgsqlDataSource CreateDataSource()
    {
        var builder = new NpgsqlDataSourceBuilder(ConnectionString().ConnectionString);

        if (Password is not null)
        {
            builder.ConnectionStringBuilder.Password = Password;
        }
        else
        {
            // A new IAM token is made every 10 minutes (each is valid for 15), and every NEW connection uses the latest one.
            // A connection that is already open stays open after its token expires: the token is only checked when signing in.
            // If making a token fails, Npgsql tries again after 5 seconds.
            var tokens = new RdsTokenProvider(RegionEndpoint.GetBySystemName(Region!), Host, Port, User);
            builder.UsePeriodicPasswordProvider((_, ct) => tokens.GetTokenAsync(ct), TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(5));
        }
        return builder.Build();
    }
}

// Makes the IAM sign-in token. It is a signed URL made on this machine from the pod's own AWS credentials;
// nothing is sent to AWS to make it. The token is a password: it is never logged.
public sealed class RdsTokenProvider(RegionEndpoint region, string host, int port, string user, AWSCredentials? credentials = null)
{
    private AWSCredentials? _credentials = credentials;

    public async ValueTask<string> GetTokenAsync(CancellationToken ct)
    {
        // The standard AWS lookup chain. In the cluster it finds the EKS Pod Identity credentials
        // (AWS_CONTAINER_CREDENTIALS_FULL_URI and AWS_CONTAINER_AUTHORIZATION_TOKEN_FILE); on a laptop it finds the profile.
        // Looked up on first use, so a missing credential is an error when signing in, not when the program starts.
        _credentials ??= DefaultAWSCredentialsIdentityResolver.GetCredentials(null);
        return await RDSAuthTokenGenerator.GenerateAuthTokenAsync(_credentials, region, host, port, user);
    }
}
