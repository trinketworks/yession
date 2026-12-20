module Yession.Site.Main

// Write the site: `node Main.js <repository root> <output directory>`.
//
// It writes the pages and copies the files that are copies (`Files.Source.Copied`). The files
// a tool builds, the stylesheet and the page's program, are the `site` verb's to make
// (`tasks.fsx`), into the same directory, after this.
//
// The directory is made from empty every time, so that it holds exactly this build: a file
// left from an earlier one would be deployed.

open Fable.NodeExtras
open Node.Api
open Yession.Site

let private write (root: string) (out: string) : unit =
    removeTree out
    mkdirp out
    for (file, document) in Output.pages do
        fs.writeFileSync (path.join (out, file), box document)
    for (file, source) in Files.all do
        match source with
        | Files.Source.Copied from ->
            let target = path.join (out, file)
            mkdirp (path.dirname target)
            copyFile (path.join (root, from)) target
        | Files.Source.Built _ -> ()
    printfn "site: wrote %d pages and %d files to %s" (List.length Output.pages) (List.length Files.all) out

match ``process``.argv |> Seq.skip 2 |> Seq.toList with
| [ root; out ] -> write root out
| _ ->
    eprintfn "usage: node Main.js <repository root> <output directory>"
    Processes.exitWith 2
