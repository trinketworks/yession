module Yession.Host.Assets

// The static asset service: the files a build ships, read once and served by path, by whichever
// process is running. Both bins use it — the Session for the client shell, the Manager
// for its own page — and neither one names a single asset.
//
// That ignorance is the point. A session may be upgraded on its own (`--spawn-bin`
// points at a floating install, Plan 11) and can then bring a typeface, a stylesheet, an image
// that the Manager beside it has never heard of. Nothing here has to learn about it: the
// directory the build left is the whole contract, and the route (`SessionRoute.Asset`) names a
// path and nothing else.
//
// The digest addresses the SET, not each file. One address for the whole directory is what lets
// a stylesheet reference a face by a plain relative name — `url(fonts/x.woff2)` inside
// `assets/<build>/app.css` resolves to `assets/<build>/fonts/x.woff2` — so nothing rewrites CSS
// at build time and nothing has to agree about naming. Immutability holds all the same: any
// byte of any file changes the digest, which changes every address in the set.
//
// Text goes out compressed, and the BUILD compresses it, not this process
// (`AssetFile.encodings`, `encodeAssets` in `tasks.fsx`). A browser that offers a coding gets
// the stored copy in it, and every other client gets the file itself. The client bundle is
// 2.3 MB, and every session has its own address for it, so a phone fetches it again for each
// new session and each new build. As brotli at quality 11 it is 0.51 MB. That quality takes
// four seconds of CPU for the bundle alone. The build pays it once per build. Paid here, it
// would be paid once per PROCESS, and a session is a process: each launch would compress the
// same bytes again, and the first page of a session launched a moment before would get them
// uncompressed or late. A lower quality at boot leaves a tenth of the gain behind and still
// costs every launch. So the compressor is in one place, the build, and this file only picks
// a stored copy.

open Fable.Core
open Fable.Core.JsInterop
open Fable.NodeExtras
open Node.Api
open Node.Buffer
open Yession.App
open Yession.Host.Interop

/// The packaged location: `assets/` beside the running bundle, which is the package root once
/// esbuild has flattened everything into one file.
let private packagedAssets : Node.Url.URL = urlBesideModule "./assets"

/// Why a root did not yield a declared file.
///
/// Two facts wearing one answer is how a permissions fault came to read as "run `build`". They
/// are told apart by the errno Node puts on the error, and only `ENOENT` is an absence: every
/// other one — `EACCES`, `EISDIR`, `EIO`, `EPERM` — says the path is THERE and this process
/// cannot have it.
[<RequireQualifiedAccess>]
type private Missing =
    /// Not there. The un-built case, and the only reason to try the next root.
    | Absent
    /// There and unreadable — a permission, a directory where a file belongs, a mount that
    /// went away. No later root answers for this, because nothing about it is about absence.
    | Unreadable of path: string * reason: string

/// One declared file's bytes from ONE root, or why that root did not have them.
///
/// Bytes, not text: a set holds woff2 as readily as CSS, and `utf8` would mangle it.
let private readFrom (root: string) (path: string) : Result<Buffer, Missing> =
    let full = root + "/" + path
    try Ok (fs.readFileSync full)
    with error ->
        match Fable.NodeExtras.Errors.errno error with
        | Some "ENOENT" -> Error Missing.Absent
        | _ -> Error (Missing.Unreadable (full, error.Message))

/// One declared file's bytes, from the package's `assets/` when installed and the build output
/// when developing.
///
/// A root that does not HAVE the file is not a failure, it is the other root's turn, and both
/// roots not having it is `Missing.Absent` — the un-built case, which `load` boots as an empty
/// set rather than a crash. A root that has it and cannot read it stops there: the next root
/// cannot speak to a fault that is not about absence, and finding the file elsewhere would
/// leave a broken deployment serving as if it were whole.
let private readFile (packaged: string) (fallback: string) (path: string) : Result<Buffer, Missing> =
    let rec pick roots =
        match roots with
        | [] -> Error Missing.Absent
        | root :: rest ->
            match readFrom root path with
            | Error Missing.Absent -> pick rest
            | answer -> answer
    pick [ packaged; fallback ]

/// One digest over the whole set: every path and every byte, in the map's own (sorted) order,
/// so the same set always addresses the same. Twelve base64url characters, the same content
/// address `Interop.contentDigest` gives a document.
let private digestEntries (entries: (string * Buffer) array) : string =
    let hash = crypto.createHash "sha256"
    for path, bytes in entries do
        hash.update path |> ignore
        hash.update bytes |> ignore
    // The digest as bytes, encoded here rather than by `digest(encoding)` — which Fable.Node
    // types as returning `obj`, so the string would be an unchecked cast away.
    (hash.digest().toString base64url).Substring (0, 12)

/// What a build ships, and the one address it all sits under.
type AssetSet =
    { Build: AssetBuild
      Files: Map<string, Buffer>
      /// The copies the build stored of each file in its codings (`AssetFile.encodings`), most
      /// preferred first, by the file's path. Every file in `Files` has an entry, and a file
      /// the build stored no copy of has an empty one.
      ///
      /// Outside the digest. `load` refuses a copy that does not decode to its file, so a copy
      /// says nothing about the content that the file does not, and an address still names
      /// exactly one content, whatever coding carries it.
      Encoded: Map<string, (ContentEncoding * Buffer) list> }

/// A copy the build stored of a file in one coding, kept only if it decodes to the file.
///
/// The build writes each copy from the file it has just made, in a directory it empties first,
/// so the two agree whenever the build made both. This guards the case where it did not: a
/// file replaced in place beside the copy of an older one. Served, that copy would give every
/// browser that offers the coding the OLD program at the NEW address, `immutable`, while every
/// other client ran the new one. So the boot stops, as it does for an unreadable file. The
/// check decodes each copy once per process: about 16 ms for the 2.3 MB client.
let private verified (path: string) (bytes: Buffer) (encoding: ContentEncoding) (stored: Buffer) =
    let decode =
        match encoding with
        | ContentEncoding.Brotli -> Zlib.brotliDecompress
        | ContentEncoding.Gzip -> Zlib.gunzip
    let decoded =
        try Ok (decode stored)
        with error -> Error error.Message
    match decoded with
    | Ok decoded when decoded.equals bytes -> encoding, stored
    | Ok _ ->
        failwithf
            "the stored %s copy of %s does not decode to %s. Build the asset set again (run: build)."
            (ContentEncoding.token encoding)
            path
            path
    | Error reason ->
        failwithf
            "the stored %s copy of %s cannot be decoded (%s). Build the asset set again (run: build)."
            (ContentEncoding.token encoding)
            path
            reason

/// Read the asset set once, at boot. Per process, never per request: the addresses a shell
/// hands out have to be the addresses this process will answer for, and a re-read could drift
/// from the document that named them.
///
/// The DECLARED set is what makes a short one readable: a file no root has was never built, and
/// an empty set is the developer case `serve` names. So absence boots, and a declared file that
/// is there and unreadable does NOT — it is a fault in this deployment, and a Manager serving a
/// blank shell while telling whoever looks to run `build` is an empty set standing in for a
/// permissions fault. The refusal names the file and what the OS said about it, which is the
/// only place that diagnosis still exists.
///
/// A stored copy in a coding is read the same way, and its absence boots too: the file is then
/// served as itself. A copy that is there and does not decode to its file does not boot
/// (`verified`).
let load (fallbackDir: string) : AssetSet =
    let packaged = FileUrls.toPath packagedAssets
    let read (path: string) : Buffer option =
        match readFile packaged fallbackDir path with
        | Ok bytes -> Some bytes
        | Error Missing.Absent -> None
        | Error (Missing.Unreadable (full, reason)) ->
            failwithf "declared asset %s exists, but it is not readable at %s: %s" path full reason
    let present =
        AssetFile.all
        |> List.choose (fun file -> read (AssetFile.path file) |> Option.map (fun bytes -> file, bytes))
    let files = present |> List.map (fun (file, bytes) -> AssetFile.path file, bytes) |> Map.ofList
    let encoded =
        present
        |> List.map (fun (file, bytes) ->
            let stored =
                AssetFile.encodings file
                |> List.choose (fun encoding ->
                    read (AssetFile.encodedPath file encoding)
                    |> Option.map (verified (AssetFile.path file) bytes encoding))
            AssetFile.path file, stored)
        |> Map.ofList
    { Build = AssetBuild (digestEntries (Map.toArray files))
      Files = files
      Encoded = encoded }

/// The set this process serves: the build output, or wherever `YESSION_ASSETS` says an
/// operator has put it. Read HERE, once, rather than by each server that wants one — a second
/// reader is a second default, and a deployment that gave the two of them different answers
/// would serve a stylesheet from one build beside the faces of another. One variable for the
/// whole directory, for the same reason `load` addresses the set rather than each file.
let configured () : AssetSet = load (envOr "YESSION_ASSETS" "app/out/public/assets")

/// The weight a request's `Accept-Encoding` gives one coding (RFC 9110 §12.5.3): the coding's
/// own `q`, else the weight of `*`, else 0. A weight of 0 refuses the coding, and a request
/// with no header names no coding, so it gets the file itself. An entry whose `q` is not a
/// number is dropped, since no weight can be read from it.
let private weightIn (acceptEncoding: string option) (encoding: ContentEncoding) : float =
    let offers =
        match acceptEncoding with
        | None -> []
        | Some header ->
            [ for entry in header.Split ',' do
                  match entry.Split ';' |> Array.map (fun part -> part.Trim ()) |> List.ofArray with
                  | coding :: parameters when coding <> "" ->
                      let weight =
                          parameters
                          |> List.tryPick (fun parameter ->
                              if parameter.ToLowerInvariant().StartsWith "q=" then Some (parameter.Substring 2) else None)
                      match weight with
                      | None -> yield coding.ToLowerInvariant (), 1.0
                      | Some text ->
                          match System.Double.TryParse text with
                          | true, q -> yield coding.ToLowerInvariant (), q
                          | false, _ -> ()
                  | _ -> () ]
    let weightOf (coding: string) = offers |> List.tryFind (fun (offered, _) -> offered = coding) |> Option.map snd
    match weightOf (ContentEncoding.token encoding) with
    | Some q -> q
    | None -> weightOf "*" |> Option.defaultValue 0.0

/// The stored copy to send for a request: the one the request weighs highest, and on a tie the
/// first, which is the one the build prefers (`AssetFile.encodings` lists them in that order).
/// `None` when the request accepts none of them, which sends the file itself.
let private chosen (acceptEncoding: string option) (stored: (ContentEncoding * Buffer) list) =
    let accepted =
        stored
        |> List.map (fun (encoding, bytes) -> weightIn acceptEncoding encoding, (encoding, bytes))
        |> List.filter (fun (q, _) -> q > 0.0)
    match accepted with
    | [] -> None
    | _ ->
        let best = accepted |> List.map fst |> List.max
        accepted |> List.tryFind (fun (q, _) -> q = best) |> Option.map snd

/// Serve one file, but only at this build's address, in the best coding the request accepts.
///
/// A `build` that is not ours is a stale document asking for a set this process no longer
/// ships, and it gets the same 404 an unknown path does — which sends the browser back to the
/// shell, where it revalidates and learns the set that does exist. Answering with CURRENT bytes
/// at an OLD address would write them into an `immutable` cache entry: wrong for a year, and
/// unfixable from the server.
///
/// A file the build stored copies of says `Vary: accept-encoding` in every coding it goes out
/// in, the file itself included, so a cache between the two ends never gives one client's
/// coding to another.
let serve (assets: AssetSet) (build: string) (path: string) (acceptEncoding: string option) (res: ServerResponse) =
    let found =
        if AssetBuild build = assets.Build then
            AssetFile.ofPath path
            |> Option.bind (fun file -> Map.tryFind path assets.Files |> Option.map (fun bytes -> file, bytes))
        else None
    match found with
    | Some (file, bytes) ->
        // `load` gives every file it read an entry, so the default is never taken. It says what
        // a missing entry would mean: no stored copy.
        let stored = Map.tryFind path assets.Encoded |> Option.defaultValue []
        let sent = chosen acceptEncoding stored
        let vary = if stored.IsEmpty then [] else [ ResponseHeader.Vary "accept-encoding" ]
        let coding =
            match sent with
            | Some (encoding, _) -> [ ResponseHeader.ContentEncoding (ContentEncoding.token encoding) ]
            | None -> []
        res.writeHead (
            200,
            [ ResponseHeader.ContentType (AssetFile.contentType file)
              ResponseHeader.CacheControl CachePolicy.asset ]
            @ vary
            @ coding)
        res.``end`` (
            match sent with
            | Some (_, encoded) -> encoded
            | None -> bytes)
    | None ->
        res.writeHead (404, [ ResponseHeader.ContentType "text/plain" ])
        // An EMPTY set is the developer case — nothing was built — and saying so beats a bare
        // 404 on an address that looks perfectly reasonable.
        res.``end`` (if Map.isEmpty assets.Files then "not built (run: build)" else "stale asset address (reload)")
