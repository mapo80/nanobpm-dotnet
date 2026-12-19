# NanoBpm.DotNet.NativeAssets.Windows

**Native Windows worker for [NanoBpm.DotNet](https://github.com/mapo80/nanobpm-dotnet).**

This package contains `nanobpm_worker.exe`, the process in which NanoBpm.DotNet runs the nano-bpm BPMN engine
(Rust). The library talks to it over stdin/stdout pipes; no native code is loaded into your .NET
process, so a crash in the engine only ever ends the worker, which the library restarts from its
journal.

The worker ships under `runtimes/<rid>/native/`; NuGet copies it to your build output and the
package's `.targets` keep it usable. Third-party licenses are in the package's `licenses/` folder.

## Installation

Add it next to the managed package:

```xml
<PackageReference Include="NanoBpm.DotNet" Version="0.1.0" />
<PackageReference Include="NanoBpm.DotNet.NativeAssets.Windows" Version="0.1.0"
    Condition="$([MSBuild]::IsOSPlatform('Windows'))" />
```

## Notes

The worker is a single Rust executable with no dependencies beyond the system libraries. For
.NET Framework applications the package's `.targets` copy the worker next to the application.

## Architectures

| Runtime Identifier | Architecture |
|---|---|
| `win-x64` | x64 |
| `win-arm64` | ARM64 |

## License

Apache-2.0 (NanoBpm.DotNet). The engine is under the licenses in `licenses/`.
