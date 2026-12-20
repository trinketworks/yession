namespace Yession.App

/// The DOM contract: every `data-*` hook and every observable text/value token the views
/// emit and the tests assert on, defined once. Views (`View`, `ManagerUi`) compose these
/// into markup; the E2E suites and the browser shell's delegation bind to the same names —
/// so a hook is renamed in exactly one place. No behaviour lives here, only the shared
/// vocabulary (docs/technical-design.md §1 "Reactive": the UI is a projection of state, and the
/// hooks are its stable surface).
module Dom =

    /// `name="value"` — an attribute with a value (e.g. `data-send-draft="draft-ui"`).
    let attr (name: string) (value: string) : string = name + "=\"" + value + "\""

    /// `hook>text<` — a hook sitting immediately before its text content, the shape a
    /// checklist assertion looks for (e.g. `data-display-name>swift-heron<`).
    let hookText (hook: string) (text: string) : string = hook + ">" + text + "<"

    /// The client shell mount element id (`<main id="app">`; the browser mounts Lit here).
    let appId = "app"

    /// The `<meta name>` carrying the serving session id, so the browser can key its local
    /// doc store by session before (and without) any connection.
    let sessionMetaName = "yession-session"

    /// The `<meta name>` carrying the Manager's public origin (Plan 11), so a client whose
    /// session has stopped knows where to ask for it back. Absent — never blank — when
    /// this session has no Manager.
    let managerMetaName = "yession-manager"

    /// The `<meta name>` marking a deployment whose sessions do NOT keep their address
    /// across launches, so browser storage does not survive one. Emitted only in that case:
    /// absence is the good deployment, exactly as with the Manager origin above.
    let ephemeralStorageMetaName = "yession-ephemeral-storage"

    /// The `<meta name>` carrying which build served this shell (`ClientModel.Build`). The
    /// client bundle has no version of its own — it is one of the server's assets — so it
    /// reads the server's off the page. Absent, never blank, when the model has none.
    let buildMetaName = "yession-build"

    /// The attribute marking the replay player's deferred stylesheet in the head, so the
    /// browser half can find it and turn it on (`Style.deferredHeadTags`, `Replay.mount`).
    /// A hook rather than a selector spelled twice, for the same reason every other one is.
    let playerStylesheetHook = "data-player-css"

    /// A button that goes IN where it is touched — the tilt in `app/tailwind.css` is keyed
    /// off this hook, and the page script that reads the touch point into it selects by it,
    /// so the look and the aim are one declaration. Worn by the Manager's Create so far.
    let press = "data-press"

    /// The class on the shell ROOT (`<html>`) that says the content column is shut. Written
    /// by two hands — the server into the first paint (`Ssr.page`) and the browser after every
    /// render (`PaneShell.setOpen`) — from the one model field, `TerminalsOpen`; the name is
    /// here so those two cannot drift apart. `Style.contentPanel` spells it a third time,
    /// inside Tailwind variants, which have to be literal to be generated at all.
    let termClosedClass = "term-closed"

    /// The pane's tab panel's `id`. ONE panel, whichever tab it is showing — the strip renders
    /// one at a time — so every tab names this one in `aria-controls`, and the panel names the
    /// selected tab back (`paneTabId`) in `aria-labelledby`. That pair is what tells assistive
    /// technology which tab the region under the strip belongs to.
    let panePanelId = "pane-panel"
    /// The list's panel, the pane's body while the list is up (`View.allPage`).
    let paneListId = "pane-list"

    /// The `id` of a preview's name, in the line under the pivot: what its panel is labelled
    /// by, after the tab of the terminal it is laid over (`View.contentPane`).
    let panePreviewNameId = "pane-preview-name"

    /// A tab's `id`, from its key (`ClientModel.tabKey`). Keys carry `:` and `/`, which an id may
    /// hold but a selector has to escape, so everything outside `[A-Za-z0-9-]` is spelled as
    /// `_` and its code in four hex digits — `_` included, and the width fixed, so two keys
    /// can never come out as one id.
    let paneTabId (key: string) : string =
        key
        |> String.collect (fun c ->
            if (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c = '-' then string c
            else sprintf "_%04x" (int c))
        |> sprintf "pane-tab-%s"

    /// `data-*` hooks on the session client shell (`View`) and its browser delegation.
    module Hooks =
        // Header — the collaborative session title and its secondary id.
        let sessionTitle = "data-session-title"
        let sessionId = "data-session-id"
        let cursorPeer = "data-cursor-peer"
        // Sidebar — identity & live sync state.
        /// The transport's exact state token, ALWAYS present and never words on the screen:
        /// a healthy client says nothing about being healthy, so this is the only thing a
        /// test (or the browser suite, waiting for a session to come up) can read it off.
        let connection = "data-connection"
        let displayName = "data-display-name"
        /// Which build served this session, at the column's foot (`ClientModel.Build`); its
        /// value is the build.
        let build = "data-build"
        /// A catch-up worth waiting on, as a bar along the header's bottom edge — the one place
        /// every screen has.
        let catchUpBar = "data-catch-up-bar"
        /// The durable event feed's health (sidebar), carrying a `Text.feed*` token.
        let feed = "data-feed"
        /// A mount of the connection report, carrying the token of whichever leg is down
        /// (`Text.degraded*` or `Text.feed*`); absent entirely when everything is healthy.
        ///
        /// TWO elements wear it — the nav column's, and the bar for where the column cannot be
        /// seen — and they are complementary, so a person only ever sees one. That is a
        /// VISIBILITY rule, which no markup test can settle: both mounts are in the document
        /// at once by design. The browser suite counts the visible ones.
        let degraded = "data-degraded"
        /// A roster row for a peer that is here NOW, valued by peer id, and the where-they-are
        /// slot on it — valued by a `Text.at*` field token, with the words for people beside
        /// it. Presence is what makes a collaborator visible from outside the surface they
        /// are in; without it, someone typing a command in another terminal is invisible.
        let peerPresence = "data-peer-presence"
        let peerAt = "data-peer-at"
        let environment = "data-environment"
        /// On the element that carries `environment`: the words the environment gave for failing
        /// to start. Empty in every other state. A hook for a reader that is not a person — a
        /// test that is waiting for a command to run, and would otherwise sit out its deadline
        /// beside a page that already holds the reason.
        let environmentReason = "data-environment-reason"
        // Conversation timeline.
        let conversation = "data-conversation"
        /// On a row of the conversation while it rises in, the first time a page load shows
        /// the conversation, valued with its lane: `app/tailwind.css` keys the motion off it,
        /// and `Arrival` puts it on and takes it off again once the row has landed.
        let arrive = "data-arrive"
        /// The float that takes a reader who has scrolled away back to the tail, valued with
        /// the `tail` of the surface it brings back. Present in every render — whether it can
        /// be SEEN is whether that surface's reader is following it, which the document holds
        /// and `Tail` toggles a class for, so markup can only say it is there.
        let jumpToLatest = "data-jump-to-latest"
        /// The quote button the tray offers over words selected in the conversation, and the
        /// × beside it (either side) that puts it away.
        let quote = "data-quote"
        let quoteDismiss = "data-quote-dismiss"
        /// A surface read from its end, valued with its name (`TailSurface.key`): the chat, a
        /// terminal's blocks, a terminal's live screen. What `Tail` keeps at the end for a
        /// reader who is there.
        let tail = "data-tail"
        /// Inside a `tail` surface, the element whose children are its entries, oldest first,
        /// each EARLIER than the next — a terminal's blocks. What a pointer's press in one opens,
        /// it opens upward: `Tail` keeps what follows the entry where it was on screen (a
        /// keyboard's press keeps the control pressed there instead).
        let tailEntries = "data-tail-entries"
        /// On a part of a `tail` surface (`HostRole.TailPart`): the browser may skip it while it
        /// is off screen (`Style.messageGroup`). `Tail` sets it, at once where the browser keeps
        /// the screen still as skipped parts are drawn, and otherwise only once the part has been
        /// laid out, so that what it measures as while skipped is its own height.
        let skippable = "data-skippable"
        let messageId = "data-message-id"
        let messageAuthor = "data-message-author"
        let messageStatus = "data-message-status"
        let messageBody = "data-message-body"
        /// The reply ref a detached agent reply wears — valued by the id of the message it
        /// answers, so a test reads WHICH message it points at, not merely that it drew one.
        let replyRef = "data-reply-ref"
        /// Marks the ref that is a JUMP — a live control, as against the inert one whose source
        /// paged out of the loaded conversation. Presence is the difference a test reads.
        let replyJump = "data-reply-jump"
        /// The rule a chapter draws across the transcript, valued by the message it opens at,
        /// and the field on it that says what the chapter is called. Beside them, the per-item
        /// control that opens a chapter there — valued by the same id, and carrying whether
        /// this item already opens one, so a test can read the state without reading a class.
        let chapterRule = "data-chapter-rule"
        /// A break where the session was away. Carries WHICH reading its label is showing, so
        /// a test can press it and see the answer change rather than inferring from the words.
        let sessionBreak = "data-session-break"
        let chapterName = "data-chapter-name"
        /// The contents: the section listing every chapter, and one entry in it valued by the
        /// message its chapter opens at.
        let chapters = "data-chapters"
        let chapterEntry = "data-chapter-entry"
        /// What is running in the environment, under its status in the sidebar: the list of
        /// the session's OPEN terminals, one entry each valued by its id, and the way to the
        /// rest valued by how many it stands for — present only when the list is capped.
        let environmentTerminals = "data-environment-terminals"
        let environmentTerminal = "data-environment-terminal"
        let environmentMore = "data-environment-more"
        /// One per sandbox that the environment lists, carrying the rendered ref of the sandbox.
        let environmentSandbox = "data-environment-sandbox"
        /// The box that holds the address of one way into a sandbox. It carries the label of
        /// the way (`ssh`, for example).
        let environmentWay = "data-environment-way"
        /// The control that puts that address on the clipboard.
        let environmentCopyWay = "data-environment-copy-way"
        /// The key under which a copy of that address is remembered (`ClientModel.Copied`).
        /// One key for each way of each sandbox, so only the box that was copied says so.
        let environmentWayBox (sandbox: string) (via: string) = sprintf "%s:%s:%s" environmentWay sandbox via
        /// The per-item actions control, valued by the message it acts on, and the menu it
        /// opens. `data-item-is-chapter` rides the CHAPTER entry rather than the control: what
        /// a test wants to read is which way the entry will go, and that is a property of
        /// the entry.
        let itemActions = "data-item-actions"
        let itemMenu = "data-item-menu"
        let itemChapter = "data-item-chapter"
        let itemIsChapter = "data-item-is-chapter"
        /// The menu entry that puts a link to the item on the clipboard, valued by the item.
        let itemLink = "data-item-link"
        /// The key under which a copy of one item's link is remembered (`ClientModel.Copied`).
        let itemLinkBox (messageId: string) = "data-item-link:" + messageId
        // What a turn in flight looks like, in the three places it is legible: the mark the
        // agent writes behind (one, in the timeline), the live region that says the same
        // thing to a reader who cannot see it, and the control that stops it.
        let agentWriting = "data-agent-writing"
        let agentStream = "data-agent-stream"
        let interruptTurn = "data-interrupt-turn"
        /// The tray's `running`, while no turn is and a command is: valued with the block it
        /// takes the reader to.
        let revealRunning = "data-reveal-running"
        // Message queue.
        let messageQueue = "data-message-queue"
        let queueId = "data-queue-id"
        let queueAuthor = "data-queue-author"
        let queueOrder = "data-queue-order"
        /// A collapsed queued message's one-line row, and the button that opens it for
        /// editing — the queue's own `draftSummary`/`expandDraft` pair.
        let queueSummary = "data-queue-summary"
        let queueOpen = "data-queue-open"
        /// The editable host a queued message moves to while it is open for editing — the
        /// same body, mounted in the composer's slot instead of the band's row.
        let queueInput = "data-queue-input"
        let queueUp = "data-queue-up"
        let queueDown = "data-queue-down"
        /// Worn only by the edit bar now (`View.queue`): the queue's own surface, spent on
        /// Delete and Done in place of the list while one entry is open.
        let queueDelete = "data-queue-delete"
        /// Back to the list and the local peer's own composer.
        let queueDone = "data-queue-done"
        // Draft composer.
        let draftEditor = "data-draft-editor"
        let draftId = "data-draft-id"
        let draftAuthor = "data-draft-author"
        let draftInput = "data-draft-input"
        let sendDraft = "data-send-draft"
        /// A collapsed draft's summary row, and the button that opens it.
        let draftSummary = "data-draft-summary"
        let expandDraft = "data-draft-expand"
        /// Starts the local peer's own draft, collapsing whoever's was open.
        let newDraft = "data-draft-new"
        /// One per live caret in a draft, so a test can assert who is shown editing it.
        let draftEditor' = "data-draft-editor-peer"
        // Chrome: the sidebar column's collapse/reveal. Its VALUE names the direction —
        // `show` (the header's reopen chevron) or `hide` (the nav head's chevron, and the
        // mobile scrim) — so the browser can hand focus to whichever control replaces the
        // one that was just pressed.
        let navToggle = "data-nav-toggle"
        // Settings, the column's other face: the toggle, the pane, the Claude section, and the
        // agent-presence surfaces (the membership row, and the header's stand-in while the
        // column is off screen). The toggle's VALUE names the control, not just the direction:
        // `open`/`close` are the column's own pivots — exactly one of each in the document, so
        // focus can be handed between them and a test can click one without ambiguity — while
        // `prompt` is any call to action that happens to lead there.
        let settingsToggle = "data-settings-toggle"
        let settingsPanel = "data-settings-panel"
        /// A row of the settings menu, valued by the page it opens (`SettingsPage.word`).
        let settingsOpen = "data-settings-open"
        /// The menu's Connections row's mark: one of its connections is signed out.
        let settingsAttention = "data-settings-attention"
        /// One settings page's body, valued by the page (`SettingsPage.word`).
        let settingsPage = "data-settings-page"
        /// A settings page's way back to the menu, where the menu's own way out stands.
        let settingsBack = "data-settings-back"
        /// The Connections page's body: one list of a person's own connections, the sheet that
        /// connects another, and what the host provides.
        let connections = "data-connections"
        /// The page's `connect`, which opens the connect sheet on its chooser.
        let connectOpen = "data-connect-open"
        /// A service the sheet can connect, valued by `ConnectedService.word`: the chooser's
        /// choices, and on a page with nothing connected, the page's own way in.
        let connectService = "data-connect-service"
        /// The connect sheet, valued by what it shows (`choosing` | a service's word), and the
        /// heading the keyboard lands on when it opens or changes in place.
        let connectSheet = "data-connect-sheet"
        let connectHeading = "data-connect-heading"
        /// The control that puts the sheet away.
        let connectClose = "data-connect-close"
        /// What this host provides, which nobody here connected: valued by what it is (`claude`,
        /// or an MCP server's name).
        let connectionFromHost = "data-connection-from-host"
        /// A service's sign-in on the connect sheet: the scope choice, the flow, the token.
        let claudePanel = "data-claude-panel"
        let githubPanel = "data-github-panel"
        /// A broken row's way to sign in again, valued by the row's scope.
        let claudeSignInAgain = "data-claude-sign-in-again"
        let githubSignInAgain = "data-github-sign-in-again"
        /// A connected credential that needs signing in again, valued by the scope it is
        /// held under ("mine" | "session") — the same value its `*-connected` row carries,
        /// so a test reads the fault off the same scope it sees the credential on.
        let claudeSignInRequired = "data-claude-signin-required"
        let githubSignInRequired = "data-github-signin-required"
        /// The choice of where a person's own connection may be used while they are away,
        /// on that connection's row. Offered only on a connected row of a person's own
        /// ("mine") credential: a session's credential is usable with nobody signed in.
        let claudeOffline = "data-claude-offline"
        let githubOffline = "data-github-offline"
        /// A person's own MCP server's row, valued by the server's name, with the reach it is
        /// held under ("mine" | "session") beside it; and on it, as on Claude's and GitHub's,
        /// the fold its `⋮` opens, its Disconnect, its offline choice and why it needs
        /// signing in again, each valued by the server's name.
        let mcpConnected = "data-mcp-connected"
        let mcpScope = "data-mcp-scope"
        let mcpManage = "data-mcp-manage"
        let mcpDisconnect = "data-mcp-disconnect"
        let mcpOffline = "data-mcp-offline"
        let mcpSignInRequired = "data-mcp-signin-required"
        /// The one choice of where all a person's open servers may be used while they are
        /// away, under the list: an open server has no credential to carry its own.
        let mcpOpenAway = "data-mcp-open-away"
        /// Why the last write on an MCP row, or on the sheet adding one, was refused.
        let mcpError = "data-mcp-error"
        /// The host an MCP row's server answers at, valued by its name; and the way to sign
        /// in to it again, or to give it the key or sign-in it never got.
        let mcpHost = "data-mcp-host"
        let mcpSignInAgain = "data-mcp-sign-in-again"
        /// The connect sheet adding a server: its address and the Check that asks the server
        /// what it wants; what was found (valued "open" | "key" | "sign-in" | "unreachable" |
        /// "refused") and the note that the address may hold a key; the name, reach, key and
        /// header fields; the press that adds it; and the sign-in to approve in another tab.
        let mcpUrl = "data-mcp-url"
        let mcpProbe = "data-mcp-probe"
        let mcpFound = "data-mcp-found"
        let mcpKeyInAddress = "data-mcp-key-in-address"
        let mcpName = "data-mcp-name"
        let mcpScopeChoice = "data-mcp-scope-choice"
        let mcpKey = "data-mcp-key"
        let mcpHeader = "data-mcp-header"
        let mcpAdd = "data-mcp-add"
        let mcpAuthorize = "data-mcp-authorize"
        let mcpOtherAddress = "data-mcp-other-address"
        /// The line under the key saying the header it is sent in; and the sheet opened from a
        /// row, valued by what it asks for ("key" | "sign-in"), with no address to type.
        let mcpKeyHelp = "data-mcp-key-help"
        let mcpAgain = "data-mcp-again"
        /// The device code a person has to type into github.com, and the control that puts
        /// it on the clipboard. The code's hook is also the KEY its copy is remembered
        /// under (`ClientModel.Copied`): one name for the box, whichever half is asking.
        let githubUserCode = "data-github-user-code"
        let githubCopyCode = "data-github-copy-code"
        /// The one prompt over the timeline (`Text.signInAgain`), valued by whichever
        /// provider needs it, and the button in it that opens the settings face. Absent
        /// entirely when nothing needs signing in — a surface that is only ever there when
        /// something is wrong cannot be mistaken for chrome.
        let signInRequired = "data-signin-required"
        let signInAgain = "data-signin-again"
        /// The launch surface — the ask card choosing the session's first repo — valued by
        /// where the act stands (`choosing` | `resolving` | `sent` | `cloning`). Present only
        /// while it is offered: docked above the composer, and gone the moment the session
        /// has begun.
        let repoPicker = "data-repo-picker"
        let repoPickerSearch = "data-repo-picker-search"
        /// Each pane's own scroller — the LIST, and nothing else in the pane: what it asks
        /// stays legible above and the commit is anchored below. A foot is watched inside the
        /// one its own pane owns.
        let repoPickerBody = "data-repo-picker-body"
        let repoBranchBody = "data-repo-branch-body"
        /// One repo a person can hold, valued by its canonical name. `aria-pressed` says
        /// whether it is held.
        let repoCandidate = "data-repo-candidate"
        /// The held row's branch field, valued by the row's name.
        let repoCandidateBranch = "data-repo-candidate-branch"
        /// The one button that sends. Disabled until a row is held.
        let repoPickerStart = "data-repo-picker-start"
        /// The FOOT of the listing, present only while a page is still to come, and valued
        /// by what reaching it does — `more` while the next page is what a scroll brings,
        /// `failed` while the last attempt at it is what a press would retry.
        let repoPickerFoot = "data-repo-picker-foot"
        /// The card's two panes and the track they ride, and the branch pane's own rows, foot
        /// and way back. Valued by which pane, so a test reads WHICH is on screen.
        let repoPickerPane = "data-repo-picker-pane"
        let repoPickerTrack = "data-repo-picker-track"
        let repoPickerSubject = "data-repo-picker-subject"
        let repoPickerBack = "data-repo-picker-back"
        let repoBranch = "data-repo-branch"
        let repoBranchName = "data-repo-branch-name"
        let repoBranchSearch = "data-repo-branch-search"
        let repoBranchFoot = "data-repo-branch-foot"
        let repoPickerAgain = "data-repo-picker-again"
        let repoPickerDismiss = "data-repo-picker-dismiss"
        /// What went wrong with the last launch, in the session's words.
        let repoPickerProblem = "data-repo-picker-problem"
        /// A listing that failed, said AS a failure: a question the person asked (a search)
        /// that the provider would not answer.
        let repoPickerFailed = "data-repo-picker-failed"
        /// The look the card took on opening, before anybody asked anything, that could not
        /// list the person's own repositories — said quietly, never as a failure.
        let repoPickerUnlisted = "data-repo-picker-unlisted"
        /// The listing's own way out when there is no credential: the settings face.
        let repoPickerConnect = "data-repo-picker-connect"
        /// The disclosure a notice folds its mechanism into, valued by which notice it
        /// belongs to. ONE hook across every one of them, because it is one move: the
        /// consequence is on the surface, the reason for it is a keypress away.
        let detail = "data-detail"
        /// The model picker (the composer's own row): the wrapper, and the control itself.
        /// The control's VALUE is the session's current choice — a model id, or `default`
        /// where the provider is left to choose — so a test reads the state off the same
        /// attribute it clicks.
        let modelPanel = "data-model-panel"
        let modelSelect = "data-model-select"
        let agentPresence = "data-agent-presence"
        let noAgent = "data-no-agent"
        let noAgentConnect = "data-no-agent-connect"
        /// One trust card per repo waiting for somebody here to trust it. Counted rather than
        /// read: what the card SAYS is a design, that there is exactly one per waiting repo is a
        /// promise.
        let trustCard = "data-repo-trust"
        let trustAnswer = "data-repo-trust-answer"
        let trustRoute = "data-repo-trust-route"
        let trustLater = "data-repo-trust-later"
        /// The agent's ask to use this reader's connection while they are away, by connection
        /// word (`github`, `claude`). Only the person asked has one.
        let offlineAsk = "data-offline-ask"
        let offlineRow = "data-offline-row"
        let offlineAllow = "data-offline-allow"
        let offlineDismiss = "data-offline-dismiss"
        /// How to read the values above it, where they are written in a vocabulary rather
        /// than in words. Carries how many entries it holds, because that is the promise
        /// worth counting: a consent prompt shows the entries ITS grants use, so a legend
        /// that grew to the whole vocabulary would be a wall of text over the button.
        let legend = "data-legend"
        // The way back to a session this page cannot reach (Plan 11), behind the status
        // line's disclosure while an attempt is failing.
        let sessionReopen = "data-session-reopen"
        /// The way back in for a page the session refused: its own sign-in.
        let sessionSignIn = "data-session-signin"
        // The CONTENT column (Plan 13): the pane itself and the control that shows or hides it.
        // One surface over several kinds of thing — a terminal, a block, a recording, a file —
        // so the column is named after what it holds rather than after the first kind it held.
        let contentPanel = "data-content-panel"
        let contentToggle = "data-content-toggle"
        /// On the edge tab that shows the shut pane (P1-4): how many terminals are open, and —
        /// present only while one is running a command — the running mark. What the face says,
        /// as facts a test can read without reading the words.
        let terminalsOpen = "data-terminals-open"
        let terminalsRunning = "data-terminals-running"
        /// The control that opens the switcher (P2-2): the pivot's last item, `all`, a tab of
        /// its own whose panel is the list. One per page.
        let paneSwitcher = "data-pane-switcher"
        /// The pane's pivot: the one row of names across its top — every tab, a preview while
        /// one is up, and `all` — and the `role="tablist"` they are the tabs of.
        let panePivot = "data-pane-pivot"
        /// The one line under the pivot about the selected item, when what the body shows
        /// does not already say it: what a live or replaying terminal is running and how it
        /// went, what kind of thing a preview is and whose. Absent rather than empty.
        let paneSubtitle = "data-pane-subtitle"
        // Terminals: the strip's terminal tabs, the blocks that have run, and the composer that
        // queues the next command. The composer's hooks mirror the message composer's, because
        // the interaction is the same one.
        let terminalTab = "data-terminal-tab"
        /// One per peer whose caret is in THAT terminal, on its tab — the strip's share of
        /// the same presence the roster reports.
        let terminalTabPeer = "data-terminal-tab-peer"
        /// A terminal tab's name, the words alone — the tab also wears marks (who is in it,
        /// whether something runs there), and a question about its NAME is not about those.
        let terminalTabName = "data-terminal-tab-name"
        /// On a terminal's tab while a command is running in it: the same pulsing mark its row
        /// in the list wears and its running block wears, so a tab you are not showing still
        /// says something is under way there.
        let terminalTabRunning = "data-terminal-tab-running"
        /// The sheet's New terminal: the one way to make a terminal, under its Terminals heading.
        let terminalNew = "data-terminal-new"
        /// Beside it, where the terminal will start, and the way into the list of places.
        let startIn = "data-start-in"
        /// One per place in that list, carrying that sandbox's rendered ref — which is what
        /// makes two repos both declaring `dev` tellable apart in a selector.
        let startInChoice = "data-start-in-choice"
        /// On a place in that list, once for each person who is in the sandbox now through
        /// the door of the session. It carries the name that the person came with.
        let startInVisitor = "data-start-in-visitor"
        /// The list of places itself: a page on a phone, unfolded under the heading on a wide
        /// screen.
        let startInList = "data-start-in-list"
        /// The list of places' way back to the sheet's terminals and files.
        let startInBack = "data-start-in-back"
        /// A terminal's stop, on its row of the list (P2-2).
        let terminalClose = "data-terminal-close"
        /// What a stopped row wears in its stop's place while the list holds it above the
        /// fold (`View.allPage`).
        let terminalStopped = "data-terminal-stopped"
        let terminalId = "data-terminal-id"
        /// The scrolling block history — the surface that stays pinned to its newest line.
        let terminalScrollback = "data-terminal-scrollback"
        let terminalBlock = "data-terminal-block"
        let terminalBlockStatus = "data-terminal-block-status"
        /// The mark that SAYS how a block went — on the block in the pane and on its chip in
        /// the chat alike, carrying the same token as `terminalBlockStatus`. Apart from that
        /// one because the article's attribute is true whether or not anything is drawn, and
        /// the question a reader asks is what is on the screen.
        let blockMark = "data-block-mark"
        /// A block's command line, which stays in view while its own output scrolls under it.
        let terminalBlockCommand = "data-terminal-block-command"
        /// Who ran a command, on the command's own line — present only when that is not the
        /// reader themselves.
        let terminalBlockAuthor = "data-terminal-block-author"
        /// The facts beneath a block's command, as a line — present when there is a fact the
        /// command line does not already say.
        let terminalBlockFacts = "data-terminal-block-facts"
        /// How long ago a block ran, on its byline — present once the page's clock has said
        /// what time it is (`ClientModel.Now`).
        let terminalBlockAgo = "data-terminal-block-ago"
        /// A terminal's Stop, on top of its command line while a command runs — ^C to it, the
        /// terminal left standing. Valued with the terminal id.
        let terminalStop = "data-terminal-stop"
        /// Who stopped a block, on its facts line, valued with their actor token.
        let terminalBlockStoppedBy = "data-terminal-block-stopped-by"
        /// A run of consecutive same-author blocks, folded under one "ran N commands"
        /// (`View.terminalBlockRun`) — the pane's own version of the chat's `chatTaskCard`.
        /// Its value is the FIRST block's id, same rule `chatTaskCard` uses for its turn
        /// key: never one block, so a lone command still carries plain `terminalBlock`.
        let terminalBlockRun = "data-terminal-block-run"
        let terminalOutput = "data-terminal-output"
        /// How many of a block's earlier lines the page leaves to the recording
        /// (`TerminalFeed.shownLines`); its value is the count. Absent when it shows them all.
        let terminalOutputElided = "data-terminal-output-elided"
        /// The button on a block in the pane's history that opens it to all it prints, or shuts
        /// it again (`FoldKey.Output`); its value is the block's id. Absent when the block
        /// prints no more than the history shows of any.
        let terminalOutputExpand = "data-terminal-output-expand"
        let terminalTruncated = "data-terminal-truncated"
        let terminalInput = "data-terminal-input"
        /// The READ half of the same `Y.Text` roots `terminalInput` writes: a mount that shows
        /// a command without offering to change it. An input would be the obvious way to do
        /// that and cannot be — a read-only field inside a `<button>` is not legal content and
        /// would swallow the press the button exists for.
        let terminalText = "data-terminal-text"
        let terminalSend = "data-terminal-send"
        let terminalDiscard = "data-terminal-discard"
        let terminalDraftAuthor = "data-terminal-draft-author"
        /// One per live caret in a terminal composer slot.
        let terminalDraftEditor = "data-terminal-draft-editor"
        let terminalQueued = "data-terminal-queued"
        let terminalQueuedStatus = "data-terminal-queued-status"
        let terminalQueueDelete = "data-terminal-queue-delete"
        /// The lease bar shown above the composer in live mode (Plan 13, stage 2e); its value
        /// is the holder's label, so a test can assert WHO without scraping prose.
        let terminalLease = "data-terminal-lease"
        /// Enter live mode, or steal it. One control, because it is one act.
        let terminalTake = "data-terminal-take"
        let terminalRelease = "data-terminal-release"
        /// The notice to the person a terminal's keyboard was taken from, in its lease bar's
        /// place; its value is the terminal. Its Take back is `terminalTake`, the same act.
        let terminalStolen = "data-terminal-stolen"
        let terminalStolenDismiss = "data-terminal-stolen-dismiss"
        /// Where a live screen's cursor stands.
        let terminalCaret = "data-terminal-caret"
        /// The banner shown when a terminal cannot run commands (Plan 13, stage 2f): its shell's
        /// marks stopped, so the session cannot bound a command there. Its value is the terminal.
        let terminalLost = "data-terminal-lost"
        /// One command the loss refused, on that banner, carrying its block's id — so a test
        /// counts what is listed without reading the words.
        let terminalRefused = "data-terminal-refused"
        /// The banner's one act: open a new terminal in the same sandbox.
        let terminalLostNew = "data-terminal-lost-new"
        /// In the CHAT: the agent's commands a loss refused, said where a person reads the
        /// conversation. Its value is the terminal's id; its control shows that terminal.
        let chatRefused = "data-chat-refused"
        let chatRefusedOpen = "data-chat-refused-open"
        /// Ask the provider for a closed terminal's stream again (Plan 19, step 4).
        let terminalReattach = "data-terminal-reattach"
        /// The replay of a CLOSED terminal (Plan 13, stage 3e): the mount the player attaches
        /// to, the tab that reaches a closed terminal at all, and the banner shown instead
        /// when retention has deleted the recording.
        let terminalClosedTab = "data-terminal-closed-tab"
        let terminalReplayGone = "data-terminal-replay-gone"
        /// A closed terminal's band — what closed it and who — carrying the terminal's id.
        let terminalClosedBand = "data-terminal-closed-band"
        /// Terminal work in the CHAT (Plan 14, stage 1). A chip per block, anchored where the
        /// command started; an item per lease stretch, anchored where it concluded. Both are
        /// buttons — tapping one opens the terminal read-only — so both are keyboard-operable
        /// by construction rather than by a handler bolted onto a div.
        ///
        /// The block chip's VALUE is the block id and the stretch item's is its terminal plus
        /// the transcript line it began at, which is the only handle a stretch has: leases are
        /// not minted with ids, and one terminal can have many stretches.
        let chatBlock = "data-chat-block"
        let chatBlockStatus = "data-chat-block-status"
        let chatStretch = "data-chat-stretch"
        let chatStretchEnd = "data-chat-stretch-end"
        /// A visit to a sandbox through the door of the session, in the CHAT: one line where
        /// the visit started and one where it ended. Each carries the offset that started the
        /// visit, which is the name of the visit. They are lines and not buttons: an entry
        /// has no recording to open.
        /// A turn's tool calls in the CHAT (Plan 16, part C). A `<details>` per RUN of
        /// consecutive calls from one turn — expandable by construction, so it is keyboard-
        /// operable without a handler — carrying the turn id; and one row inside it per
        /// call, carrying the Process-minted `ToolUseId` that a deep link will address.
        ///
        /// A call that became a block is not here at all: the block chip beside it already
        /// says who ran what and how it went.
        let chatToolRun = "data-chat-tool-run"
        let chatTool = "data-chat-tool"
        /// One agent burst in the CHAT (Plan 20, stage 4): the timeline's ONE fold
        /// (`View.foldArrow`/`foldBody`, keyed by `FoldKey.Task`) per RUN of consecutive
        /// commands from one turn, carrying the turn id. Its lines are ordinary block chips,
        /// addressable by `chatBlock` exactly as an ungrouped one is — a chip that moved
        /// inside a card is still the same chip, and a test that has to know whether it was
        /// grouped is a test of the grouping, not of the chip.
        let chatTaskCard = "data-chat-task-card"
        /// An agent's A2UI surface in the dock, carrying its surface id.
        let surface = "data-surface"
        /// One component drawn on a surface, carrying the component's id. A template's
        /// component is drawn once per item, so the id can repeat within one surface.
        let surfaceComponent = "data-surface-component"
        /// One option of a choice picker, carrying the option's value; `aria-checked` says
        /// whether it is chosen.
        let surfaceChoice = "data-surface-choice"
        /// A component this renderer does not draw yet, carrying the catalog's name for it.
        let surfaceUnsupported = "data-surface-unsupported"
        /// The × on every surface, which puts it away to its line above the composer for this
        /// reader alone (`FoldSurfaceMsg`).
        let surfaceFold = "data-surface-fold"
        /// A surface put away, as its line in the dock's band, carrying its surface id.
        let surfaceFolded = "data-surface-folded"
        /// The app's own control that takes a surface down unanswered for everyone, on every
        /// put-away surface's line, in one press.
        let surfaceDismiss = "data-surface-dismiss"
        /// The call's outcome, in the SAME tokens a block's status uses (`running` / `ok` /
        /// `failed`) rather than a parallel vocabulary meaning the same three things.
        let chatToolStatus = "data-chat-tool-status"
        /// A command WAITING to run, in the chat: the same chip a finished one leaves behind,
        /// carrying its queue id, drawn where the block will be. Tapping it opens the terminal
        /// it is queued in, which is where it can be edited, reordered or withdrawn — so the
        /// chat reads what is about to run and the terminal is where it is answered.
        let chatPending = "data-chat-pending"
        /// Which hold it is under, in the same tokens the terminal's own card uses
        /// (`terminalQueuedStatus`): one vocabulary for one fact on two surfaces.
        let chatPendingStatus = "data-chat-pending-status"
        /// A command the agent's call asked for that has not started: the call's own chip,
        /// carrying the call's minted id, drawn as the command it will be and where its block
        /// will be. When the command starts, the block's chip (`chatBlock`) takes its place.
        let chatCommandCall = "data-chat-command-call"
        /// Where it has got to: `commandStarting`, a queued command's hold (the tokens
        /// `chatPendingStatus` uses), or `commandNotStarted`.
        let chatCommandCallStatus = "data-chat-command-call-status"
        /// The pane's tab strip (Plan 14, stage 2). Every tab in it is a terminal's (P2-1),
        /// and its value is the terminal's tab key (`ClientModel.tabKey`, `terminal:<id>`).
        let paneTab = "data-pane-tab"
        /// The strip's scroll box — what moves when there are more tabs than room. The browser
        /// scrolls it to keep the selected tab and the focused one in view (`PaneShell`).
        let paneStrip = "data-pane-strip"
        /// Which ends of the strip have tabs scrolled past them (`TabStrip.Hidden.token`):
        /// written by the browser after every render and every scroll, never by the view,
        /// because it is a fact about one scroll position. The fade is keyed on it.
        let paneStripHidden = "data-pane-strip-hidden"
        /// The pane's body, carrying the key of whatever it is showing.
        let panePanel = "data-pane-panel"
        /// A preview laid over the selected terminal (P2-1) — a block, a stretch or a file
        /// opened from the chat — carrying its subject's key (`PreviewSubject.key`). Present
        /// exactly while one is up, on its panel.
        let panePreview = "data-pane-preview"
        /// The preview's name, carrying the same key — in the line under the pivot, never in
        /// the pivot itself: a preview is a layer OF the terminal it is laid over (F3), whose
        /// own tab stays the selected item, not a sibling tab beside it.
        let panePreviewName = "data-pane-preview-name"
        /// The preview's close, in the same line, after its name.
        let panePreviewClose = "data-pane-preview-close"
        /// A tab's × on its pivot item, carrying its id: it puts the tab away
        /// (`DismissTabMsg`), open terminal or closed, and ends nothing.
        let paneTabDismiss = "data-pane-tab-dismiss"
        /// A terminal's state mark beside its name, on the pivot and the `all` page alike
        /// (`View.terminalMark`): `running`, `failed` (its last command did not succeed) or
        /// `closed` — or, for a terminal that finished something since THIS person last looked
        /// at it (`ClientModel.unseen`), `unseen-ok` or `unseen-failed`. Absent for an open
        /// terminal that is idle and fine, and has nothing new.
        let paneMark = "data-pane-mark"
        /// A block's read-only view: its command line and everything it printed.
        let paneBlock = "data-pane-block"
        /// The pane's action row: the acts about the thing on screen, in ONE place at the
        /// bottom of the column whatever kind that thing is — take the keyboard, watch the
        /// recording, download the file. Its value is the tab's key, so a test can say which
        /// thing the verbs it finds are about. Absent when the selected tab affords nothing,
        /// because a bordered strip with nothing in it says there are no controls.
        let paneActions = "data-pane-actions"
        /// Where a player mounts (Plan 13, stage 3e; Plan 14, stage 4). ONE hook for all
        /// three kinds of recording — a whole terminal, a block's range, a stretch's — with
        /// the tab's key as its value, because they differ in what they play rather than in
        /// how they are mounted. Two hooks would be two mount paths to keep correct.
        let paneReplay = "data-pane-replay"
        /// A stretch's facts, above its recording.
        let paneStretch = "data-pane-stretch"
        /// A block's way between its two reads: the output it printed, and the recording of
        /// it printing. One control saying whichever the reader is not looking at, so the
        /// press that swaps the body keeps the focus it was pressed with. Its VALUE is the
        /// face it will show — `watch` / `output` — the same contract the list toggle keeps.
        let paneWatch = "data-pane-watch"
        /// A reference to a file under the session's content root, anywhere it is drawn — the
        /// chip in a message body, the chip in a fold's note. Its value is the content path.
        ///
        /// It is the hook a CLICK is delegated on: the chip is a real `<a>` to the bytes, and
        /// the timeline turns a press on one into a pane tab instead of leaving the page. One
        /// hook and one listener, rather than a dispatch threaded into every surface that can
        /// name a file — and with no script the link still works, which is what makes the
        /// interception an improvement rather than the only way in.
        let content = "data-content"
        /// The picture itself, when the pane can draw the file. Its value is the content path.
        let contentImage = "data-content-image"
        /// On a picture in a conversation's gallery: the paths of all of them, space apart, so
        /// the pane can step through the set the reader opened one of.
        let gallery = "data-gallery"
        /// The pane's step to the previous and next picture; a swipe presses them.
        let galleryPrev = "data-gallery-prev"
        let galleryNext = "data-gallery-next"
        /// The box the pane's picture is shown in, which the zoom gestures are heard on.
        let contentBox = "data-content-box"
        /// The pane's zoom slider.
        let contentZoom = "data-content-zoom"
        /// The pane's content section, which holds the box and the slider.
        let contentPane = "data-pane-content"
        /// The way to HAVE the file, wherever it is offered — the action row today. A real `<a>`
        /// with `download`, so it works without script and names the file the way a person knows
        /// it rather than by the version leaf it is addressed as.
        let contentDownload = "data-content-download"
        /// A markdown file's text in the pane, whose value is the content path and which says
        /// how it is read: `formatted` or `plain` (`Dom.Values`).
        let contentText = "data-content-text"
        /// The action that flips a markdown file between its source and its formatted read.
        /// Pressed (`aria-pressed`) while the source is showing.
        let contentPlain = "data-content-plain"
        /// The live screen of a terminal in live mode (Plan 14, stage 6). Its value is the
        /// terminal's id; the holder's copy is the one that takes keystrokes, and every other
        /// peer's is the same screen read-only.
        let terminalScreen = "data-terminal-screen"
        /// The text field inside the holder's live screen that takes its keys (P3-3). Its value
        /// is the terminal's id. Only the holder's screen has one, so its presence IS "this
        /// screen types": it is where focus goes to type into a terminal, on every device.
        let terminalKeys = "data-terminal-keys"
        /// A terminal's one way between its two reads (Plan 14, stage 7; Plan 25, stage 3):
        /// its text — the live screen, or the blocks that ran — and its recording.
        ///
        /// ONE control, in one slot, whatever the terminal is doing. It was four: two ways in
        /// at the top of the scrollback (`↑ replay from the start`, `↑ play the recording`)
        /// and two ways out floating over it (`Back to blocks`, `Jump to live`), each
        /// removing another from the document and each needing focus handed on after it.
        /// A toggle that relabels in place is the same act with none of that, and the words
        /// are the reader's: on a live terminal, watching means going behind its edge and the
        /// way back is `Live`.
        ///
        /// Its VALUE is the face it will show — `watch` / `output` / `live` — so a test can
        /// read the state off the attribute it clicks, and the browser can hand focus to
        /// whichever control replaced the one it just lost.
        let terminalWatch = "data-terminal-watch"
        /// How far behind live the rewound reader is, growing as the terminal keeps
        /// printing under them.
        let terminalBehind = "data-terminal-behind"
        /// The bar that stands where a rewound terminal's command line was, saying the reader
        /// is watching a recording. Its VALUE is the terminal; it is present exactly while
        /// `ClientModel.isRewound` is true for it, and the command line is absent exactly then.
        let terminalRewound = "data-terminal-rewound"
        /// That bar's way back to the live terminal: the same press as the `live` face of
        /// `terminalWatch`, beside the recording rather than at the foot of the pane.
        let terminalRewoundLive = "data-terminal-rewound-live"
        /// The SWITCHER (Plan 20, stage 0; P2-2): everything this pane can show — every
        /// terminal the session has ever had with every verb one of them affords, and every
        /// file shared into it — as the pivot's `all` page (`paneSwitcher`). It has been the
        /// pane's other face and a popover under its head; the hook kept its name through
        /// both because the thing it marks is still the list.
        let contentList = "data-content-list"
        /// One row, carrying its terminal's id — and the control that shows that terminal,
        /// so a row is keyboard-operable by construction rather than by a handler on a div.
        let terminalListRow = "data-terminal-list-row"
        /// The list's one row for its closed terminals: the fold they are under, which
        /// `aria-expanded` says is open or not (`ClientModel.ClosedShown`).
        let listClosedFold = "data-list-closed-fold"
        /// A list row's name, inside the row's button with the line under it: the button's
        /// accessible name (`aria-labelledby`).
        let terminalListName = "data-terminal-list-name"
        /// A closed row whose recording the per-terminal cap ate. The stated gap, where a
        /// play affordance would otherwise be — an audit trail's hole is said, never left to
        /// look like a terminal that printed nothing.
        let terminalListGone = "data-terminal-list-gone"
        /// An artifact's row in that same list, carrying the content path it opens. The list is
        /// the ONLY way to reach an artifact whose chip has scrolled out of the conversation,
        /// which is why the section exists at all — and why the hook is on the row's control
        /// rather than on a wrapper: it is a button, operable from the keyboard by construction.
        let artifactListRow = "data-artifact-list-row"
        /// The `all` page's way to send a file into the artifacts: the `<label>` that is the
        /// face of the file input inside it (`artifactUploadInput`), which is what the browser's
        /// own chooser is opened from.
        let artifactUpload = "data-artifact-upload"
        let artifactUploadInput = "data-artifact-upload-input"
        /// A file on its way into the artifacts, carrying the name it will have, with
        /// `data-upload-state` saying where it has got to — `sending`, `failed` or `refused`.
        let uploadRow = "data-upload-row"
        let uploadState = "data-upload-state"
        /// Send a failed upload again, and put one away.
        let uploadRetry = "data-upload-retry"
        let uploadDismiss = "data-upload-dismiss"
        /// The composer's way to attach a file to the open draft: the `<label>` of the file
        /// input inside it (`draftAttachInput`), as `artifactUpload` is on the `all` page.
        let draftAttach = "data-draft-attach"
        let draftAttachInput = "data-draft-attach-input"
        /// A file on the open draft, carrying its name, with `data-upload-state` saying where
        /// this browser's upload of it has got to — `sending`, `failed`, `refused`, or
        /// `attached` once nothing here is still sending it.
        let draftFile = "data-draft-file"
        /// Send a failed attachment again, and take one off the draft.
        let draftFileRetry = "data-draft-file-retry"
        let draftFileRemove = "data-draft-file-remove"
        /// A picture on the open draft, drawn as a tile in the composer's strip. A pinch on it
        /// lifts it (`PinchZoom`), as on a conversation's picture.
        let draftPicture = "data-draft-picture"

    /// Observable text/value tokens the session view emits (labels and status words that
    /// tests assert exactly — never free-text message bodies, which are model data).
    module Text =
        // Connection state.
        let disconnected = "Disconnected"
        let connecting = "Connecting"
        let connected = "Connected"
        let reconnecting = "Reconnecting"
        let retrying = "Retrying"
        // Catch-up. Said in ONE place — the header — because "everything is fine" is the
        // least actionable thing a screen can carry and it used to be on screen twice at
        // once (the header's status and the sidebar's sync row).
        let catchingUp = "Catching up"
        /// The event a folded startup stands for, said after the names of who took part.
        let startedSession = "started session"
        let upToDate = "Up to date"

        // An agent's surface: what it is called to a screen reader, what its × says, and what
        // it says in place of a component this app does not draw yet.
        let agentSurface = "From the agent"
        let surfaceFoldLabel = "Put this away for now"
        let surfaceUnfoldLabel = "Open the agent's question"
        let surfaceDismissLabel = "Dismiss this without answering"
        /// Who asks, on a surface's line while another ask's card is in front.
        let surfaceAsker = "agent asks"
        /// What a surface's line says when the surface has no text to name it by.
        let surfaceUntitled = "a question"
        /// What the pressed button says while the answer is on its way, in the box its own
        /// label leaves (`Style.whenBusy`), as the launch card's START says `cloning…`.
        let surfaceSending = "sending…"
        /// What the pressed button says once the answer is on the record, in the same box,
        /// until the agent's turn on it ends.
        let surfaceAnsweredWord = "answered"
        /// The line under an answered surface, for every reader: who answered (their mark, their
        /// name, then `surfaceAnsweredWord`), and that it is the agent's move now — the agent's
        /// mark, then this.
        let surfaceAwaitingAgent = "waiting…"
        /// What a screen reader hears for the agent's mark on that line, which it cannot see.
        let surfaceAwaitingAgentSr = "the agent is"
        let surfaceUnsupported (kind: string) : string =
            sprintf "The agent put a %s here, which this app does not show yet." kind

        // The chapter rule, and the menu a chapter is opened from.
        //
        // ONE word, on the surface and in the code alike. It used to be "bookmark" here and
        // "landmark" underneath — the code's word admitting that some of them arrive without
        // anybody asking, the surface's word describing the person who put one there — and a
        // feature with two names is a feature nobody can search for.
        //
        // The entry NAMES which way it goes, unlike the toggle this replaced — a menu entry
        // is read before it is chosen, so it can afford the longer name that a control
        // wearing `aria-pressed` could not.
        let itemActions = "More actions"

        let killIdle = "idle"
        let killTerminal (title: string) : string = "Stop " + title
        let makeChapter = "Make chapter"
        let removeChapter = "Remove chapter"
        let copyLink = "Copy link"
        let linkCopied = "Link copied"
        let dismissMenu = "Close menu"
        let chapters = "Chapters"
        /// The environment's way to the terminals it does not list: short on screen, and the
        /// whole of what it does to a screen reader — which keeps the visible words in the name.
        let moreShort (count: int) : string = sprintf "+%d more" count
        let moreTerminals (count: int) : string = sprintf "+%d more terminals" count

        /// A chapter on a message that has not said anything yet — a turn that has started and
        /// written nothing. Rare, and the alternative is a control with no name at all.
        let unnamedChapter = "Unnamed chapter"

        /// What the field on a rule is, for a reader who cannot see the rule it sits on. The
        /// name itself is the value, so the label says what KIND of thing it is.
        let chapterNameLabel = "Chapter name"

        /// What an empty name field offers, shown only under the pointer or the keyboard's
        /// focus: a chapter nobody has named shows no name on its divider, and this is how
        /// the divider still says it can be given one.
        let chapterNamePlaceholder = "name this chapter"
        /// What an untitled session's heading offers, in the chapter's words. It is a verb
        /// phrase and not "session" because the empty title sizes to it (`Style.titleInput`),
        /// and one word made the heading narrower than the id hanging under it.
        let sessionTitlePlaceholder = "name this session"
        /// The break's label says how long the session was away; its accessible name and its
        /// tooltip say the whole of what pressing it does, because the visible words are a
        /// duration and a duration does not announce that it is a control.
        let sessionBreakShowMoment = "Show when the session came back"
        let sessionBreakShowElapsed = "Show how long the session was away"
        /// Which reading the label is showing, for the hook above.
        let breakElapsed = "elapsed"
        let breakMoment = "moment"

        /// What a copy control says once it has copied, IN THE BOX that held the value —
        /// the confirmation lands where the eye already is, rather than beside it. A moment
        /// and not a state: the wait the model declares for it takes it back (`ClientModel.timers`).
        let copied = "copied"

        /// The word on every notice's disclosure. ONE word across all of them: the move is
        /// the same wherever it appears — what this costs you is on the surface, why it is
        /// happening is one keypress in — and a surface that invented its own word for it
        /// would read as a different kind of control.
        let details = "Details"

        /// The row on every act's fold that quotes the sentence the agent was handed for it,
        /// after the agent's own mark and name: `agent told “…”`. A person sees the facts
        /// laid out by default and can always see what the agent read — the same phrase,
        /// behind one keypress — which is the promise `Act` keeps.
        let actSaid = "told"

        // Where a peer is (presence, in the roster and on a terminal tab). The VALUE of
        // `data-peer-at` is one of these FIELD tokens — stable, one per collaborative field
        // — and the words beside it are for people, so they may name a terminal or a
        // collaborator and are composed rather than fixed.
        let atTitle = "title"
        let atDraft = "draft"
        let atQueued = "queued"
        let atTerminal = "terminal"
        let atTerminalQueued = "terminal-queued"
        let atChapter = "chapter"

        let renamingSession = "renaming"
        /// Writing their own message — the plain case, and the one worth the fewest words.
        let writing = "writing"
        let inYourDraft = "in your message"
        let inDraftOf (name: string) : string = "in " + name + "'s message"
        let editingQueued = "in the queue"
        /// In a terminal, named when the terminal is known to this client.
        let inTerminal (title: string) : string = "in " + title
        let atSomeTerminal = "at a terminal"
        /// Writing a chapter's name, named when this client knows the chapter.
        let namingChapter (name: string) : string = "naming " + name
        let atSomeChapter = "naming a chapter"
        // Event-feed health tokens (the HTTP leg that carries history). `SessionLink.Fetching`
        // says there is more to read; these say whether reading is getting through.
        let feedLive = "live"
        let feedRetrying = "retrying"
        let feedPaused = "paused"
        // Session-leg tokens for the same strip: the link itself, not its history feed.
        let degradedSignedOut = "signed-out"
        let degradedReconnecting = "reconnecting"
        let degradedRetrying = "session-retrying"
        let degradedConnecting = "session-connecting"
        /// What a client says while its first attempt to reach the session is still running,
        /// once that has lasted long enough to say (`ClientModel.connectingQuietMs`) — and while
        /// that attempt is failing, because a failing attempt to connect is still connecting.
        /// How many attempts have failed is behind the disclosure (`retryingWhy`).
        let connectingStatus = "connecting"
        /// The same, for a page that had its session and lost it.
        let reconnectingStatus = "reconnecting"
        /// Behind a connect's disclosure, before an error nothing handled (`PageFault`): what it
        /// may have done, and what undoes it.
        let pageFaultLead = "An error on this page may have stopped it connecting. Reload to start again."
        /// The error itself, behind the disclosure; its frames follow it.
        let pageFaultWhy (name: string) (message: string) = if message = "" then name else name + ": " + message
        /// Load this page again, which is what starts its way to the session again.
        let reload = "Reload"
        /// Why it is still trying, behind the disclosure: the last attempt's fault and how many
        /// have failed, in the shape the history feed's retries already use.
        let retryingWhy (reason: string) (failures: int) = sprintf "%s · attempt %d" reason failures
        /// A sign-in that has lapsed: this page's own, which the session would not have, or a
        /// connection's on the Connections page. Only signing in again lets it back
        /// (`signInAgain`, the verb beside it), so the status names the state and leaves the
        /// verb to the button rather than saying it twice.
        let signedOutStatus = "signed out"
        /// What being signed out costs, said under the status: nothing is lost, and nothing
        /// syncs until the sign-in is back.
        let signedOutPromise = "Your work is saved, and syncs once you sign in."
        /// History stopped arriving: the reads gave up (`SessionLink.Stalled`).
        let historyPausedStatus = "history paused"
        /// History is arriving slowly: a read failed, and is being tried again.
        let historyRetryingStatus = "history retrying"
        /// The way back to a session this page cannot reach, behind the status line's
        /// disclosure (Plan 11).
        let reopenSession = "Reopen session"
        /// What a credential that stopped working asks for, on a button, in the sentence case
        /// the other actions use: the prompt over the timeline and a broken connection's row.
        /// The row's status beside it says `signedOutStatus`, the state, not this verb again.
        let signInAgain = "Sign in again"
        /// The agent's standing: a status in the caps the other status words use, on the
        /// Manager's roster and in this page's header, where no button sits beside it.
        let signInAgainStatus = Yession.Domain.Standings.AgentStatus.signInAgain
        /// What opens the pasted-token fallback, behind its own disclosure: signing in is
        /// the way in, and the token is the exception for where that flow does not reach, so
        /// it should not sit at the same weight as the button that starts the flow.
        let useTokenInstead = "use a token instead"
        /// A credential on its way onto a connection panel: sent, and not yet on the status.
        let saving = "saving…"
        /// A credential on its way off one.
        let disconnecting = "disconnecting…"
        /// Under a row whose write was accepted and whose status is late showing it
        /// (`Pending.Overdue`). What happened, what the row is waiting for, and the one
        /// thing to do. Never "failed", and never "try again": the write was stored, and
        /// storing it twice is the thing to avoid.
        let overdue (connected: bool) : string =
            if connected then "Saved. Waiting for it to appear. Reload the page if it doesn't."
            else "Disconnected. Waiting for this row to clear. Reload the page if it doesn't."
        /// What a dead credential COSTS, on the prompt over the timeline. The button beside
        /// it already says what to do; this says why doing it matters, which is the half a
        /// status word and a button cannot carry between them.
        let signInLost (provider: string) : string = "This session cannot reach " + provider + " on your behalf."
        /// Ask now rather than waiting out the supervised backoff (Plan 20). The wording is
        /// what a person wants of it, not what it does to the loop.
        let retryNow = "Try again"
        /// What every degraded state promises: this is a local-first client, so a lost leg
        /// costs sync, not the ability to work.
        let localFallback = "Your work is saved on this device, and syncs when the session is back."
        /// The same promise where it cannot be kept (Plan 13): this deployment addresses
        /// sessions by port, so a session that restarts comes back at a new origin — and a
        /// browser partitions storage by origin, which strands anything written here in the
        /// meantime. Everything already sent is safe; it is on the server.
        let localFallbackEphemeral = "Anything you write while the session is away will be lost."
        /// WHY those two differ, said once and folded away on both surfaces that carry it.
        /// Nobody needs the browser's storage model to understand what it costs them — but
        /// the reader who wonders why a local-first client would lose anything is owed it.
        let ephemeralAddress =
            "The session reopens at a new address, and a browser keeps saved work per address."
        /// The model picker's state token, and its first option, for when nobody has chosen:
        /// the provider decides. Named rather than blank because "no model is set" and
        /// "whatever the provider picks" are the same fact, and only one of them is a
        /// sentence — a picker showing an empty row reads as a control that failed to load.
        let modelDefault = "default"
        let modelDefaultLabel = "default model"
        /// Why this client is keeping no history (Plan 20). The Cache API needs a secure
        /// context; a session reached over plain HTTP at a non-loopback address has none, so
        /// nothing is kept and — without this — nothing says why, which is indistinguishable
        /// from a bug. The remedy is the operator's, and it is one flag, so name it.
        let historyNotKept = "This session's history will not be kept on this device."
        let historyNotKeptWhy =
            "It is served over plain HTTP. Serve it over HTTPS to keep it."
        let historyUnread = "This device's copy of the session could not be read."
        let historyUnreadWhy =
            "The conversation comes from the session instead, and may not be kept here until the page reopens."
        /// What the composer's keys do, as the send button's tooltip. A tooltip is a hover,
        /// and only a desktop hovers, so it names the desktop's keys (`Editor.editorKeymap`);
        /// a phone's return key opens a paragraph and its Send is the button itself.
        let composerKeys = "Enter sends, Alt+Enter paragraph, Shift+Enter line"
        /// What an empty composer says, so that a thin unmarked bar reads as somewhere to
        /// write. Lowercase and wordless of instruction, like every other prompt on the
        /// surface — `composerKeys` above teaches the keys, and this only says what the bar
        /// is. Drawn from a node decoration (`Editor.placeholderPlugin`), never content.
        let composerPlaceholder = "write a message"
        /// What a screen reader hears while an @ is hinted: the whole name, and the key.
        let addressHintSpoken (name: string) = sprintf "%s, Tab to complete" name
        /// The floating "jump to latest" control's accessible name, since it carries only a down
        /// chevron (`Icon.down`), so this is the whole of what a screen reader says it does.
        let jumpToLatest = "Jump to latest message"
        /// The tray's offer to quote selected words in a message, and the name of the × on
        /// either side of it.
        let quoteSelection = "Quote selection in a message"
        let dismissQuote = "Dismiss quote"
        /// The same control over a terminal, where what is newest is output rather than a
        /// message.
        let jumpToLatestOutput = "Jump to latest output"
        // The ask card, asking for the session's repo. The question carries the whole of it —
        // a caps `session asks` over it said the same thing in fewer words and one line more.
        /// The head's two lines, on the repo pane. The subtitle is who is asking; the branch
        /// pane fills the same slot with the repo it is a pane of, which is what makes the
        /// title below it sit at the same height on both.
        let repoPickerAsker = "session asks"
        let repoPickerTitle = "Which repository?"
        let repoPickerBranchTitle = "Which branch?"
        let repoPickerSearchLabel = "search repositories, or paste a link"
        let repoPickerSearchPlaceholder = "search github, or paste a link"
        let repoPickerLooking = "looking…"
        /// At the foot of the list, standing in for the rows still to come.
        let repoPickerMoreComing = "more"
        let repoPickerAgain = "try again"
        let repoPickerNothing = "nothing by that name"
        let repoPickerBranchOf = "branch:"
        let repoPickerBranchDefault = "default"
        /// What a name the provider does not have says about itself: `switch_branch` makes it.
        let repoPickerBranchNew = "new"
        let repoPickerNoBranch = "no branch by that name"
        let repoPickerBranchSearchLabel = "search branches, or name a new one"
        let repoPickerBranchSearchPlaceholder = "search branches, or name a new one"
        let repoPickerBack = "back to the repositories"
        let repoPickerStart = "Start"
        /// The way out's accessible name and its tooltip, one string for both. Says what the
        /// press DOES rather than only that it closes something: the question is put away for
        /// the whole session, and the session goes on without a repository.
        let repoPickerDismiss = "dismiss: start without a repository"
        /// What the card says when it could not list the person's own repositories before they
        /// asked for anything. Quiet, and pointing at what still works, because nobody did
        /// anything wrong; the provider's own reason follows it, as the detail.
        let repoPickerUnlisted = "could not list your repositories here. Search github, or paste a link."
        let repoPickerConnect = "Connect GitHub"
        let repoPickerCloning = "cloning…"
        // The trust card: the launch card's anatomy, asking the repo's next question.
        let trustTitle = "Do you trust this repo?"
        /// Under the question, before the rows: what saying yes means.
        let trustWhy = "Commands you or your agent run in it, on any branch or pull request, use your GitHub."
        let trustRouteGit = "push and fetch"
        let trustRouteGitDetail = "git"
        let trustRouteApi = "GitHub API"
        let trustRouteApiDetail = "gh, pull requests, Actions"
        let trustAnswer = "Trust"
        /// The way out's accessible name and tooltip. Says what the press does: nothing is
        /// decided, and only this reader stops being asked until the repo asks for more.
        let trustLater = "not now"
        // The offline ask card: the trust card's anatomy, asking for a person's connection
        // while they are away. The head reads as one line: "agent asks / to keep using your
        // GitHub while you're away".
        let offlineAsker (agent: string) : string = sprintf "%s asks" agent
        let offlineTitle (connection: string) : string = sprintf "to keep using your %s while you're away" connection
        let offlineRowSession = "This session"
        let offlineRowSessionDetail = "only here"
        let offlineRowAll = "All my sessions"
        let offlineRowAllDetail = "every session you joined"
        let offlineAllow = "Allow"
        /// The way out's accessible name and tooltip: the grant stays as it is, and the agent
        /// is told.
        let offlineDismiss = "dismiss without allowing"
        /// What stands where history this device does not hold would be (Plan 20). Said only
        /// while nothing is coming to fill it — see `View.chat` — so it is a fact about this
        /// client's own store rather than a complaint about the network.
        let historyMissingLocally = "earlier history is not on this device"
        /// What stands where a conversation would be on a page that holds none of it and cannot
        /// reach the session to read it: not that the session is empty, which nobody here knows.
        let historyNotOnDevice = "this session's history is not on this device yet"
        // Non-human authors.
        let agent = "agent"
        let sessionProcess = "session-process"
        /// The lines above a block's shown window, counted — they are in the recording, not lost.
        let outputElided (lines: int) =
            if lines = 1 then "1 earlier line is in the recording"
            else sprintf "%d earlier lines are in the recording" lines
        /// Open a capped block to everything the page draws of it. `total` is how many lines it
        /// printed.
        let showAllLines (total: int) = sprintf "show all %d lines" total
        /// The same, for a block that printed more than any block draws: only the last `shown`.
        let showLastLines (shown: int) = sprintf "show last %d lines" shown
        /// Shut an opened block back to the `shown` lines the history gives each.
        let showFewerLines (shown: int) = sprintf "show only last %d lines" shown
        // Terminal block/queue status tokens (Plan 13).
        let blockRunning = "running"
        let blockOk = "ok"
        let blockFailed = "failed"
        let blockRejected = "rejected"
        /// Over with nothing on the record saying how (`BlockEnded`): neither a pass nor a
        /// failure, so it borrows neither word.
        let blockEnded = "ended"
        /// The shell refused the line, so nothing ran (`CommandNotRun`): not a failure of
        /// the command, which never started, and said as what it was.
        let blockNotRun = "not-run"
        /// The same, in words.
        let blockDidNotRun = "did not run"
        /// The block a loss left open: the record still calls it running, and nothing will say
        /// how it ended. Not the pulse — a spinner over a command nobody can see the end of
        /// says "be patient" about a thing that may already be over.
        let blockUnknown = "unknown"
        /// The same, in words. The hedge is the fact: it may have run, and it may not.
        let blockMayHaveRun = "may have run"
        /// How a block went, in WORDS — what a screen reader hears where a sighted reader
        /// sees `✓ 0` or `✕ 1`, and what a chip's accessible name carries. The mark is a
        /// glyph and a number; neither says what it means to anybody who cannot see it.
        let blockSucceeded (exitCode: int) = sprintf "succeeded, exit %d" exitCode
        let blockExitFailed (exitCode: int) = sprintf "failed, exit %d" exitCode
        let blockTimedOut = "timed out"
        /// The kernel killed it for memory (`MemoryKill`). The same words the agent reads.
        let blockKilledForMemory = Yession.Domain.MemoryKill.headline
        /// A refusal names who refused, as a person's name — the visible mark draws them as
        /// a reference after this word.
        let blockRefused = "refused by"
        let blockRefusedBy (who: string) = sprintf "%s %s" blockRefused who
        /// A refusal by the session or the system: no party a person knows, so no name. The
        /// actor's token (`session-process`) is an internal word, and a block reading
        /// "refused by session-process" named it to someone who could do nothing with it.
        let blockRefusedPlain = "refused"
        /// How a lease stretch ended, on its chat item (Plan 14, stage 1). Four tokens rather
        /// than one, because the question a reader asks afterwards — "did nick finish, get
        /// taken over, drop out, or just wander off?" — has four different answers.
        let stretchReleased = "released"
        let stretchStolen = "stolen"
        let stretchGone = "holder-gone"
        let stretchIdle = "idle"
        /// The way to HAVE a file the pane is showing — beside a picture, and instead of one
        /// for a kind this build cannot draw.
        let download = "Download"
        let zoom = "Zoom"
        let openPicture = "Open picture"
        let previousPicture = "Previous picture"
        let nextPicture = "Next picture"
        /// The action that shows a markdown file as its source instead of formatted.
        let contentPlain = "Plain text"
        /// What a markdown file's pane says while its text is on its way, and when it is not
        /// to be had.
        let contentLoading = "Loading"
        let contentUnreadable = "This file could not be read."
        /// Taking the keyboard of a terminal nobody holds. The STEAL — taking it from somebody
        /// — is the lease bar's `Take over`, which names who it would be taken from; this one
        /// takes nothing from anyone, and the two are not the same act. Said as what it LETS
        /// you do rather than as a grab: "control" is the model's word for a lease, and what a
        /// person wants from the press is to type.
        let typeHere = "Interactive"
        /// The one control between a terminal's two reads (`terminalWatch`): its recording,
        /// the text it ran, and the live edge. Named after what the reader gets.
        ///
        /// Two words for two acts, and each act has ONE word on every surface it is on.
        /// Going back from a terminal that is still LIVE is a rewind — this control's face while
        /// the terminal runs (`rewindAct`), and the way back is `live`. A recording of something
        /// that has ENDED — a closed terminal, a command's output — has no live edge to be
        /// behind, so it is a replay, and the way back is `output`.
        let replay = "Replay"
        /// The footer control's face on a terminal that is still live: what it does is
        /// `RewindTerminalMsg`.
        let rewindAct = "Rewind"
        let output = "Output"
        let live = "Live"
        /// The rewound reader's bar, where the command line was: what they are looking at,
        /// said as what it is. The way out is `backToLive`.
        let watchingRecording = "Watching a recording"
        let backToLive = "Back to live"
        /// The `all` page's row verbs, as the words they are drawn as — the accessible names
        /// above say which terminal each is about.
        let kill = "stop"
        /// What a row says in its stop's place once its terminal has ended, while the list
        /// still holds it above the fold.
        let stopped = "stopped"
        let reattach = "attach"
        /// The list's fold over its closed terminals, and its name for a screen reader. Said
        /// as "stopped", the word of the row's own `stop` that put them there.
        let closedHeading = "stopped"
        let closedTerminals (count: int) = sprintf "%d stopped %s" count (if count = 1 then "terminal" else "terminals")
        /// The heading over the list's files, which carries the way to add one.
        let filesHeading = "files"
        /// A rewound reader, told how far behind the live edge they are — when there is any
        /// distance yet to tell.
        let behindLive (distance: string option) =
            match distance with
            | Some d -> sprintf "%s behind live" d
            | None -> "behind live"
        /// A closed terminal whose recording the output cap ate: a gap in the audit trail,
        /// said as what it is to a reader rather than as a retention policy.
        let recordingLost = "recording lost"
        /// Who closed a terminal, when it was somebody — the band draws them after this.
        let killedBy = "killed by"
        /// The same, when the one who closed it is the person reading: the band is saying it
        /// to them, and a name they picked nothing of is a stranger's. The word is the one the
        /// lease bar already uses for the viewer.
        let youKilled = "you killed"
        /// How many lines a stretch's recording holds.
        let linesRecorded (n: int) = if n = 1 then "1 line recorded" else sprintf "%d lines recorded" n
        /// A preview's close, naming what it closes. It says PREVIEW, because "close" on its
        /// own is the word this product uses for ending a terminal.
        let closePreview (what: string) = sprintf "Close preview %s" what
        /// A command chip's accessible name: what ran, how it went, and WHERE — the part the
        /// chip's look leaves to its terminal name, and the part a screen reader walking a
        /// chat of forty commands across three terminals has no other way to hear. Status
        /// is the block's status in words (`blockSucceeded` and friends) — the same words the
        /// block's mark in the pane says to a screen reader, so the two surfaces are heard
        /// alike as well as seen alike.
        let commandChip (command: string) (status: string) (terminal: string) =
            sprintf "%s, %s, in %s" command status terminal
        /// The verb a command chip opens with, before its description: "ran Run the unit
        /// tests" is what a present-tense description would read as. The agent's guidance
        /// (`AgentTools.CommandDescription` in Yession.Session) quotes this word, so it
        /// follows a change here by itself.
        let ran = "ran"
        /// A command the agent asked for, before it has started anywhere: a terminal opening,
        /// a shell starting. The token and the word are one.
        let commandStarting = "starting"
        /// A command the agent asked for that will not run: the call failed, or it queued
        /// nothing. The token, and the word a reader sees.
        let commandNotStarted = "not-started"
        let commandDidNotStart = "did not start"
        /// The sheet's way to make a terminal.
        let aNewTerminal = "new terminal"
        /// The name of this session's own sandbox where a place is chosen. It is not a
        /// sandbox name a repo declared, so the face writes it apart from those.
        let defaultPlace = "default"
        /// New terminal's accessible name: the whole act, with the scope, since two repos may
        /// both declare `dev`. It CONTAINS the visible label, which is what keeps a voice
        /// control that hears "new terminal" able to press it.
        let newTerminalIn (sandbox: string) = sprintf "New terminal in %s" sandbox
        /// The word before where a new terminal will start, and the link's accessible name,
        /// which contains "in" and the place as the face shows them.
        let startInWord = "in"
        let startInNamed (place: string) = sprintf "New terminals start in %s. Choose where" place
        /// The heading over the list of places, and its way back.
        let startInHeading = "start a terminal in sandbox"
        /// The accessible name of the control that copies the address of a way into a
        /// sandbox, before the copy and after it.
        let copyWay (via: string) = sprintf "Copy the %s address" via
        let wayCopied (via: string) = sprintf "The %s address is copied" via
        let backToList = "Back to terminals and files"
        /// The hidden pane's edge tab (P1-4): what the column holds, counted, so that a
        /// session with work in it says so with the pane shut. With none open it is still the
        /// door to making one, and says what kind of thing is behind it. The tab's FACE is the
        /// terminal mark and the bare number (`View.contentReopen`); these words are its name.
        let terminalsCount (n: int) =
            match n with
            | 0 -> "terminals"
            | 1 -> "1 terminal"
            | n -> sprintf "%d terminals" n
        /// Its hover title — the act, where the face is the count.
        let showTerminals = "Show terminals"
        /// Its accessible name: the act and the count, and WHICH terminals are running a
        /// command, by the names the strip and the list call them (`Entity.terminalName`) —
        /// the face does not say it at all. It contains the count the face shows, so a voice
        /// control that hears "2 terminals" can still press it.
        let showTerminalsNamed (n: int) (running: string list) =
            let count = terminalsCount n
            match running with
            | [] -> sprintf "Show %s" count
            | names -> sprintf "Show %s, %s running" count (String.concat ", " names)
        /// What a refusal notice leads with. The session's own sentence follows it, and says
        /// which act and why; this is only the word that makes the row scannable.
        let refused = "refused"
        let dismissRefusal = "Dismiss"
        /// What the `all` page says when nothing has been opened. It offers nothing: making
        /// a terminal is the New terminal on the Terminals heading, and this answers what exists.
        let nothingOpenedYet = "No terminals yet"
        /// The `all` page's verb for sending a file in, and what it says to a screen reader.
        let upload = "upload files"
        let uploadNamed = "Upload a file to the artifacts"
        /// What the sheet says where a file being dragged over it will land.
        let dropToUpload = "drop to upload"
        /// A file on its way: how much of it has gone.
        let uploadSending (sent: string) (total: string) = sprintf "sending %s of %s" sent total
        let retryUpload (name: string) = sprintf "Send %s again" name
        let dismissUpload (name: string) = sprintf "Put away %s" name
        let retry = "retry"
        let remove = "remove"
        /// The composer's verb for attaching a file, and what it says to a screen reader.
        let attach = "attach"
        let attachNamed = "Attach a file to this message"
        let removeAttachment (name: string) = sprintf "Take %s off this message" name
        /// A file on the draft, read out with what it is doing.
        let draftFilesNamed = "attached files"
        let draftPicturesNamed = "attached pictures"
        /// What a terminal's mark says to a screen reader (`View.terminalMark`): it has
        /// closed, or the last thing it ran did not succeed. Running says `blockRunning`, as
        /// every running mark does.
        let markClosed = "closed"
        /// A tab's ×: close the tab, which ends nothing.
        let dismissTab (terminal: string) = sprintf "Close the %s tab" terminal
        let markFailed = "last command failed"
        /// A terminal that finished something since this person last looked at it
        /// (`ClientModel.unseen`): all of it went through, or something did not.
        let markUnseenOk = "finished since you looked"
        let markUnseenFailed = "failed since you looked"
        /// The pivot's last item: everything, as a page. Lowercase, as every pivot word is.
        let all = "all"
        /// Its title: what it does, and the key that does it too.
        let switchTerminal = "Every terminal and file (Ctrl+` or ⌘`)"
        /// The `all` page's own name, as a list.
        let terminalsAndFiles = "Terminals and files"
        /// The list's terminals above its fold, as a list.
        let terminalsHeading = "terminals"
        /// The pivot itself, as a tablist.
        let paneItems = "Open in this pane"
        /// The way out of the pane, back to the conversation.
        let backToChat = "Back to the chat"
        /// A command line's send control, named for what pressing it does NOW: it runs the
        /// line, or — while somebody holds the terminal's keyboard, when the session holds the
        /// queue rather than refusing it — it queues the line for the hand-back.
        let run = "Run"
        let queue = "Queue"
        /// Said to the person a terminal's keyboard was taken from, and what they can do.
        let tookTheKeyboard (who: string) = who + " took the keyboard"
        let takeBack = "take back"
        let dismissStolen = "Dismiss"
        /// When a queued line will run, said on the control that queues it. `None` is this
        /// peer holding the keyboard: the hand-back is theirs to make.
        let runsOnHandBack (holder: string option) =
            match holder with
            | Some name -> sprintf "Runs when %s hands the terminal back" name
            | None -> "Runs when you hand the terminal back"
        /// A queued command that will run as soon as the terminal is free.
        let queuedReady = "ready"
        /// A queued command held because a peer is typing in its terminal (Plan 13, stage
        /// 2e) — it resolves when the person finishes their task, and a queue that said
        /// only *pending* would leave that looking like a stall.
        let queuedAwaitingTerminal = "awaiting-terminal"
        /// A terminal that cannot run commands, on its own band (Plan 13, stage 2f). Written to
        /// Simplified Technical English: one term for the state ("cannot run commands") and one
        /// for what became of its queue ("refused"), everywhere, on every surface. The session
        /// knows only that the marks stopped, so the cause is said with "may".
        let terminalCannotRun = "This terminal cannot run commands. Another program may have replaced the shell."
        /// When, and after which command. `since` is a `Moment.stamp`.
        let terminalCannotRunSince (since: string option) (after: string option) =
            match since, after with
            | Some at, Some command -> sprintf "Since %s, after %s." at command
            | Some at, None -> sprintf "Since %s." at
            | None, Some command -> sprintf "After %s." command
            | None, None -> ""
        /// The mechanism, in the banner's detail note.
        let terminalCannotRunWhy =
            "The shell stopped saying where commands start and end."
        /// What the shell printed when the session stopped waiting for it: the evidence.
        let terminalShellPrinted (said: string) =
            if said = "" then "The shell printed nothing after the command."
            else sprintf "The shell printed: “%s”" said
        /// The command the loss left open. The hedge is exactly as strong as the fact.
        let terminalOpenUnknown (command: string) = sprintf "%s may have run. Its result is not known." command
        /// What the loss refused here.
        let terminalRefusedHere (n: int) =
            match n with
            | 0 -> ""
            | 1 -> "Refused 1 queued command:"
            | n -> sprintf "Refused %d queued commands:" n
        /// What a person can still do: the terminal is not closed, only its commands.
        let terminalStillTypes = "You can still type in this terminal."
        let openNewTerminal = "Open a new terminal"
        /// The chat's row for the agent's refused commands. The terminal's name is the row's
        /// control, never the sentence's subject: a name is often a long command.
        let chatRefused (n: int) =
            if n = 1 then
                "Refused 1 agent command. Its terminal cannot run commands."
            else
                sprintf
                    "Refused %d agent commands. Their terminal cannot run commands."
                    n
        let showTerminal = "Show terminal"
        let system = "system"
        /// Why a turn nobody asked for exists (Plan 20, stage 2). The token a test reads off
        /// `data-message-woke`; the word beside it on screen is `turnWoke`.
        let wokeCommandFinished = "command-finished"
        /// The vocabulary's other two reasons (Plan 20, stage 5). One token per reason, so a
        /// test asserting WHY a turn exists never has to read the sentence a person reads.
        let wokeStreamEnded = "stream-ended"
        let wokeIntegrationLost = "integration-lost"
        let wokePrChanged = "pr-changed"
        let wokeCutOff = "cut-off"
        let wokeSurfaceAnswered = "surface-answered"
        let wokeOfflineAccessSettled = "offline-access-settled"
        /// What a woken turn wears in the chat, in the slot its siblings — *streaming*,
        /// *interrupted* — already occupy. A word rather than a new glyph: this design says
        /// a message's state in one lowercase word, and a mark nobody can decode without a
        /// tooltip would be a worse semantic than the vocabulary the surface already has.
        let turnWoke = "woke"
        /// The same fact, at length, for the reader who wants it. Never the visible label:
        /// the chat's meta line is three short words wide.
        let turnWokeCommandFinished = "Started on its own: a background command finished."
        let turnWokeStreamEnded = "Started on its own: a terminal's stream ended."
        let turnWokeIntegrationLost = "Started on its own: a terminal it was using cannot run commands."
        let turnWokePrChanged = "Started on its own: a watched pull request changed."
        let turnWokeCutOff = "Resuming the turn cut off when the session stopped."
        let turnWokeSurfaceAnswered = "Started because someone answered its surface."
        let turnWokeOfflineAccessSettled = "Started because someone answered its ask to use their connection while they are away."
        /// Stands where the quoted message would be when the ref points past the loaded page —
        /// the reply is real, its cause simply is not on screen yet.
        let replyRefMissing = "earlier message"
        /// What a screen reader hears before an act's cause: "Caused by: Ada added repo
        /// octo/hello".
        let causedBy = "Caused by:"
        /// The accessible name of the mark that jumps to the cause. It says what it does.
        let causeJumpLabel = "Go to the cause"
        /// Said, not drawn, where an act continues the chain above it (the mark is hidden).
        let causeChained = "Same cause as above"
        /// A cause that has scrolled out of what is loaded. It was real; it is not on screen.
        let causeMissing = "an earlier item"
        /// The cause when the session starting brought a sandbox up.
        let causeBooted = "The session started"
        let causeResumed = "Resumed session"
        /// The verb after the person whose credential arrived: "Ada connected".
        let causeConnected = "connected"
        /// The accessible name of the ref, said in full for a reader who does not get the
        /// quote's visual context.
        let replyRefLabel = "In reply to"
        /// The accessible name of the ref that JUMPS: a control's name says what it does, and
        /// this one takes the reader to the message it quotes.
        let replyRefJumpLabel = "Go to the message this replies to"
        /// The accessible name of the composer's leading verb. A control's name says what it
        /// DOES, and this one stops the turn that is running — which is also the only reason
        /// the control is on the band at all.
        let interruptLabel = "Interrupt the agent"
        /// The accessible name of the tray's `running`: what it does, and which command —
        /// the face says only that one is.
        let revealRunningLabel (command: string) = sprintf "Go to the running command: %s" command
        /// A running block's Stop, named for the command it stops: a pane with three commands
        /// running is three Stop controls, and a name that did not say which is a list of
        /// identical words.
        let stopCommand (command: string) : string = "Stop " + command
        /// The same control's tooltip: what it does to the terminal, and the key that does it
        /// from the command line.
        let stopCommandHint = "Send ^C; the terminal stays open"
        /// The same control's accessible name while its click is in flight (`AgentViewState.
        /// Interrupting`) — between the press and the stop actually landing, so a screen
        /// reader is told the request went somewhere rather than repeating the verb as if
        /// nothing had happened.
        let interruptingLabel = "Stopping the agent"
        /// What a screen reader is told while the agent writes, carried by the composer's
        /// live region. The only place this sentence still exists: what everyone else gets is
        /// the caret standing where the words are landing.
        let agentResponding = "agent is responding"
        // Conversation item status.
        let complete = "complete"
        let streaming = "streaming"
        /// An act that is under way — a sandbox coming up. Both the screen-reader name for its
        /// pulse and the `data-act-status` value a test counts running work by. Also the
        /// command chip's verb (`ran`, above) wears while its block has not finished, or has
        /// not started yet: the same word for the same fact, not a second one invented here.
        let running = "running"
        let failed = "failed"
        /// How a turn stopped, as `data-turn-stopped` says it (`View.stoppedItem`): `failed`
        /// above, or this — a person's hand on the stop.
        let interrupted = "interrupted"
        /// The screen-reader name of a turn stop's mark: the word the stop glyph says to
        /// anyone who cannot see it.
        let turnStopped = "stopped"
        // A sandbox-start act note's fact labels (`View.sandboxStartFacts`). One quiet word
        // each: the screen labels the parts the sentence would have chained into prose.
        let sandboxFactFor = "for"
        let sandboxFactBackend = "backend"
        let sandboxFactCheckout = "checkout"
        let sandboxFactForwarding = "forwarding"
        let sandboxFactAdjusted = "adjusted"
        /// The key on a refusal's fold row holding what refused underneath, in its own words.
        let refusalFactDetail = "detail"
        /// A repo's capability ask's one fact label (`View.capabilityFacts`).
        let capabilityFactGrants = "grants"
        // A tool call's two blocks (`View.toolCall`): what it was given, what it answered.
        let toolInput = "input"
        let toolOutput = "output"
        // Environment lifecycle.
        let envNotStarted = "not-started"
        let envStarting = "starting"
        let envRunning = "running"
        let envFailed = "failed"
        let envStopped = "stopped"
        // Command output streams.
        let stdout = "stdout"
        let stderr = "stderr"

    /// `data-*` hooks and status tokens on the management UI (`ManagerUi`).
    module Manager =
        let sessions = "data-sessions"
        let session = "data-session"
        let status = "data-status"
        let stop = "data-stop"
        /// Launch WITHOUT opening: the unfolded row's verb for a stopped, exited or failed
        /// session, which starts it in place and leaves the reader on this page.
        let start = "data-start"
        /// The row's chevron, a press that unfolds the row; carries the session id.
        let rowMark = "data-row-mark"
        /// What a row unfolds to. Present on every row and folded until its row is open.
        let rowDetail = "data-row-detail"
        /// On the ONE row that is open. The page's program sets it, and sets it again on the
        /// same session's row after a frame swaps the table, so a stream never folds a row
        /// out from under the reader.
        let expanded = "data-expanded"
        /// The name, in every state a session can be opened from — it links to the stable
        /// `/open` route, which launches a stopped session on the way in. Opening is launching;
        /// `start` is the one way to launch and stay on this page.
        let openLink = "data-open"
        /// The media query that is true where the Manager runs as an installed app — added to a
        /// phone's home screen, its window with no tabs. The Manager page's program reads it to
        /// open a row in place there (`ManagerPage.fs`); a test stands in for it by name.
        let installedApp = "(display-mode: standalone)"
        let createSession = "data-create-session"
        /// The row's archive verb, and the archived row's way back. Both carry the session id.
        let archive = "data-archive"
        let unarchive = "data-unarchive"
        /// The address a control POSTs to, spelled by the server (`ManagerRoute.path`) on
        /// every control that has one. The page's script reads it and builds no address of
        /// its own — so the routes it speaks and the routes the server claims are one
        /// declaration, not a string here and a match there.
        let post = "data-post"
        /// The rows stream's address, on the section it fills — the same rule, for the one
        /// address the script opens rather than posts to.
        let stream = "data-stream"
        /// Which build the MANAGER is running, in the page's footer. There is no per-session
        /// twin on this page: the roster row's plumbing line was cut so the summary could
        /// have the column, and a session says its own build at the foot of its own sidebar
        /// (`Hooks.build`).
        let managerBuild = "data-manager-build"
        /// One standing a session says about ITSELF, rendered beside its status word, and
        /// valued with the standing's facet. The Manager shows the standing without learning
        /// what it means, so this hook marks the place rather than the content — a test
        /// asserts that what the session said is what the row shows, never what a session
        /// ought to say.
        let standing = "data-session-standing"
        /// A filter or sort control. Carries a STABLE name (`show-archived`, `sort`) rather
        /// than the query it links to, so a swap can put focus back on the control that was
        /// pressed even though its href just changed.
        let filter = "data-filter"
        /// The opening screen's hooks. Its program is inline and literal
        /// (`ManagerUi.openingProgram`), so it names these five by VALUE: rename one here and
        /// rename it there.
        ///
        /// The launch address (`POST /sessions/{id}/launch`), on the screen that sends it. The
        /// open route itself changes nothing, so the screen is what asks for the launch.
        let openingLaunch = "data-opening-launch"
        /// The readiness address (`/sessions/{id}/ready`), on the screen it polls for —
        /// spelled by the server, like every other address its pages carry.
        let openingReady = "data-opening-ready"
        /// The opening screen's status word: `starting`, then `ready`.
        let openingWord = "data-word"
        /// The classes the opening screen's status line takes when it gives up waiting, carried
        /// on that line so its program is handed them rather than spelling them.
        let openingFailed = "data-opening-failed"
        /// The session's own shell address, on the screen only where it is known before the
        /// launch (`PublicAccess.stableSessionAddress`). A browser that already keeps a copy of
        /// that shell goes there at once instead of waiting for the session to answer.
        let openingShell = "data-opening-shell"
        // Process status words shown in a row.
        let statusStopped = "stopped"
        let statusRunning = "running"
        let statusExited = "exited"
        let statusStarting = "starting"
        /// The last launch never came up; the row says why.
        let statusFailed = "failed"
        /// Not a process status — an operator's durable decision. It sits in the same cell
        /// because "archived" is the answer a reader wants there, and "stopped" for a
        /// session that can no longer start is true and useless.
        let statusArchived = "archived"
