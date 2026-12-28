using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using MiniErp.Platform.Companies;
using PeachImage;
using Shouldly;

namespace MiniErp.IntegrationTests;

/// <summary>
/// <c>/api/platform/company/logo</c>: the picture printed on the company's documents. It is part of the company, so
/// it has the company's ETag. How it is printed: <c>InvoicePdfTests</c>.
/// </summary>
public class CompanyLogoTests(ApiFactory api)
{
    private const string CompanyUrl = "/api/platform/company";
    private const string Url = "/api/platform/company/logo";

    private static readonly object Details = new { name = "Alfa d.o.o.", taxId = "100002887", registrationNo = "07023014", address = "Bulevar 1", postalCode = "11000", city = "Beograd" };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Admin_uploads_replaces_and_removes_the_logo()
    {
        var (admin, etag) = await EnterCompanyAsync(Guid.NewGuid());
        using var _ = admin;
        (await admin.GetAsync(Url, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await HasLogoAsync(admin)).ShouldBeFalse();
        var first = Picture(40, 20);
        var second = Picture(30, 30);

        var uploaded = await SendAsync(admin, HttpMethod.Put, etag, first);
        uploaded.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await ShouldHaveLogoAsync(admin, first);
        (await HasLogoAsync(admin)).ShouldBeTrue();

        var replaced = await SendAsync(admin, HttpMethod.Put, uploaded.Headers.ETag!.Tag, second);
        replaced.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await ShouldHaveLogoAsync(admin, second);

        var removed = await SendAsync(admin, HttpMethod.Delete, replaced.Headers.ETag!.Tag);
        removed.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await admin.GetAsync(Url, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await HasLogoAsync(admin)).ShouldBeFalse();
        (await SendAsync(admin, HttpMethod.Delete, removed.Headers.ETag!.Tag)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Changing_the_company_keeps_its_logo()
    {
        var (admin, etag) = await EnterCompanyAsync(Guid.NewGuid());
        using var _ = admin;
        var logo = Picture(40, 20);
        etag = (await SendAsync(admin, HttpMethod.Put, etag, logo)).Headers.ETag!.Tag;

        var request = new HttpRequestMessage(HttpMethod.Put, CompanyUrl) { Content = JsonContent.Create(Details) };
        request.Headers.IfMatch.Add(new EntityTagHeaderValue(etag));
        (await admin.SendAsync(request, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        await ShouldHaveLogoAsync(admin, logo);
    }

    public static TheoryData<string, byte[]> RefusedFiles => new()
    {
        { "empty", [] },
        { "not a picture", "<svg></svg>"u8.ToArray() },
        { "another format", Picture(40, 20, "jpeg") },
        { "cut off", Picture(200, 200)[..^40] },
        { "too wide", Picture(2001, 1) },
        { "too high", Picture(1, 2001) },
        { "over 1 MB", Noise(700, 700) },
        { "impossible chunk length", WithImpossibleHeaderLength(Picture(40, 20)) },
    };

    [Theory]
    [MemberData(nameof(RefusedFiles))]
    public async Task A_file_that_cannot_be_printed_answers_400_and_keeps_the_old_logo(string reason, byte[] file)
    {
        var (admin, etag) = await EnterCompanyAsync(Guid.NewGuid());
        using var _ = admin;
        var logo = Picture(40, 20);
        etag = (await SendAsync(admin, HttpMethod.Put, etag, logo)).Headers.ETag!.Tag;

        var response = await SendAsync(admin, HttpMethod.Put, etag, file);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, reason);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("errors").EnumerateObject().Select(error => error.Name).ShouldBe(["logo"]);
        await ShouldHaveLogoAsync(admin, logo);
    }

    [Fact]
    public async Task The_largest_allowed_picture_is_accepted()
    {
        var (admin, etag) = await EnterCompanyAsync(Guid.NewGuid());
        using var _ = admin;

        (await SendAsync(admin, HttpMethod.Put, etag, Picture(2000, 2000))).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    /// <summary>
    /// A PNG can carry texts and a colour profile. They can be damaged, or so packed that a file under 1 MB takes
    /// gigabytes when it is read: here 15 parts of 60 MB. Only the picture is kept, so neither the upload nor any
    /// printing of an invoice reads them.
    /// </summary>
    [Theory]
    [InlineData("zTXt")]
    [InlineData("iCCP")]
    public async Task Only_the_picture_is_kept_and_what_is_hidden_in_the_file_is_never_unpacked(string chunk)
    {
        var (admin, etag) = await EnterCompanyAsync(Guid.NewGuid());
        using var _ = admin;
        using var packed = new MemoryStream();
        using (var zlib = new ZLibStream(packed, CompressionLevel.SmallestSize))
        {
            zlib.Write(new byte[60 * 1024 * 1024]);
        }

        var picture = Picture(40, 20);
        var file = picture;
        for (var i = 0; i < 15; i++)
        {
            file = WithChunk(file, chunk, [(byte)'x', 0, 0, .. packed.ToArray()]);
        }

        file.Length.ShouldBeLessThan(1024 * 1024);
        var before = GC.GetTotalAllocatedBytes();

        (await SendAsync(admin, HttpMethod.Put, etag, file)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        // The whole process is measured, with the tests that run at the same time. Unpacking takes over 4 GB.
        (GC.GetTotalAllocatedBytes() - before).ShouldBeLessThan(3L * 1024 * 1024 * 1024);
        await ShouldHaveLogoAsync(admin, picture);
        (await admin.GetByteArrayAsync(Url, Ct)).AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(chunk)).ShouldBe(-1);
    }

    /// <summary>
    /// Called directly: the test server has no size limit of its own, while Kestrel throws on the first read of a
    /// body over its limit.
    /// </summary>
    [Fact]
    public async Task A_body_that_says_it_is_too_large_is_refused_without_reading_it()
    {
        await using var body = new MemoryStream(Picture(40, 20));
        var request = new DefaultHttpContext().Request;
        request.Body = body;
        request.ContentLength = 31 * 1024 * 1024;

        (await CompanyLogo.ReadAsync(request, Ct)).ShouldBeNull();

        body.Position.ShouldBe(0);
    }

    [Fact]
    public async Task A_content_type_other_than_png_answers_415()
    {
        var (admin, etag) = await EnterCompanyAsync(Guid.NewGuid());
        using var _ = admin;

        (await SendAsync(admin, HttpMethod.Put, etag, Picture(40, 20), "image/jpeg")).StatusCode.ShouldBe(HttpStatusCode.UnsupportedMediaType);
    }

    [Fact]
    public async Task A_change_with_a_stale_etag_answers_412_and_without_one_428()
    {
        var (admin, staleETag) = await EnterCompanyAsync(Guid.NewGuid());
        using var _ = admin;
        var logo = Picture(40, 20);
        (await SendAsync(admin, HttpMethod.Put, staleETag, logo)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await SendAsync(admin, HttpMethod.Put, staleETag, Picture(30, 30))).StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
        (await SendAsync(admin, HttpMethod.Put, null, Picture(30, 30))).StatusCode.ShouldBe(HttpStatusCode.PreconditionRequired);
        (await SendAsync(admin, HttpMethod.Delete, staleETag)).StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
        (await SendAsync(admin, HttpMethod.Delete, null)).StatusCode.ShouldBe(HttpStatusCode.PreconditionRequired);

        await ShouldHaveLogoAsync(admin, logo);
    }

    [Fact]
    public async Task Without_a_company_there_is_nothing_to_put_a_logo_on()
    {
        using var admin = api.CreateClientFor(Guid.NewGuid(), "Admin");

        (await admin.GetAsync(Url, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await SendAsync(admin, HttpMethod.Put, "\"1\"", Picture(40, 20))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await SendAsync(admin, HttpMethod.Delete, "\"1\"")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("Sales")]
    [InlineData("Warehouse")]
    [InlineData("Finance")]
    public async Task Other_roles_read_the_logo_but_only_an_admin_changes_it(string role)
    {
        var tenant = Guid.NewGuid();
        var (admin, etag) = await EnterCompanyAsync(tenant);
        using var _ = admin;
        var logo = Picture(40, 20);
        etag = (await SendAsync(admin, HttpMethod.Put, etag, logo)).Headers.ETag!.Tag;
        using var client = api.CreateClientFor(tenant, role);

        (await SendAsync(client, HttpMethod.Put, etag, Picture(30, 30))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await SendAsync(client, HttpMethod.Delete, etag)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        await ShouldHaveLogoAsync(client, logo);
    }

    [Fact]
    public async Task BR13_another_tenants_logo_is_not_seen_changed_or_removed()
    {
        var (alfa, alfaETag) = await EnterCompanyAsync(Guid.NewGuid());
        var (beta, betaETag) = await EnterCompanyAsync(Guid.NewGuid());
        using var _ = alfa;
        using var __ = beta;
        var logo = Picture(40, 20);
        (await SendAsync(alfa, HttpMethod.Put, alfaETag, logo)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await beta.GetAsync(Url, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await SendAsync(beta, HttpMethod.Delete, betaETag)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await SendAsync(beta, HttpMethod.Put, betaETag, Picture(30, 30))).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        await ShouldHaveLogoAsync(alfa, logo);
    }

    /// <summary>A picture whose left half is another colour than the right one.</summary>
    internal static byte[] Picture(int width, int height, string format = "png")
    {
        using var image = Image.Create(width, height, PixelFormat.Rgb24);
        for (var y = 0; y < height; y++)
        {
            image.GetRowSpan(y)[..(width / 2 * 3)].Fill(200);
        }

        return Save(image, format);
    }

    /// <summary>The PNG with one more chunk after its header (8 bytes of signature, 25 of the IHDR chunk).</summary>
    private static byte[] WithChunk(byte[] png, string type, byte[] data)
    {
        byte[] typeAndData = [.. System.Text.Encoding.ASCII.GetBytes(type), .. data];
        var length = new byte[4];
        var checksum = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        BinaryPrimitives.WriteUInt32BigEndian(checksum, Crc32.HashToUInt32(typeAndData));
        return [.. png[..33], .. length, .. typeAndData, .. checksum, .. png[33..]];
    }

    private static byte[] WithImpossibleHeaderLength(byte[] png) => [.. png[..8], 0xFF, 0xFF, 0xFF, 0xFF, .. png[12..]];

    /// <summary>Random pixels do not compress, so the file is as large as the picture.</summary>
    private static byte[] Noise(int width, int height)
    {
        using var image = Image.Create(width, height, PixelFormat.Rgb24);
        new Random(1).NextBytes(image.GetPixelSpan());
        return Save(image, "png");
    }

    private static byte[] Save(Image image, string format)
    {
        using var file = new MemoryStream();
        image.Save(file, format);
        return file.ToArray();
    }

    private async Task<(HttpClient Admin, string ETag)> EnterCompanyAsync(Guid tenant)
    {
        var admin = api.CreateClientFor(tenant, "Admin");
        var response = await admin.PutAsJsonAsync(CompanyUrl, Details, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (admin, response.Headers.ETag!.Tag);
    }

    private static Task<HttpResponseMessage> SendAsync(
        HttpClient client, HttpMethod method, string? etag, byte[]? file = null, string contentType = "image/png")
    {
        var request = new HttpRequestMessage(method, Url);
        if (file is not null)
        {
            request.Content = new ByteArrayContent(file);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        }

        if (etag is not null)
        {
            request.Headers.IfMatch.Add(new EntityTagHeaderValue(etag));
        }

        return client.SendAsync(request, Ct);
    }

    private static async Task ShouldHaveLogoAsync(HttpClient client, byte[] logo)
    {
        var response = await client.GetAsync(Url, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("image/png");
        response.Headers.ETag.ShouldBe((await client.GetAsync(CompanyUrl, Ct)).Headers.ETag);
        using var stored = Image.Load(await response.Content.ReadAsByteArrayAsync(Ct));
        using var expected = Image.Load(logo);
        (stored.Width, stored.Height).ShouldBe((expected.Width, expected.Height));
        stored.GetPixelSpan().SequenceEqual(expected.GetPixelSpan()).ShouldBeTrue("the picture itself does not change");
    }

    private static async Task<bool> HasLogoAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<JsonElement>(CompanyUrl, Ct)).GetProperty("hasLogo").GetBoolean();
}
