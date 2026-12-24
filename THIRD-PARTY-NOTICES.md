# Third-party notices

barakoCMS depends on other people's work. Every NuGet dependency, with its exact version, is in
the `packages.lock.json` beside each project, and each package carries its own licence on
nuget.org. This page covers the cases where a licence asks something of you, or changed under
you, so they are not left for you to find in a lock file.

## SixLabors.ImageSharp (no longer used)

**BarakoCMS.Files 4.5.0 and later do not use ImageSharp.** They make image variants with SkiaSharp,
below. Nothing in this repository or in the published images references ImageSharp today.

**BarakoCMS.Files up to 4.4.0** depended on SixLabors.ImageSharp 3.1.12. From 3.0, ImageSharp is not
plain Apache-2.0 as it was before: it is under the
[Six Labors Split License 1.0](https://github.com/SixLabors/ImageSharp/blob/v3.1.12/LICENSE). Under
it, ImageSharp is licensed to you under Apache-2.0 when any one of these holds, and otherwise needs
a Six Labors commercial licence:

- you use it in software under an open source or source available licence;
- you consume it as a transitive package dependency, installed by a package not related to Six
  Labors, which is how BarakoCMS.Files brought it in;
- you reference it directly as a for-profit company or individual with less than 1M USD annual
  gross revenue, or as a non-profit or registered charity.

So a host that took ImageSharp only through BarakoCMS.Files 4.4.0 or earlier consumed it as a
transitive dependency. A host that also references ImageSharp directly in its own project is a
direct consumer and should check the terms above for itself. Upgrading to BarakoCMS.Files 4.5.0 or
later removes the question.

## SkiaSharp and the native Skia library

BarakoCMS.Files resizes images with
[SkiaSharp](https://github.com/mono/SkiaSharp) (MIT) and its Linux native build
`SkiaSharp.NativeAssets.Linux.NoDependencies`, over Google's Skia (BSD-3-Clause). The native library
bundles code under several more licences, including Apache-2.0, the IJG licence, zlib and FreeType.
Their notices travel with the binary: the suite image ships them under `/app/licenses`, and the
NuGet package ships them as `THIRD-PARTY-NOTICES.txt`.

## Fido2 and libsodium

The core verifies passkeys with [Fido2](https://github.com/passwordless-lib/fido2-net-lib) (MIT). It
brings `NSec.Cryptography` (MIT), which calls the native libsodium library (ISC) that the `libsodium`
package ships for Windows, macOS and Linux on x64 and arm64, glibc and musl. Nothing has to be
installed on the host.

## Preact and htm

The browser client in `examples/small-business-suite/` carries copies of
[Preact](https://github.com/preactjs/preact) 10.29.8 with its hooks (MIT) and
[htm](https://github.com/developit/htm) 3.1.1 (Apache-2.0). They are in `web/vendor/`, with the licence
texts beside them as `LICENSE-preact.txt` and `LICENSE-htm.txt` and the way they were made in its
`README.md`. The example is not part of any package or of the published images.

## barakoCMS itself

The core (`barakoCMS/`, `BarakoCMS.Abstractions/`) is MPL-2.0 and every other package is MIT, as the
[README](README.md#license) and D24 in [DECISIONS.md](DECISIONS.md) say.
