# Release Build

When asked to **"build new release"**, run the self-contained single-file Windows x64 Release publish for the Desktop app:

```powershell
dotnet publish apps\Desktop -c Release -r win-x64 -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true --self-contained true -p:DebugType=None -p:DebugSymbols=false
```

This overwrites:

`apps\Desktop\bin\Release\net10.0\win-x64\publish\DuplicateVideoRemover.Desktop.exe`

> **Note:** If NuGet restore is blocked in a sandboxed environment and packages are already restored, pass `--no-restore`.
