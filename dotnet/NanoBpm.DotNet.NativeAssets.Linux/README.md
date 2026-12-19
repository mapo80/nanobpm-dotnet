# NanoBpm.DotNet.NativeAssets.Linux

**Native Linux worker for [NanoBpm.DotNet](https://github.com/mapo80/nanobpm-dotnet).**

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
<PackageReference Include="NanoBpm.DotNet.NativeAssets.Linux" Version="0.1.0"
    Condition="$([MSBuild]::IsOSPlatform('Linux'))" />
```

## Notes

The worker is a single Rust executable built against glibc; run `ldd nanobpm_worker` to list the shared
libraries a given build needs. Alpine (musl) is not packaged: build the worker yourself and point
`BpmEngineOptions.WorkerPath` (or `NANOBPM_WORKER_PATH`) at it.

## Architectures

| Runtime Identifier | Architecture |
|---|---|
| `linux-x64` | x86_64 (glibc) |
| `linux-arm64` | ARM64 (glibc) |

## License

Apache-2.0 (NanoBpm.DotNet). The engine is under the licenses in `licenses/`.
