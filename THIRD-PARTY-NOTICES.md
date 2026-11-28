# Third-party notices

## Material Color Utilities — scalar color mathematics

Copyright 2021 Google LLC.

Source: https://github.com/material-foundation/material-color-utilities/blob/main/typescript/utils/color_utils.ts

License: Apache License, Version 2.0; full text in `licenses/Apache-2.0.txt`.

`src/core/MaterialColorMath.cs` adapts the sRGB linearization/delinearization and
L*/Y conversion functions to .NET Framework-compatible C#. Bounds checking and
names were changed. No full HCT quantizer, C# package, Rust binary, or source
generator is included. Wallpaper extraction/ranking and semantic palette
assembly in `WallpaperAppearance.cs` are CloverStart's own implementation.

## Design references (no copied source)

- Matugen: https://github.com/InioX/matugen — wallpaper-derived semantic palettes.
- Dusky merged PR #359: https://github.com/dusklinux/dusky/pull/359 — achromatic
  input uses neutral colors without overwriting the saved scheme.
- pywal PR #543 (not merged): https://github.com/dylanaraps/pywal/pull/543 —
  foreground/background pairs must also be checked in selected states.
- WinUI issue #5707 (open): https://github.com/microsoft/microsoft-ui-xaml/issues/5707
  — backdrop fallback must preserve foreground contrast.

These references are not runtime dependencies. No GPL-licensed source from
Matugen has been incorporated.

## Launcher identity design references (no copied source)

- Flow Launcher v2.1.4 `Programs/Win32.cs`: target/argument grouping and Start
  Menu source priority. https://github.com/Flow-Launcher/Flow.Launcher/tree/v2.1.4
- Playnite 10.64 `PlayniteSDK/Models/GameAction.cs`: named launch actions with
  separate executable, arguments and working directory.
  https://github.com/JosefNemec/Playnite/tree/10.64

Both are MIT projects. CloverStart implements its own conservative .NET
Framework identity rules; neither plugin nor SDK is added as a dependency.
Arguments remain case-sensitive and working directory, show mode and elevation
are preserved. Embedded-certificate equality is association evidence only, not
a claim of Authenticode trust or file safety.

## WPF UI runtime

WPF-UI / WPF-UI.Abstractions 4.3.0, https://github.com/lepoco/wpfui/tree/4.3.0.
Copyright Leszek Pomianowski and WPF UI Contributors. MIT; full notice in
`licenses/WPF-UI-MIT.txt`. Unmodified net472 DLLs provide window, title bar,
navigation and in-window confirmation components.

System.Memory 4.6.3, System.Buffers 4.6.1, System.Numerics.Vectors 4.6.1,
System.Runtime.CompilerServices.Unsafe 6.1.2 are Microsoft/.NET runtime support
packages. MIT, `licenses/DotNet-MIT.txt`. Exact package versions, assembly hashes
and provenance in `vendor/wpf-ui/README.md` and `dependencies.psd1`.

All six DLLs and notices are embedded in the single executable; `--licenses`
displays the included licenses. Builds and UI tests verify pinned DLL SHA256.
