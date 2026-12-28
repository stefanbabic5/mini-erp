using Microsoft.AspNetCore.DataProtection;

namespace MiniErp.Api.Hosting;

/// <summary>
/// The keys of ASP.NET Core Data Protection, which encrypts the API keys of SEF in the database (ADR-0021). They must
/// outlive the process and be shared by all its copies: an API key encrypted with lost keys has to be entered again.
/// </summary>
internal static class EncryptionKeysRegistration
{
    /// <summary>The folder where the keys are. Whoever can read it and the database can read the API keys.</summary>
    private const string KeyDirectorySetting = "DataProtection:KeyDirectory";

    public static WebApplicationBuilder AddEncryptionKeys(this WebApplicationBuilder builder)
    {
        var dataProtection = builder.Services.AddDataProtection().SetApplicationName("mini-erp");

        var directory = builder.Configuration[KeyDirectorySetting];
        if (!string.IsNullOrWhiteSpace(directory))
        {
            dataProtection.PersistKeysToFileSystem(new DirectoryInfo(directory));
        }
        else if (!builder.Environment.IsDevelopment())
        {
            // The default is the user's profile, which a container loses with every new version.
            throw new InvalidOperationException($"{KeyDirectorySetting} is missing: a folder for the encryption keys that survives a new version of the API.");
        }

        return builder;
    }
}
