namespace Yession.Domain.Tasks

// The agent's task list: what it means to do for the work in hand, in the order it means to do
// it, and how far it has got. The agent keeps it through one tool (`mcp__yession__update_tasks`),
// and every screen reads it; nobody else writes it. A person who finds it stale says so, and
// the agent changes it.
//
// The log stores each accepted batch of operations (`TasksChanged`), not the list. A list
// rewritten on every change made the agent retype the whole of it to tick one box, and made a
// reader diff two lists to see what happened. The list is the fold of the batches
// (`TaskList.apply`), and the turn's context and every tool answer show the folded list with
// its ids, so the ids the agent writes are the ones it was just shown.
//
// The ids are the session's. They count up from 1 in the order tasks are added, and are never
// reused or renumbered: a move changes where a task stands, not what it is called. A place is
// relative to another task (`TaskPlace`), because there is one writer and the log is totally
// ordered, so "after 2" replays to the same list every time.

/// A task's number, as the session gave it.
type TaskId = TaskId of int

module TaskId =

    let value (TaskId id) : int = id

/// How far a task has got.
[<RequireQualifiedAccess>]
type TaskStage =
    | Pending
    | Active
    | Done

/// Where a task stands in the list: at the front, or just after another task.
[<RequireQualifiedAccess>]
type TaskPlace =
    | First
    | After of TaskId

/// One task as the list holds it.
///
/// `Subject` is a short imperative ("Run the tests"), and `ActiveForm` what it reads while it
/// is the task in hand ("Running the tests"). `Description` says, in a sentence or three of
/// plain words, what the task covers and what done looks like, for a person who did not
/// follow the work.
type TaskItem =
    { Id : TaskId
      Subject : string
      ActiveForm : string option
      Description : string option
      Stage : TaskStage }

/// A task to add. Without a place, it goes at the end.
[<RequireQualifiedAccess>]
type TaskAdded =
    { Subject : string
      ActiveForm : string option
      Description : string option
      Stage : TaskStage
      Place : TaskPlace option }

/// A change to one task. An absent field is kept. An empty `ActiveForm` or `Description`
/// takes it away.
[<RequireQualifiedAccess>]
type TaskRevised =
    { Id : TaskId
      Subject : string option
      ActiveForm : string option
      Description : string option
      Stage : TaskStage option
      Place : TaskPlace option }

[<RequireQualifiedAccess>]
type TaskOperation =
    | Add of TaskAdded
    | Update of TaskRevised
    | Remove of TaskId

/// A batch of operations the agent made, as it gave them. Only an accepted batch is written,
/// so a replay applies every one.
[<RequireQualifiedAccess>]
type TasksChanged = { Operations : TaskOperation list }

/// How far the list has got, which is all a summary of it shows.
[<RequireQualifiedAccess>]
type TaskProgress =
    { Done : int
      Total : int
      /// The task in hand, if one is.
      Current : TaskItem option }

/// The list, folded from its batches. Private, so a list that breaks a rule below cannot be
/// built: `apply` is the only way in.
type TaskList = private { Items : TaskItem list; Next : int }

module TaskList =

    /// The longest subject, in characters: about two lines of the sidebar.
    [<Literal>]
    let SubjectLimit = 60

    /// The longest description, in characters: about three sentences.
    [<Literal>]
    let DescriptionLimit = 400

    /// The most tasks one list holds.
    [<Literal>]
    let TaskLimit = 20

    let empty : TaskList = { Items = []; Next = 1 }

    /// Every task, in list order.
    let items (list: TaskList) : TaskItem list = list.Items

    let isEmpty (list: TaskList) : bool = List.isEmpty list.Items

    let progress (list: TaskList) : TaskProgress =
        { TaskProgress.Done = list.Items |> List.filter (fun task -> task.Stage = TaskStage.Done) |> List.length
          Total = List.length list.Items
          Current = list.Items |> List.tryFind (fun task -> task.Stage = TaskStage.Active) }

    /// Whether a summary of the list (the header's bar, the Manager's) has anything to say:
    /// while a task is unfinished, or while a turn runs and may add one. A finished list
    /// under an idle agent is a record, and the sidebar keeps it until the next list.
    let owed (turnRunning: bool) (list: TaskList) : bool =
        not (List.isEmpty list.Items)
        && (turnRunning || list.Items |> List.exists (fun task -> task.Stage <> TaskStage.Done))

    let private named (id: TaskId) = sprintf "task %d" (TaskId.value id)

    let private subject (raw: string) : Result<string, string> =
        match raw.Trim () with
        | "" -> Error "a task needs a subject"
        | text when text.Length > SubjectLimit ->
            Error (sprintf "the subject \"%s\" is %d characters. Keep a subject to %d or fewer" text text.Length SubjectLimit)
        | text -> Ok text

    /// An optional text: blank is none.
    let private optional (what: string) (limit: int) (raw: string option) : Result<string option, string> =
        match raw |> Option.map (fun text -> text.Trim ()) with
        | None
        | Some "" -> Ok None
        | Some text when text.Length > limit ->
            Error (sprintf "the %s \"%s\" is %d characters. Keep it to %d or fewer" what text text.Length limit)
        | Some text -> Ok (Some text)

    let private activeForm = optional "active form" SubjectLimit
    let private description = optional "description" DescriptionLimit

    /// The items with `task` put at `place`. `task` is not in `items`.
    let private placed (place: TaskPlace) (task: TaskItem) (items: TaskItem list) : Result<TaskItem list, string> =
        match place with
        | TaskPlace.First -> Ok (task :: items)
        | TaskPlace.After anchor when anchor = task.Id -> Error (sprintf "%s cannot go after itself" (named anchor))
        | TaskPlace.After anchor ->
            match items |> List.tryFindIndex (fun item -> item.Id = anchor) with
            | None -> Error (sprintf "there is no %s to put a task after" (named anchor))
            | Some index ->
                let before, after = List.splitAt (index + 1) items
                Ok (before @ [ task ] @ after)

    let private applyOne (list: TaskList) (operation: TaskOperation) : Result<TaskList, string> =
        match operation with
        | TaskOperation.Add added ->
            match subject added.Subject, activeForm added.ActiveForm, description added.Description with
            | Error reason, _, _
            | _, Error reason, _
            | _, _, Error reason -> Error reason
            | Ok subject, Ok activeForm, Ok description ->
                let task =
                    { Id = TaskId list.Next
                      Subject = subject
                      ActiveForm = activeForm
                      Description = description
                      Stage = added.Stage }
                let items =
                    match added.Place with
                    | None -> Ok (list.Items @ [ task ])
                    | Some place -> placed place task list.Items
                items |> Result.map (fun items -> { Items = items; Next = list.Next + 1 })
        | TaskOperation.Update revised ->
            match list.Items |> List.tryFind (fun item -> item.Id = revised.Id) with
            | None -> Error (sprintf "there is no %s" (named revised.Id))
            | Some task ->
                let kept (raw: string option) (current: string option) (check: string option -> Result<string option, string>) =
                    match raw with
                    | None -> Ok current
                    | Some _ -> check raw
                let subject =
                    match revised.Subject with
                    | None -> Ok task.Subject
                    | Some raw -> subject raw
                match subject, kept revised.ActiveForm task.ActiveForm activeForm, kept revised.Description task.Description description with
                | Error reason, _, _
                | _, Error reason, _
                | _, _, Error reason -> Error reason
                | Ok subject, Ok activeForm, Ok description ->
                    let changed =
                        { task with
                            Subject = subject
                            ActiveForm = activeForm
                            Description = description
                            Stage = revised.Stage |> Option.defaultValue task.Stage }
                    match revised.Place with
                    | None ->
                        Ok { list with Items = list.Items |> List.map (fun item -> if item.Id = task.Id then changed else item) }
                    // A done or active task is history, and the list reads as history only
                    // if it stays where it happened.
                    | Some _ when changed.Stage <> TaskStage.Pending ->
                        Error (sprintf "%s is not pending, so it cannot move. Only a pending task moves" (named task.Id))
                    | Some place ->
                        placed place changed (list.Items |> List.filter (fun item -> item.Id <> task.Id))
                        |> Result.map (fun items -> { list with Items = items })
        | TaskOperation.Remove id ->
            if list.Items |> List.exists (fun item -> item.Id = id) then
                Ok { list with Items = list.Items |> List.filter (fun item -> item.Id <> id) }
            else Error (sprintf "there is no %s to remove" (named id))

    /// The list after a batch, or why the batch was refused. The whole batch applies, or none
    /// of it: "finish 2 and start 3" never leaves 2 finished and 3 waiting. The rules about the
    /// whole list are read after the last operation, so a batch may pass through a state that
    /// breaks one, as a swap of the task in hand does.
    let apply (operations: TaskOperation list) (list: TaskList) : Result<TaskList, string> =
        let folded =
            match operations with
            | [] -> Error "the batch has no operations"
            | operations ->
                operations
                |> List.fold (fun result operation -> result |> Result.bind (fun list -> applyOne list operation)) (Ok list)
        folded
        |> Result.bind (fun next ->
            let active = next.Items |> List.filter (fun task -> task.Stage = TaskStage.Active) |> List.length
            if List.length next.Items > TaskLimit then
                Error (sprintf "the list would have %d tasks. It holds %d or fewer" (List.length next.Items) TaskLimit)
            elif active > 1 then
                Error (sprintf "the list would have %d active tasks. Only one task is active at a time" active)
            else Ok next)
