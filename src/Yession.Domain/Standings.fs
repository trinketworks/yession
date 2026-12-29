namespace Yession.Domain.Standings

/// How much a standing wants a person, least first. Its own ladder rather than a
/// `QueryTone`, because a tone says how a thing WENT and this says who the ball is with:
/// an idle agent ("waiting") and a healthy pull request are both fine, and only the first
/// is somebody's turn.
type Attention =
    /// Nothing to say: the session is stopped, or the line is an output no machine is
    /// working on (`Output.attention`).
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

/// One thing the session's work has made and follows outside it: a pull request today, a
/// deploy or a release tomorrow. Not a `Standing`, because an output never asks for a person
/// and never sets the session's mark: red is for the session itself, and an output the agent
/// cannot drive shows as the agent's "waiting". All it can say beside its words is whether a
/// machine is still working on it, which its own line draws as the spin mark.
[<RequireQualifiedAccess>]
type Output =
    { /// A key the listener dedupes by and never reads, as a standing's is.
      Facet : string
      Word : string
      /// A machine is still working on it: checks running, a merge queue, a deploy rolling out.
      UnderWay : bool }

module Output =

    /// The mark its own line wears, from the same ladder a standing's does, so every listener
    /// draws an output with the shapes it already has: the spin mark while it is under way,
    /// otherwise the point at rest.
    let attention (output: Output) : Attention = if output.UnderWay then Pending else Rest

    /// Whether a machine is still working on any of these outputs.
    let anyUnderWay (outputs: Output list) : bool = outputs |> List.exists (fun output -> output.UnderWay)

/// What a session says about itself to whoever lists it, each line by its role: what it is
/// doing now, what its work has made and follows outside it, and how far its task list has
/// got. A role says where a line goes, and only the activity says how loudly, so a listener
/// places a line without learning what it is about, and a broken pull request cannot push
/// what the session is doing out of its place.
type StatusReport =
    { /// What the session is doing right now ("working", "waiting"). At most one. It alone
      /// sets the session's mark: the rail, the header and the tab title.
      Activity : Standing option
      /// What the work has made and follows outside the session: its pull requests today.
      Outputs : Output list
      Tasks : TaskGauge option }

module StatusReport =

    let empty : StatusReport = { Activity = None; Outputs = []; Tasks = None }

    let make (activity: Standing option) (outputs: Output list) (tasks: TaskGauge option) : StatusReport =
        { Activity = activity; Outputs = outputs; Tasks = tasks }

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
      SignInRequired : bool
      /// A question the agent asked is still up: a surface nobody has answered, dismissed or
      /// taken down. The agent asks people through surfaces, never in prose, so this is the
      /// fact that the next word is a person's.
      Asking : bool }

/// What the agent is doing, said as one standing. "Waiting" is a person's turn: the agent
/// asked something, or is idle with nothing else to wait on. "Watching" is the agent idle
/// while a machine works on one of its outputs (a pull request's checks): it is waiting on
/// the machine, not on anybody, so it rests.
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
    /// signed in. Otherwise what needs a person outranks what needs nobody: a sign-in, then
    /// no agent, then an open question, which is owed an answer even while a command or a
    /// pull request's checks run. Then a command still running, then an output under way.
    ///
    /// A command left running is Pending, not Working: no turn is thinking, a machine is,
    /// and the agent wakes when it ends. An output under way (`outputsUnderWay`) is quieter
    /// still, because its own line already spins: the agent only watches it.
    ///
    /// "running" names no command. A command's name is a sentence of its own, and it took
    /// the roster row's and the header's room; the composer's tray names it, one press from
    /// the terminal.
    let standing (situation: AgentSituation) (outputsUnderWay: bool) : Standing =
        let say word attention = { Facet = facet; Word = word; Attention = attention }
        if situation.TurnRunning then say "working" Working
        elif situation.SignInRequired then say signInAgain Wrong
        elif situation.NoAgent then say noAgent Absent
        elif situation.Asking then say "waiting" Wanted
        elif not (List.isEmpty situation.BusyTerminals) then say "running" Pending
        elif outputsUnderWay then say "watching" Rest
        else say "waiting" Wanted
