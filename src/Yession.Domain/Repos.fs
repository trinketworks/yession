namespace Yession.Domain.Repos

open Yession.Domain

/// The session's repos, projected from events (Plan 14). The agent's git verbs and the
/// settings panel are two interfaces over one Process-side function; this projection is
/// the read model both render — deterministic, a pure function of the ordered event
/// sequence, like `EnvironmentStatus`.

type SessionRepo =
    { Repo : RepoRef
      /// The branch the checkout is on, per the last recorded add/switch. The FILESYSTEM
      /// is the truth (a terminal can move a branch without an event); this is the last
      /// state the repo manager recorded, which the manager itself reconciles on list.
      Branch : string
      /// Who brought the repo in -- what the shared-trust disclosure names.
      AddedBy : ActorRef
      /// The checkout's root `AGENTS.md`, as read when this repo was added -- repo-
      /// authored convention info, not something the projection or the operator wrote.
      /// `None` when the checkout had none, or a re-add's read found none.
      AgentsMd : string option
      /// The skills that the checkout holds, as the last `RepoSkillsChanged` recorded them.
      /// Empty until the first read finds one. The session reads the checkout before each
      /// turn, so this is not the `AgentsMd` rule: an add does not set it, and a new add of
      /// the same repo keeps it.
      Skills : SkillSummary list }

type ReposProjection =
    { Repos : SessionRepo list }

module ReposProjection =

    let empty : ReposProjection = { Repos = [] }

    /// Fold one event. A repo is here once its clone is (`RepoCloned`), not when it was
    /// asked for. Re-adding an existing repo replaces its entry (the clone was re-verified;
    /// the newest add wins), keeping list order stable otherwise. The skills are not the
    /// add's to say: a new add keeps the list that the last read recorded, and the fold drops
    /// a list for a repo that is not here.
    let applyEvent (proj: ReposProjection) (event: SessionEvent) : ReposProjection =
        match event with
        | RepoCloned r ->
            match proj.Repos |> List.tryFind (fun s -> s.Repo = r.Repo) with
            | Some known ->
                let entry = { Repo = r.Repo; Branch = r.Branch; AddedBy = r.Actor; AgentsMd = r.AgentsMd; Skills = known.Skills }
                { Repos = proj.Repos |> List.map (fun s -> if s.Repo = r.Repo then entry else s) }
            | None ->
                { Repos = proj.Repos @ [ { Repo = r.Repo; Branch = r.Branch; AddedBy = r.Actor; AgentsMd = r.AgentsMd; Skills = [] } ] }
        | RepoSkillsChanged c ->
            { Repos = proj.Repos |> List.map (fun s -> if s.Repo = c.Repo then { s with Skills = c.Skills } else s) }
        | RepoRemoved r ->
            { Repos = proj.Repos |> List.filter (fun s -> s.Repo <> r.Repo) }
        | RepoBranchSwitched r ->
            { Repos =
                proj.Repos
                |> List.map (fun s -> if s.Repo = r.Repo then { s with Branch = r.Branch } else s) }
        | _ -> proj

    let tryFind (repo: RepoRef) (proj: ReposProjection) : SessionRepo option =
        proj.Repos |> List.tryFind (fun s -> s.Repo = repo)

/// One repo as the verbs and the panel report it. WHICH repos is the log's answer (the
/// projection above); each one's state is the FILESYSTEM's — the checkout is the truth, and
/// a listing that disagreed with `git status` would teach everyone to distrust the panel.
type RepoListing =
    { Repo : RepoRef
      Branch : string
      /// Uncommitted changes present. Told, not fixed: resume drift is a fact to
      /// surface, never something a list call quietly cleans.
      Dirty : bool
      /// Where the checkout is, as a TERMINAL in this session sees it — the one fact an
      /// agent needs to do anything with a repo it just cloned, and the one nothing used
      /// to tell it. Answering "added octo/hello" and leaving the path to be guessed is
      /// how a clone turns into `ls ~/repos`, twice, and then a turn that ran out of steps.
      ///
      /// Said from where terminals start NOW, so it changes when the shell profile does.
      /// Anything compared with a profile takes `Checkout` instead.
      Path : string
      /// The same checkout said from the default sandbox's root: what a profile pointing
      /// at it holds, whatever the profile is at the moment.
      Checkout : Yession.Domain.Sandboxes.RootPath }

/// One repo the log records, as git read its checkout: listed, or unreadable with
/// git's reason.
///
/// A case of its own rather than a failure of the whole listing, because one directory git
/// cannot read says nothing about its neighbours. It used to say everything: a worktree the
/// agent made inside a container left a `.git` FILE pointing at `/repos/…`, a path only that
/// container has, and the session's listing stopped at it. The fold that reads every
/// checkout's `yession.yaml` then read none, and a relaunched session refused to start a
/// sandbox its healthy repo declared (session TNQDWN3T).
[<RequireQualifiedAccess>]
type RepoRead =
    | Listed of RepoListing
    | Unreadable of RepoUnreadable

/// A checkout git could not read, named by repo and by the path a terminal reaches it at,
/// so whoever reads the reason knows which directory to look at.
and RepoUnreadable =
    { Repo : RepoRef
      Path : string
      Reason : string }

module RepoRead =

    let repo (read: RepoRead) : RepoRef =
        match read with
        | RepoRead.Listed listing -> listing.Repo
        | RepoRead.Unreadable unreadable -> unreadable.Repo

    let listed (reads: RepoRead list) : RepoListing list =
        reads |> List.choose (function RepoRead.Listed listing -> Some listing | RepoRead.Unreadable _ -> None)

    let unreadable (reads: RepoRead list) : RepoUnreadable list =
        reads |> List.choose (function RepoRead.Unreadable unreadable -> Some unreadable | RepoRead.Listed _ -> None)

/// One repository a person could choose, as the provider lists it — enough to choose it
/// and to clone it. Provider-neutral by construction: a forge's listing is decoded into
/// this in the session, and the browser's picker reads only this.
///
/// The name is the one the PROVIDER calls canonical, which is the fact a clone cannot
/// learn: github.com follows a renamed repository's old name with a redirect, so a
/// checkout made from one clones fine and keeps an `origin` the provider no longer answers
/// to by that name. A repo chosen from a listing was named by the provider.
[<RequireQualifiedAccess>]
type RepoCandidate =
    { Repo : RepoRef
      Description : string option
      DefaultBranch : string
      /// Whether the credential is what makes it visible: a private repo chosen here will
      /// not clone for a session whose credential cannot see it.
      Private : bool
      /// When it was last pushed to, as the provider reports it — what "recent" is ordered by.
      PushedAt : string option }

/// One page of a listing, and the way to ask for what follows it.
///
/// `Next` is OPAQUE, and that is the whole of its contract: the session mints it, the
/// browser carries it back unread, and the session alone knows what is in it. Opaque means
/// the browser cannot compose one — so what the next page IS stays a decision of the side
/// that talks to the provider, and a forge that pages by cursor rather than by number needs
/// no change here.
///
/// `None` is the end of the listing, said once, rather than a page that comes back empty.
[<RequireQualifiedAccess>]
type RepoPage =
    { Candidates : RepoCandidate list
      Next : string option }

/// One page of a repository's branches, on the same terms as `RepoPage` and for the same
/// reason: a repository with six hundred branches is read the way one with six is, and what
/// the next page IS stays the provider side's to decide.
[<RequireQualifiedAccess>]
type BranchPage =
    { Names : string list
      Next : string option }

module RepoListing =

    /// Render one listing line the way both interfaces say it.
    let describe (listing: RepoListing) : string =
        sprintf
            "%s (branch %s%s) at %s"
            (RepoRef.value listing.Repo)
            listing.Branch
            (if listing.Dirty then ", uncommitted changes" else "")
            listing.Path

/// What a pasted link, or a typed name, asks for: a repository, one of its branches, or a
/// pull request — the three things a person copies out of a forge's address bar.
///
/// A link is read here rather than sent to the provider to resolve, because two of the
/// three need no provider at all: `owner/name` is already what `add_repo` takes, and a
/// branch link is that plus a switch. Only a pull request has to be asked about, since
/// which repository and branch it comes FROM is a fact only the provider holds — a fork's
/// as often as not.
[<RequireQualifiedAccess>]
type RepoLink =
    | Repo of RepoRef
    | Branch of RepoRef * branch: string
    | PullRequest of RepoRef * number: int

module RepoLink =

    /// The hosts a link is recognised under. github.com is the one this session clones from
    /// (`RepoRef.cloneUrl`), so a link anywhere else is not a repo link, whatever its path.
    let private hosts = [ "github.com"; "www.github.com" ]

    let private stripPrefix (prefix: string) (text: string) : string option =
        if text.StartsWith prefix then Some (text.Substring prefix.Length) else None

    /// The path under the host, when `text` is a URL to one of `hosts`: `https://`,
    /// `http://`, or bare — because a URL copied from a browser has a scheme and one read
    /// off a page often does not.
    let private hostedPath (text: string) : string option =
        let unschemed =
            stripPrefix "https://" text
            |> Option.orElse (stripPrefix "http://" text)
            |> Option.defaultValue text
        hosts
        |> List.tryPick (fun host -> stripPrefix (host + "/") unschemed)

    /// A path's tail with the query and fragment gone — a link to a pull request's files
    /// tab, or a branch link with a search in it, is still a link to that thing.
    let private untailed (text: string) : string =
        let cut (c: char) (s: string) =
            match s.IndexOf c with
            | -1 -> s
            | i -> s.Substring (0, i)
        text |> cut '?' |> cut '#'

    /// Read what a link asks for, or nothing when it is not one. The forms:
    ///
    ///   owner/name                       owner/name.git
    ///   github.com/owner/name            https://github.com/owner/name/
    ///   git@github.com:owner/name.git
    ///   https://github.com/owner/name/tree/<branch>      branches carry `/`
    ///   https://github.com/owner/name/pull/<n>           and anything after the number
    ///
    /// A `blob` link is deliberately not one: `blob/main/src/x.fs` does not say where the
    /// branch ends and the path begins, and GitHub itself only knows by asking. A link that
    /// names a branch this way is pasted as a `tree` link instead, which every branch page
    /// offers.
    let parse (text: string) : RepoLink option =
        let trimmed = if isNull text then "" else text.Trim ()
        let repoOf (segment: string) = RepoRef.create segment |> Result.toOption
        let segments =
            match stripPrefix "git@github.com:" trimmed with
            | Some rest -> Some (untailed rest)
            | None -> hostedPath trimmed |> Option.map untailed |> Option.orElse (Some trimmed)
        match segments |> Option.map (fun s -> s.TrimEnd('/').Split '/' |> Array.toList) with
        | Some [ owner; name ] -> repoOf (owner + "/" + name) |> Option.map RepoLink.Repo
        | Some (owner :: name :: "tree" :: branch) when not branch.IsEmpty ->
            repoOf (owner + "/" + name) |> Option.map (fun repo -> RepoLink.Branch (repo, String.concat "/" branch))
        | Some (owner :: name :: "pull" :: number :: _) ->
            match System.Int32.TryParse number with
            | true, n when n > 0 -> repoOf (owner + "/" + name) |> Option.map (fun repo -> RepoLink.PullRequest (repo, n))
            | _ -> None
        | _ -> None

/// Where a pull request comes FROM, as the provider says: the repository holding its head
/// branch — the fork, when it is one — and that branch. What a link to a pull request
/// becomes once asked about, and all `add_repo` needs to check it out.
[<RequireQualifiedAccess>]
type PullHead =
    { Repo : RepoRef
      Branch : string }

/// The commit that the log last recorded for each checkout (`RepoHeadMoved`), by rendered
/// repo. A checkout with no record is not in the map.
module RepoHeads =

    let recorded (events: SessionEvent list) : Map<string, string> =
        events
        |> List.fold
            (fun acc event ->
                match event with
                | SessionEvent.RepoHeadMoved moved -> Map.add (RepoRef.value moved.Repo) moved.Commit acc
                | _ -> acc)
            Map.empty
