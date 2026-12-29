using Npgsql;

namespace MiniErp.EInvoiceSimulator;

internal enum InvoiceStatus
{
    Sent,
    Approved,
    Rejected,
}

/// <summary>An invoice to save, with the decision the simulated buyer will make and when.</summary>
internal sealed record NewInvoice(
    string ApiKey,
    string RequestId,
    UblInvoice Invoice,
    DateTimeOffset ReceivedAt,
    InvoiceStatus Decision,
    DateTimeOffset DecidedAt);

internal sealed record StoredInvoice(
    long SalesInvoiceId,
    string InvoiceNumber,
    string SellerPib,
    string BuyerPib,
    string RequestId,
    InvoiceStatus Status,
    DateTimeOffset ReceivedAt,
    DateTimeOffset StatusChangedAt);

/// <summary>One change of a status: that an invoice was received, or that the buyer decided.</summary>
internal sealed record StatusChange(long EventId, DateTimeOffset ChangedAt, InvoiceStatus Status, long SalesInvoiceId);

/// <summary>
/// The received invoices, in the simulator's own database. The decision about an invoice is saved when it is
/// received, with the time from which it counts: until then the status is <see cref="InvoiceStatus.Sent"/>. So
/// nothing has to run in the background, and a restart changes no decision.
/// </summary>
internal sealed class InvoiceStore(NpgsqlDataSource database, TimeProvider clock)
{
    private const string Columns = """
        sales_invoice_id, invoice_number, seller_pib, buyer_pib, request_id,
        CASE WHEN decided_at <= @now THEN decision ELSE 'Sent' END,
        received_at,
        CASE WHEN decided_at <= @now THEN decided_at ELSE received_at END
        """;

    public async Task CreateTableAsync()
    {
        await using var command = database.CreateCommand("""
            CREATE TABLE IF NOT EXISTS invoices (
                sales_invoice_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                api_key text NOT NULL,
                request_id text NOT NULL,
                seller_pib text NOT NULL,
                buyer_pib text NOT NULL,
                invoice_number text NOT NULL,
                received_at timestamptz NOT NULL,
                decision text NOT NULL CHECK (decision IN ('Approved', 'Rejected')),
                decided_at timestamptz NOT NULL,
                UNIQUE (api_key, request_id),
                UNIQUE (seller_pib, invoice_number)
            )
            """);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Saves the invoice and returns its id, or why it was refused. The same invoice under a request id that is
    /// already known gets the id it got the first time. Exactly one of the two results is not null.
    /// </summary>
    public async Task<(long? SalesInvoiceId, Refusal? Refusal)> AddAsync(NewInvoice invoice, CancellationToken cancellationToken)
    {
        // Of parallel requests one inserts, and the others wait here until it is committed.
        await using var insert = database.CreateCommand("""
            INSERT INTO invoices (api_key, request_id, seller_pib, buyer_pib, invoice_number, received_at, decision, decided_at)
            VALUES (@apiKey, @requestId, @sellerPib, @buyerPib, @number, @receivedAt, @decision, @decidedAt)
            ON CONFLICT DO NOTHING
            RETURNING sales_invoice_id
            """);
        insert.Parameters.AddWithValue("apiKey", invoice.ApiKey);
        insert.Parameters.AddWithValue("requestId", invoice.RequestId);
        insert.Parameters.AddWithValue("sellerPib", invoice.Invoice.SellerPib);
        insert.Parameters.AddWithValue("buyerPib", invoice.Invoice.BuyerPib);
        insert.Parameters.AddWithValue("number", invoice.Invoice.Number);
        insert.Parameters.AddWithValue("receivedAt", invoice.ReceivedAt);
        insert.Parameters.AddWithValue("decision", invoice.Decision.ToString());
        insert.Parameters.AddWithValue("decidedAt", invoice.DecidedAt);
        if (await insert.ExecuteScalarAsync(cancellationToken) is long added)
        {
            return (added, null);
        }

        await using var find = database.CreateCommand(
            "SELECT sales_invoice_id, invoice_number, seller_pib, buyer_pib FROM invoices WHERE api_key = @apiKey AND request_id = @requestId");
        find.Parameters.AddWithValue("apiKey", invoice.ApiKey);
        find.Parameters.AddWithValue("requestId", invoice.RequestId);
        await using var reader = await find.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return (null, new Refusal("SimulatorDuplicateInvoiceNumber", $"The seller has already sent an invoice with the number {invoice.Invoice.Number}."));
        }

        // Answering with the id of the first invoice would hide that this one was never received.
        var first = new UblInvoice(reader.GetString(1), reader.GetString(2), reader.GetString(3));
        return first == invoice.Invoice
            ? (reader.GetInt64(0), null)
            : (null, new Refusal("SimulatorRequestIdReused", $"The requestId was already used for the invoice {first.Number}."));
    }

    /// <summary>The invoice, if it was sent with this API key.</summary>
    public async Task<StoredInvoice?> FindAsync(string apiKey, long salesInvoiceId, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(
            $"SELECT {Columns} FROM invoices WHERE sales_invoice_id = @id AND api_key = @apiKey");
        command.Parameters.AddWithValue("id", salesInvoiceId);
        command.Parameters.AddWithValue("apiKey", apiKey);
        return (await ReadAsync(command, cancellationToken)).SingleOrDefault();
    }

    /// <summary>What changed from one moment to another for the invoices sent with this API key, oldest first.</summary>
    public async Task<List<StatusChange>> ListChangesAsync(string apiKey, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        // Every invoice has at most two changes, so their ids follow from the id of the invoice.
        await using var command = database.CreateCommand("""
            SELECT event_id, changed_at, status, sales_invoice_id
            FROM (
                SELECT sales_invoice_id * 2 AS event_id, received_at AS changed_at, 'Sent' AS status, sales_invoice_id FROM invoices WHERE api_key = @apiKey
                UNION ALL
                SELECT sales_invoice_id * 2 + 1, decided_at, decision, sales_invoice_id FROM invoices WHERE api_key = @apiKey AND decided_at <= @now) changes
            WHERE changed_at >= @from AND changed_at < @to
            ORDER BY changed_at, event_id
            """);
        command.Parameters.AddWithValue("apiKey", apiKey);
        command.Parameters.AddWithValue("now", clock.GetUtcNow());
        command.Parameters.AddWithValue("from", from);
        command.Parameters.AddWithValue("to", to);

        var changes = new List<StatusChange>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            changes.Add(new StatusChange(
                reader.GetInt64(0), reader.GetFieldValue<DateTimeOffset>(1), Enum.Parse<InvoiceStatus>(reader.GetString(2)), reader.GetInt64(3)));
        }

        return changes;
    }

    /// <summary>The last 100 invoices, newest first, of every sender.</summary>
    public async Task<List<StoredInvoice>> ListAsync(string? sellerPib, string? invoiceNumber, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand($"""
            SELECT {Columns} FROM invoices
            WHERE (@sellerPib::text IS NULL OR seller_pib = @sellerPib) AND (@number::text IS NULL OR invoice_number = @number)
            ORDER BY sales_invoice_id DESC
            LIMIT 100
            """);
        command.Parameters.AddWithValue("sellerPib", (object?)sellerPib ?? DBNull.Value);
        command.Parameters.AddWithValue("number", (object?)invoiceNumber ?? DBNull.Value);
        return await ReadAsync(command, cancellationToken);
    }

    /// <summary>Decides now, unless it is already decided. Returns whether it did.</summary>
    public async Task<bool> DecideAsync(long salesInvoiceId, InvoiceStatus decision, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(
            "UPDATE invoices SET decision = @decision, decided_at = @now WHERE sales_invoice_id = @id AND decided_at > @now");
        command.Parameters.AddWithValue("id", salesInvoiceId);
        command.Parameters.AddWithValue("decision", decision.ToString());
        command.Parameters.AddWithValue("now", clock.GetUtcNow());
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <summary>The invoice of any sender, for the endpoints that control the simulator.</summary>
    public async Task<StoredInvoice?> FindAsync(long salesInvoiceId, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand($"SELECT {Columns} FROM invoices WHERE sales_invoice_id = @id");
        command.Parameters.AddWithValue("id", salesInvoiceId);
        return (await ReadAsync(command, cancellationToken)).SingleOrDefault();
    }

    private async Task<List<StoredInvoice>> ReadAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        command.Parameters.AddWithValue("now", clock.GetUtcNow());
        var invoices = new List<StoredInvoice>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            invoices.Add(new StoredInvoice(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                Enum.Parse<InvoiceStatus>(reader.GetString(5)),
                reader.GetFieldValue<DateTimeOffset>(6),
                reader.GetFieldValue<DateTimeOffset>(7)));
        }

        return invoices;
    }
}
