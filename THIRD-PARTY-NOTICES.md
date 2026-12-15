# Third-party notices

The original code in this repository is licensed under MIT, Apache 2.0 or BSD 3-Clause, at your
option (see `LICENSE`). That choice does not extend to the third-party projects below. Each keeps
its own license and copyright notice, reproduced here.

No file in this repository is a copy of a third-party source file. The projects below are listed
because parts of this code follow file formats, layouts, matching rules or data tables that those
projects document or implement, as the comments in the named files say.

| Project | License | Used for | Files here |
| --- | --- | --- | --- |
| [microsoft/WinObjC](https://github.com/microsoft/WinObjC) (`tools/vsimporter/xib2nib`) | MIT | The compiled nib container layout and UIKit keyed-coding keys | `src/Majorsilence.AppleTools/NibArchive.cs`, `InterfaceBuilder.cs` |
| [facebook/xcbuild](https://github.com/facebookarchive/xcbuild) (`Libraries/libbom`, `Libraries/libcar`) | BSD 3-Clause | The BOM container and compiled asset catalog (`Assets.car`) layouts | `src/Majorsilence.AppleTools/Bom.cs`, `CarWriter.cs` |
| [blacktop/ipsw](https://github.com/blacktop/ipsw) (`pkg/car`) | MIT | The multisize image set payload layout | `src/Majorsilence.AppleTools/CarWriter.cs` |
| [swiftlang/swift](https://github.com/swiftlang/swift) (`stdlib/public/Darwin`, `stdlib/public/ClangOverlays/linker-support`) | Apache 2.0 with Runtime Library Exception | The list of Swift 5.1 Darwin overlay modules and the `_Builtin_float` library move | `src/Majorsilence.AppleTools/IosStubs.cs` |
| [dotnet/macios](https://github.com/dotnet/macios) and [dotnet/macios-devtools](https://github.com/dotnet/macios-devtools) | MIT | Provisioning profile matching rules; the Microsoft.iOS binding metadata the generated headers and link stubs are read from | `src/Majorsilence.AppleTools/Provisioning.cs`, `ObjCShims.cs`, `BindingSymbols.cs`, `src/sysroot` |
| [dotnet/runtime](https://github.com/dotnet/runtime) and [dotnet/maui](https://github.com/dotnet/maui) | MIT | Undefined symbols of their iOS native libraries, read to decide which symbols the link stubs list | `src/sysroot` |
| [ziglang/zig](https://github.com/ziglang/zig) | MIT | The libSystem symbol list the link stubs use | `src/sysroot` |
| Firebase Analytics and Google App Measurement (the `AdamE.Firebase.iOS.Analytics` and `AdamE.Google.iOS.GoogleAppMeasurement` packages and the archive the latter downloads) | Google's binaries, under the [Firebase terms of service](https://firebase.google.com/terms/) | The names of the Apple symbols their static libraries import, read to decide which symbols the link stubs list; nothing of theirs is in the stubs or this repository | `src/sysroot`, `src/sysroot-maccatalyst` |
| Google Maps SDK for iOS (the `AdamE.Google.iOS.Maps` package and the archive it downloads) | Google's binaries, under the [Google Maps Platform terms of service](https://cloud.google.com/maps-platform/terms) | The names of the Apple symbols its static framework imports, read to decide which symbols the iOS link stubs list; nothing of its is in the stubs or this repository | `src/sysroot` |
| [apple-oss-distributions/cctools](https://github.com/apple-oss-distributions/cctools) (`misc/strip.c`) and [apple-oss-distributions/dyld](https://github.com/apple-oss-distributions/dyld) (`other-tools/prune_trie.cpp`, `mach_o_writer/ExportsTrieWriter.cpp`) | Apple Public Source License 2.0 | Which symbols `strip -s` keeps and how it lays out the symbol, string and indirect tables; how the export trie is rebuilt | `src/Majorsilence.AppleTools/Strip.cs`, `ExportTrie.cs` |
| [jbevain/cecil](https://github.com/jbevain/cecil) (the `Mono.Cecil` NuGet package) | MIT | Shipped unmodified with the tools; rewrites one method in a build-local copy of a workload assembly | `src/Majorsilence.AppleTools/WorkloadPatch.cs` |
| [StuDevLabs/AotAnywhere](https://github.com/StuDevLabs/AotAnywhere) | MIT | The project these tools were first written in, as its iOS support; the zig resolver and SDK entry point are adapted from its MSBuild files | whole repository; `src/Majorsilence.AppleTools.Package/build/AppleToolsZig.targets`, `Sdk/` |

`src/sysroot` holds generated linker stubs (`.tbd` files). They list symbol and library names only,
and are produced by `eng/generate-apple-ios-sysroot.cs` from the inputs above. No Apple SDK file is
read to make them; see `src/sysroot/README.md`.

The copyright lines below are given as each project states them in its license file. Check them
against the upstream repository before relying on them.

---

## WinObjC

Copyright (c) Microsoft. All rights reserved.

Licensed under the MIT License (text below).

## xcbuild

Copyright (c) 2015-present, Facebook, Inc. All rights reserved.

Licensed under the BSD 3-Clause License (text below).

## ipsw

Copyright (c) blacktop

Licensed under the MIT License (text below).

## Swift

Copyright (c) Apple Inc. and the Swift project authors

Licensed under the Apache License, Version 2.0 with Runtime Library Exception. The Apache License
text is in `LICENSE-APACHE`. The exception reads:

> As an exception, if you use this Software to compile your source code and portions of this
> Software are embedded into the binary product as a result, you may redistribute such product
> without providing attribution as would otherwise be required by Sections 4(a), 4(b) and 4(d) of
> the License.

## dotnet/macios, dotnet/macios-devtools, dotnet/runtime, dotnet/maui

Copyright (c) .NET Foundation and Contributors

Licensed under the MIT License (text below).

## Mono.Cecil

Copyright (c) 2008 - 2015 Jb Evain
Copyright (c) 2008 - 2011 Novell, Inc.

Licensed under the MIT License (text below).

## Zig

Copyright (c) Zig contributors

Licensed under the MIT (Expat) License (text below).

## cctools, dyld

Copyright (c) Apple Inc. All rights reserved.

Licensed under the Apple Public Source License, Version 2.0
(https://opensource.apple.com/apsl). No APSL source file is copied here; `Strip.cs` and
`ExportTrie.cs` are written in C# to produce the same output as those programs.

## AotAnywhere

Copyright (c) Michal Strehovsky (original PublishAotCross)
Copyright (c) 2025-2026 Stuart Lang (AotAnywhere)

Licensed under the MIT License (text below).

---

## MIT License

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.

## BSD 3-Clause License

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this
   list of conditions and the following disclaimer.
2. Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.
3. Neither the name of the copyright holder nor the names of its contributors
   may be used to endorse or promote products derived from this software
   without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND
ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED
WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE
FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER
CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY,
OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
