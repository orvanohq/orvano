# Orvano.Sdk

The Orvano SDK for server side .NET: every `client` and `server` operation a server key or an agent token can call, typed queries on your tables, retries that are safe to make, and one exception family. It needs .NET 10, has no dependency outside the .NET libraries, and works with trimming and Native AOT. MIT licensed.

```bash
dotnet add package Orvano.Sdk --prerelease
```

```csharp
using Orvano.Sdk;

using var orvano = new OrvanoServer(new OrvanoServerOptions
{
    Url = new Uri("https://orvano.example.com"),
    Project = "prj_...",
    ApiKey = Environment.GetEnvironmentVariable("ORVANO_KEY"),
});

var user = await orvano.User.CreateAsync(new CreateUserRequest { Email = "ada@example.com" });
```

Generate typed models for your tables with `orvano types --lang cs --out OrvanoTypes.cs`, then query with `orvano.Db.Table(Tables.Posts)`. The full guide is at https://orvano.dev/docs/sdks/csharp/.

This is a server SDK: it sends a key and holds no user session, so never ship it, or the key, in an app.

## Folders (for contributors)

| Folder | What it holds |
|---|---|
| `Client/` | Hand written: `OrvanoServer` and its options, `HttpTransport` (requests, retries, timeouts), `Validation`, the exceptions |
| `Core/` | Hand written: the seam every generated method calls (`ApiCall`, `ITransport`, `Page<T>`, `OrvanoJson`, `OrvanoUpload` and `OrvanoForm`) |
| `Db/` | Hand written: `OrvanoDb` (`From` on `JsonObject` rows, `Table` typed), `OrvanoTable` and the column classes, `RowInsert` and `RowUpdate`, `RowJson` (the helpers the generated `OrvanoTypes.cs` calls), `OrvanoFileLink` |
| `Generated/` | Written by `tools/Orvano.SdkGen` (target `cs-server`) from `contract/`; never edit it, run `dotnet run --project tools/Orvano.SdkGen -- generate` from the repo root |

Tests: `Orvano.Sdk.Tests` (no server, a fake `HttpMessageHandler`, the generator's fixture output and the types golden) and `Orvano.Sdk.IntegrationTests` (against `tools/Orvano.SdkTestServer`).
