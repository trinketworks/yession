module Yession.Site.Output

// Everything the site is: its pages, rendered, and the files beside them. `main/Main.fs`
// writes exactly this, and the suite reads it to check that a page names nothing else.

/// The pages, by their path in the site.
let pages : (string * string) list =
    [ "index.html", Page.index
      "404.html", Page.notFound ]

/// The path of every file the site holds.
let paths : string list = (pages |> List.map fst) @ (Files.all |> List.map fst)
