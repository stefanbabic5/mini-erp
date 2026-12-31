using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace MiniErp.DemoData;

/// <summary>A request that the API did not accept.</summary>
internal sealed class DemoDataException(string message) : Exception(message);

/// <summary>A record of master data that the examples use, whether the program created it or found it.</summary>
/// <param name="Fault">Why the API would refuse an order with it: "is blocked", "is incomplete" or null.</param>
/// <param name="ExemptionReasonId">Only for an exempt item.</param>
internal sealed record MasterRecord(Guid Id, string? Fault, Guid? ExemptionReasonId = null);

/// <summary>
/// Writes the data of a demo company through the API, each step as the user whose job it is. It adds what is
/// missing and changes nothing that is there, so it can run again.
/// </summary>
/// <param name="clientOf">Gives a client that is logged in as the user, for example <c>alfa.sales</c>.</param>
internal sealed class DemoDataWriter(Func<string, HttpClient> clientOf, TextWriter output)
{
    private const string Orders = "api/sales/orders";
    private const string CompanyInformation = "api/platform/company";
    private const string ExemptionReason = "PDV-RS-DEMO";

    public async Task WriteAsync(DemoCompany company, CancellationToken cancellationToken)
    {
        using var admin = clientOf($"{company.UserPrefix}.admin");
        using var sales = clientOf($"{company.UserPrefix}.sales");
        using var warehouse = clientOf($"{company.UserPrefix}.warehouse");
        using var finance = clientOf($"{company.UserPrefix}.finance");

        await WriteCompanyAsync(admin, company, cancellationToken);

        var units = await AddMissingAsync(warehouse, "api/catalog/units-of-measure", "unitsOfMeasure", "code",
        [
            ("PCS", new { code = "PCS", officialCode = "H87" }),
            ("KG", new { code = "KG", officialCode = "KGM" }),
            ("M", new { code = "M", officialCode = "MTR" }),
        ], cancellationToken);
        var reasons = await AddMissingAsync(finance, "api/catalog/vat-exemption-reasons", "vatExemptionReasons", "code",
        [
            (ExemptionReason, new { code = ExemptionReason, category = "E", textSr = "Oslobođeno PDV-a (demo podatak)", textEn = "Exempt from VAT (demo data)" }),
        ], cancellationToken);
        var terms = await AddMissingAsync(finance, "api/sales/payment-terms", "paymentTerms", "code",
        [
            ("NET15", new { code = "NET15", name = "15 days", dueDays = 15 }),
            ("NET30", new { code = "NET30", name = "30 days", dueDays = 30 }),
        ], cancellationToken);

        var customers = await AddMissingAsync(sales, "api/sales/customers", "customers", "taxId",
            company.Customers.Select(customer => (customer.TaxId, (object)new
            {
                customer.Name,
                customer.TaxId,
                customer.RegistrationNo,
                customer.Address,
                customer.PostalCode,
                customer.City,
                customer.Language,
                paymentTermsId = customer.PaymentTerms is null ? (Guid?)null : terms[customer.PaymentTerms].Id,
            })), cancellationToken);
        var items = await AddMissingAsync(warehouse, "api/catalog/items", "items", "sku",
            company.Items.Select(item => (item.Sku, (object)new
            {
                item.Sku,
                item.Name,
                item.UnitPrice,
                item.VatRate,
                unitOfMeasureId = units[item.Unit].Id,
                vatExemptionReasonId = item.VatRate == "Exempt" ? reasons[ExemptionReason].Id : (Guid?)null,
            })), cancellationToken);
        var warehouses = await AddMissingAsync(warehouse, "api/inventory/warehouses", "warehouses", "code",
            [("MAIN", new { code = "MAIN", name = "Main warehouse" })], cancellationToken);

        var main = warehouses["MAIN"];
        if (main.Fault is null)
        {
            await ReceiveStockAsync(warehouse, company, main.Id, items, cancellationToken);
        }

        var obstacle = await FindObstacleAsync(admin, sales, company, main, customers, items, reasons, cancellationToken);
        if (obstacle is null)
        {
            await WriteOrdersAsync(sales, warehouse, finance, company, main.Id, customers, items, cancellationToken);
        }

        await output.WriteLineAsync($"{company.Name}: ready, " + (obstacle is null
            ? $"with {company.Orders.Count} example order(s)."
            : $"but it got no example orders: {obstacle}"));
    }

    private static async Task WriteCompanyAsync(HttpClient admin, DemoCompany company, CancellationToken cancellationToken)
    {
        if (!await ExistsAsync(admin, CompanyInformation, cancellationToken))
        {
            await SendAsync(admin, HttpMethod.Put, CompanyInformation,
                new { company.Name, company.TaxId, company.RegistrationNo, company.Address, company.PostalCode, company.City }, null, cancellationToken);
        }

        // The first account becomes the main one (BR-21).
        const string accounts = "api/platform/company/bank-accounts";
        if ((await ReadAsync(admin, accounts, cancellationToken)).GetProperty("bankAccounts").GetArrayLength() == 0)
        {
            await SendAsync(admin, HttpMethod.Post, accounts, new { bankName = "Demo Banka", accountNo = company.BankAccountNo }, null, cancellationToken);
        }

        // The simulator takes any key, and tells the companies apart by it (ADR-0020).
        const string key = "api/invoicing/e-invoicing-key";
        if (!await ExistsAsync(admin, key, cancellationToken))
        {
            await SendAsync(admin, HttpMethod.Put, key, new { apiKey = $"demo-{company.UserPrefix}" }, null, cancellationToken);
        }
    }

    /// <summary>Creates the records whose key is not in the list yet, and returns all of them by their key.</summary>
    private static async Task<Dictionary<string, MasterRecord>> AddMissingAsync(
        HttpClient client, string path, string list, string key, IEnumerable<(string Key, object Body)> records, CancellationToken cancellationToken)
    {
        var existing = (await ReadAllAsync(client, path, list, cancellationToken))
            .ToDictionary(record => record.GetProperty(key).GetString()!, ToRecord);
        foreach (var record in records.Where(record => !existing.ContainsKey(record.Key)))
        {
            existing[record.Key] = ToRecord((await SendAsync(client, HttpMethod.Post, path, record.Body, null, cancellationToken)).Body);
        }

        return existing;
    }

    private static MasterRecord ToRecord(JsonElement record)
    {
        var isBlocked = record.TryGetProperty("isBlocked", out var blocked) && blocked.GetBoolean();
        Guid? exemptionReasonId = record.TryGetProperty("vatExemptionReasonId", out var reason) && reason.ValueKind != JsonValueKind.Null ? reason.GetGuid() : null;
        return new MasterRecord(IdOf(record), isBlocked ? "is blocked" : IsIncomplete(record) ? "is incomplete" : null, exemptionReasonId);
    }

    /// <summary>A record from before these fields existed or were required (BR-22, BR-23, BR-25). A field the record does not have is not missing.</summary>
    private static bool IsIncomplete(JsonElement record)
    {
        return IsEmpty("postalCode") || IsEmpty("city") || IsEmpty("unitOfMeasureId") || IsEmpty("category")
            || (record.TryGetProperty("vatRate", out var vatRate) && vatRate.GetString() == "Exempt" && IsEmpty("vatExemptionReasonId"));

        bool IsEmpty(string field) =>
            record.TryGetProperty(field, out var value) && (value.ValueKind == JsonValueKind.Null || value.GetString() == string.Empty);
    }

    /// <summary>One receipt for the items that never had stock in the warehouse, so a second run does not receive them twice.</summary>
    private static async Task ReceiveStockAsync(
        HttpClient warehouse, DemoCompany company, Guid warehouseId, Dictionary<string, MasterRecord> items, CancellationToken cancellationToken)
    {
        // An item keeps its balance also when nothing is left of it.
        var received = (await ReadAllAsync(warehouse, "api/inventory/balances", "balances", cancellationToken, $"&warehouseId={warehouseId}"))
            .Select(balance => balance.GetProperty("itemId").GetGuid())
            .ToHashSet();
        var lines = company.Items
            .Where(item => !received.Contains(items[item.Sku].Id))
            .Select(item => new { itemId = items[item.Sku].Id, quantity = item.Stock })
            .ToList();
        if (lines.Count > 0)
        {
            await SendAsync(warehouse, HttpMethod.Post, "api/inventory/receipts", new { warehouseId, lines }, null, cancellationToken);
        }
    }

    /// <summary>
    /// Why the example orders cannot be written, or null. Asked before the first of them, because an order that is
    /// refused halfway stays behind. It covers the usual reasons; any other refusal of the API ends the company with an error.
    /// </summary>
    private static async Task<string?> FindObstacleAsync(
        HttpClient admin, HttpClient sales, DemoCompany company, MasterRecord warehouse,
        Dictionary<string, MasterRecord> customers, Dictionary<string, MasterRecord> items, Dictionary<string, MasterRecord> reasons,
        CancellationToken cancellationToken)
    {
        // Examples between a user's own orders would only confuse.
        if ((await ReadAsync(sales, $"{Orders}?limit=1", cancellationToken)).GetProperty("orders").GetArrayLength() > 0)
        {
            return "it already has orders. If they come from a run that was interrupted, some examples are missing; "
                + "all of them are written only into an empty database.";
        }

        if (IsIncomplete(await ReadAsync(admin, CompanyInformation, cancellationToken)))
        {
            return "the company is incomplete: enter its whole address.";
        }

        if (warehouse.Fault is not null)
        {
            return $"the warehouse MAIN {warehouse.Fault}.";
        }

        if (company.Orders.FirstOrDefault(order => customers[order.CustomerTaxId].Fault is not null) is { } order)
        {
            return $"the customer with PIB {order.CustomerTaxId} {customers[order.CustomerTaxId].Fault}.";
        }

        var available = (await ReadAllAsync(sales, "api/inventory/balances", "balances", cancellationToken, $"&warehouseId={warehouse.Id}"))
            .ToDictionary(balance => balance.GetProperty("itemId").GetGuid(), balance => balance.GetProperty("available").GetDecimal());
        foreach (var needed in company.Orders.SelectMany(order => order.Lines).GroupBy(line => line.Sku, line => line.Quantity))
        {
            var item = items[needed.Key];
            if (item.Fault is not null)
            {
                return $"the item {needed.Key} {item.Fault}.";
            }

            if (reasons.Values.SingleOrDefault(reason => reason.Id == item.ExemptionReasonId)?.Fault is { } fault)
            {
                return $"the VAT exemption reason of {needed.Key} {fault}.";
            }

            if (available.GetValueOrDefault(item.Id) < needed.Sum())
            {
                return $"the warehouse MAIN has too little of {needed.Key}.";
            }
        }

        return null;
    }

    private static async Task WriteOrdersAsync(
        HttpClient sales, HttpClient warehouse, HttpClient finance, DemoCompany company, Guid warehouseId,
        Dictionary<string, MasterRecord> customers, Dictionary<string, MasterRecord> items, CancellationToken cancellationToken)
    {
        foreach (var order in company.Orders)
        {
            // Every change of an order needs the ETag of the one before it, so nobody changes what they have not seen.
            var (created, etag) = await SendAsync(sales, HttpMethod.Post, Orders,
                new { customerId = customers[order.CustomerTaxId].Id, warehouseId }, null, cancellationToken);
            var path = $"{Orders}/{IdOf(created)}";
            foreach (var line in order.Lines)
            {
                (_, etag) = await SendAsync(sales, HttpMethod.Post, $"{path}/lines", new { itemId = items[line.Sku].Id, line.Quantity }, etag, cancellationToken);
            }

            if (order.Stage >= DemoStage.Released)
            {
                await SendAsync(sales, HttpMethod.Post, $"{path}/release", null, etag, cancellationToken);
            }

            if (order.Stage >= DemoStage.Shipped)
            {
                await PostLinesAsync(warehouse, path, "shipments", order, items, cancellationToken);
            }

            if (order.Stage >= DemoStage.Invoiced)
            {
                await PostLinesAsync(finance, path, "invoices", order, items, cancellationToken);
            }
        }
    }

    /// <summary>Posts a shipment, or an invoice for what was shipped: both name the lines of the order with a quantity.</summary>
    private static async Task PostLinesAsync(
        HttpClient client, string orderPath, string document, DemoOrder order, Dictionary<string, MasterRecord> items, CancellationToken cancellationToken)
    {
        var (current, etag) = await SendAsync(client, HttpMethod.Get, orderPath, null, null, cancellationToken);
        var lineIds = current.GetProperty("lines").EnumerateArray().ToDictionary(line => line.GetProperty("itemId").GetGuid(), IdOf);
        var lines = order.Lines.Select(line => new { salesOrderLineId = lineIds[items[line.Sku].Id], quantity = line.ToShip ?? line.Quantity });

        await SendAsync(client, HttpMethod.Post, $"{orderPath}/{document}", new { lines }, etag, cancellationToken);
    }

    private static Guid IdOf(JsonElement record) => record.GetProperty("id").GetGuid();

    private static async Task<bool> ExistsAsync(HttpClient client, string path, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(path, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        await ThrowIfRefusedAsync(response, cancellationToken);
        return true;
    }

    private static async Task<List<JsonElement>> ReadAllAsync(HttpClient client, string path, string list, CancellationToken cancellationToken, string filter = "")
    {
        var records = new List<JsonElement>();
        JsonElement page;
        do
        {
            page = await ReadAsync(client, $"{path}?skip={records.Count}&take=100{filter}", cancellationToken);
            records.AddRange(page.GetProperty(list).EnumerateArray());
        }
        while (page.GetProperty(list).GetArrayLength() > 0 && records.Count < page.GetProperty("total").GetInt32());

        return records;
    }

    private static async Task<JsonElement> ReadAsync(HttpClient client, string path, CancellationToken cancellationToken) =>
        (await SendAsync(client, HttpMethod.Get, path, null, null, cancellationToken)).Body;

    private static async Task<(JsonElement Body, string? ETag)> SendAsync(
        HttpClient client, HttpMethod method, string path, object? body, string? etag, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        if (etag is not null)
        {
            request.Headers.Add("If-Match", etag);
        }

        using var response = await client.SendAsync(request, cancellationToken);
        await ThrowIfRefusedAsync(response, cancellationToken);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken), response.Headers.ETag?.ToString());
    }

    private static async Task ThrowIfRefusedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            var request = response.RequestMessage!;
            throw new DemoDataException(
                $"{request.Method} {request.RequestUri!.AbsolutePath} answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(cancellationToken)}");
        }
    }
}
