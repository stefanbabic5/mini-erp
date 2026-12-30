using Microsoft.EntityFrameworkCore.Storage;
using MiniErp.Platform.Database;
using MiniErp.Platform.Security;
using Npgsql;

namespace MiniErp.Platform.Numbering;

/// <summary>Hands out the numbers of documents that must have no gaps: invoices and credit memos (BR-09, ADR-0009).</summary>
public interface IGaplessNumberSeries
{
    /// <summary>
    /// The next number of the current tenant's series for the year of <paramref name="documentDate"/>. It is
    /// taken in the running cross-module transaction (ADR-0013) and throws outside one: when the posting is
    /// rolled back, so is the number, and the next posting gets it. Until the transaction ends, every other
    /// posting of the same tenant, series and year waits here, so call it as late as possible.
    /// </summary>
    Task<string> NextAsync(string code, DateOnly documentDate, CancellationToken cancellationToken);
}

internal sealed class GaplessNumberSeries(PlatformDbContext db, CrossModuleTransaction transaction, ITenantContext tenantContext)
    : IGaplessNumberSeries
{
    // One atomic statement, like the one in NumberSeriesService, but in the caller's transaction, so the row
    // stays locked until it ends. The first number of a year creates the year's row, with the format of the
    // closest year before it, or the default one.
    // Raw SQL bypasses EF Core's tenant filter, so the tenant is part of the statement, twice (ADR-0003).
    private const string NextNumberSql = """
        INSERT INTO platform.number_series (tenant_id, code, year, prefix, digits, last_no, updated_at)
        SELECT @tenant_id, @code, @year, COALESCE(previous.prefix, @prefix), COALESCE(previous.digits, @digits), 1, now()
        FROM (SELECT 1) AS always_one_row
        LEFT JOIN (
            SELECT prefix, digits
            FROM platform.number_series
            WHERE tenant_id = @tenant_id AND code = @code AND year < @year
            ORDER BY year DESC
            LIMIT 1
        ) AS previous ON true
        ON CONFLICT (tenant_id, code, year)
        DO UPDATE SET last_no = number_series.last_no + 1, updated_at = now()
        RETURNING prefix, digits, last_no;
        """;

    public async Task<string> NextAsync(string code, DateOnly documentDate, CancellationToken cancellationToken)
    {
        if (!NumberSeriesCodes.Defaults.TryGetValue(code, out var defaults) || !defaults.Yearly)
        {
            throw new ArgumentException($"'{code}' is not a series without gaps.", nameof(code));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(documentDate.Year, NumberSeries.MinYear, nameof(documentDate));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(documentDate.Year, NumberSeries.MaxYear, nameof(documentDate));

        await transaction.JoinAsync(db, cancellationToken);

        var running = (NpgsqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction();
        await using var command = new NpgsqlCommand(NextNumberSql, running.Connection, running);
        command.Parameters.AddWithValue("tenant_id", tenantContext.TenantId);
        command.Parameters.AddWithValue("code", code);
        command.Parameters.AddWithValue("year", documentDate.Year);
        command.Parameters.AddWithValue("prefix", defaults.Prefix);
        command.Parameters.AddWithValue("digits", defaults.Digits);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);

        return NumberSeries.Format(
            prefix: reader.GetString(0),
            year: documentDate.Year,
            digits: reader.GetInt32(1),
            number: reader.GetInt64(2));
    }
}
