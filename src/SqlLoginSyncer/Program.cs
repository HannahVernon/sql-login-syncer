using Microsoft.Data.SqlClient;

namespace SqlLoginSyncer;

internal sealed record LoginInfo(
    string Name,
    string TypeDesc,
    byte[] Sid,
    byte[]? PasswordHash,
    string DefaultDatabase,
    string DefaultLanguage,
    bool IsDisabled,
    bool IsPolicyChecked,
    bool IsExpirationChecked);

internal static class Program
{
    private const string SourceLoginQuery = """
        SELECT
              sp.[name]
            , sp.[type_desc]
            , sp.[sid]
            , [password_hash] = CONVERT(varbinary(max), LOGINPROPERTY(sp.[name], N'PasswordHash'))
            , sp.[default_database_name]
            , sp.[default_language_name]
            , [is_disabled] = CONVERT(bit, sp.[is_disabled])
            , [is_policy_checked] = CONVERT(bit, COALESCE(sl.[is_policy_checked], 0))
            , [is_expiration_checked] = CONVERT(bit, COALESCE(sl.[is_expiration_checked], 0))
        FROM sys.server_principals sp
            LEFT JOIN sys.sql_logins sl ON sp.[principal_id] = sl.[principal_id]
        WHERE sp.[type_desc] IN (N'SQL_LOGIN', N'WINDOWS_LOGIN', N'WINDOWS_GROUP')
            AND sp.[name] NOT LIKE N'NT %\%' ESCAPE N'\'
            AND sp.[name] NOT LIKE N'##%'
            AND sp.[principal_id] > 1
        ORDER BY sp.[name];
        """;

    private const string TargetLoginQuery = """
        SELECT sp.[name], sp.[sid]
        FROM sys.server_principals sp
        WHERE sp.[type_desc] IN (N'SQL_LOGIN', N'WINDOWS_LOGIN', N'WINDOWS_GROUP');
        """;

    private static int Main(string[] args)
    {
        Console.WriteLine($"sql-login-syncer v{typeof(Program).Assembly.GetName().Version?.ToString(3)}");

        string? source = null;
        var targets = new List<string>();
        var loginFilter = new List<string>();
        var scriptOnly = false;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--source" when i + 1 < args.Length:
                    source = args[++i];
                    break;
                case "--target" when i + 1 < args.Length:
                    targets.AddRange(args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                    break;
                case "--login" when i + 1 < args.Length:
                    loginFilter.AddRange(args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                    break;
                case "--script-only":
                    scriptOnly = true;
                    break;
                case "--help" or "-h" or "-?":
                    PrintUsage();
                    return 0;
                default:
                    Console.Error.WriteLine($"Unrecognized argument: {args[i]}");
                    PrintUsage();
                    return 1;
            }
        }

        if (string.IsNullOrWhiteSpace(source) || targets.Count == 0)
        {
            PrintUsage();
            return 1;
        }

        List<LoginInfo> logins;
        try
        {
            logins = GetSourceLogins(source);
        }
        catch (SqlException ex)
        {
            Console.Error.WriteLine($"ERROR: could not read logins from source {source}: {ex.Message}");
            return 2;
        }

        if (loginFilter.Count > 0)
        {
            logins = logins
                .Where(l => loginFilter.Contains(l.Name, StringComparer.OrdinalIgnoreCase))
                .ToList();
            foreach (var requested in loginFilter.Where(f => !logins.Any(l => l.Name.Equals(f, StringComparison.OrdinalIgnoreCase))))
            {
                Console.Error.WriteLine($"WARNING: login '{requested}' was not found on {source} (or is excluded from syncing).");
            }
        }

        Console.WriteLine($"{logins.Count} syncable login(s) found on {source}.");

        var failureCount = 0;
        foreach (var target in targets)
        {
            failureCount += SyncToTarget(target, logins, scriptOnly);
        }

        if (failureCount > 0)
        {
            Console.Error.WriteLine($"{failureCount} login(s) failed to sync.");
            return 3;
        }
        return 0;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            Copies logins from a source SQL Server instance to one or more targets,
            preserving passwords (as hashes) and SIDs.  Windows authentication only.

            Usage:
              sql-login-syncer --source <instance> --target <instance>[,<instance>...] [options]

            Options:
              --source <instance>    Source SQL Server instance (required)
              --target <list>        Comma-separated target instance(s) (required)
              --login <list>         Only sync these login name(s) (default: all syncable logins)
              --script-only          Print the generated DDL without executing it
              --help                 Show this help

            Excluded from syncing: sa, NT SERVICE/NT AUTHORITY accounts, ##...## logins,
            and certificate- or asymmetric-key-mapped logins.  Existing logins on the
            target are never modified; a warning is printed when a same-named SQL login
            exists on the target with a different SID.
            """);
    }

    private static SqlConnectionStringBuilder BuildConnectionString(string server) => new()
    {
        DataSource = server,
        InitialCatalog = "master",
        IntegratedSecurity = true,
        ApplicationName = "sql-login-syncer",
        ApplicationIntent = ApplicationIntent.ReadWrite,
        TrustServerCertificate = true,
        Encrypt = true,
        ConnectRetryCount = 5,
        ConnectTimeout = 15,
    };

    private static List<LoginInfo> GetSourceLogins(string source)
    {
        var logins = new List<LoginInfo>();
        using var connection = new SqlConnection(BuildConnectionString(source).ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = SourceLoginQuery;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            logins.Add(new LoginInfo(
                Name: reader.GetString(0),
                TypeDesc: reader.GetString(1),
                Sid: (byte[])reader[2],
                PasswordHash: reader.IsDBNull(3) ? null : (byte[])reader[3],
                DefaultDatabase: reader.GetString(4),
                DefaultLanguage: reader.GetString(5),
                IsDisabled: reader.GetBoolean(6),
                IsPolicyChecked: reader.GetBoolean(7),
                IsExpirationChecked: reader.GetBoolean(8)));
        }
        return logins;
    }

    private static int SyncToTarget(string target, List<LoginInfo> logins, bool scriptOnly)
    {
        Console.WriteLine($"--- Target: {target} ---");

        Dictionary<string, byte[]> existing;
        SqlConnection connection;
        try
        {
            connection = new SqlConnection(BuildConnectionString(target).ConnectionString);
            connection.Open();
            existing = GetTargetLogins(connection);
        }
        catch (SqlException ex)
        {
            Console.Error.WriteLine($"ERROR: could not connect to target {target}: {ex.Message}");
            return logins.Count;
        }

        var failureCount = 0;
        using (connection)
        {
            foreach (var login in logins)
            {
                if (existing.TryGetValue(login.Name, out var targetSid))
                {
                    if (login.TypeDesc == "SQL_LOGIN" && !login.Sid.AsSpan().SequenceEqual(targetSid))
                    {
                        Console.Error.WriteLine(
                            $"WARNING: [{login.Name}] already exists on {target} with a DIFFERENT SID " +
                            $"(source {ToHex(login.Sid)}, target {ToHex(targetSid)}). " +
                            "Database users mapped to this login will orphan on restore/failover. Skipping.");
                    }
                    else
                    {
                        Console.WriteLine($"[{login.Name}] already exists on {target}; skipping.");
                    }
                    continue;
                }

                string ddl;
                try
                {
                    ddl = BuildCreateLoginDdl(login);
                }
                catch (InvalidOperationException ex)
                {
                    Console.Error.WriteLine($"ERROR: {ex.Message}");
                    failureCount++;
                    continue;
                }

                if (scriptOnly)
                {
                    Console.WriteLine(ddl);
                    continue;
                }

                try
                {
                    using var command = connection.CreateCommand();
                    command.CommandText = ddl;
                    command.ExecuteNonQuery();
                    Console.WriteLine($"Created [{login.Name}] on {target}.");
                }
                catch (SqlException ex)
                {
                    Console.Error.WriteLine($"ERROR: failed to create [{login.Name}] on {target}: {ex.Message}");
                    failureCount++;
                }
            }
        }
        return failureCount;
    }

    private static Dictionary<string, byte[]> GetTargetLogins(SqlConnection connection)
    {
        var existing = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        using var command = connection.CreateCommand();
        command.CommandText = TargetLoginQuery;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            existing[reader.GetString(0)] = (byte[])reader[1];
        }
        return existing;
    }

    internal static string BuildCreateLoginDdl(LoginInfo login)
    {
        var name = QuoteName(login.Name);
        string ddl;
        if (login.TypeDesc is "WINDOWS_LOGIN" or "WINDOWS_GROUP")
        {
            ddl = $"""
                CREATE LOGIN {name}
                FROM WINDOWS
                WITH DEFAULT_DATABASE = {QuoteName(login.DefaultDatabase)};
                """;
        }
        else if (login.PasswordHash is null)
        {
            // A NULL hash for a SQL login means the caller lacks the permission
            // to read it (LOGINPROPERTY returns NULL without CONTROL SERVER or
            // membership in securityadmin).
            throw new InvalidOperationException(
                $"No password hash available for [{login.Name}]. " +
                "Ensure the account running this tool has securityadmin or CONTROL SERVER on the source.");
        }
        else
        {
            ddl = $"""
                CREATE LOGIN {name}
                WITH PASSWORD = {ToHex(login.PasswordHash)} HASHED
                    , SID = {ToHex(login.Sid)}
                    , DEFAULT_DATABASE = {QuoteName(login.DefaultDatabase)}
                    , DEFAULT_LANGUAGE = {QuoteName(login.DefaultLanguage)}
                    , CHECK_POLICY = {OnOff(login.IsPolicyChecked)}
                    , CHECK_EXPIRATION = {OnOff(login.IsExpirationChecked)};
                """;
        }

        if (login.IsDisabled)
        {
            ddl += $"{Environment.NewLine}ALTER LOGIN {name} DISABLE;";
        }
        return ddl;
    }

    private static string QuoteName(string name) => $"[{name.Replace("]", "]]")}]";

    private static string OnOff(bool value) => value ? "ON" : "OFF";

    private static string ToHex(byte[] bytes) => $"0x{Convert.ToHexString(bytes)}";
}
