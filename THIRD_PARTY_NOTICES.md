# Third-party notices

DevModManager is licensed under **GPL-3.0-only**. The projects and reference
materials listed here retain their own copyright and license notices.

## Nifly / NiflySharp

- **Upstream:** <https://github.com/ousnius/NiflySharp>
- **Copyright:** ousnius and NiflySharp contributors.
- **License:** GNU General Public License, version 3.
- **Use in this repository:** version `1.0.0` (upstream commit `8f91cf7f183629efb23fb6deb75000d3ed04c974`) is centrally pinned and referenced as a NuGet package by
  `DMM.AssetManagers`. No NiflySharp source checkout is vendored in this
  repository.

## nifxml

- **Upstream:** <https://github.com/niftools/nifxml>
- **Copyright:** NifTools team and contributors.
- **License:** GNU General Public License, version 3, as distributed with
  NiflySharp's source-generation inputs.
- **Use in this repository:** upstream source-generation schema input used upstream by NiflySharp. It is not copied
  into or authored by DMM.

## NifSkope

- **Upstream:** <https://github.com/niftools/nifskope>
- **Copyright and license:** retained in `_references/nifskope/LICENSE.md`.
- **Use in this repository:** reference source only; it is not compiled into
  DevModManager.

## Caprica

- **Upstream:** <https://github.com/Orvid/Caprica>
- **Use in this repository:** reference for the Starfield PEX binary layout and opcodes.
- **License:** MIT, reproduced below.

Copyright (c) 2015 Orvid King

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

## Other reference trees

The `_references/` tree contains independently licensed research/reference
material. Their upstream license and copyright files are retained in place.
Those files are not relicensed by DevModManager's GPL-3.0-only license.
