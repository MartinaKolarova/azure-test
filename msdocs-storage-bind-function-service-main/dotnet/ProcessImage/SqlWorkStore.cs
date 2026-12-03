using System.Data;
using Microsoft.Data.SqlClient;

namespace ProcessImage;

// Historical filename retained; the simplified implementation has no job ledger.
public sealed class SqlWorkStore(string? connectionString = null) : ICandidateStore
{
    private async Task<SqlConnection> Open(CancellationToken ct)
    {
        var builder = new SqlConnectionStringBuilder(connectionString ?? Environment.GetEnvironmentVariable("SqlConnection")
            ?? throw new InvalidOperationException("sql_configuration_missing"))
        { ConnectTimeout = 15, ConnectRetryCount = 0 };
        var connection = new SqlConnection(builder.ConnectionString);
        try { await connection.OpenAsync(ct); return connection; }
        catch { await connection.DisposeAsync(); throw; }
    }

    public async Task<bool> Exists(string key, CancellationToken ct)
    {
        await using var c = await Open(ct);
        using var cmd = new SqlCommand("SELECT 1 FROM dbo.candidates WHERE processing_key=@key", c) { CommandTimeout = 15 };
        cmd.Parameters.Add("@key", SqlDbType.Char, 64).Value = key;
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    public async Task<bool> Insert(SourceVersion source, string text, Contacts contacts, CancellationToken ct)
    {
        ProcessingPolicy.ValidateSource(source);
        if (text.Length > ProcessingPolicy.MaxOcrChars) throw new InputRejected();
        var key = ProcessingPolicy.Key(source);
        await using var c = await Open(ct);
        using var cmd = new SqlCommand("""
            INSERT dbo.candidates
                (processing_key,cv_file_name,ocr_text,created_at,full_name,email,phone,status)
            VALUES (@key,@file,@ocr,SYSUTCDATETIME(),@name,@email,@phone,@status);
            """, c) { CommandTimeout = 15 };
        cmd.Parameters.Add("@key", SqlDbType.Char, 64).Value = key;
        AddText("@file", 255, source.Name);
        AddText("@ocr", 4000, text);
        AddText("@name", 80, contacts.Name);
        AddText("@email", 254, contacts.Email);
        AddText("@phone", 64, contacts.Phone);
        AddText("@status", 20, contacts.Status);
        try
        {
            // Statement atomicity: no partially filled candidate can be committed.
            await cmd.ExecuteNonQueryAsync(ct);
            return true;
        }
        catch (SqlException error) when (error.Number is 2601 or 2627)
        {
            // The UNIQUE index resolves races. Never hide an unrelated constraint failure.
            if (await Exists(key, ct)) return false;
            throw;
        }

        void AddText(string name, int size, string? value)
        {
            if (value?.Length > size) throw new InputRejected();
            cmd.Parameters.Add(name, SqlDbType.NVarChar, size).Value = (object?)value ?? DBNull.Value;
        }
    }
}
