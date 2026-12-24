using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Studiofed.Web.Data;

public static class DuplicateRows
{
    /// <summary>Whether a save was refused by a unique index, as when the same thing is saved twice at once.</summary>
    public static bool IsDuplicate(this DbUpdateException exception)
        => exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };
}
