module Yession.Site.Files

// The files the site is made of that are not pages: each one's path in the site, and where it
// comes from. `Page.fs` names a file by the value here, `Main.fs` copies what is `Copied`, and
// `tasks.fsx` makes what is `Built`. So a page cannot name a file nobody writes, and the suite
// (`tests/Yession.Tests/Site.fs`) checks that against the rendered pages.

/// Where a file of the site comes from.
[<RequireQualifiedAccess>]
type Source =
    /// A file of this repository, by its path from the root, copied as it is.
    | Copied of string
    /// A file the `site` verb makes with a tool. The string says with what, for a reader.
    | Built of string

/// The stylesheet: `tools/Yession.Site/site.css` through Tailwind, which resolves the
/// product's tokens (`app/tokens.css`) into it.
let styleSheet = "site.css"

/// The page's program: `tools/Yession.Site/browser`, bundled.
let program = "client.js"

let mark = "logo.svg"
let favicon = "favicon-32.png"
let touchIcon = "icon-180.png"

/// The faces the stylesheet names, under the directory it names them in. The product vendors
/// them (`app/fonts`), so the site serves the same files and asks no other host for a font.
let fonts =
    [ "noto-sans-latin-200-normal.woff2"
      "noto-sans-latin-300-normal.woff2"
      "noto-sans-latin-400-normal.woff2"
      "noto-sans-latin-600-normal.woff2"
      "source-serif-4-latin-350-normal.woff2"
      "source-serif-4-latin-400-normal.woff2"
      "monaspace-neon-latin-400-normal.woff2"
      "monaspace-neon-latin-600-normal.woff2" ]

let fontDirectory = "fonts"

/// Every file of the site but its pages.
let all : (string * Source) list =
    [ styleSheet, Source.Built "tailwind, from tools/Yession.Site/site.css"
      program, Source.Built "esbuild, from tools/Yession.Site/browser"
      mark, Source.Copied "assets/logo/logo.svg"
      favicon, Source.Copied "assets/logo/favicon-32.png"
      touchIcon, Source.Copied "assets/logo/icon-180.png"
      Content.tryFile, Source.Copied "docs/deployment/try.md" ]
    @ [ for font in fonts -> fontDirectory + "/" + font, Source.Copied ("app/fonts/" + font) ]
