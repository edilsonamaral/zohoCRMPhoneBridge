using System;
using System.Data;
using System.Threading.Tasks;
using MySqlConnector;
using Serilog;
using Polly;

namespace AsteriskZoho
{
    // Custom exception to wrap MySqlException
    public class DatabaseAccessException : Exception
    {
        public int? ErrorCode { get; }
        public DatabaseAccessException(string message, int? errorCode = null, Exception? innerException = null)
            : base(message, innerException)
        {
            ErrorCode = errorCode;
        }
    }

    public readonly struct DbReader : IAsyncDisposable
    {
        public MySqlConnection Conn { get; }
        public MySqlDataReader Reader { get; }
        public DbReader(MySqlConnection conn, MySqlDataReader reader)
        {
            Conn = conn ?? throw new ArgumentNullException(nameof(conn));
            Reader = reader ?? throw new ArgumentNullException(nameof(reader));
        }
        public async ValueTask DisposeAsync()
        {
            try
            {
                if (Reader != null)
                    await Reader.DisposeAsync();
            }
            finally
            {
                if (Conn != null)
                    await Conn.DisposeAsync();
            }
        }
    }

    public readonly struct DbTransaction : IAsyncDisposable
    {
        public MySqlConnection Conn { get; }
        public MySqlTransaction Transaction { get; }
        public DbTransaction(MySqlConnection conn, MySqlTransaction transaction)
        {
            Conn = conn ?? throw new ArgumentNullException(nameof(conn));
            Transaction = transaction ?? throw new ArgumentNullException(nameof(transaction));
        }
        public void Deconstruct(out MySqlConnection conn, out MySqlTransaction transaction)
        {
            conn = Conn;
            transaction = Transaction;
        }
        public async ValueTask DisposeAsync()
        {
            try
            {
                if (Transaction != null)
                    await Transaction.DisposeAsync();
            }
            finally
            {
                if (Conn != null)
                    await Conn.DisposeAsync();
            }
        }
    }

    public interface IDatabaseAccess
    {
        void Init(string connectionString);
        Task<MySqlConnection> GetOpenConnectionAsync();
        Task<int> ExecuteAsync(string sql, Action<MySqlCommand>? configure);
        Task<object?> ExecuteScalarAsync(string sql, Action<MySqlCommand>? configure);
        Task<DbReader> ExecuteReaderAsync(string sql, Action<MySqlCommand>? configure);
        Task<DbTransaction> BeginTransactionAsync(IsolationLevel level = IsolationLevel.ReadCommitted);

        // New: resolve services.maincallerid for a zoho user id or email (via stored proc)
	Task<string?> GetMainCallerIdAsync(string? zohoUser = null, string? email = null, string? accountCode = null);

        Task EnsureCallRecordsTableAsync(CancellationToken ct = default);
        Task SaveCallRecordAsync(CallRecord record, CancellationToken ct = default);
        Task EnsureVoicemailRecordsTableAsync(CancellationToken ct = default);
        Task SaveVoicemailRecordAsync(VoicemailRecord record, CancellationToken ct = default);
    }

    internal class DatabaseAccess : IDatabaseAccess
    {
        private MySqlDataSource? _dataSource;
        private string? _cs;
        private readonly IAsyncPolicy _retryPolicy; // Store the policy

        public DatabaseAccess()
        {
            // Define the retry policy for lock timeout (1205) and deadlock (1213)
            _retryPolicy = Policy
                .Handle<MySqlException>(ex => ex.Number == 1205 || ex.Number == 1213)
                .WaitAndRetryAsync(
                    2,
                    _ => TimeSpan.FromMilliseconds(100),
                    (exception, time, attempt) =>
                    {
                        if (exception is MySqlException mySqlEx)
                        {
                            Log.Logger.Debug(
                                "Retry {Attempt} after {Time}ms for MySqlException {ErrorCode}",
                                attempt, time.TotalMilliseconds, mySqlEx.Number
                            );
                        }
                    }
                );
        }

        public void Init(string connectionString)
        {
            if (_dataSource != null && string.Equals(_cs, connectionString, StringComparison.Ordinal))
                return;

            _dataSource?.Dispose();
            _cs = connectionString;

            try
            {
                _dataSource = new MySqlDataSourceBuilder(connectionString).Build();
                Log.Logger.Information("[MySQL] DataSource initialized");
                // Masked log of connection string components (do not show password)
                try
                {
                    var builder = new MySqlConnectionStringBuilder(connectionString);
                    Log.Logger.Debug("[MySQL] Init connection info: Server={Server}, Database={Database}, UserID={UserID}", builder.Server, builder.Database, builder.UserID);
                }
                catch { /* ignore masking failure */ }
            }
            catch (MySqlException ex)
            {
                throw new DatabaseAccessException("Failed to initialize MySQL DataSource", ex.Number, ex);
            }
        }

        public async Task<MySqlConnection> GetOpenConnectionAsync()
        {
            if (_dataSource == null)
                throw new DatabaseAccessException("DatabaseAccess.Init(...) was not called.");

            try
            {
                var conn = await _dataSource.OpenConnectionAsync();
                var mysqlConn = (MySqlConnection)conn;

                // Force the session to UTC so CURRENT_TIMESTAMP()/NOW() (e.g. zoho_tokens.updated_at's
                // ON UPDATE CURRENT_TIMESTAMP) line up with the UTC values the app writes explicitly
                // (e.g. zoho_tokens.issued_at). The server's SYSTEM time zone is local, not UTC.
                try
                {
                    await using var tzCmd = mysqlConn.CreateCommand();
                    tzCmd.CommandText = "SET time_zone = '+00:00';";
                    await tzCmd.ExecuteNonQueryAsync();
                }
                catch (Exception ex)
                {
                    Log.Logger.Warning(ex, "[MySQL] Failed to set session time_zone to UTC");
                }

                // Try to log CURRENT_USER() and the datasource/database to make it explicit which credentials are in effect.
                try
                {
                    await using var cmd = mysqlConn.CreateCommand();
                    cmd.CommandText = "SELECT CURRENT_USER();";
                    var userObj = await cmd.ExecuteScalarAsync();
                    var userStr = userObj?.ToString() ?? "<unknown>";
                    //Log.Logger.Debug("[MySQL] Opened connection to {DataSource}/{Database} as {EffectiveUser}", mysqlConn.DataSource, mysqlConn.Database, userStr);
                }
                catch (Exception ex)
                {
                    // Best-effort debug info; don't fail opening connection if this query fails.
                    Log.Logger.Debug(ex, "[MySQL] Opened connection but failed to query CURRENT_USER()");
                }

                return mysqlConn;
            }
            catch (MySqlException ex)
            {
                throw new DatabaseAccessException("Failed to open MySQL connection", ex.Number, ex);
            }
        }

        public async Task<int> ExecuteAsync(string sql, Action<MySqlCommand>? configure)
        {
            await using var conn = await GetOpenConnectionAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            configure?.Invoke(cmd);
            try
            {
                return await _retryPolicy.ExecuteAsync(() => cmd.ExecuteNonQueryAsync());
            }
            catch (MySqlException ex)
            {
                throw new DatabaseAccessException("Failed to execute non-query", ex.Number, ex);
            }
        }

        public async Task<object?> ExecuteScalarAsync(string sql, Action<MySqlCommand>? configure)
        {
            await using var conn = await GetOpenConnectionAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            configure?.Invoke(cmd);
            try
            {
                return await _retryPolicy.ExecuteAsync(() => cmd.ExecuteScalarAsync());
            }
            catch (MySqlException ex)
            {
                throw new DatabaseAccessException("Failed to execute scalar query", ex.Number, ex);
            }
        }

        public async Task<DbReader> ExecuteReaderAsync(string sql, Action<MySqlCommand>? configure)
        {
            var conn = await GetOpenConnectionAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            configure?.Invoke(cmd);
            try
            {
                var reader = await _retryPolicy.ExecuteAsync(() => cmd.ExecuteReaderAsync());
                return new DbReader(conn, reader);
            }
            catch (MySqlException ex)
            {
                await conn.DisposeAsync();
                throw new DatabaseAccessException("Failed to execute reader query", ex.Number, ex);
            }
        }

        public async Task<DbTransaction> BeginTransactionAsync(IsolationLevel level = IsolationLevel.ReadCommitted)
        {
            var conn = await GetOpenConnectionAsync();
            try
            {
                var tx = await _retryPolicy.ExecuteAsync(async () =>
                {
                    var task = conn.BeginTransactionAsync(level);
                    return await task.AsTask(); // Convert ValueTask to Task
                });
                return new DbTransaction(conn, tx);
            }
            catch (MySqlException ex)
            {
                await conn.DisposeAsync();
                throw new DatabaseAccessException("Failed to begin transaction", ex.Number, ex);
            }
        }


/// <summary>
/// Looks up the main caller ID for a user by Zoho user ID, email, or account code.
/// Executes the existing stored procedure sp_getuser which runs under its own DEFINER (preserves permissions).
/// </summary>
/// <param name="zohoUser">Zoho user ID (e.g. "1234567890")</param>
/// <param name="email">User email address</param>
/// <param name="accountCode">Account code (if used)</param>
/// <returns>The maincallerid value if found and not empty; otherwise null</returns>
// Add this method inside the DatabaseAccess class in Database.cs
public async Task<string?> GetMainCallerIdAsync(
    string? zohoUser = null,
    string? email = null,
    string? accountCode = null)
{
    // Use the stored procedure name as the CommandText and set CommandType to StoredProcedure.
    const string spName = "sp_getuser";

    await using var dbReader = await ExecuteReaderAsync(spName, cmd =>
    {
        cmd.CommandType = CommandType.StoredProcedure;

        cmd.Parameters.AddWithValue("@p_zoho_user",
            string.IsNullOrWhiteSpace(zohoUser) ? (object)DBNull.Value : zohoUser);

        cmd.Parameters.AddWithValue("@p_email",
            string.IsNullOrWhiteSpace(email) ? (object)DBNull.Value : email);

        cmd.Parameters.AddWithValue("@p_accountcode",
            string.IsNullOrWhiteSpace(accountCode) ? (object)DBNull.Value : accountCode);
    });

    var reader = dbReader.Reader;

    if (await reader.ReadAsync())
    {
        // stored proc selects s.maincallerid as shown earlier; read it if present
        var ordinal = reader.GetOrdinal("maincallerid");
        if (!reader.IsDBNull(ordinal))
        {
            var value = reader.GetString(ordinal).Trim();
            return string.IsNullOrEmpty(value) ? null : value;
        }
    }

    return null;
}

        public async Task EnsureCallRecordsTableAsync(CancellationToken ct = default)
        {
            const string sql = @"
CREATE TABLE IF NOT EXISTS call_records (
  pbx_call_id VARCHAR(64) NOT NULL PRIMARY KEY,
  internal_number VARCHAR(64) NOT NULL DEFAULT '',
  external_number VARCHAR(64) NOT NULL DEFAULT '',
  direction VARCHAR(16) NOT NULL DEFAULT '',
  call_start DATETIME(6) NOT NULL,
  duration_sec INT NOT NULL DEFAULT 0,
  is_recorded TINYINT NOT NULL DEFAULT 0,
  download_status VARCHAR(32) NOT NULL DEFAULT '',
  status VARCHAR(32) NOT NULL DEFAULT '',
  created_at DATETIME(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
  updated_at DATETIME(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6) ON UPDATE CURRENT_TIMESTAMP(6),
  KEY idx_call_records_start (call_start),
  KEY idx_call_records_status (status)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;";

            await ExecuteAsync(sql, null);
            Log.Logger.Information("[MySQL] Ensured call_records table exists");
        }

        public async Task SaveCallRecordAsync(CallRecord record, CancellationToken ct = default)
        {
            const string sql = @"
INSERT INTO call_records
  (pbx_call_id, internal_number, external_number, direction, call_start, duration_sec, is_recorded, download_status, status)
VALUES
  (@pbx, @internal, @external, @dir, @start, @duration, @recorded, @download, @status)
ON DUPLICATE KEY UPDATE
  internal_number = VALUES(internal_number),
  external_number = VALUES(external_number),
  direction = VALUES(direction),
  call_start = VALUES(call_start),
  duration_sec = VALUES(duration_sec),
  is_recorded = VALUES(is_recorded),
  download_status = VALUES(download_status),
  status = VALUES(status);";

            await ExecuteAsync(sql, cmd =>
            {
                cmd.Parameters.AddWithValue("@pbx", record.PbxCallId ?? "");
                cmd.Parameters.AddWithValue("@internal", record.InternalNumber ?? "");
                cmd.Parameters.AddWithValue("@external", record.ExternalNumber ?? "");
                cmd.Parameters.AddWithValue("@dir", record.Direction ?? "");
                cmd.Parameters.AddWithValue("@start", record.CallStart);
                cmd.Parameters.AddWithValue("@duration", record.DurationSec);
                cmd.Parameters.AddWithValue("@recorded", record.IsRecorded);
                cmd.Parameters.AddWithValue("@download", record.DownloadStatus ?? "");
                cmd.Parameters.AddWithValue("@status", record.Status ?? "");
            });
        }

        public async Task EnsureVoicemailRecordsTableAsync(CancellationToken ct = default)
        {
            const string sql = @"
CREATE TABLE IF NOT EXISTS app_voicemail_records (
  id VARCHAR(64) NOT NULL PRIMARY KEY,
  pbx_call_id VARCHAR(64) NOT NULL DEFAULT '',
  audio_data LONGBLOB NULL,
  created_at DATETIME(6) NOT NULL,
  KEY idx_app_vm_pbx (pbx_call_id),
  KEY idx_app_vm_created (created_at)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;";

            await ExecuteAsync(sql, null);
            Log.Logger.Information("[MySQL] Ensured app_voicemail_records table exists");
        }

        public async Task SaveVoicemailRecordAsync(VoicemailRecord record, CancellationToken ct = default)
        {
            const string sql = @"
INSERT INTO app_voicemail_records (id, pbx_call_id, audio_data, created_at)
VALUES (@id, @pbx, @audio, @created)
ON DUPLICATE KEY UPDATE
  pbx_call_id = VALUES(pbx_call_id),
  audio_data = VALUES(audio_data),
  created_at = VALUES(created_at);";

            await ExecuteAsync(sql, cmd =>
            {
                cmd.Parameters.AddWithValue("@id", record.Id ?? "");
                cmd.Parameters.AddWithValue("@pbx", record.PbxCallId ?? "");
                cmd.Parameters.AddWithValue("@audio", (object?)record.AudioData ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@created", record.CreatedAt);
            });
        }

    }
}
