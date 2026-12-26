using System.Text;
using Npgsql;
using NpgsqlTypes;

record TableRef(string? Schema, string? Table);
record RowsRequest(string? Schema, string? Table, int Page, int Size, string? Sort, bool Descending, string? FilterColumn, string? FilterHow, string? FilterValue);
record CellRequest(string? Schema, string? Table, Dictionary<string, string?>? Key, string? Column, string? Value, string? Old);
record InsertRequest(string? Schema, string? Table, Dictionary<string, string?>? Values);
record DeleteRowsRequest(string? Schema, string? Table, Dictionary<string, string?>[]? Keys);

/// <summary>
/// Shows and changes the contents of a database for the panel. It logs in as the database's own role
/// and never as administrator: views, triggers and functions in there were made by the site, and run
/// with the rights of whoever is looking. Names come from the catalogue and are quoted, values are parameters.
/// </summary>
class DataBrowser(Postgres postgres)
{
    const int Shown = 300; // characters of a value in the list

    record Column(string Name, string Type, bool NotNull, bool Generated, bool AlwaysIdentity, string? Default, string[]? Choices)
    {
        public bool Binary => Type == "bytea";
        public string Q => Postgres.Quote(Name);
        public string AsText => Binary ? $"octet_length({Q})::text || ' bytes'" : $"{Q}::text";
    }
    record Table(string From, string Kind, Column[] Columns, Column[] Key, long Estimate);

    // ---- looking ----

    public Task<object> TablesAsync(Database db) => ReadAsync<object>(db, async c =>
    {
        List<object> tables = [];
        await using var command = new NpgsqlCommand(
            """
            SELECT n.nspname, c.relname, c.relkind IN ('v', 'm'), greatest(c.reltuples, 0)::bigint, pg_total_relation_size(c.oid), c.reltuples < 0
            FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE c.relkind IN ('r', 'p', 'v', 'm', 'f') AND NOT c.relispartition
              AND n.nspname <> 'information_schema' AND n.nspname !~ '^pg_'
            ORDER BY n.nspname <> 'public', n.nspname, c.relname
            """, c);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            tables.Add(new
            {
                schema = reader.GetString(0), name = reader.GetString(1), view = reader.GetBoolean(2),
                rows = reader.GetInt64(3), size = reader.GetInt64(4), counted = !reader.GetBoolean(5),
            });
        return tables;
    });

    public Task<object> RowsAsync(Database db, RowsRequest q) => ReadAsync<object>(db, async c =>
    {
        var table = await DescribeAsync(c, q.Schema, q.Table);
        var size = Math.Clamp(q.Size, 10, 200);
        var page = Math.Clamp(q.Page, 0, 10_000_000);
        List<NpgsqlParameter> values = [];
        var where = Filter(table, q, values);

        // Named through the table: on its own, "id" would mean the text made of it for the list, and 10 would come before 2.
        List<string> order = [];
        if (q.Sort is not null) order.Add($"sh.{Find(table, q.Sort).Q} {(q.Descending ? "DESC NULLS LAST" : "ASC NULLS FIRST")}");
        order.AddRange(table.Key.Where(k => k.Name != q.Sort).Select(k => "sh." + k.Q));

        long? total = null;
        try
        {
            await using var inner = await c.BeginTransactionAsync();
            await ExecuteAsync(c, "SET LOCAL statement_timeout = '3s'");
            await using var count = new NpgsqlCommand($"SELECT count(*) FROM {table.From}{where}", c);
            foreach (var v in values) count.Parameters.Add(v.Clone());
            total = (long)(await count.ExecuteScalarAsync())!;
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.QueryCanceled) { } // too many to count while waiting

        await using var transaction = await c.BeginTransactionAsync();
        await ExecuteAsync(c, "SET LOCAL statement_timeout = '10s'");
        await using var command = new NpgsqlCommand(
            $"SELECT {Projection(table)} FROM {table.From} AS sh{where}" +
            (order.Count > 0 ? " ORDER BY " + string.Join(", ", order) : "") + $" LIMIT {size} OFFSET {(long)page * size}", c);
        foreach (var v in values) command.Parameters.Add(v.Clone());
        await using var reader = await command.ExecuteReaderAsync();
        List<object> rows = [];
        while (await reader.ReadAsync()) rows.Add(Row(table, reader));
        return new
        {
            page, size, total, estimate = table.Estimate, rows,
            editable = table.Key.Length > 0,
            view = table.Kind is "v" or "m",
            columns = table.Columns.Select(x => new
            {
                name = x.Name, type = x.Type, key = table.Key.Contains(x), required = x is { NotNull: true, Default: null, Generated: false, AlwaysIdentity: false },
                nullable = !x.NotNull, locked = x.Generated || x.Binary, identity = x.AlwaysIdentity, @default = x.Default, choices = x.Choices,
            }),
        };
    });

    /// <summary>A value in full, for editing one that was cut off in the list.</summary>
    public Task<object> CellAsync(Database db, CellRequest q) => ReadAsync<object>(db, async c =>
    {
        var table = await DescribeAsync(c, q.Schema, q.Table);
        List<NpgsqlParameter> values = [];
        await using var command = new NpgsqlCommand($"SELECT {Find(table, q.Column).AsText} FROM {table.From} WHERE {ByKey(table, q.Key, values)}", c);
        command.Parameters.AddRange(values.ToArray());
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) throw new SiteException("That row no longer exists.");
        return new { value = reader.IsDBNull(0) ? null : reader.GetString(0) };
    });

    // ---- changing ----

    /// <summary>Changes one value, and only if it still is what the user was looking at.</summary>
    public Task<object> UpdateAsync(Database db, CellRequest q) => WriteAsync<object>(db, async c =>
    {
        var table = await DescribeAsync(c, q.Schema, q.Table);
        var column = Find(table, q.Column);
        if (column.Generated || column.Binary || column.AlwaysIdentity) throw new SiteException($"{column.Name} cannot be changed here.");
        List<NpgsqlParameter> values = [Untyped(q.Value)];
        var key = ByKey(table, q.Key, values);
        values.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)q.Old ?? DBNull.Value });
        await using var command = new NpgsqlCommand(
            $"UPDATE {table.From} SET {column.Q} = $1 WHERE {key} AND {column.Q}::text IS NOT DISTINCT FROM ${values.Count} RETURNING {Projection(table)}", c);
        command.Parameters.AddRange(values.ToArray());
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
            throw new SiteException("Nothing was changed: this value was changed or removed by someone else in the meantime. Reload to see it.");
        var row = Row(table, reader);
        if (await reader.ReadAsync()) throw new SiteException("Nothing was changed: more than one row matches.");
        return new { row };
    });

    public Task<object> InsertAsync(Database db, InsertRequest q) => WriteAsync<object>(db, async c =>
    {
        var table = await DescribeAsync(c, q.Schema, q.Table);
        if (table.Kind is not ("r" or "p")) throw new SiteException("Rows can only be added to a table.");
        List<NpgsqlParameter> values = [];
        List<string> names = [];
        foreach (var (name, value) in q.Values ?? [])
        {
            var column = Find(table, name);
            if (column.Generated || column.Binary || column.AlwaysIdentity) throw new SiteException($"{column.Name} is filled in by the database.");
            names.Add(column.Q);
            values.Add(Untyped(value));
        }
        await using var command = new NpgsqlCommand(
            $"INSERT INTO {table.From} " + (names.Count == 0 ? "DEFAULT VALUES"
                : $"({string.Join(", ", names)}) VALUES ({string.Join(", ", names.Select((_, i) => $"${i + 1}"))})") +
            $" RETURNING {Projection(table)}", c);
        command.Parameters.AddRange(values.ToArray());
        await using var reader = await command.ExecuteReaderAsync();
        return new { row = await reader.ReadAsync() ? Row(table, reader) : null };
    });

    /// <summary>All of the chosen rows or none of them.</summary>
    public Task<object> DeleteAsync(Database db, DeleteRowsRequest q) => WriteAsync<object>(db, async c =>
    {
        var table = await DescribeAsync(c, q.Schema, q.Table);
        if (q.Keys is not { Length: > 0 and <= 200 }) throw new SiteException("Choose between 1 and 200 rows.");
        foreach (var key in q.Keys)
        {
            List<NpgsqlParameter> values = [];
            await using var command = new NpgsqlCommand($"DELETE FROM {table.From} WHERE {ByKey(table, key, values)}", c);
            command.Parameters.AddRange(values.ToArray());
            if (await command.ExecuteNonQueryAsync() != 1)
                throw new SiteException("Nothing was deleted: one of the rows was already gone. Reload and try again.");
        }
        return new { deleted = q.Keys.Length };
    });

    // ---- building blocks ----

    static async Task<Table> DescribeAsync(NpgsqlConnection c, string? schema, string? name)
    {
        await using var find = new NpgsqlCommand(
            """
            SELECT c.oid, n.nspname, c.relname, c.relkind::text, greatest(c.reltuples, 0)::bigint
            FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = $1 AND c.relname = $2 AND c.relkind IN ('r', 'p', 'v', 'm', 'f')
              AND n.nspname <> 'information_schema' AND n.nspname !~ '^pg_'
            """, c);
        find.Parameters.Add(new NpgsqlParameter { Value = schema ?? "" });
        find.Parameters.Add(new NpgsqlParameter { Value = name ?? "" });
        uint oid; string from, kind; long estimate;
        await using (var reader = await find.ExecuteReaderAsync())
        {
            if (!await reader.ReadAsync()) throw new SiteException("That table no longer exists.");
            oid = reader.GetFieldValue<uint>(0);
            from = Postgres.Quote(reader.GetString(1)) + "." + Postgres.Quote(reader.GetString(2));
            kind = reader.GetString(3);
            estimate = reader.GetInt64(4);
        }

        List<Column> columns = [];
        await using (var command = new NpgsqlCommand(
            """
            SELECT a.attname, format_type(a.atttypid, a.atttypmod), a.attnotnull, a.attgenerated <> '', a.attidentity = 'a',
                   CASE WHEN a.attidentity <> '' THEN 'next number' WHEN a.attgenerated = '' THEN pg_get_expr(d.adbin, d.adrelid) END,
                   (SELECT array_agg(e.enumlabel::text ORDER BY e.enumsortorder) FROM pg_catalog.pg_enum e WHERE e.enumtypid = a.atttypid)
            FROM pg_catalog.pg_attribute a LEFT JOIN pg_catalog.pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
            WHERE a.attrelid = $1 AND a.attnum > 0 AND NOT a.attisdropped ORDER BY a.attnum
            """, c))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = oid, NpgsqlDbType = NpgsqlDbType.Oid });
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                columns.Add(new Column(reader.GetString(0), reader.GetString(1), reader.GetBoolean(2), reader.GetBoolean(3), reader.GetBoolean(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetFieldValue<string[]>(6)));
        }

        // What tells rows apart: the primary key, or else a unique index that covers every row.
        HashSet<string> key = [];
        await using (var command = new NpgsqlCommand(
            """
            SELECT ARRAY(SELECT a.attname::text FROM pg_catalog.pg_attribute a WHERE a.attrelid = i.indrelid AND a.attnum = ANY(i.indkey))
            FROM pg_catalog.pg_index i
            WHERE i.indrelid = $1 AND i.indisvalid AND i.indisunique AND i.indpred IS NULL AND i.indexprs IS NULL
              AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_attribute a WHERE a.attrelid = i.indrelid AND a.attnum = ANY(i.indkey) AND NOT a.attnotnull)
            ORDER BY i.indisprimary DESC, i.indnatts LIMIT 1
            """, c))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = oid, NpgsqlDbType = NpgsqlDbType.Oid });
            if (kind is "r" or "p" && await command.ExecuteScalarAsync() is string[] names) key = [.. names];
        }
        return new Table(from, kind, [.. columns], [.. columns.Where(x => key.Contains(x.Name))], estimate);
    }

    static Column Find(Table table, string? name) =>
        table.Columns.FirstOrDefault(c => c.Name == name) ?? throw new SiteException("That column no longer exists.");

    /// <summary>Every column shortened for the list, then the key columns in full.</summary>
    static string Projection(Table table) => string.Join(", ",
        [.. table.Columns.Select(c => $"left({c.AsText}, {Shown + 1})"), .. table.Key.Select(k => k.Q + "::text")]);

    static object Row(Table table, NpgsqlDataReader reader)
    {
        var cells = new string?[table.Columns.Length];
        List<int> cut = [];
        for (var i = 0; i < cells.Length; i++)
        {
            cells[i] = reader.IsDBNull(i) ? null : reader.GetString(i);
            if (cells[i]?.Length > Shown) { cells[i] = cells[i]![..Shown]; cut.Add(i); }
        }
        return new { cells, cut, key = table.Key.Select((k, i) => (k.Name, Value: reader.GetString(cells.Length + i))).ToDictionary(k => k.Name, k => k.Value) };
    }

    static string ByKey(Table table, Dictionary<string, string?>? key, List<NpgsqlParameter> values)
    {
        if (table.Key.Length == 0) throw new SiteException("This table has no primary key, so its rows cannot be told apart. It can only be looked at.");
        return string.Join(" AND ", table.Key.Select(k =>
        {
            if (key is null || !key.TryGetValue(k.Name, out var value) || value is null) throw new SiteException("The row is not identified completely. Reload and try again.");
            values.Add(Untyped(value));
            return $"{k.Q} = ${values.Count}";
        }));
    }

    static string Filter(Table table, RowsRequest q, List<NpgsqlParameter> values)
    {
        var how = q.FilterHow ?? "";
        var any = string.IsNullOrEmpty(q.FilterColumn);
        if (how is "empty" or "filled")
            return any ? "" : $" WHERE {Find(table, q.FilterColumn).Q} IS {(how == "empty" ? "" : "NOT ")}NULL";
        if (string.IsNullOrEmpty(q.FilterValue)) return "";

        Column[] columns = any ? [.. table.Columns.Where(c => !c.Binary)] : [Find(table, q.FilterColumn)];
        if (columns.Length == 0) return "";
        if (how is "more" or "less" && !any)
        {
            // Compared as the column's own type, so 10 comes after 9.
            values.Add(Untyped(q.FilterValue));
            return $" WHERE {columns[0].Q} {(how == "more" ? ">" : "<")} $1";
        }
        var text = how == "is" ? q.FilterValue
            : (how == "starts" ? "" : "%") + q.FilterValue.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_") + "%";
        values.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = text });
        return " WHERE (" + string.Join(" OR ", columns.Select(c => $"{c.AsText} {(how == "is" ? "=" : "ILIKE")} $1")) + ")";
    }

    /// <summary>Sent as plain text, so PostgreSQL reads it as the type of the column it is meant for.</summary>
    static NpgsqlParameter Untyped(string? value) => new() { NpgsqlDbType = NpgsqlDbType.Unknown, Value = (object?)value ?? DBNull.Value };

    // ---- connections ----

    Task<T> ReadAsync<T>(Database db, Func<NpgsqlConnection, Task<T>> work) =>
        WithAsync(db, "-c default_transaction_read_only=on -c statement_timeout=10s", work);

    Task<T> WriteAsync<T>(Database db, Func<NpgsqlConnection, Task<T>> work) =>
        WithAsync(db, "-c statement_timeout=15s -c lock_timeout=5s", async c =>
        {
            T result;
            await using var transaction = await c.BeginTransactionAsync();
            result = await work(c);
            await transaction.CommitAsync();
            return result;
        });

    async Task<T> WithAsync<T>(Database db, string options, Func<NpgsqlConnection, Task<T>> work)
    {
        if (postgres.State != "running") throw new SiteException("PostgreSQL is not running. See the system log.");
        var settings = new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1", Port = postgres.Port, Database = db.Name, Username = db.Role, Password = db.Password,
            Pooling = false, Timeout = 5, CommandTimeout = 20, Options = options, IncludeErrorDetail = true, ApplicationName = "Site Host panel",
        };
        try
        {
            await using var connection = new NpgsqlConnection(settings.ConnectionString);
            await connection.OpenAsync();
            return await work(connection);
        }
        catch (PostgresException e)
        {
            var text = new StringBuilder(e.SqlState == PostgresErrorCodes.QueryCanceled ? "This took too long and was stopped." : e.MessageText);
            if (e.Detail is not null) text.Append('\n').Append(e.Detail);
            throw new SiteException(text.ToString());
        }
        catch (NpgsqlException e) { throw new SiteException("The database could not be reached: " + e.Message); }
    }

    static async Task ExecuteAsync(NpgsqlConnection c, string sql)
    {
        await using var command = new NpgsqlCommand(sql, c);
        await command.ExecuteNonQueryAsync();
    }
}
