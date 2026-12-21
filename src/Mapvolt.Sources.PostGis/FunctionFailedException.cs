using System.Data.Common;
using Npgsql;

namespace Mapvolt.Sources.PostGis;

/// <summary>
/// The database answered, but a function that a published table or view calls failed inside it. The message is
/// advice for the operator and goes only to the log; the cause keeps PostgreSQL's own error and its code.
/// </summary>
internal sealed class FunctionFailedException(string message, PostgresException cause) : DbException(message, cause)
{
    public override string SqlState => cause.SqlState;
}
