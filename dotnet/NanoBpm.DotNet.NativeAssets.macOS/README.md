# NanoBpm.DotNet.NativeAssets.macOS

**Native macOS worker for [NanoBpm.DotNet](https://github.com/mapo80/nanobpm-dotnet).**

This package contains `nanobpm_worker`, the process in which NanoBpm.DotNet runs the nano-bpm BPMN engine
(Rust). The library talks to it over stdin/stdout pipes; no native code is loaded into your .NET
process, so a crash in the engine only ever ends the worker, which the library restarts from its
journal.

The worker ships under `runtimes/<rid>/native/`; NuGet copies it to your build output and the
package's `.targets` keep it usable. Third-party licenses are in the package's `licenses/` folder.

## Installation

Add it next to the managed package:

```xml
<PackageReference Include="NanoBpm.DotNet" Version="0.1.0" />
<PackageReference Include="NanoBpm.DotNet.NativeAssets.macOS" Version="0.1.0"
    Condition="$([MSBuild]::IsOSPlatform('OSX'))" />
```

## Notes

The worker is a single Rust executable with no dependencies beyond the system libraries. If
Gatekeeper quarantines a copied binary, clear it with `xattr -d com.apple.quarantine nanobpm_worker`.

## Architectures

| Runtime Identifier | Architecture |
|---|---|
| `osx-arm64` | Apple silicon |
| `osx-x64` | Intel |

## License

Apache-2.0 (NanoBpm.DotNet). The engine is under the licenses in `licenses/`.
