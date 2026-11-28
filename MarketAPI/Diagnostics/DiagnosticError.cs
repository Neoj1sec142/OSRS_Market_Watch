using Microsoft.Data.Sqlite;

namespace MarketAPI.Diagnostics;

public sealed record DiagnosticError(
    string Category, string ExceptionType, int? SqliteCode = null, int? SqliteExtendedCode = null)
{
    public static DiagnosticError Classify(Exception exception, CancellationToken cancellation = default)
    {
        for (Exception? cause = exception; cause != null; cause = cause.InnerException)
        {
            if (cause is SqliteException sqlite)
            {
                var category = (sqlite.SqliteErrorCode & 0xff) switch
                {
                    11 or 26 => "SqliteCorruption",
                    5 or 6 => "SqliteBusyOrLocked",
                    10 => "SqliteIo",
                    13 => "SqliteFull",
                    19 => "SqliteConstraint",
                    _ => "SqliteOther"
                };
                return new(category, nameof(SqliteException), sqlite.SqliteErrorCode, sqlite.SqliteExtendedErrorCode);
            }
        }

        if (exception is OperationCanceledException && cancellation.IsCancellationRequested)
            return new("Cancellation", exception.GetType().Name);

        for (Exception? cause = exception; cause != null; cause = cause.InnerException)
        {
            if (cause is TimeoutException)
                return new("ExternalTimeout", cause.GetType().Name);
        }

        for (Exception? cause = exception; cause != null; cause = cause.InnerException)
        {
            if (cause is HttpRequestException)
                return new("ExternalUnavailable", cause.GetType().Name);
            if (cause is OperationCanceledException)
                return new("Cancellation", cause.GetType().Name);
            if (cause is IOException)
                return new("Io", cause.GetType().Name);
        }

        return new("Unexpected", exception.GetType().Name);
    }
}
