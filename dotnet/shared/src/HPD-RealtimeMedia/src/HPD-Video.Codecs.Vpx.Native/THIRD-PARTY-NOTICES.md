# Third-party notices

This package contains libvpx v1.17.0 (<https://chromium.googlesource.com/webm/libvpx>), built
unmodified from the upstream release, with the VP8 encoder and decoder only.

libvpx is distributed under the three-clause BSD license reproduced in `libvpx-LICENSE.txt`,
with the additional patent grant in `libvpx-PATENTS.txt`; its authors are listed in
`libvpx-AUTHORS.txt`.

The x64 libraries are assembled with the macros of `third_party/x86inc/x86inc.asm`, under the
ISC license:

> Copyright (C) 2005-2019 x264 project
>
> Permission to use, copy, modify, and/or distribute this software for any purpose with or
> without fee is hereby granted, provided that the above copyright notice and this permission
> notice appear in all copies.
>
> THE SOFTWARE IS PROVIDED "AS IS" AND THE AUTHOR DISCLAIMS ALL WARRANTIES WITH REGARD TO THIS
> SOFTWARE INCLUDING ALL IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS. IN NO EVENT SHALL
> THE AUTHOR BE LIABLE FOR ANY SPECIAL, DIRECT, INDIRECT, OR CONSEQUENTIAL DAMAGES OR ANY
> DAMAGES WHATSOEVER RESULTING FROM LOSS OF USE, DATA OR PROFITS, WHETHER IN AN ACTION OF
> CONTRACT, NEGLIGENCE OR OTHER TORTIOUS ACTION, ARISING OUT OF OR IN CONNECTION WITH THE USE
> OR PERFORMANCE OF THIS SOFTWARE.

`libvpx-manifest.json` records the source, the configure line, the tools and the SHA-256 digest
of every bundled library.
