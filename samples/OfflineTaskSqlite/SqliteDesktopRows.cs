using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using Node.Contracts.Ui;
using OfflineDesktop;

namespace OfflineTaskSqlite;

/// <summary>Reads bounded desktop views of an offline task from its confirmed SQLite prefix.</summary>
/// <param name="createReadConnection">The host must check owner and task and return a new,
/// unopened, read-only connection to that task's existing results.sqlite. Ownership of the
/// connection passes to the reader. The factory is called on a background thread.</param>
public sealed class SqliteDesktopRows(Func<Guid, Guid, DbConnection> createReadConnection)
{
    private readonly Func<Guid, Guid, DbConnection> connect =
        createReadConnection ?? throw new ArgumentNullException(nameof(createReadConnection));

    private static readonly string[] Queries = BuildQueries();

    public Task<ImmutableArray<RowView>> ReadAsync(Guid owner, Guid taskId, ResultCategory category,
        string? exactAccount, CancellationToken ct = default)
    {
        if (owner == Guid.Empty || taskId == Guid.Empty) throw new ArgumentException("缺少所有者或任务标识。");
        if (!ResultCategories.IsValid(category)) throw new ArgumentOutOfRangeException(nameof(category));
        string? account = null;
        if (exactAccount is not null)
        {
            if (!OfflineFixtureInput.TryAccount(exactAccount, out var key))
                throw new ArgumentException("请输入完整的合成标识。", nameof(exactAccount));
            account = key;
        }

        // Some SQLite providers perform synchronous I/O in their asynchronous methods.
        // Offload once per explicit query or refresh, never once per row.
        return Task.Run(() => ReadCoreAsync(owner, taskId, category, account, ct), ct);
    }

    private async Task<ImmutableArray<RowView>> ReadCoreAsync(Guid owner, Guid task, ResultCategory category,
        string? account, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var connection = connect(owner, task);
        if (connection.State != ConnectionState.Closed) throw new InvalidOperationException("需要独立的未打开只读连接。");
        await connection.OpenAsync(ct).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = Queries[(account is null ? 0 : 1) | (category == ResultCategory.All ? 0 : 2)];
        if (account is not null) Add(command, "$account", DbType.String, account);
        if (category != ResultCategory.All) Add(command, "$category", DbType.Int32, (int)category);

        // The checkpoint predicate and the rows are read together in one SELECT and one SQLite snapshot.
        // Providers that implement DbCommand.Cancel may also interrupt an executing sqlite3_step.
        using var cancel = ct.Register(static state =>
        {
            try { ((DbCommand)state!).Cancel(); }
            catch (Exception e) when (e is DbException or InvalidOperationException or NotSupportedException) { }
        }, command);
        try
        {
            ct.ThrowIfCancellationRequested();
            using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, ct).ConfigureAwait(false);
            var rows = ImmutableArray.CreateBuilder<RowView>();
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                int code = checked((int)reader.GetInt64(3));
                int? reasonCode = reader.IsDBNull(10) ? null : checked((int)reader.GetInt64(10));
                string login = Text(reader, 1), password = Text(reader, 2);
                // Accept only the 0.9.1 offline value shapes, even if a host supplies the wrong database.
                if (!ValidLabels(code, login, password)) throw new InvalidDataException("任务库含非离线展示字段。");
                string outcome = code == 0 ? reasonCode switch
                {
                    0 => "用户停止", 20 => "未验证", 21 => "未回传", _ => "其他"
                } : ResultCategories.Label((ResultCategory)code);
                string reason = (code, reasonCode) switch
                {
                    (0, 0) => "用户停止（未回传）", (8, 9) => "模拟 503 服务不可用",
                    (8, 10) => "模拟入口故障（无响应）", _ => outcome
                };
                rows.Add(new RowView(checked((int)reader.GetInt64(0)), login, password, outcome,
                    reader.GetInt64(4), checked((int)reader.GetInt64(5)), checked((int)reader.GetInt64(6)),
                    checked((int)reader.GetInt64(7)), new DeviceUsage(checked((int)reader.GetInt64(8)),
                        checked((int)reader.GetInt64(9))), reason));
            }
            ct.ThrowIfCancellationRequested();
            return rows.ToImmutable();
        }
        catch (DbException) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
    }

    private static string Text(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? string.Empty : reader.GetString(ordinal);

    private static bool ValidLabels(int code, string account, string password)
    {
        if (code is 10 or 11 or 12) return account.Length == 0 && password.Length == 0;
        if (password.Length is < 5 or > 12 || !password.StartsWith("mock", StringComparison.Ordinal)) return false;
        foreach (char c in password.AsSpan(4)) if (!char.IsAsciiDigit(c)) return false;
        return OfflineFixtureInput.TryAccount(account, out var key) && key == account;
    }

    private static void Add(DbCommand c, string name, DbType type, object value)
    {
        var parameter = c.CreateParameter();
        parameter.ParameterName = name; parameter.DbType = type; parameter.Value = value;
        c.Parameters.Add(parameter);
    }

    private static string[] BuildQueries()
    {
        using var resource = typeof(SqliteDesktopRows).Assembly.GetManifestResourceStream("OfflineTaskSqlite.DesktopRows.sql")
            ?? throw new InvalidOperationException("缺少桌面查询资源。");
        using var reader = new StreamReader(resource);
        var lines = reader.ReadToEnd().Split('\n');
        // With both filters, the typed integer comparison on +result is deliberately a residual
        // predicate. Exact-account lookup starts at results_by_account even when a category
        // has millions of rows. Category-only lookups use results_by_status.
        return Enumerable.Range(0, 4).Select(mask => string.Join("\n", lines.Where(line =>
            ((mask & 1) != 0 || !line.StartsWith("/*account*/", StringComparison.Ordinal)) &&
            (mask == 2 || !line.StartsWith("/*category*/", StringComparison.Ordinal)) &&
            (mask == 3 || !line.StartsWith("/*both*/", StringComparison.Ordinal))))).ToArray();
    }
}
