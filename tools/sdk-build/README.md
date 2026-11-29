# SDK-style build (no Visual Studio)

The upstream project is an old-style csproj. This one builds the same sources with the .NET SDK:

```
cd tools/sdk-build
dotnet build -c Release
```

Output: `bin/Release/net462/`. Copy it into the plugin's folder under `%APPDATA%\Playnite\Extensions\` while Playnite is closed.
