# Our programs in containers, one target for each (ADR-0034). compose.app.yaml builds and starts them.

# .NET SDK: MIT; Alpine Linux: its packages have licences of their own, mostly MIT and GPL-2.0
FROM mcr.microsoft.com/dotnet/sdk:10.0.405-alpine3.25 AS build
WORKDIR /repo
COPY . .
# The packages stay in a cache of the builder, so a changed line of code does not download them again.
RUN --mount=type=cache,target=/root/.nuget/packages \
    for program in Migrator Api EInvoiceSimulator Web DemoData; do \
      dotnet publish "src/MiniErp.$program" --configuration Release --output "/out/$program" -p:UseAppHost=false || exit 1; \
    done

# ASP.NET Core runtime: MIT; Alpine Linux as above. "extra" has the time zones and languages that the API needs.
FROM mcr.microsoft.com/dotnet/aspnet:10.0.16-alpine3.25-extra AS runtime
WORKDIR /app

FROM runtime AS migrator
COPY --from=build /out/Migrator .
USER $APP_UID
ENTRYPOINT ["dotnet", "MiniErp.Migrator.dll"]

FROM runtime AS api
COPY --from=build /out/Api .
# A new volume takes over the owner of the folder it is mounted on.
RUN mkdir /keys && chown "$APP_UID" /keys && chmod 700 /keys
USER $APP_UID
ENTRYPOINT ["dotnet", "MiniErp.Api.dll"]

FROM runtime AS e-invoice-simulator
COPY --from=build /out/EInvoiceSimulator .
USER $APP_UID
ENTRYPOINT ["dotnet", "MiniErp.EInvoiceSimulator.dll"]

FROM runtime AS web
COPY --from=build /out/Web .
USER $APP_UID
ENTRYPOINT ["dotnet", "MiniErp.Web.dll"]

FROM runtime AS demo-data
COPY --from=build /out/DemoData .
USER $APP_UID
ENTRYPOINT ["dotnet", "MiniErp.DemoData.dll"]
