# TFM.Imaging

Fast, pure managed image decoding for JPEG, PNG, GIF, TIFF and WebP, with EXIF, built for PDF output and Blazor WebAssembly.

## Install

```
dotnet add package TFM.Imaging
```

Published to GitHub Packages under the `twofatmonkeys` organisation, so the feed must be
configured and authenticated. See [docs/publishing.md](docs/publishing.md).

## Target frameworks

`net8.0` and `net10.0`.

## Usage

```csharp
builder.Services.AddImaging(builder.Configuration);
```

```json
{
  "TFM": {
    "Imaging": {
      "BaseAddress": "https://api.example.com/v1",
      "ApiKey": "..."
    }
  }
}
```

Then depend on the interface:

```csharp
public sealed class Consumer(IImagingClient client)
{
    public Task DoWorkAsync(CancellationToken cancellationToken) => throw new NotImplementedException();
}
```

> The sample client copied from the scaffold is a working reference implementation, not the real
> package. Replace it, then rewrite this section to describe what TFM.Imaging actually does.

## Documentation

- [docs/conventions.md](docs/conventions.md) - layout, naming, project properties
- [docs/versioning.md](docs/versioning.md) - the `MAJOR.YY.DDD.N` schema
- [docs/publishing.md](docs/publishing.md) - feeds, credentials, releases

## Licence

MIT. See [LICENSE.txt](LICENSE.txt).