module Yession.Tests.Assets

// The static asset service serves what the build DECLARES (`AssetFile`) — not what happens to
// be lying in a directory, and not whatever a request path asks for.
//
// The declaration is shared with `tasks.fsx`, which matches over it exhaustively to produce
// each file, so build-and-server agreement is a compile error rather than a test. What is left
// for a test is the serving contract: the right bytes, under this build's address only, wearing
// the content type the declaration gives them, in a coding the request accepts.
//
// Node only: `Assets` reads files and writes an HTTP response, which is the runtime the product
// runs on. No capability — writing a temp directory is what every store suite here already does.

open FSharp
open Fable.Core
open Fable.Core.JsInterop
open Fable.NodeExtras
open Fable.Pyxpecto
open Thoth.Json
open Yession.App
open Yession.Host

/// What a response was. `ServerResponse` is an interface over Node's, so the cheapest honest
/// double is an object carrying the three members `Assets.serve` uses.
type private Reply =
    { mutable Status: int
      mutable Headers: Map<string, string>
      mutable Body: Node.Buffer.Buffer }

/// The headers `writeHead` was given. `Assets.serve` builds them as the plain object Node
/// takes, so the double reads every pair it carries — once, as it arrives — rather than being
/// asked for one name at a time and answering a miss with the empty string, which made
/// "served with no content type" and "served as empty" the same answer.
let private headersOf (headers: OutgoingHeaders) : Map<string, string> =
    if isNull (box headers) then Map.empty
    else
        match Decode.fromString (Decode.keyValuePairs Decode.string) (JS.JSON.stringify headers) with
        | Ok pairs -> Map.ofList pairs
        | Error reason -> failwithf "a response was given headers this double cannot read: %s" reason

/// The double itself: the three members `Assets.serve` calls, under the names Node's response
/// carries them by (`AttachMembers` keeps them on the object as written), each a real F#
/// method, so what a call to it DOES is F# the compiler reads rather than statements inside a
/// string.
///
/// `end` is handed exactly two things — the bytes of a file, and a sentence for a miss — so
/// its argument says both, rather than asking `String()` to stringify whatever turned up. Both
/// are kept as bytes, since the bytes of a file may be in a coding that text would mangle.
[<AttachMembers>]
type private ResponseDouble (reply: Reply) =
    member _.writeHead (status: int, headers: OutgoingHeaders) : unit =
        reply.Status <- status
        reply.Headers <- headersOf headers

    member _.write (_text: string) : bool = true

    member _.``end`` (body: U2<string, Node.Buffer.Buffer>) : unit =
        reply.Body <-
            match body with
            | U2.Case1 sentence -> Node.Api.buffer.Buffer.from (sentence, Node.Buffer.BufferEncoding.Utf8)
            // `Buffer` is an interface, and Fable cannot type-test one (the test compiles to
            // `false`), so the case that is not a string is read as the only other one the
            // union admits — on this line, and typed at once.
            | _ -> unbox<Node.Buffer.Buffer> body // fsharpanalyzer: ignore-line YES016

/// The double, as the response `serve` is handed. F# has no structural typing to say that an
/// object answering these members IS one, so this line says it — about an object built on it.
let private responseInto (reply: Reply) : ServerResponse = unbox (ResponseDouble reply)

/// A request for one path, offering the codings `acceptEncoding` names.
let private requestInto (assets: Assets.AssetSet) (build: string) (path: string) (acceptEncoding: string option) =
    let reply = { Status = 0; Headers = Map.empty; Body = Node.Api.buffer.Buffer.alloc 0 }
    Assets.serve assets build path acceptEncoding (responseInto reply)
    reply

/// A request that offers no coding, which is what every case about something else sends.
let private serveInto (assets: Assets.AssetSet) (build: string) (path: string) =
    requestInto assets build path None

/// What a browser reads from a reply: the body, decoded by the coding the reply names.
let private readByBrowser (reply: Reply) : string =
    match Map.tryFind "content-encoding" reply.Headers with
    | None -> reply.Body.toString ()
    | Some "br" -> (Zlib.brotliDecompress reply.Body).toString ()
    | Some "gzip" -> (Zlib.gunzip reply.Body).toString ()
    | Some other -> failwithf "a reply in a coding this double does not decode: %s" other

let private buildOf (assets: Assets.AssetSet) = let (AssetBuild digest) = assets.Build in digest

/// The stylesheet a set below holds, long enough that a coding has something to shrink.
let private sheet = String.replicate 40 "body{color:red}\n"

/// A set as a build leaves it: the stylesheet, and beside it one copy of it in each coding the
/// declaration names, made by Node's own coders.
let private withEncodedAssets (name: string) (body: Assets.AssetSet -> 'a) : 'a =
    let dir = "tests/Yession.Tests/out/.assets/" + name
    TestFiles.removeTree dir
    TestFiles.ensureDir (dir + "/fonts")
    let file = AssetFile.``app``
    TestFiles.write (dir + "/" + AssetFile.path file) sheet
    let bytes = Node.Api.buffer.Buffer.from (sheet, Node.Buffer.BufferEncoding.Utf8)
    for encoding in AssetFile.encodings file do
        let encoded =
            match encoding with
            | ContentEncoding.Brotli -> Zlib.brotliCompress bytes
            | ContentEncoding.Gzip -> Zlib.gzip bytes
        TestFiles.writeBytes (dir + "/" + AssetFile.encodedPath file encoding) encoded
    body (Assets.load dir)

/// One request for the stylesheet of an encoded set, as `(the coding it names, what a browser
/// reads)`.
let private sheetAs (name: string) (acceptEncoding: string option) =
    withEncodedAssets name (fun assets ->
        let reply = requestInto assets (buildOf assets) (AssetFile.path AssetFile.``app``) acceptEncoding
        Map.tryFind "content-encoding" reply.Headers, readByBrowser reply)

/// A directory holding two declared files — and one that is not declared, because a stray file
/// beside the set must not become a public URL.
let private withAssets (name: string) (body: Assets.AssetSet -> 'a) : 'a =
    let dir = "tests/Yession.Tests/out/.assets/" + name
    TestFiles.removeTree dir
    TestFiles.ensureDir (dir + "/fonts")
    TestFiles.write (dir + "/" + AssetFile.path AssetFile.``app``) "body{color:red}"
    TestFiles.write (dir + "/" + AssetFile.path AssetFile.``source-serif-350``) "not really a face, but bytes are bytes"
    TestFiles.write (dir + "/undeclared.txt") "no route to here"
    body (Assets.load dir)

let tests =
    testList "Static assets" [
        testCase "a file is served as what the declaration says it is" <| fun () ->
            // Measured, not assumed: serving the set as `application/octet-stream` leaves a
            // standards-mode document with zero stylesheet rules applied and a `type="module"`
            // script refused outright — the page paints nothing and the client never starts.
            // The type is part of shipping the bytes, which is why it is declared beside them.
            withAssets "types" (fun assets ->
                let css = serveInto assets (buildOf assets) (AssetFile.path AssetFile.``app``)
                Expect.equal css.Status 200 "the stylesheet serves"
                Expect.equal (Map.tryFind "content-type" css.Headers) (Some "text/css; charset=utf-8") "as a stylesheet"

                let face = serveInto assets (buildOf assets) (AssetFile.path AssetFile.``source-serif-350``)
                Expect.equal face.Status 200 "the face serves"
                Expect.equal (Map.tryFind "content-type" face.Headers) (Some "font/woff2") "as a font")

        testCase "a file the build did not declare has no address" <| fun () ->
            // The service answers from the DECLARATION, so a stray file in the directory is not
            // a public URL — and nothing derived from a request path ever reaches the disk.
            withAssets "undeclared" (fun assets ->
                let reply = serveInto assets (buildOf assets) "undeclared.txt"
                Expect.equal reply.Status 404 "not declared, not served")

        testCase "an address is only ever this build's" <| fun () ->
            // A document from an older build names an older set. Answering it with CURRENT
            // bytes would write them into an `immutable` cache entry under that address —
            // wrong for a year, and unfixable from the server.
            withAssets "stale" (fun assets ->
                let reply = serveInto assets "notthisbuild" (AssetFile.path AssetFile.``app``)
                Expect.equal reply.Status 404 "another build's address is refused, not answered")

        testCase "changing any file changes every address in the set" <| fun () ->
            // Why one digest over the whole set is safe to cache forever, and why a stylesheet
            // may reference a face by a plain relative name: the sheet and the face move
            // together or not at all.
            let before = withAssets "digest" id
            let dir = "tests/Yession.Tests/out/.assets/digest"
            TestFiles.write (dir + "/" + AssetFile.path AssetFile.``source-serif-350``) "different bytes entirely"
            let after = Assets.load dir
            Expect.notEqual after.Build before.Build "a byte anywhere is a new set"
            Expect.equal (Assets.load dir).Build after.Build "and the same set always addresses the same"

        testCase "a declared file no root has is an absence, not a failure" <| fun () ->
            // Each root is TRIED in turn, and a file that is NOT THERE is that root's turn
            // passing to the next rather than an error to propagate — which is why the
            // un-built and the half-built directory both boot rather than taking the process
            // down. Only absence reads that way; see the case below for what does not.
            let dir = "tests/Yession.Tests/out/.assets/partial"
            TestFiles.removeTree dir
            TestFiles.ensureDir dir
            TestFiles.write (dir + "/" + AssetFile.path AssetFile.``app``) "body{color:red}"
            let assets = Assets.load dir
            Expect.equal
                (assets.Files |> Map.toList |> List.map fst)
                [ AssetFile.path AssetFile.``app`` ]
                "the file that is there, and only it"

        testCase "a declared file that is there and unreadable refuses the boot" <| fun () ->
            // The other half of the sentence above. `AssetFile.all` is DECLARED, so a file
            // that exists and cannot be read is a broken deployment — a permission, a mount
            // that went away, a directory where a file belongs — and no later root answers
            // for it, because nothing about it is about absence. Reading it as absence boots
            // a Manager that serves a blank shell and tells whoever looks to run `build`,
            // which will not help. So the boot stops, naming the file and what the OS said.
            //
            // Induced as a DIRECTORY where a declared file belongs (EISDIR): this runs as
            // root often enough that `chmod 000` is not a denial, and a directory is a
            // genuine there-and-unreadable for any user.
            let dir = "tests/Yession.Tests/out/.assets/unreadable"
            TestFiles.removeTree dir
            TestFiles.ensureDir (dir + "/fonts")
            TestFiles.write (dir + "/" + AssetFile.path AssetFile.``app``) "body{color:red}"
            TestFiles.ensureDir (dir + "/" + AssetFile.path AssetFile.``client``)
            Expect.throwsC
                (fun () -> Assets.load dir |> ignore)
                (fun error ->
                    Expect.stringContains error.Message (AssetFile.path AssetFile.``client``) "it names the file"
                    Expect.stringContains error.Message "EISDIR" "and what the OS said about it")

        testCase "the digest is over the paths as well as the bytes" <| fun () ->
            // The same bytes under a different NAME are a different set. A digest over the
            // bytes alone would hand a renamed file the old address, and every cached copy
            // under it would stay `immutable` and wrong — which is the one failure the
            // set-wide address exists to make impossible.
            let setOf (name: string) (file: AssetFile) =
                let dir = "tests/Yession.Tests/out/.assets/" + name
                TestFiles.removeTree dir
                TestFiles.ensureDir (dir + "/fonts")
                TestFiles.write (dir + "/" + AssetFile.path file) "the very same bytes"
                Assets.load dir

            Expect.notEqual
                (setOf "named-face" AssetFile.``source-serif-350``).Build
                (setOf "named-css" AssetFile.``app``).Build
                "one file's bytes under another file's name is another set"

        testCase "an unbuilt directory is an empty set that says so" <| fun () ->
            // The developer case: not a crash at boot, and not a bare 404 on an address that
            // looks perfectly reasonable.
            let assets = Assets.load "tests/Yession.Tests/out/.assets/never-built"
            let reply = serveInto assets (buildOf assets) (AssetFile.path AssetFile.``app``)
            Expect.equal reply.Status 404 "nothing to serve"
            Expect.stringContains (reply.Body.toString ()) "not built" "and it names the reason"

        testCase "a request that offers brotli gets the file as brotli" <| fun () ->
            // What every browser over HTTPS sends. The 2.3 MB client goes out as 0.51 MB, and
            // what the page reads is still exactly the file.
            Expect.equal
                (sheetAs "brotli" (Some "gzip, deflate, br, zstd"))
                (Some "br", sheet)
                "sent as brotli, and it decodes to the file"

        testCase "a request that offers no coding gets the file itself" <| fun () ->
            Expect.equal (sheetAs "identity" None) (None, sheet) "sent as itself"

        testCase "a coding the request refuses is never sent" <| fun () ->
            // `q=0` refuses a coding (RFC 9110 §12.5.3). The stored brotli copy is the build's
            // first choice, and the request's refusal outranks it.
            Expect.equal
                (sheetAs "refused" (Some "br;q=0, gzip"))
                (Some "gzip", sheet)
                "brotli refused, so gzip, and it decodes to the file"

        testCase "a file with stored copies varies by Accept-Encoding in every coding" <| fun () ->
            // A cache between a browser and this process keys the reply by the URL alone unless
            // it is told otherwise. Told in only one coding, it can still give the file itself
            // to a client that asked for brotli, or brotli to one that cannot decode it.
            withEncodedAssets "vary" (fun assets ->
                let varies (acceptEncoding: string option) =
                    let reply = requestInto assets (buildOf assets) (AssetFile.path AssetFile.``app``) acceptEncoding
                    Map.tryFind "vary" reply.Headers
                Expect.equal
                    ([ Some "br"; Some "gzip"; None ] |> List.map varies)
                    [ Some "accept-encoding"; Some "accept-encoding"; Some "accept-encoding" ]
                    "every reply says what it varies by")

        testCase "a stored copy that does not decode to its file refuses the boot" <| fun () ->
            // A file replaced in place beside an older build's copy. Served, the copy would give
            // a browser that offers brotli the OLD program at the NEW address, `immutable`, while
            // every other client ran the new one.
            let dir = "tests/Yession.Tests/out/.assets/stale-copy"
            TestFiles.removeTree dir
            TestFiles.ensureDir dir
            TestFiles.write (dir + "/" + AssetFile.path AssetFile.``app``) sheet
            TestFiles.writeBytes
                (dir + "/" + AssetFile.encodedPath AssetFile.``app`` ContentEncoding.Brotli)
                (Zlib.brotliCompress (Node.Api.buffer.Buffer.from ("an older stylesheet", Node.Buffer.BufferEncoding.Utf8)))
            Expect.throwsC
                (fun () -> Assets.load dir |> ignore)
                (fun error -> Expect.stringContains error.Message (AssetFile.path AssetFile.``app``) "it names the file")

        testCase "a document names a file through the build's address" <| fun () ->
            withAssets "urls" (fun assets ->
                let inShell, _ = DocumentBase.declare ""
                let url = RelativeUrl.inDocument inShell (AssetBuild.url assets.Build AssetFile.``app``)
                Expect.isFalse (url.StartsWith "/") "relative, so a path-mounted session resolves it under its own prefix"
                Expect.equal
                    (SessionRoute.parse "GET" (RelativeUrl.under "" (AssetBuild.url assets.Build AssetFile.``app``)))
                    (Some (Asset (buildOf assets, AssetFile.path AssetFile.``app``)))
                    "and what the document names is what the router claims")

        testCase "the set holds every declared file, each with its own path" <| fun () ->
            // `all` is hand-listed — F# will not enumerate a union's cases without reflection,
            // and `AssetFile` compiles to the browser too. So the count is checked HERE, where
            // reflection is affordable: a case added to the type and forgotten in the list is
            // never built and never served, and this is what says so.
            Expect.equal
                (List.length AssetFile.all)
                (Reflection.FSharpType.GetUnionCases(typeof<AssetFile>).Length)
                "every case of the type is in the list"
            let paths = AssetFile.all |> List.map AssetFile.path
            Expect.equal (List.distinct paths) paths "no two cases name the same file"
            Expect.equal
                (paths |> List.filter (fun path -> (AssetFile.ofPath path).IsNone))
                []
                "and every declared path resolves back to its file"
    ]
