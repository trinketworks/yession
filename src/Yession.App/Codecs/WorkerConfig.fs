namespace Yession.App.Codecs

open Thoth.Json
open Fable.BrowserExtras

/// What the session shell's service worker is told about the build it serves, and how it is
/// told. The worker is a compiled program (`Yession.Browser.ServiceWorker`), one bundle for
/// every session; what varies is what only the SERVER knows — which asset set it read at boot,
/// and where under its mount each thing is. So the server serves the bundle with this record in
/// front of it, and the worker decodes it before it does anything else.
///
/// In front of the bundle rather than anywhere else, and the alternatives are why:
///
/// * **Not baked in at build time.** The build digest is a digest of the asset set, which this
///   bundle is part of — the bundle cannot contain the address of the set that contains it.
/// * **Not a query string on the registration URL.** The page that registers the worker would
///   then have to know the set's file list, which only the server reading the directory knows.
/// * **Not fetched by the worker.** A worker is stopped and restarted at the browser's whim,
///   and `fetch` has to be answered synchronously from state it already has — a config that
///   arrived over the network after start-up would be a config the first event did not have.
///
/// And it keeps the property the browser's update check depends on: `Build` is in the bytes, so
/// a new build is a byte-different worker — the browser installs it, and `activate` lets go of
/// what this worker's scope kept under any other build (`store`).
module WorkerConfig =

    /// One build's worth of what the worker keeps. Every address is relative to the worker's
    /// own scope (`DocumentBase.serviceWorker`), which is the mount root — the worker resolves
    /// them against `self.registration.scope`, so a path-mounted session keeps its own.
    [<RequireQualifiedAccess>]
    type Config =
        { /// The asset set's digest. Names the store (`store`), so one build's keep is one store.
          Build: string
          /// The shell document's address.
          Shell: string
          /// Where every static file sits (`SessionRoute.assetsPrefix`).
          Assets: string
          /// What this build ships, named by the server that ships it — read from the same map
          /// it answers from, never a list kept by hand.
          Keep: string list }

    let private encoder (config: Config) =
        Encode.object
            [ "build", Encode.string config.Build
              "shell", Encode.string config.Shell
              "assets", Encode.string config.Assets
              "keep", config.Keep |> List.map Encode.string |> Encode.list ]

    let private decoder: Decoder<Config> =
        Decode.object (fun get ->
            { Config.Build = get.Required.Field "build" Decode.string
              Config.Shell = get.Required.Field "shell" Decode.string
              Config.Assets = get.Required.Field "assets" Decode.string
              Config.Keep = get.Required.Field "keep" (Decode.list Decode.string) })

    let toJson (config: Config) : string = config |> encoder |> Encode.toString 0

    let ofJson (json: string) : Result<Config, string> = Decode.fromString decoder json

    /// Where the config sits between the two: a property of the worker's global scope, set by
    /// the statement in front of the bundle and read by the bundle.
    let private carried : PageGlobal<string> = PageGlobal.named "yessionWorkerConfig"

    /// The worker as served for one build: the config published, then the program.
    let script (config: Config) (program: string) : string =
        PageGlobal.script carried (toJson config) + program

    /// The config this worker was served with — the worker's half of `script`. An `Error` is a
    /// worker served without one, or with one it cannot read: never a default, because a
    /// worker guessing which build it belongs to would keep the wrong one.
    let served () : Result<Config, string> =
        match PageGlobal.tryGet carried with
        | Some json -> ofJson json
        | None -> Error "served without a config (the server puts one in front of the program)"

    /// How a build from before stores were swept by entry named its store. Its worker, when it
    /// starts, drops every store under this prefix but its own, and such a build still runs
    /// wherever a session was started from one.
    let private olderPrefix = "yession/shell/"

    /// What every store `store` names starts with. Not `olderPrefix`, because an older build's
    /// worker drops whatever is under that one. The space keeps it apart from the page's own
    /// stores, which are `yession/` and then a session id or a host (`Yession.Browser.Browser`),
    /// and neither of those can hold one.
    let private storePrefix = "yession/service worker/"

    /// The store a worker on `build` keeps in: what it precaches, and what it keeps on the way
    /// past.
    ///
    /// One per BUILD, and shared by every scope on that build. Cache Storage belongs to the
    /// origin, and a path-mounted deployment serves every session from one origin, each session
    /// with a worker scoped to its own mount and on its own build. So no store belongs to one
    /// worker. A worker that starts lets go of the ENTRIES it answers for in another build's
    /// store, and drops a store only when nothing is left in it
    /// (`Yession.Browser.ServiceWorker`). A worker that dropped every store but its own took the
    /// offline open of every other session on the origin with it.
    let store (build: string) : string = storePrefix + build

    /// The store a worker on `build` keeps in, where that build is from before stores were swept
    /// by entry.
    let olderStore (build: string) : string = olderPrefix + build

    /// Whether `name` is a store that some build's worker keeps in, this design's or the older one.
    let isStore (name: string) : bool =
        name.StartsWith (storePrefix, System.StringComparison.Ordinal)
        || name.StartsWith (olderPrefix, System.StringComparison.Ordinal)
