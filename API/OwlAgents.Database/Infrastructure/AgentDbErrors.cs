using Microsoft.Data.SqlClient;
using Npgsql;

namespace OwlAgents.Database.Infrastructure;

public static class AgentDbErrors
{
    public static bool IsDuplicate(Exception error) => error is SqlException { Number: 2601 or 2627 } or PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };
    public static bool IsReferenceViolation(Exception error) => error is SqlException { Number: 547 } or PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation };
    public static bool IsMissingTable(Exception error) => error is SqlException { Number: 208 or 3701 } or PostgresException { SqlState: PostgresErrorCodes.UndefinedTable };
    public static bool IsDeadlock(Exception error) => error is SqlException { Number: 1205 } or PostgresException { SqlState: PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure };
}
