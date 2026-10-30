using System;
using System.Collections.Generic;

namespace MovieParadise.Sync.Persistence
{
    /// <summary>
    /// The SQL the journal needs from a host, nothing more: SQLite statements with positional parameters named
    /// $1, $2, ... (bound in order), values of type long, double, string, byte[] or null. Each host implements it on
    /// the SQLite it already ships (Phase S): no driver is bundled.
    /// </summary>
    public interface ISqlDatabase
    {
        /// <summary>Starts a write transaction (BEGIN IMMEDIATE: one writer at a time, no upgrade deadlocks).</summary>
        ISqlTransaction Begin();
    }

    /// <summary>One transaction. Disposing without <see cref="Commit"/> rolls it back.</summary>
    public interface ISqlTransaction : IDisposable
    {
        int Execute(string sql, params object?[] args);
        IReadOnlyList<SqlRow> Query(string sql, params object?[] args);
        void Commit();
    }

    /// <summary>One result row, read by column position.</summary>
    public sealed class SqlRow
    {
        private readonly object?[] _values;

        public SqlRow(object?[] values)
        {
            _values = values;
        }

        public bool IsNull(int i) => _values[i] == null || _values[i] is DBNull;

        public long? Long(int i) => IsNull(i) ? (long?)null : Convert.ToInt64(_values[i], System.Globalization.CultureInfo.InvariantCulture);

        public string? Text(int i) => IsNull(i) ? null : Convert.ToString(_values[i], System.Globalization.CultureInfo.InvariantCulture);

        public byte[]? Blob(int i) => IsNull(i) ? null : (byte[])_values[i]!;
    }

    internal static class Time
    {
        public static long ToMs(DateTimeOffset t) => t.ToUnixTimeMilliseconds();

        public static DateTimeOffset FromMs(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms);
    }
}
