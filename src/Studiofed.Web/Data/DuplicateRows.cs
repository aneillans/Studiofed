using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Studiofed.Web.Data;

public static class DuplicateRows
{
    /// <summary>Whether a save was refused by a unique index, as when the same thing is saved twice at once.</summary>
    public static bool IsDuplicate(this DbUpdateException exception)
        => exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };

    /// <summary>
    /// Whether a save was refused for a value the database can't hold (a data exception, such as text with a null
    /// character), which it will refuse again however often it's tried.
    /// </summary>
    public static bool IsUnstorable(this DbUpdateException exception)
        => exception.InnerException is PostgresException { SqlState: ['2', '2', ..] };
}
