namespace Dav.AspNetCore.Server.Extensions;

public class SqlLockOptions
{
    /// <summary>
    /// Gets the default resource lock table.
    /// </summary>
    public const string DefaultResourceLockTable = "dav_aspnetcore_server_resource_lock";

    /// <summary>
    /// Gets or sets the connection string.
    /// </summary>
    public string ConnectionString { get; set; } = string.Empty;
    
    /// <summary>
    /// Gets or sets the database schema.
    /// </summary>
    public string? Schema { get; set; }

    /// <summary>
    /// Gets the database table name.
    /// </summary>
    public string Table { get; set; } = DefaultResourceLockTable;

    /// <summary>
    /// Gets or sets the maximum number of active locks. Lock requests beyond this limit are
    /// rejected with <c>507 Insufficient Storage</c>, mirroring the in-memory lock manager, so a
    /// client cannot exhaust the table (or memory) by creating locks forever.
    /// </summary>
    public int MaxLocks { get; set; } = 10_000;
}