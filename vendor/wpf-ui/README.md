# Pinned UI runtime

Downloaded from NuGet's HTTPS flat-container API, unmodified DLLs. Offline builds
verify each SHA256 in `dependencies.psd1`. Framework 4.8 uses the net472 WPF UI
assemblies and net462 .NET support assemblies. No analyzers/source generators run.

| Package | Version | Assembly |
| --- | --- | --- |
| WPF-UI | 4.3.0 | Wpf.Ui.dll |
| WPF-UI.Abstractions | 4.3.0 | Wpf.Ui.Abstractions.dll |
| System.Memory | 4.6.3 | System.Memory.dll |
| System.Buffers | 4.6.1 | System.Buffers.dll |
| System.Numerics.Vectors | 4.6.1 | System.Numerics.Vectors.dll |
| System.Runtime.CompilerServices.Unsafe | 6.1.2 | System.Runtime.CompilerServices.Unsafe.dll |

Source: https://github.com/lepoco/wpfui/tree/4.3.0 (package commit
153baadeaf475875a81a4605881ca5c2dbe53972), https://github.com/dotnet/maintenance-packages.
MIT notices: `licenses/WPF-UI-MIT.txt`, `licenses/DotNet-MIT.txt`.

The executable and UI test executables embed these exact bytes. `UiDependencies`
resolves only these six names from executable resources; it does not extract DLLs,
download at runtime, or scan the user's writable configuration directory.
