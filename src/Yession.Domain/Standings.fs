namespace Yession.Domain.Standings

/// How much a standing wants a person, least first. Its own ladder rather than a
/// `QueryTone`, because a tone says how a thing WENT and this says who the ball is with:
/// an idle agent ("waiting") and a healthy pull request are both fine, and only the first
/// is somebody's turn.
type Attention =
    /// Nothing to say: the session is stopped, or the line is one of its outputs, which
    /// never set its mark.
    | Rest
    /// Nobody is there to do anything, and the person chose that knowingly: no agent.
    | Absent
    /// Under way on a machine, and nobody is needed for it to finish: a command the agent
    /// left running.
    | Pending
    /// The agent itself at work: a turn is running.
    | Working
    /// A person's turn: the agent is idle and the next word is theirs.
    | Wanted
    /// Something went wrong, and nothing moves until a person fixes it.
    | Wrong

module Attention =

    /// One word, the same on the wire and in every `data-` hook that spells it.
    let name (attention: Attention) : string =
        match attention with
        | Rest -> "rest"
        | Absent -> "absent"
        | Pending -> "pending"
        | Working -> "working"
        | Wanted -> "wanted"
        | Wrong -> "wrong"

    let parse (raw: string) : Attention option =
        match raw with
        | "rest" -> Some Rest
        | "absent" -> Some Absent
        | "pending" -> Some Pending
        | "working" -> Some Working
        | "wanted" -> Some Wanted
        | "wrong" -> Some Wrong
        | _ -> None

/// One thing a session says about itself to whoever lists it — the Manager's roster, the
/// session page's header band, the tab title. The listener learns what a STATUS is and never
/// what it is about: `Facet` is a key it dedupes by and never reads, `Word` is the sentence
/// it shows, and `Attention` is how much it wants a person.
///
/// The middle of three shapes. An opaque line was too little: a listener could not colour
/// it, rank it, or pick the one to show when there is room for one. A shared vocabulary of
/// what sessions do was too much: the Manager would have to learn "conflicted" and "waiting"
/// and every word a producer adds after them.
///
/// No time. A listener stamps arrival per facet change itself, because the producer's clock
/// is not one it may trust.
type Standing =
    { Facet : string
      Word : string
      Attention : Attention }

module Standing =

    /// Most first.
    let private concern (attention: Attention) : int =
        match attention with
        | Wrong -> 0
        | Wanted -> 1
        | Working -> 2
        | Pending -> 3
        | Absent -> 4
        | Rest -> 5

    /// The one to show where there is room for one. Ties go to the earlier, so a list in a
    /// fixed order gets a stable answer.
    let worst (standings: Standing list) : Standing option =
        // A fold rather than `List.minBy`, whose tie under Fable is the LAST.
        standings
        |> List.fold
            (fun held s ->
                match held with
                | Some h when concern h.Attention <= concern s.Attention -> held
                | _ -> Some s)
            None

    /// All of them, for a surface with room for all, worst first and otherwise in the
    /// order given.
    let byConcern (standings: Standing list) : Standing list =
        standings |> List.sortBy (fun s -> concern s.Attention)

/// How far a session's task list has got, as whoever lists the session draws it: two counts
/// and the words of the task in hand. Not a `Standing`, because progress does not rank how
/// much a session wants a person. The listener learns to draw progress and never what the
/// work is.
[<RequireQualifiedAccess>]
type TaskGauge =
    { Done : int
      Total : int
      /// What the task in hand reads while it runs, if a task is in hand.
      Current : string option }

module TaskGauge =

    /// The gauge of a list, while a summary of it is owed (`TaskList.owed`), and nothing
    /// for a list that is empty, or finished under an idle agent.
    let ofList (turnRunning: bool) (list: Yession.Domain.Tasks.TaskList) : TaskGauge option =
        if Yession.Domain.Tasks.TaskList.owed turnRunning list then
            let progress = Yession.Domain.Tasks.TaskList.progress list
            Some
                { TaskGauge.Done = progress.Done
                  Total = progress.Total
                  Current = progress.Current |> Option.map (fun task -> task.ActiveForm |> Option.defaultValue task.Subject) }
        else None

/// What a session says about itself to whoever lists it, each line by its role: what it is
/// doing now, what its work has made and follows outside it, and how far its task list has
/// got. A role says where a line goes, and its attention says how loudly, so a listener
/// places a line without learning what it is about, and a broken pull request cannot push
/// what the session is doing out of its place.
type StatusReport =
    { /// What the session is doing right now ("working", "waiting"). At most one.
      Activity : Standing option
      /// What the work has made and follows outside the session: its pull requests today.
      Outputs : Standing list
      Tasks : TaskGauge option }

module StatusReport =

    let empty : StatusReport = { Activity = None; Outputs = []; Tasks = None }

    /// Every line of either role, the activity first, for a listener that ranks them all:
    /// the rail mark and the tab title wear the worst of them, whatever its role.
    let lines (report: StatusReport) : Standing list = Option.toList report.Activity @ report.Outputs

/// What the session knows about its agent right now — the same facts the host already reads
/// to decide whether it is in use, put where a cheap test reaches the rule over them.
type AgentSituation =
    { /// A turn is running.
      TurnRunning : bool
      /// The terminals running a command the agent asked for in the background, by the name
      /// people know them by (`Projection.awaitedByAgent`). Each owes the agent a wake, so it
      /// is the agent's work in flight.
      BusyTerminals : string list
      /// No agent can run here: nobody has connected one and the environment holds none.
      /// Not "a message is waiting for one", because without an agent the queue drains
      /// straight into the conversation and nothing ever waits.
      NoAgent : bool
      /// The agent's provider wants somebody to sign in before it can run.
      SignInRequired : bool }

/// What the agent is doing, said as one standing. "Waiting" is the honest word for idle: the
/// ball is with the people, and the log holds no fact that says the agent asked them
/// something, so this does not guess at one.
///
/// The words are the ones the session page's sidebar already says for the same states
/// ("sign in again", "no agent"), because a state has one name on every screen
/// (docs/visual-design.md, Colour). "Waiting" is a person's turn, so it asks for more than
/// work under way does, which asks for nobody. "No agent" is a choice somebody made, not a
/// wrong thing, so it is the quietest of the levels that say anything.
module AgentStatus =

    let facet = "agent"

    let noAgent = "no agent"
    let signInAgain = "sign in again"

    /// A running turn is work whatever else holds, because it proves an agent is there and
    /// signed in. Otherwise the two that need a person outrank a command still running,
    /// which is under way and needs nobody.
    ///
    /// A command left running is Pending, not Working: no turn is thinking, a machine is,
    /// and the agent wakes when it ends, as it would for a pull request's checks.
    ///
    /// "running" names no command. A command's name is a sentence of its own, and it took
    /// the roster row's and the header's room; the composer's tray names it, one press from
    /// the terminal.
    let standing (situation: AgentSituation) : Standing =
        let say word attention = { Facet = facet; Word = word; Attention = attention }
        if situation.TurnRunning then say "working" Working
        elif situation.SignInRequired then say signInAgain Wrong
        elif situation.NoAgent then say noAgent Absent
        elif List.isEmpty situation.BusyTerminals then say "waiting" Wanted
        else say "running" Pending

    /// Where a session stands: its agent is its activity, and what it watches are its
    /// outputs. The one way the two are put together, so the Manager's roster and the session
    /// page cannot disagree about it.
    ///
    /// An idle agent is a person's turn only while nothing it watches is under way. With a
    /// pull request still checking, the agent is waiting on the checks, not on anybody, and a
    /// green "waiting" ranked over them sent a person to a session that had nothing for them.
    /// It still says "waiting", at rest, so the sidebar still names what the agent is doing.
    /// `underWay` is said beside the outputs rather than read off them, because an output's
    /// line is always at rest: it never sets the session's mark.
    let withWatched (underWay: bool) (watched: Standing list) (agent: Standing option) (tasks: TaskGauge option) : StatusReport =
        { Activity =
            agent
            |> Option.map (fun a -> if underWay && a.Attention = Wanted then { a with Attention = Rest } else a)
          Outputs = watched
          Tasks = tasks }
