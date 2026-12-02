# Third-Party Notices

Stavefall includes or depends on the following third-party open-source packages and font assets. All runtime dependencies have been verified for `win-x64` and `win-arm64` compatibility and permissive open-source licensing.

---

## 1. Runtime NuGet Dependencies (`Stavefall.App`, `Stavefall.Core`, `Stavefall.Midi`)

The following 21 packages appear in `src/Stavefall.App/obj/project.assets.json` (`net10.0/win-x64` and `net10.0/win-arm64`). Only the `Win32` native assets matching the target architecture (`av_libglesv2.dll`, `libSkiaSharp.dll`, `libHarfBuzzSharp.dll`) are included in Windows builds; `Stavefall.Core` and `Stavefall.Midi` contain zero native dependencies (`Melanchall.DryWetMidi.Nativeless` is pure managed IL).

| Package | Version | License | Copyright / Author | Project URL |
|---|---|---|---|---|
| `Avalonia` | 11.3.12 | MIT | Copyright 2013-2026 © The AvaloniaUI Project | https://avaloniaui.net/ |
| `Avalonia.Angle.Windows.Natives` | 2.1.25547.20250602 | BSD-3-Clause | Copyright 2018 The ANGLE Project Authors / Copyright 2013-2025 © The AvaloniaUI Project | https://avaloniaui.net/ |
| `Avalonia.BuildServices` | 11.3.2 | MIT | Copyright 2023-2025 © The AvaloniaUI Project | https://avaloniaui.net/ |
| `Avalonia.Fonts.Inter` | 11.3.12 | MIT (package) / SIL OFL 1.1 (Inter font) | Copyright 2013-2026 © The AvaloniaUI Project | https://avaloniaui.net/ |
| `Avalonia.Remote.Protocol` | 11.3.12 | MIT | Copyright 2013-2026 © The AvaloniaUI Project | https://avaloniaui.net/ |
| `Avalonia.Skia` | 11.3.12 | MIT | Copyright 2013-2026 © The AvaloniaUI Project | https://avaloniaui.net/ |
| `Avalonia.Themes.Fluent` | 11.3.12 | MIT | Copyright 2013-2026 © The AvaloniaUI Project | https://avaloniaui.net/ |
| `Avalonia.Win32` | 11.3.12 | MIT | Copyright 2013-2026 © The AvaloniaUI Project | https://avaloniaui.net/ |
| `CommunityToolkit.Mvvm` | 8.4.2 | MIT | (c) .NET Foundation and Contributors. All rights reserved. | https://github.com/CommunityToolkit/dotnet |
| `HarfBuzzSharp` | 8.3.1.1 | MIT | © Microsoft Corporation. All rights reserved. | https://github.com/mono/SkiaSharp |
| `HarfBuzzSharp.NativeAssets.Linux` | 8.3.1.1 | MIT | © Microsoft Corporation. All rights reserved. | https://github.com/mono/SkiaSharp |
| `HarfBuzzSharp.NativeAssets.macOS` | 8.3.1.1 | MIT | © Microsoft Corporation. All rights reserved. | https://github.com/mono/SkiaSharp |
| `HarfBuzzSharp.NativeAssets.WebAssembly` | 8.3.1.1 | MIT | © Microsoft Corporation. All rights reserved. | https://github.com/mono/SkiaSharp |
| `HarfBuzzSharp.NativeAssets.Win32` | 8.3.1.1 | MIT | © Microsoft Corporation. All rights reserved. | https://github.com/mono/SkiaSharp |
| `Melanchall.DryWetMidi.Nativeless` | 8.0.3 | MIT | Copyright © Melanchall 2025 | https://github.com/melanchall/drywetmidi |
| `MicroCom.Runtime` | 0.11.0 | MIT | Copyright 2021 © Nikita Tsukanov | https://github.com/kekekeks/MicroCom |
| `SkiaSharp` | 2.88.9 | MIT | Copyright (c) 2015-2016 Xamarin, Inc.; Copyright (c) 2017-2018 Microsoft Corporation | https://github.com/mono/SkiaSharp |
| `SkiaSharp.NativeAssets.Linux` | 2.88.9 | MIT | © Microsoft Corporation. All rights reserved. | https://github.com/mono/SkiaSharp |
| `SkiaSharp.NativeAssets.macOS` | 2.88.9 | MIT | © Microsoft Corporation. All rights reserved. | https://github.com/mono/SkiaSharp |
| `SkiaSharp.NativeAssets.WebAssembly` | 2.88.9 | MIT | © Microsoft Corporation. All rights reserved. | https://github.com/mono/SkiaSharp |
| `SkiaSharp.NativeAssets.Win32` | 2.88.9 | MIT | © Microsoft Corporation. All rights reserved. | https://github.com/mono/SkiaSharp |

---

## 2. Bundled Font Assets

| Asset | Version | License | Copyright / Reserved Font Name |
|---|---|---|---|
| `src/Stavefall.App/Assets/Fonts/Bravura.otf` | 1.482 | SIL Open Font License, Version 1.1 (OFL-1.1) | Copyright 2026, Steinberg Media Technologies GmbH (`http://www.steinberg.net/`), with Reserved Font Name `"Bravura"` |
| Inter font (bundled via `Avalonia.Fonts.Inter`) | — | SIL Open Font License, Version 1.1 (OFL-1.1) | The Inter Project Authors |

---

## 3. Development & Test Dependencies (Not Shipped in Published Binaries)

The following packages are referenced solely by `tests/Stavefall.Core.Tests` and `tests/Stavefall.E2E.Tests` and are not included in published `Stavefall.App` binaries:

| Package | Version | License | Copyright / Author | Project URL |
|---|---|---|---|---|
| `Avalonia.Headless` | 11.3.12 | MIT | Copyright 2013-2026 © The AvaloniaUI Project | https://avaloniaui.net/ |
| `Avalonia.Headless.XUnit` | 11.3.12 | MIT | Copyright 2013-2026 © The AvaloniaUI Project | https://avaloniaui.net/ |
| `Microsoft.CodeCoverage` | 17.14.1 | MIT | © Microsoft Corporation. All rights reserved. | https://github.com/microsoft/vstest |
| `Microsoft.NET.Test.Sdk` | 17.14.1 | MIT | © Microsoft Corporation. All rights reserved. | https://github.com/microsoft/vstest |
| `Microsoft.TestPlatform.ObjectModel` | 17.14.1 | MIT | © Microsoft Corporation. All rights reserved. | https://github.com/microsoft/vstest |
| `Microsoft.TestPlatform.TestHost` | 17.14.1 | MIT | © Microsoft Corporation. All rights reserved. | https://github.com/microsoft/vstest |
| `Newtonsoft.Json` | 13.0.3 | MIT | Copyright © James Newton-King 2008 | https://www.newtonsoft.com/json |
| `xunit` | 2.9.3 | Apache-2.0 | Copyright (C) .NET Foundation (James Newkirk, Brad Wilson) | https://github.com/xunit/xunit |
| `xunit.abstractions` | 2.0.3 | Apache-2.0 | James Newkirk, Brad Wilson (`xunit/license.txt`) | https://github.com/xunit/xunit |
| `xunit.analyzers` | 1.18.0 | Apache-2.0 | Copyright (C) .NET Foundation | https://github.com/xunit/xunit |
| `xunit.assert` | 2.9.3 | Apache-2.0 | Copyright (C) .NET Foundation | https://github.com/xunit/xunit |
| `xunit.core` | 2.9.3 | Apache-2.0 | Copyright (C) .NET Foundation | https://github.com/xunit/xunit |
| `xunit.extensibility.core` | 2.9.3 | Apache-2.0 | Copyright (C) .NET Foundation | https://github.com/xunit/xunit |
| `xunit.extensibility.execution` | 2.9.3 | Apache-2.0 | Copyright (C) .NET Foundation | https://github.com/xunit/xunit |
| `xunit.runner.visualstudio` | 2.8.2 | Apache-2.0 | Copyright (C) .NET Foundation | https://github.com/xunit/xunit |

Build-time SDK tooling (not shipped in published binaries): `Microsoft.NETCore.App.Crossgen2.win-x64` (`10.0.15`, MIT — © .NET Foundation and Contributors) is downloaded by the `.NET 10` SDK during ReadyToRun compilation.

---

## 4. License Texts

### MIT License (Applies to MIT-licensed packages listed above)

```text
Permission is hereby granted, free of charge, to any person obtaining a copy of
this software and associated documentation files (the "Software"), to deal in
the Software without restriction, including without limitation the rights to
use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of
the Software, and to permit persons to whom the Software is furnished to do so,
subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS
FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR
COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER
IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN
CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
```

---

### BSD 3-Clause License (`Avalonia.Angle.Windows.Natives` / ANGLE)

```text
Copyright 2018 The ANGLE Project Authors.
All rights reserved.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions
are met:

    Redistributions of source code must retain the above copyright
    notice, this list of conditions and the following disclaimer.

    Redistributions in binary form must reproduce the above
    copyright notice, this list of conditions and the following
    disclaimer in the documentation and/or other materials provided
    with the distribution.

    Neither the name of TransGaming Inc., Google Inc., 3DLabs Inc.
    Ltd., nor the names of their contributors may be used to endorse
    or promote products derived from this software without specific
    prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS
"AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT
LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS
FOR A PARTICULAR PURPOSE ARE DISCLAIMED. IN NO EVENT SHALL THE
COPYRIGHT OWNER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT,
INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING,
BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES;
LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER
CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT
LIABILITY, OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN
ANY WAY OUT OF THE USE OF THIS SOFTWARE, EVEN IF ADVISED OF THE
POSSIBILITY OF SUCH DAMAGE.
```

---

### SIL Open Font License, Version 1.1 (`Bravura.otf` and Inter Font)

```text
Copyright 2026, Steinberg Media Technologies GmbH (http://www.steinberg.net/),
with Reserved Font Name "Bravura".

This Font Software is licensed under the SIL Open Font License, Version 1.1.
This license is copied below, and is also available with a FAQ at:
http://scripts.sil.org/OFL

SIL OPEN FONT LICENSE Version 1.1 - 26 February 2007

PREAMBLE
The goals of the Open Font License (OFL) are to stimulate worldwide
development of collaborative font projects, to support the font creation
efforts of academic and linguistic communities, and to provide a free and
open framework in which fonts may be shared and improved in partnership
with others.

The OFL allows the licensed fonts to be used, studied, modified and
redistributed freely as long as they are not sold by themselves. The
fonts, including any derivative works, can be bundled, embedded,
redistributed and/or sold with any software provided that any reserved
names are not used by derivative works. The fonts and derivatives,
however, cannot be released under any other type of license. The
requirement for fonts to remain under this license does not apply
to any document created using the fonts or their derivatives.

DEFINITIONS
"Font Software" refers to the set of files released by the Copyright
Holder(s) under this license and clearly marked as such. This may
include source files, build scripts and documentation.

"Reserved Font Name" refers to any names specified as such after the
copyright statement(s).

"Original Version" refers to the collection of Font Software components as
distributed by the Copyright Holder(s).

"Modified Version" refers to any derivative made by adding to, deleting,
or substituting -- in part or in whole -- any of the components of the
Original Version, by changing formats or by porting the Font Software to a
new environment.

"Author" refers to any designer, engineer, programmer, technical
writer or other person who contributed to the Font Software.

PERMISSION & CONDITIONS
Permission is hereby granted, free of charge, to any person obtaining
a copy of the Font Software, to use, study, copy, merge, embed, modify,
redistribute, and sell modified and unmodified copies of the Font
Software, subject to the following conditions:

1) Neither the Font Software nor any of its individual components,
in Original or Modified Versions, may be sold by itself.

2) Original or Modified Versions of the Font Software may be bundled,
redistributed and/or sold with any software, provided that each copy
contains the above copyright notice and this license. These can be
included either as stand-alone text files, human-readable headers or
in the appropriate machine-readable metadata fields within text or
binary files as long as those fields can be easily viewed by the user.

3) No Modified Version of the Font Software may use the Reserved Font
Name(s) unless explicit written permission is granted by the corresponding
Copyright Holder. This restriction only applies to the primary font name as
presented to the users.

4) The name(s) of the Copyright Holder(s) or the Author(s) of the Font
Software shall not be used to promote, endorse or advertise any
Modified Version, except to acknowledge the contribution(s) of the
Copyright Holder(s) and the Author(s) or with their explicit written
permission.

5) The Font Software, modified or unmodified, in part or in whole,
must be distributed entirely under this license, and must not be
distributed under any other license. The requirement for fonts to
remain under this license does not apply to any document created
using the Font Software.

TERMINATION
This license becomes null and void if any of the above conditions are
not met.

DISCLAIMER
THE FONT SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND,
EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF
MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT
OF COPYRIGHT, PATENT, TRADEMARK, OR OTHER RIGHT. IN NO EVENT SHALL THE
COPYRIGHT HOLDER BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY,
INCLUDING ANY GENERAL, SPECIAL, INDIRECT, OR CONSEQUENTIAL DAMAGES,
WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT
OF THE USE OR INABILITY TO USE THE FONT SOFTWARE OR FROM OTHER DEALINGS
IN THE FONT SOFTWARE.
```

---

### Apache License, Version 2.0 (Test-Only `xunit*` Packages)

```text
Apache License, Version 2.0, January 2004
http://www.apache.org/licenses/

Test-only dependencies (`xunit`, `xunit.abstractions`, `xunit.analyzers`,
`xunit.assert`, `xunit.core`, `xunit.extensibility.core`,
`xunit.extensibility.execution`, and `xunit.runner.visualstudio`) are licensed
under the Apache License, Version 2.0:

Licensed under the Apache License, Version 2.0 (the "License");
you may not use these files except in compliance with the License.
You may obtain a copy of the License at

    http://www.apache.org/licenses/LICENSE-2.0

Unless required by applicable law or agreed to in writing, software
distributed under the License is distributed on an "AS IS" BASIS,
WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
See the License for the specific language governing permissions and
limitations under the License.
```
