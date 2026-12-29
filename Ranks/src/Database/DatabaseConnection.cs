using System.Data;
using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Database;

namespace Ranks.Database;

/// <summary>The connection core and every module share, resolved and proved usable at boot.</summary>
/// <remarks>
/// Core never holds credentials: <c>Database.Connection</c> names an entry in SwiftlyS2's global
/// <c>configs/database.jsonc</c>.
/// </remarks>
internal sealed class DatabaseConnection
{
    private readonly ISwiftlyCore _core;

    private DatabaseConnection(ISwiftlyCore core, string name, DatabaseConnectionInfo info)
    {
        _core = core;
        Name = name;
        Info = info;
    }

    public string Name { get; }

    /// <remarks>
    /// Resolved once and passed down — the migration runner's engine dispatch reads
    /// <see cref="DatabaseConnectionInfo.Driver"/> off this same struct rather than querying again.
    /// </remarks>
    public DatabaseConnectionInfo Info { get; }

    /// <summary>Resolves the named connection, reports it, and throws if it cannot be opened.</summary>
    /// <remarks>
    /// Core does not police <em>which</em> database the operator pointed it at. The framework
    /// substitutes the default connection for a name it cannot find, and that substitution cannot
    /// be told apart from an entry legitimately matching the default — so the resolved target is
    /// logged and the judgement left with the operator, who owns the file (FR-DB-02).
    /// </remarks>
    public static DatabaseConnection Resolve(ISwiftlyCore core, string name, ILogger logger)
    {
        var info = core.Database.GetConnectionInfo(name);

        if (IsSqlite(info))
            logger.LogInformation(
                "Ranks: database '{Name}' resolved to sqlite {File}", name, SqliteFile(info));
        else
            logger.LogInformation(
                "Ranks: database '{Name}' resolved to {Driver} {Host}:{Port}/{Database}",
                name, info.Driver, info.Host, info.Port, info.Database);

        ProveUsable(core, name, info);

        return new DatabaseConnection(core, name, info);
    }

    /// <summary>Hands out a fresh, <em>unopened</em> connection.</summary>
    /// <remarks>
    /// The framework returns it closed and the migration runner requires it that way:
    /// MySqlConnector strips the password from <c>ConnectionString</c> once opened, and
    /// FluentMigrator builds its own connection from that string.
    /// </remarks>
    public IDbConnection Create() => _core.Database.GetConnection(Name);

    private static void ProveUsable(ISwiftlyCore core, string name, DatabaseConnectionInfo info)
    {
        try
        {
            using var probe = core.Database.GetConnection(name);
            probe.Open();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(OpenFailure(name, info), ex);
        }
    }

    /// <remarks>
    /// An object entry's <c>database</c> reaches SQLite as written, so a relative path opens from the
    /// server's working directory; SwiftlyS2 resolves only a bare <c>sqlite://</c> file name under
    /// <c>swiftlys2/data</c>.
    /// </remarks>
    private static string OpenFailure(string name, DatabaseConnectionInfo info) =>
        IsSqlite(info)
            ? $"Database.Connection '{name}' could not open the SQLite file {SqliteFile(info)}. " +
              "Its folder must exist and be writable by the server. In SwiftlyS2's " +
              "configs/database.jsonc, an object entry's relative \"database\" path is opened from " +
              "the server's working directory, not swiftlys2/data: use \"sqlite://<file>\" or an " +
              "absolute path."
            : $"Database.Connection '{name}' could not be opened. Check the entry in SwiftlyS2's " +
              "configs/database.jsonc — host, port, credentials and database name.";

    /// <remarks>
    /// SwiftlyS2 opens SQLite for this exact driver name only; any other spelling is unsupported.
    /// </remarks>
    private static bool IsSqlite(DatabaseConnectionInfo info) => info.Driver == "sqlite";

    /// <summary>The file the SQLite connection opens, as a full path; a blank one as it is.</summary>
    /// <remarks>
    /// System.Data.SQLite resolves a relative <c>Data Source</c> against the working directory.
    /// </remarks>
    private static string SqliteFile(DatabaseConnectionInfo info) =>
        string.IsNullOrWhiteSpace(info.Database) ? info.Database : Path.GetFullPath(info.Database);
}
