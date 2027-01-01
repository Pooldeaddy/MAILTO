using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Mailto.Core;

/// <summary>Envoltorio mínimo de SQLite con parámetros por posición. No es seguro entre hilos: lo protege quien lo usa.</summary>
internal sealed class Db : IDisposable
{
    private readonly SqliteConnection _c;
    private int _depth;

    public Db(string path)
    {
        _c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        _c.Open();
        _c.CreateFunction("fold", (string? s) => s is null ? null : Text.Fold(s), isDeterministic: true);
        Run("PRAGMA journal_mode=WAL"); Run("PRAGMA synchronous=NORMAL"); Run("PRAGMA foreign_keys=ON"); Run("PRAGMA busy_timeout=5000");
    }

    private SqliteCommand Command(string sql, object?[] args)
    {
        var cmd = _c.CreateCommand();
        if (args.Length > 0)
        {
            var sb = new StringBuilder(sql.Length + args.Length * 3);
            var n = 0;
            foreach (var ch in sql)
                if (ch == '?') sb.Append("$p").Append(n++); else sb.Append(ch);
            if (n != args.Length) throw new ArgumentException($"{n} marcas para {args.Length} valores");
            sql = sb.ToString();
            for (var i = 0; i < args.Length; i++) cmd.Parameters.AddWithValue("$p" + i, Convert(args[i]));
        }
        cmd.CommandText = sql;
        return cmd;
    }

    private static object Convert(object? v) => v switch
    {
        null => DBNull.Value,
        bool b => b ? 1L : 0L,
        DateTimeOffset d => d.ToUnixTimeMilliseconds() / 1000.0,
        Enum e => System.Convert.ToInt64(e, CultureInfo.InvariantCulture),
        ulong u => unchecked((long)Math.Min(u, long.MaxValue)),
        uint u => (long)u,
        _ => v,
    };

    public int Run(string sql, params object?[] args) { using var c = Command(sql, args); return c.ExecuteNonQuery(); }

    public long? Scalar(string sql, params object?[] args)
    {
        using var c = Command(sql, args);
        return c.ExecuteScalar() is { } v and not DBNull ? System.Convert.ToInt64(v, CultureInfo.InvariantCulture) : null;
    }

    public List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, params object?[] args)
    {
        using var c = Command(sql, args);
        using var r = c.ExecuteReader();
        var list = new List<T>();
        while (r.Read()) list.Add(map(r));
        return list;
    }

    public long LastId => Scalar("SELECT last_insert_rowid()") ?? 0;

    public void Tx(Action body)
    {
        if (_depth > 0) { body(); return; }
        Run("BEGIN IMMEDIATE");
        _depth++;
        try { body(); Run("COMMIT"); }
        catch { Run("ROLLBACK"); throw; }
        finally { _depth--; }
    }

    public void Dispose() => _c.Dispose();
}

public static class Text
{
    /// <summary>Minúsculas sin acentos, para ordenar y comparar.</summary>
    public static string Fold(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s.Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }
}

internal static class ReaderExtensions
{
    public static DateTimeOffset Date(this SqliteDataReader r, int i) => DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(r.GetDouble(i) * 1000));
    public static DateTimeOffset? DateOrNull(this SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.Date(i);
}
