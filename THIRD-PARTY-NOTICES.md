# Third-party components

iLibrary is licensed under the GNU General Public License v3.0 or later (see [LICENSE](LICENSE)).
It includes or uses the following components.

## Shipped with the app

| Component | Used for | License |
|---|---|---|
| [DjVuLibre](https://djvu.sourceforge.net/) 3.5.30.1 — `native/djvulibre` | Decoding DjVu books (built into `libdjvulibre.dll`) | GPL-2.0-or-later. Copyright © 2002 Léon Bottou and Yann Le Cun, © 2001 AT&T, © 1999–2001 LizardTech, Inc. See [`native/djvulibre/COPYRIGHT`](native/djvulibre/COPYRIGHT) and [`native/djvulibre/COPYING`](native/djvulibre/COPYING). |
| [PdfPig](https://github.com/UglyToad/PdfPig) 0.1.16 | Reading the text of PDF pages for selecting and copying | Apache-2.0 |
| [Windows App SDK](https://github.com/microsoft/WindowsAppSDK) (WinUI 3) | User interface | MIT |
| [.NET](https://github.com/dotnet/runtime) | Runtime | MIT |

Only the `libdjvu` sources of DjVuLibre are kept in this repository: they are exactly what the app is built from.

## Provided by Windows (not redistributed)

- **Windows.Data.Pdf** — the PDF engine built into Windows, used to render PDF books.
- **Microsoft Edge WebView2 Runtime** — shows FB2 books as HTML.

## Used only to build or test (not shipped)

| Component | License |
|---|---|
| Microsoft.Windows.SDK.BuildTools | Microsoft Software License Terms |
| [xUnit](https://github.com/xunit/xunit) | Apache-2.0 |
| Microsoft.NET.Test.Sdk | MIT |
| [Pillow](https://python-pillow.org/) (`tools/make-icon.py`) | MIT-CMU (HPND) |

## Own work

- Russian hyphenation (`RussianHyphenator`) is an original implementation of P. Khristov's syllable rules.
- The app icon is drawn by `tools/make-icon.py`.
