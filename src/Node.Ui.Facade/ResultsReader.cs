using System.Collections.Immutable;
using System.Text;
using Microsoft.Data.Sqlite;
using Node.Contracts.Ui;

namespace Node.Ui.Facade;

/// <summary>
/// 只读查询。独立只读连接 + WAL，读不会被写入者阻塞。
/// 分页、最近记录、精确查询与导出都只读 <c>checkpointed_results</c>，即已确认的连续前缀。
/// 库内 line 是任务内序号 1..N，对外展示用 <c>FirstSourceLine + line - 1</c>。
/// </summary>
internal sealed class ResultsReader
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>固定保留的八类条目名，索引为 1..8。</summary>
    private static readonly string[] OutcomeEntries =
    [
        "", "密码正确.txt", "密码错误.txt", "未激活.txt", "锁定.txt",
        "双重验证.txt", "不存在.txt", "超时.txt", "其他.txt"
    ];

    /// <summary>仅在存在记录时出现的导入分类条目。</summary>
    private static readonly Dictionary<int, string> ImportEntries = new()
    {
        [9] = "解析成功未验证.txt",
        [10] = "空行.txt",
        [11] = "编码非法.txt",
        [12] = "超长行.txt",
        [13] = "已成功跳过.txt"
    };

    /// <summary>占位按 reason_code 分流。</summary>
    private static readonly Dictionary<int, string> PlaceholderEntries = new()
    {
        [0] = "用户停止.txt",
        [20] = "未验证.txt",
        [21] = "未回传.txt"
    };

    private readonly string connectionString;

    internal ResultsReader(string databasePath)
    {
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 1
        }.ToString();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout=250; PRAGMA query_only=ON;";
        pragma.ExecuteNonQuery();
        return connection;
    }

    private const string Columns =
        "line,account,password,result,elapsed_ms,timeout_count,entry_switch_count,attempt_count,device_used,device_limit";

    internal PagedRows Page(long through, long firstSourceLine, ResultCategory category, int page, int size)
    {
        var offset = (long)page * size;
        using var connection = Open();
        var filter = category == ResultCategory.All ? "" : " AND result = $category";
        using var total = connection.CreateCommand();
        total.CommandText = $"SELECT count(*) FROM checkpointed_results WHERE line <= $through{filter}";
        total.Parameters.AddWithValue("$through", through);
        if (category != ResultCategory.All) total.Parameters.AddWithValue("$category", (int)category);
        var count = (long)(total.ExecuteScalar() ?? 0L);

        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {Columns} FROM checkpointed_results WHERE line <= $through{filter} " +
                              "ORDER BY line LIMIT $size OFFSET $offset";
        command.Parameters.AddWithValue("$through", through);
        command.Parameters.AddWithValue("$size", size);
        command.Parameters.AddWithValue("$offset", offset);
        if (category != ResultCategory.All) command.Parameters.AddWithValue("$category", (int)category);

        var builder = ImmutableArray.CreateBuilder<RowView>(size);
        using var reader = command.ExecuteReader();
        while (reader.Read()) builder.Add(Map(reader, firstSourceLine));
        return new PagedRows(page, size, count, builder.ToImmutable());
    }

    /// <summary>桌面默认视图：当前分类最近 100 条，按物理行号倒序。</summary>
    internal ImmutableArray<RowView> Recent(long through, long firstSourceLine, ResultCategory category, int limit)
    {
        using var connection = Open();
        var filter = category == ResultCategory.All ? "" : " AND result = $category";
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {Columns} FROM checkpointed_results WHERE line <= $through{filter} " +
                              "ORDER BY line DESC LIMIT $limit";
        command.Parameters.AddWithValue("$through", through);
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 100));
        if (category != ResultCategory.All) command.Parameters.AddWithValue("$category", (int)category);
        var builder = ImmutableArray.CreateBuilder<RowView>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) builder.Add(Map(reader, firstSourceLine));
        return builder.ToImmutable();
    }

    /// <summary>
    /// 桌面精确查询：在整个已确认前缀内按账号精确匹配，按物理行号倒序最多 limit 条。
    /// 同时接受裸标识与 <c>@example.test</c> 别名，保留前导零。
    /// </summary>
    internal ImmutableArray<RowView> Search(long through, long firstSourceLine, ResultCategory category,
        string query, int limit)
    {
        var text = query.Trim();
        if (text.Length == 0) return Recent(through, firstSourceLine, category, limit);
        var bare = text.EndsWith("@example.test", StringComparison.OrdinalIgnoreCase)
            ? text[..^"@example.test".Length]
            : text;
        using var connection = Open();
        var filter = category == ResultCategory.All ? "" : " AND result = $category";
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {Columns} FROM checkpointed_results WHERE line <= $through{filter} " +
                              "AND (account = $query OR account = $bare OR account = $qualified) " +
                              "ORDER BY line DESC LIMIT $limit";
        command.Parameters.AddWithValue("$through", through);
        command.Parameters.AddWithValue("$query", text);
        command.Parameters.AddWithValue("$bare", bare);
        command.Parameters.AddWithValue("$qualified", bare + "@example.test");
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 100));
        if (category != ResultCategory.All) command.Parameters.AddWithValue("$category", (int)category);
        var builder = ImmutableArray.CreateBuilder<RowView>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) builder.Add(Map(reader, firstSourceLine));
        return builder.ToImmutable();
    }

    private static RowView Map(SqliteDataReader reader, long firstSourceLine)
    {
        var line = reader.GetInt64(0);
        var category = (ResultCategory)reader.GetInt32(3);
        var label = ResultCategories.Label(category);
        var physical = firstSourceLine + line - 1;
        return new RowView(
            (int)Math.Min(physical, int.MaxValue),
            reader.IsDBNull(1) ? "" : reader.GetString(1),
            reader.IsDBNull(2) ? "" : reader.GetString(2),
            label,
            reader.GetInt64(4),
            reader.GetInt32(5),
            reader.GetInt32(6),
            reader.GetInt32(7),
            new DeviceUsage(reader.GetInt32(8), reader.GetInt32(9)),
            label);
    }

    /// <summary>各分类计数，一次分组查询；索引为 result 码。仅用于恢复时重建。</summary>
    internal int[] Counts(long through)
    {
        var counts = new int[14];
        try
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT result,count(*) FROM checkpointed_results WHERE line <= $through GROUP BY result";
            command.Parameters.AddWithValue("$through", through);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var code = reader.GetInt32(0);
                if (code is >= 0 and < 14) counts[code] = reader.GetInt32(1);
            }
        }
        catch (SqliteException) { }
        return counts;
    }

    /// <summary>
    /// 导出。只导出已确认前缀；每条恰好一次，按物理行号升序；
    /// UTF-8 无 BOM、无表头、每条以 LF 结尾。返回实际写出的逻辑行数。
    /// </summary>
    internal async Task<long> ExportAsync(long through, long firstSourceLine, ResultCategory category,
        Stream output, CancellationToken token, IProgress<long>? progress)
    {
        if (category != ResultCategory.All)
            return await WriteTxtAsync(through, firstSourceLine, (int)category, null, output, token, progress)
                .ConfigureAwait(false);
        return await WriteZipAsync(through, firstSourceLine, output, token, progress).ConfigureAwait(false);
    }

    private async Task<long> WriteZipAsync(long through, long first, Stream output,
        CancellationToken token, IProgress<long>? progress)
    {
        using var archive = new System.IO.Compression.ZipArchive(output,
            System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true);
        var total = 0L;

        // 1..8 固定保留，空类也写零字节条目。
        for (var code = 1; code <= 8; code++)
            total += await WriteEntryAsync(archive, OutcomeEntries[code], through, first, code, null, token, total, progress)
                .ConfigureAwait(false);

        // 导入分类：有记录才加条目。
        foreach (var (code, name) in ImportEntries)
            total += await WriteEntryAsync(archive, name, through, first, code, null, token, total, progress, optional: true)
                .ConfigureAwait(false);

        // 占位：按 reason_code 分成三组，有记录才加条目。
        foreach (var (reason, name) in PlaceholderEntries)
            total += await WriteEntryAsync(archive, name, through, first, 0, reason, token, total, progress, optional: true)
                .ConfigureAwait(false);

        progress?.Report(total);
        await output.FlushAsync(token).ConfigureAwait(false);
        return total;
    }

    private async Task<long> WriteEntryAsync(System.IO.Compression.ZipArchive archive, string name,
        long through, long first, int code, int? reason, CancellationToken token, long writtenSoFar,
        IProgress<long>? progress, bool optional = false)
    {
        using var buffer = new MemoryStream();
        var count = await WriteTxtAsync(through, first, code, reason, buffer, token, null).ConfigureAwait(false);
        if (optional && count == 0) return 0;
        var entry = archive.CreateEntry(name, System.IO.Compression.CompressionLevel.Fastest);
        await using var stream = entry.Open();
        buffer.Position = 0;
        await buffer.CopyToAsync(stream, token).ConfigureAwait(false);
        progress?.Report(writtenSoFar + count);
        return count;
    }

    private async Task<long> WriteTxtAsync(long through, long first, int code, int? reason, Stream output,
        CancellationToken token, IProgress<long>? progress)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = reason is null
            ? "SELECT line,account,password,result FROM checkpointed_results " +
              "WHERE line <= $through AND result = $code ORDER BY line"
            : "SELECT line,account,password,result FROM checkpointed_results " +
              "WHERE line <= $through AND result = 0 AND reason_code = $reason ORDER BY line";
        command.Parameters.AddWithValue("$through", through);
        if (reason is null) command.Parameters.AddWithValue("$code", code);
        else command.Parameters.AddWithValue("$reason", reason);

        var written = 0L;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            var line = reader.GetInt64(0);
            var physical = first + line - 1;
            var result = reader.GetInt32(3);
            string text;
            if (result is 10 or 11 or 12)
            {
                text = physical.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            else
            {
                var account = reader.IsDBNull(1) ? "" : reader.GetString(1);
                var password = reader.IsDBNull(2) ? "" : reader.GetString(2);
                if (account.Length == 0 || password.Length == 0) continue;
                text = account + "----" + password;
            }
            var bytes = Utf8NoBom.GetBytes(text + "\n");
            await output.WriteAsync(bytes, token).ConfigureAwait(false);
            written++;
            if (written % 1000 == 0) progress?.Report(written);
        }
        if (written > 0) progress?.Report(written);
        return written;
    }

    /// <summary>恢复：已确认前缀的行号，用于重启后决定重放起点。</summary>
    internal long ReadCheckpoint()
    {
        try
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT through_line FROM checkpoint WHERE singleton=1";
            return command.ExecuteScalar() is long value ? value : 0L;
        }
        catch (SqliteException) { return 0; }
    }
}
