# Soulseek.NET 10.0.2, our own copy

ORBIT's connection to Soulseek is the [Soulseek.NET](https://github.com/jpdillingham/Soulseek.NET) library by
JP Dillingham. In December 2026 its author hid all versions on NuGet, on purpose, and was
[not sure a new one would follow](https://github.com/jpdillingham/Soulseek.NET/issues/1019). Hidden versions still
download, but that could end. With this copy ORBIT can always be built.

| File | What |
|---|---|
| `soulseek.10.0.2.nupkg` | The package as NuGet.org published and signed it. Unchanged. |
| `soulseek-10.0.2-source.zip` | Its source: `src`, `LICENSE`, `NOTICE` and `README.md` of commit `94fba7d4056796af067e6d7b2a8628099723cd26` (tag 10.0.2), the commit the package names. |
| `LICENSE`, `NOTICE` | GPL-3.0-only with additional terms. |

`nuget.config` in the root sends `Soulseek` to this folder and every other package to NuGet.org.

To move to a newer version: replace the package and the source, check the package with `dotnet nuget verify`, and change
the version in `SLSKDONET.csproj`.
