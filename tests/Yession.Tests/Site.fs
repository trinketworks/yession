module Yession.Tests.Site

// The landing page (`tools/Yession.Site`) names nothing the site does not hold.
//
// The page is rendered to a string and its files are declared beside it (`Files.all`), so the
// two can be read against each other without building anything: an address on a page, or in
// the stylesheet, is either a path of the site or a broken link a visitor finds. The same goes
// for the prompt, the one thing the page asks a visitor to copy: it sends their agent to an
// address, and that address has to be a file the site serves. The site serves a copied
// document at another path than the repository holds it at, so the links in it get the same
// rule. So does each link to a file of the repository on GitHub: a move of the file breaks it.
//
// The hooks are here for the same reason. The page's program finds things by attributes that
// `Hooks.fs` names, and the page has to spell each one out, because a template takes no hole
// in an attribute's name. A hook the page stopped carrying leaves a program that runs, finds
// nothing and says nothing.
//
// Nothing here reads what the page SAYS or how it looks: copy and design change, and a test
// of either goes red on every edit. Cheap tier: it renders strings and reads a few files.

open Fable.Pyxpecto
open Yession.Site

/// Every address a document names in an `href` or a `src`.
let private addresses (document: string) : string list =
    System.Text.RegularExpressions.Regex.Matches (document, "(?:href|src)=\"([^\"]*)\"")
    |> Seq.map (fun found -> found.Groups.[1].Value)
    |> List.ofSeq

/// Every address a stylesheet names in a `url()`.
let private urls (sheet: string) : string list =
    System.Text.RegularExpressions.Regex.Matches (sheet, "url\\(\\s*['\"]?([^'\")]+)['\"]?\\s*\\)")
    |> Seq.map (fun found -> found.Groups.[1].Value)
    |> List.ofSeq

/// An address of the site's own: not another origin's, and not a place in the same page.
let private own (address: string) : bool =
    not (address.Contains "://") && not (address.StartsWith "#") && not (address.StartsWith "mailto:")

/// The path an address of the site's own names. The site's root is its index, whether a page
/// names it from where it is (`./`) or from the top (`/`, as the page for a missing address
/// does: it is served at an address nobody chose).
let private pathOf (address: string) : string =
    match address.Split('#').[0] with
    | ""
    | "./"
    | "/" -> "index.html"
    | path -> path

/// The offenders, for a failure to name: a rule that says only that something is wrong sends
/// its reader to find out what.
let private listed (items: string list) : string = String.concat "; " items

/// Every address a Markdown document names as the target of a link, `[text](address)`.
let private links (document: string) : string list =
    System.Text.RegularExpressions.Regex.Matches (document, "\\]\\(([^)\\s]+)\\)")
    |> Seq.map (fun found -> found.Groups.[1].Value)
    |> List.ofSeq

/// The Markdown documents the site copies: each one's path in the site, and its path in the
/// repository.
let private documents : (string * string) list =
    [ for (path, source) in Files.all do
        match source with
        | Files.Source.Copied from when from.EndsWith ".md" -> path, from
        | _ -> () ]

/// The file of this repository that an address on GitHub names, if it names one: its path on
/// master, without the place in it.
let private ofRepository (address: string) : string option =
    let prefix = Content.repository + "/blob/master/"
    if address.StartsWith prefix then Some (address.Substring(prefix.Length).Split('#').[0]) else None

/// The stylesheet as it is written, which is where its addresses are: Tailwind passes a
/// `url()` through as it finds it (`buildAssets` in tasks.fsx says the same of the app's).
let private sheetSource = "tools/Yession.Site/site.css"

let private page (name: string) : string =
    match Output.pages |> List.tryFind (fun (path, _) -> path = name) with
    | Some (_, document) -> document
    | None -> failwithf "the site has no page %s; this suite reads the pages `Output.pages` declares" name

let tests =
    testList "The landing page" [

        testCase "every address a page names is a file of the site" <| fun () ->
            let missing =
                [ for (name, document) in Output.pages do
                    for address in addresses document |> List.filter own do
                        if not (List.contains (pathOf address) Output.paths) then name + " names " + address ]
            Expect.isEmpty
                missing
                (sprintf
                    "A page names an address that is not a path in `Output.paths` (%s). Add the file to `Files.all`, or fix the address in `Page.fs`."
                    (listed missing))

        testCase "every address the stylesheet names is a file of the site" <| fun () ->
            let named = urls (TestFiles.read sheetSource)
            if List.isEmpty named then
                failwithf "%s names no url() this can read, so the rule below would hold over nothing" sheetSource
            let missing = named |> List.filter (fun address -> not (List.contains address Output.paths))
            Expect.isEmpty
                missing
                (sprintf
                    "%s names a file that is not a path in `Output.paths` (%s). A face it names has to be in `Files.fonts`."
                    sheetSource
                    (listed missing))

        testCase "every file the site copies is in the repository" <| fun () ->
            let missing =
                [ for (path, source) in Files.all do
                    match source with
                    | Files.Source.Copied from when not (TestFiles.exists from) -> path + " from " + from
                    | _ -> () ]
            Expect.isEmpty
                missing
                (sprintf
                    "The site copies a file that does not exist (%s). `Files.all` names it by its path from the repository's root."
                    (listed missing))

        // A relative link in a copied document names one file on GitHub, and another file or
        // none where the site serves the copy. So a copied document names each file of the
        // repository by its full address on GitHub. The next rule checks that the file exists.
        testCase "every address a document the site copies names is a file of the site" <| fun () ->
            if List.isEmpty documents then
                failwith "the site copies no Markdown document, so the rule below would hold over nothing"
            let missing =
                [ for (path, from) in documents do
                    for address in links (TestFiles.read from) |> List.filter own do
                        if not (List.contains (pathOf address) Output.paths) then path + " names " + address ]
            Expect.isEmpty
                missing
                (sprintf
                    "A document the site copies names an address that is not a path in `Output.paths` (%s). The site serves the copy at another path: name the file by its address on GitHub."
                    (listed missing))

        testCase "every file of the repository that the site links to exists" <| fun () ->
            let named =
                [ for (name, document) in Output.pages do
                    for address in addresses document do
                        name, address
                  for (path, from) in documents do
                    for address in links (TestFiles.read from) do
                        path, address ]
                |> List.choose (fun (name, address) -> ofRepository address |> Option.map (fun file -> name, file))
            if List.isEmpty named then
                failwith "the site links to no file of the repository, so the rule below would hold over nothing"
            let missing =
                named
                |> List.filter (fun (_, file) -> not (TestFiles.exists file))
                |> List.map (fun (name, file) -> name + " links " + file)
            Expect.isEmpty
                missing
                (sprintf
                    "The site links to a file of the repository that does not exist (%s). A link names %s/blob/master/ and then the file's path from the repository's root."
                    (listed missing)
                    Content.repository)

        testCase "the prompt sends an agent to a file of the site" <| fun () ->
            let address = Content.origin + "/" + Content.tryFile
            Expect.isTrue
                (Content.prompt.Ask.Contains address && List.contains Content.tryFile Output.paths)
                (sprintf "The prompt must name %s, and %s must be a path in `Output.paths`: the prompt is an instruction to fetch it." address Content.tryFile)

        testCase "the page carries every hook its program reads" <| fun () ->
            let document = page "index.html"
            let missing = Hooks.all |> List.filter (fun hook -> not (document.Contains (" " + hook)))
            Expect.isEmpty
                missing
                (sprintf
                    "A hook in `Hooks.all` is on no element of the page (%s). `Page.fs` spells each hook out as an attribute. Add it there, or remove the hook."
                    (listed missing))

        testCase "every page says its language and has a title" <| fun () ->
            let bare =
                Output.pages
                |> List.filter (fun (_, document) -> not (document.Contains "<html lang=\"") || not (document.Contains "<title>"))
                |> List.map fst
            Expect.isEmpty
                bare
                (sprintf "A page has no `lang` on its root, or no `<title>` (%s). Both come from `document` in `Page.fs`." (listed bare))
    ]
