using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace SqlFlow.Core.Engine;

/// <summary>
/// A <see cref="DbDataReader"/> that hands every call to the reader it wraps, for a reader that changes one thing about the
/// rows on their way to the bulk loader (which rows pass, how one column reads) to override only that. It owns the wrapped
/// reader and disposes it.
/// </summary>
[SuppressMessage("Design", "CA1010:Generic interface should also be implemented",
    Justification = "DbDataReader's non-generic GetEnumerator is the established ADO.NET contract; rows are object arrays, not a homogeneous T.")]
public abstract class ForwardingDataReader : DbDataReader
{
    protected ForwardingDataReader(DbDataReader inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        Inner = inner;
    }

    /// <summary>The wrapped reader.</summary>
    protected DbDataReader Inner { get; }

    public override bool Read() => Inner.Read();
    public override Task<bool> ReadAsync(CancellationToken cancellationToken) => Inner.ReadAsync(cancellationToken);

    public override int Depth => Inner.Depth;
    public override int FieldCount => Inner.FieldCount;
    public override bool HasRows => Inner.HasRows;
    public override bool IsClosed => Inner.IsClosed;
    public override int RecordsAffected => Inner.RecordsAffected;
    public override object this[int ordinal] => Inner[ordinal];
    public override object this[string name] => Inner[name];

    public override bool GetBoolean(int ordinal) => Inner.GetBoolean(ordinal);
    public override byte GetByte(int ordinal) => Inner.GetByte(ordinal);
    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => Inner.GetBytes(ordinal, dataOffset, buffer, bufferOffset, length);
    public override char GetChar(int ordinal) => Inner.GetChar(ordinal);
    public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => Inner.GetChars(ordinal, dataOffset, buffer, bufferOffset, length);
    public override string GetDataTypeName(int ordinal) => Inner.GetDataTypeName(ordinal);
    public override DateTime GetDateTime(int ordinal) => Inner.GetDateTime(ordinal);
    public override decimal GetDecimal(int ordinal) => Inner.GetDecimal(ordinal);
    public override double GetDouble(int ordinal) => Inner.GetDouble(ordinal);
    public override Type GetFieldType(int ordinal) => Inner.GetFieldType(ordinal);
    public override float GetFloat(int ordinal) => Inner.GetFloat(ordinal);
    public override Guid GetGuid(int ordinal) => Inner.GetGuid(ordinal);
    public override short GetInt16(int ordinal) => Inner.GetInt16(ordinal);
    public override int GetInt32(int ordinal) => Inner.GetInt32(ordinal);
    public override long GetInt64(int ordinal) => Inner.GetInt64(ordinal);
    public override string GetName(int ordinal) => Inner.GetName(ordinal);
    public override int GetOrdinal(string name) => Inner.GetOrdinal(name);
    public override string GetString(int ordinal) => Inner.GetString(ordinal);
    public override object GetValue(int ordinal) => Inner.GetValue(ordinal);
    public override int GetValues(object[] values) => Inner.GetValues(values);
    public override bool IsDBNull(int ordinal) => Inner.IsDBNull(ordinal);
    public override bool NextResult() => Inner.NextResult();
    public override IEnumerator GetEnumerator() => Inner.GetEnumerator();

    public override T GetFieldValue<T>(int ordinal) => Inner.GetFieldValue<T>(ordinal);
    public override Task<T> GetFieldValueAsync<T>(int ordinal, CancellationToken cancellationToken) => Inner.GetFieldValueAsync<T>(ordinal, cancellationToken);
    public override Task<bool> IsDBNullAsync(int ordinal, CancellationToken cancellationToken) => Inner.IsDBNullAsync(ordinal, cancellationToken);
    public override Task<bool> NextResultAsync(CancellationToken cancellationToken) => Inner.NextResultAsync(cancellationToken);
    public override DataTable? GetSchemaTable() => Inner.GetSchemaTable();
    public override Stream GetStream(int ordinal) => Inner.GetStream(ordinal);
    public override TextReader GetTextReader(int ordinal) => Inner.GetTextReader(ordinal);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Inner.Dispose();
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await Inner.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }
}
