namespace Yession.App

/// A content coding that a build stores a file in, beside the file itself
/// (`AssetFile.encodings`). A server then hands a browser the compressed bytes and never runs
/// a compressor itself.
[<RequireQualifiedAccess>]
type ContentEncoding =
    | Brotli
    | Gzip

module ContentEncoding =

    /// The coding's token on the wire, in `Accept-Encoding` and `Content-Encoding` alike.
    let token (encoding: ContentEncoding) : string =
        match encoding with
        | ContentEncoding.Brotli -> "br"
        | ContentEncoding.Gzip -> "gzip"

    /// What the stored copy's name adds to the file's own: `client.js.br` beside `client.js`.
    /// The build writes this name and the server reads it, so both read it here.
    let suffix (encoding: ContentEncoding) : string =
        match encoding with
        | ContentEncoding.Brotli -> ".br"
        | ContentEncoding.Gzip -> ".gz"

/// Every static file a build ships, declared once — the case, its path, and what its bytes
/// ARE. Three consumers read this and nothing else: `tasks.fsx` (which produces each file),
/// `Assets` (which reads and serves them), and the documents that link them. Each consumer
/// matches over the type, so adding a file is a compile error everywhere until it is handled.
/// That is the point of a union here rather than a directory listing: the build cannot ship
/// what the server will not serve, and the server cannot claim what the build does not ship.
///
/// This does NOT make one process's set another's business. A session upgraded on its own has
/// its own binary, so its own declaration, and serves faces this Manager has never heard of —
/// the route (`SessionRoute.Asset`) still carries a path and nothing more. What is exhaustive
/// is a build against ITSELF.
///
/// The identifier would be the file name if F# allowed it. It does not: `.` and `/` are
/// invalid in a union case even inside backticks (FS0883), and a lowercase case needs
/// `RequireQualifiedAccess` (FS0053, which is why the attribute is here). So the case is the
/// backticked stem, and the name lives exactly once — in `describe`, beside what the bytes
/// are, because the two are one fact. Telling a browser the wrong thing about bytes is the same
/// class of bug as serving the wrong bytes: a stylesheet that is not `text/css` is DROPPED by
/// a standards-mode document, and a module script at a non-JS type is refused outright.
[<RequireQualifiedAccess>]
type AssetFile =
    /// The browser client bundle (esbuild over the Fable output).
    | ``client``
    /// The Manager page's program — the fragment swaps, the rows stream, focus kept through
    /// both — bundled the same way from its own entry in the browser project.
    | ``manager-page``
    /// The session shell's service worker, bundled from its own entry in the browser project
    /// (`Yession.Browser.ServiceWorker`). In the set because the set is what every deployment
    /// ships. A browser registers it from the session's mount root rather than from here, with
    /// the build's config in front of it (`Codecs.WorkerConfig`), because a worker controls
    /// only its own path and below.
    | ``service-worker``
    /// The shell's stylesheet (Tailwind over `app/tailwind.css`).
    | ``app``
    /// The replay player's stylesheet, its own file because the shell defers it.
    | ``player``
    // The faces, vendored under `app/fonts` (all SIL OFL 1.1; see the LICENCE files beside
    // them). Three families for four voices, because the agent speaks in the system's face —
    // sans is the machine, serif is the person, and the terminal is the terminal.
    //
    // One case per FACE, not per family, so a weight a stylesheet asks for cannot be forgotten
    // by the build — and the weights are exactly the ones the surfaces wear: the chrome sets
    // four (and the agent rides on them), a person's three, a terminal two (400, and 600
    // because that is what ANSI bold renders as).
    | ``noto-sans-200``
    | ``noto-sans-300``
    | ``noto-sans-400``
    | ``noto-sans-600``
    | ``neon-400``
    | ``neon-600``
    | ``source-serif-350``
    | ``source-serif-400``
    | ``source-serif-600``

module AssetFile =

    /// What a file's bytes are. Two facts follow from it: what a browser is told about them
    /// (`contentType`), and whether a compressed copy gains anything (`encodings`).
    type private Bytes =
        | Script
        | Stylesheet
        | Face

    /// Where the file sits inside the asset set, and what its bytes are. THE declaration: no
    /// other place in the product spells an asset's name.
    let private describe (file: AssetFile) : string * Bytes =
        match file with
        | AssetFile.``client`` -> "client.js", Script
        | AssetFile.``manager-page`` -> "manager-page.js", Script
        | AssetFile.``service-worker`` -> "service-worker.js", Script
        | AssetFile.``app`` -> "app.css", Stylesheet
        | AssetFile.``player`` -> "player.css", Stylesheet
        | AssetFile.``noto-sans-200`` -> "fonts/noto-sans-latin-200-normal.woff2", Face
        | AssetFile.``noto-sans-300`` -> "fonts/noto-sans-latin-300-normal.woff2", Face
        | AssetFile.``noto-sans-400`` -> "fonts/noto-sans-latin-400-normal.woff2", Face
        | AssetFile.``noto-sans-600`` -> "fonts/noto-sans-latin-600-normal.woff2", Face
        | AssetFile.``neon-400`` -> "fonts/monaspace-neon-latin-400-normal.woff2", Face
        | AssetFile.``neon-600`` -> "fonts/monaspace-neon-latin-600-normal.woff2", Face
        | AssetFile.``source-serif-350`` -> "fonts/source-serif-4-latin-350-normal.woff2", Face
        | AssetFile.``source-serif-400`` -> "fonts/source-serif-4-latin-400-normal.woff2", Face
        | AssetFile.``source-serif-600`` -> "fonts/source-serif-4-latin-600-normal.woff2", Face

    let path (file: AssetFile) : string = fst (describe file)

    /// A module script is REFUSED at anything but a JavaScript type, and a stylesheet in a
    /// standards-mode document is dropped at anything but `text/css` — both measured, by
    /// serving the set as `application/octet-stream` and watching the page paint nothing and
    /// the client never start. `font/woff2` is the odd one out: a browser sniffs the container
    /// and would take the face regardless. It is here because the set says what its bytes are,
    /// and a font is not an unlabelled blob.
    let contentType (file: AssetFile) : string =
        match snd (describe file) with
        | Script -> "text/javascript; charset=utf-8"
        | Stylesheet -> "text/css; charset=utf-8"
        | Face -> "font/woff2"

    /// The codings the build stores this file in beside itself, most preferred first. Text
    /// shrinks four to five times: the 2.3 MB client is 0.51 MB as brotli at quality 11, and
    /// 0.64 MB as gzip. A browser offers `br` only over HTTPS, so gzip is what a session
    /// reached over plain HTTP gets. A woff2 face is brotli inside already, and gains nothing.
    let encodings (file: AssetFile) : ContentEncoding list =
        match snd (describe file) with
        | Script
        | Stylesheet -> [ ContentEncoding.Brotli; ContentEncoding.Gzip ]
        | Face -> []

    /// Where the build stores the file in one coding, inside the asset set.
    let encodedPath (file: AssetFile) (encoding: ContentEncoding) : string =
        path file + ContentEncoding.suffix encoding

    /// The whole set: what a build produces, and what a server reads. Hand-listed, because F#
    /// will not enumerate a union's cases without reflection and this compiles to the browser
    /// too — so the suite counts the cases by reflection instead, where that is affordable, and
    /// fails when one is missing here. The same shape the route contract's `every` uses.
    let all =
        [ AssetFile.``client``
          AssetFile.``manager-page``
          AssetFile.``service-worker``
          AssetFile.``app``
          AssetFile.``player``
          AssetFile.``noto-sans-200``
          AssetFile.``noto-sans-300``
          AssetFile.``noto-sans-400``
          AssetFile.``noto-sans-600``
          AssetFile.``neon-400``
          AssetFile.``neon-600``
          AssetFile.``source-serif-350``
          AssetFile.``source-serif-400``
          AssetFile.``source-serif-600`` ]

    /// The file a request's path names, if it names one at all. The lookup a server does — and
    /// the reason nothing derived from a request path ever reaches the file system.
    let ofPath (requested: string) : AssetFile option =
        all |> List.tryFind (fun file -> path file = requested)
