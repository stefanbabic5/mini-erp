namespace MiniErp.DemoData;

/// <summary>What one company gets. Prices and quantities are written as the API takes them.</summary>
internal sealed record DemoCompany(
    string UserPrefix,
    string Name,
    string TaxId,
    string RegistrationNo,
    string Address,
    string PostalCode,
    string City,
    string BankAccountNo,
    IReadOnlyList<DemoCustomer> Customers,
    IReadOnlyList<DemoItem> Items,
    IReadOnlyList<DemoOrder> Orders)
{
    // Everything here is invented. The tax ids start with 999, far above the numbers given out so far, and
    // have a valid check digit (BR-15), so they pass the API's check without belonging to a real company.

    /// <summary>The company to work in: an order in every state of the normal flow.</summary>
    public static readonly DemoCompany Alfa = new(
        "alfa", "Alfa Alati d.o.o.", "999000017", "99000001", "Industrijska 12", "11000", "Beograd", "999-1-51",
        [
            new("Gradnja Plus d.o.o.", "999000025", "99000011", "Cara Dušana 45", "21000", "Novi Sad", "sr", "NET30"),
            new("Stolarija Hrast d.o.o.", "999000033", "99000012", "Kralja Petra 8", "34000", "Kragujevac", "sr", "NET15"),
            new("Metal Servis d.o.o.", "999000041", "99000013", "Vojvode Mišića 101", "18000", "Niš", "sr", "NET30"),
            new("Danube Trading d.o.o.", "999000050", "99000014", "Dunavska 3", "11000", "Beograd", "en", "NET15"),
            new("Zanatska Radnja Kovač d.o.o.", "999000068", "99000015", "Glavna 27", "24000", "Subotica", "sr", null),
        ],
        [
            new("BOLT-M8", "Hex bolt M8 x 40", 18.50m, "Standard", "PCS", 5000m),
            new("NUT-M8", "Hex nut M8", 6.20m, "Standard", "PCS", 5000m),
            new("SCREW-450", "Wood screw 4.5 x 50", 4.90m, "Standard", "PCS", 10000m),
            new("DRILL-18V", "Cordless drill 18 V", 14990m, "Standard", "PCS", 25m),
            new("SAW-190", "Circular saw 190 mm", 18750m, "Standard", "PCS", 12m),
            new("CABLE-3X15", "Cable 3 x 1.5 mm2", 145m, "Standard", "M", 800m),
            new("NAIL-70", "Nails 70 mm", 320m, "Standard", "KG", 150.5m),
            new("BOOK-WOOD", "Handbook: working with wood", 1890m, "Reduced", "PCS", 40m),
            new("PELLET-15", "Wood pellets, bag of 15 kg", 690m, "Reduced", "PCS", 300m),
            new("COURSE-SAFE", "Safety training, printed course", 5000m, "Exempt", "PCS", 100m),
        ],
        [
            new("999000025", DemoStage.Invoiced, new("DRILL-18V", 2m), new("BOOK-WOOD", 3m)),
            new("999000033", DemoStage.Shipped, new("SCREW-450", 2000m), new("PELLET-15", 20m)),
            new("999000041", DemoStage.Shipped, new("BOLT-M8", 1000m, ToShip: 600m), new("NUT-M8", 1000m)),
            new("999000050", DemoStage.Released, new("CABLE-3X15", 120.5m), new("NAIL-70", 12.5m)),
            new("999000068", DemoStage.Draft, new("SAW-190", 1m), new("COURSE-SAFE", 2m)),
        ]);

    /// <summary>
    /// The other company, only as large as it takes to see that the two are separate: an item with the same SKU
    /// as one of Alfa's, and an order with the same number.
    /// </summary>
    public static readonly DemoCompany Beta = new(
        "beta", "Beta Papir d.o.o.", "999000076", "99000002", "Bulevar Oslobođenja 60", "21000", "Novi Sad", "999-2-48",
        [
            new("Knjižara Centar d.o.o.", "999000084", "99000021", "Trg Slobode 2", "21000", "Novi Sad", "sr", "NET15"),
        ],
        [
            new("PAPER-A4", "Copy paper A4, 500 sheets", 520m, "Standard", "PCS", 600m),
            new("BOOK-WOOD", "Notebook with a wooden cover", 950m, "Standard", "PCS", 80m),
        ],
        [
            new("999000084", DemoStage.Draft, new("PAPER-A4", 50m), new("BOOK-WOOD", 10m)),
        ]);
}

/// <summary>A customer without payment terms pays on the day of the invoice (BR-20).</summary>
internal sealed record DemoCustomer(
    string Name, string TaxId, string RegistrationNo, string Address, string PostalCode, string City, string Language, string? PaymentTerms);

internal sealed record DemoItem(string Sku, string Name, decimal UnitPrice, string VatRate, string Unit, decimal Stock);

/// <summary>How far an order is taken. Each stage includes the ones before it.</summary>
internal enum DemoStage
{
    Draft,
    Released,
    Shipped,
    Invoiced,
}

internal sealed record DemoOrder(string CustomerTaxId, DemoStage Stage, params DemoOrderLine[] Lines);

/// <summary>Without <paramref name="ToShip"/> the whole quantity is shipped.</summary>
internal sealed record DemoOrderLine(string Sku, decimal Quantity, decimal? ToShip = null);
