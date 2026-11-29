# SDK-style build (no Visual Studio)

The upstream project is an old-style csproj. This one builds the same sources with the .NET SDK:

```
cd tools/sdk-build
dotnet build -c Release
```

Output: `bin/Release/net462/`. Copy it into `%APPDATA%\Playnitextensions\<plugin folder>\` while Playnite is closed.
