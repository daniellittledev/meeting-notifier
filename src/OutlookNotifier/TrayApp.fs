namespace OutlookNotifier

open System
open System.Diagnostics
open System.Drawing
open System.IO
open System.Net.Http
open System.Reflection
open System.Threading
open System.Threading.Tasks
open System.Windows.Forms
open OutlookNotifier.Domain

/// Tray lifecycle: builds the NotifyIcon + context menu, owns the polling
/// loop, threads AlertEngine state immutably, and dispatches fireAlert
/// onto the UI thread when needed.
module TrayApp =

    /// Returns the tray icon plus a flag for whether we own it (and so must
    /// dispose it). The shared `SystemIcons.Application` must never be
    /// disposed, so the fallback is reported as not-owned.
    let private loadTrayIcon () : Icon * bool =
        let asm = Assembly.GetExecutingAssembly()
        // Prefer the embedded icon if present, otherwise fall back to the
        // system application icon so the tray isn't empty.
        let onDisk =
            let dir = Path.GetDirectoryName asm.Location
            Path.Combine(dir, "appicon.ico")
        if File.Exists onDisk then new Icon(onDisk), true
        else SystemIcons.Application, false

    /// Whether the background poll is currently reaching the calendar source.
    /// Surfaced as a coloured indicator at the top of the tray menu so the
    /// user can tell at a glance that meetings are actually being tracked.
    type private ConnectionStatus =
        | Connecting
        | Connected
        | Disconnected of reason: string

    /// A small filled circle used as the status glyph in the menu. One
    /// bitmap is created per colour and reused for the tray's lifetime.
    let private makeDot (color: Color) : Bitmap =
        let bmp = new Bitmap(12, 12)
        use g = Graphics.FromImage bmp
        g.SmoothingMode <- Drawing2D.SmoothingMode.AntiAlias
        use brush = new SolidBrush(color)
        g.FillEllipse(brush, 1, 1, 10, 10)
        bmp

    type TrayContext(cfg: Config.AppConfig,
                     source: GraphClient.ICalendarSource,
                     mailSource: GraphClient.IMailSource option,
                     tokenProvider: Auth.TokenProvider,
                     uiContext: SynchronizationContext) =
        inherit ApplicationContext()

        let mutable cfg = cfg
        let mutable state = AlertState.empty
        let mutable lastSnapshot : Meeting list = []
        let emailRules = EmailRules.enabledRules cfg.EmailRules
        // Pending / checked-off emails and the cursor survive restarts.
        let mutable emailStore =
            if Option.isSome mailSource then
                EmailStore.load () |> EmailStore.prune DateTimeOffset.Now
            else EmailStore.empty
        // What's on disk, so saves only happen when something meaningful changed.
        let mutable savedEmailStore = emailStore
        // Start the first poll at least a full look-back ago, so mail that
        // landed overnight or before a rule existed is still caught.
        let mutable emailState : EmailRules.EmailState =
            { Since = EmailStore.startSince DateTimeOffset.Now cfg.EmailLookbackHours emailStore
              Seen = Map.empty }
        // A downloaded, ready-to-apply update, once a check has found one.
        let mutable preparedUpdate
            : (Velopack.UpdateManager * Velopack.UpdateInfo) option = None
        let mutable reminderWindow : ReminderWindow option = None
        let mutable settingsView : SettingsWindow.SettingsView option = None
        // Latest connection line, surfaced on the Settings Account page.
        let mutable connectionText = "Connecting..."
        let stateLock = obj()
        let cts = new CancellationTokenSource()
        let notifyIcon = new NotifyIcon()
        let trayIcon, ownsTrayIcon = loadTrayIcon ()
        let menu = new ContextMenuStrip()
        let statusItem = new ToolStripMenuItem("Connecting...")
        let connectedDot = makeDot (Color.FromArgb(0x2E, 0xCC, 0x71))
        let connectingDot = makeDot (Color.FromArgb(0xF1, 0xC4, 0x0F))
        let disconnectedDot = makeDot (Color.FromArgb(0xE7, 0x4C, 0x3C))
        let upcomingItem = new ToolStripMenuItem("Upcoming meetings")
        let startupItem = new ToolStripMenuItem("Run at startup")
        let keepOnTopItem = new ToolStripMenuItem("Keep reminders on top")
        let soundItem = new ToolStripMenuItem("Play sound")
        let soundFinalOnlyItem = new ToolStripMenuItem("Only chime on final reminder")
        let checkNowItem = new ToolStripMenuItem("Check now")
        let settingsItem = new ToolStripMenuItem("Settings")
        let reconnectItem = new ToolStripMenuItem("Reconnect to Microsoft 365...")
        let updateItem = new ToolStripMenuItem("Check for updates...")
        let exitItem = new ToolStripMenuItem("Exit")

        let postToUi (f: unit -> unit) =
            uiContext.Post(SendOrPostCallback(fun _ -> f ()), null)

        // Reflect the latest poll outcome in the status indicator and the
        // tray-icon tooltip. Touches WinForms controls, so it must run on the
        // UI thread — background callers marshal through postToUi.
        let setConnection (status: ConnectionStatus) =
            let text, dot, tip =
                match status with
                | Connecting -> "Connecting...", connectingDot, null
                | Connected -> "Connected", connectedDot, null
                | Disconnected reason -> "Not connected", disconnectedDot, reason
            statusItem.Text <- text
            statusItem.Image <- dot
            statusItem.ToolTipText <- tip
            notifyIcon.Text <- sprintf "Outlook Notifier — %s" text
            connectionText <- text

        /// Apply a change to the email store (pruning old checked-off ids) and
        /// write it to disk when it differs meaningfully from what's saved.
        /// Callers must hold `stateLock`.
        let commitEmailStore (now: DateTimeOffset) (store: EmailStore.EmailStore) =
            let store = EmailStore.prune now store
            emailStore <- store
            if EmailStore.needsSave savedEmailStore store then
                try
                    EmailStore.save store
                    savedEmailStore <- store
                with ex -> eprintfn "saving email reminders failed: %s" ex.Message

        let handleEmailAction (action: EmailAction) =
            match action with
            | OpenEmail url -> Browser.openEmail url
            // Remember them on disk so they never come back, even after a
            // restart. A whole "Dismiss all" arrives as one Done: one write.
            | Done shown ->
                lock stateLock (fun () ->
                    let now = DateTimeOffset.Now
                    commitEmailStore now (EmailStore.markDone now shown emailStore))

        // Lazily create the single reminders window. Must run on the UI
        // thread, so only call it from inside postToUi.
        let getWindow () =
            match reminderWindow with
            | Some w -> w
            | None ->
                let w = ReminderWindow()
                w.SetKeepOnTop cfg.KeepOnTop
                w.SetEmailActionHandler handleEmailAction
                reminderWindow <- Some w
                w

        let snapshotMeetings () =
            lock stateLock (fun () -> lastSnapshot)

        let updateState (f: AlertState -> AlertState) =
            lock stateLock (fun () -> state <- f state)

        let refreshUpcomingMenu () =
            upcomingItem.DropDownItems.Clear()
            let now = DateTimeOffset.Now
            let upcoming =
                snapshotMeetings ()
                |> List.filter (fun m -> not m.IsCancelled && m.End > now)
                |> List.sortBy (fun m -> m.Start)
                |> List.truncate 5
            if List.isEmpty upcoming then
                let none = new ToolStripMenuItem("(none in the next 24h)")
                none.Enabled <- false
                upcomingItem.DropDownItems.Add(none :> ToolStripItem) |> ignore
            else
                for m in upcoming do
                    let label =
                        sprintf "%s — %s"
                            (m.Start.ToLocalTime().ToString("t"))
                            m.Subject
                    let item = new ToolStripMenuItem(label)
                    match m.JoinUrl with
                    | Some url ->
                        item.Click.Add(fun _ ->
                            try
                                Process.Start(
                                    ProcessStartInfo(url, UseShellExecute = true))
                                |> ignore
                            with _ -> ())
                    | None ->
                        item.Enabled <- false
                    upcomingItem.DropDownItems.Add(item :> ToolStripItem) |> ignore

        let refreshStartupCheckmark () =
            try startupItem.Checked <- Startup.isEnabled ()
            with _ -> startupItem.Checked <- false

        let applyKeepOnTop (v: bool) =
            cfg <- { cfg with KeepOnTop = v }
            try Config.save cfg with _ -> ()
            reminderWindow |> Option.iter (fun w -> w.SetKeepOnTop v)

        let applySound (v: bool) =
            cfg <- { cfg with SoundEnabled = v }
            try Config.save cfg with _ -> ()

        let applySoundFinalOnly (v: bool) =
            cfg <- { cfg with SoundOnFinalOnly = v }
            try Config.save cfg with _ -> ()


        // Mark the menu so the user can apply an update we've already
        // fetched in the background; the next click applies and restarts.
        let markUpdateReady () =
            updateItem.Text <- "Restart to apply update"

        let applyPreparedUpdate () =
            match preparedUpdate with
            | Some(mgr, info) ->
                try Updater.applyAndRestart mgr info
                with ex -> eprintfn "apply update failed: %s" ex.Message
            | None -> ()

        // Manual "Check for updates" flow: check + download, then offer to
        // restart. `interactive` controls whether we tell the user when
        // there's nothing to do (we stay quiet on the background check).
        let runUpdateCheck (interactive: bool) =
            if interactive then
                updateItem.Enabled <- false
                updateItem.Text <- "Checking for updates..."
            Async.Start(async {
                let! result = Updater.checkForUpdate ()
                postToUi (fun () ->
                    updateItem.Enabled <- true
                    match result with
                    | Some _ ->
                        preparedUpdate <- result
                        markUpdateReady ()
                        if interactive then
                            let restart =
                                MessageBox.Show(
                                    "An update was downloaded. Restart now to "
                                    + "apply it?",
                                    "Update — Outlook Notifier",
                                    MessageBoxButtons.YesNo,
                                    MessageBoxIcon.Information)
                            if restart = DialogResult.Yes then applyPreparedUpdate ()
                    | None ->
                        if interactive then
                            updateItem.Text <- "Check for updates..."
                            MessageBox.Show(
                                "You're running the latest version.",
                                "Update — Outlook Notifier",
                                MessageBoxButtons.OK,
                                MessageBoxIcon.Information)
                            |> ignore)
            }, cts.Token)

        let handleAlertAction (pa: PendingAlert) (action: AlertAction) =
            match action with
            | Join url
            | OpenChat url ->
                try
                    Process.Start(ProcessStartInfo(url, UseShellExecute = true))
                    |> ignore
                with _ -> ()
            | Snooze until ->
                updateState (AlertEngine.markSnoozedUntil pa.Meeting.Id until)
            | Dismiss ->
                updateState (AlertEngine.markDismissed pa.Meeting.Id)

        /// Scan the last `hours` of mail with `rules` without raising any
        /// reminders, so a rule can be checked against what actually arrived.
        let dryRunEmails (hours: int) (rules: Config.EmailRule list) =
            async {
                match mailSource with
                | None ->
                    return Error "Email isn't connected yet. Add a rule, restart the app and try again."
                | Some mail ->
                    let! result = mail.GetEmailsSince(DateTimeOffset.Now - TimeSpan.FromHours(float hours))
                    let live : EmailRules.LivePoller =
                        lock stateLock (fun () ->
                            { Rules = emailRules
                              Cursor = emailState.Since
                              Surfaced = EmailStore.surfacedStatus emailStore })
                    return result |> Result.map (EmailRules.dryRun live rules)
            }

        /// Apply one poll's row changes to the window. Must run on the UI
        /// thread. Rows are read back from the store here, so one checked off
        /// since the poll isn't shown again.
        let showRowChanges (changes: EmailStore.RowChange list) =
            let store = lock stateLock (fun () -> emailStore)
            let rowsWhere choose =
                changes |> List.choose choose |> List.choose (fun id -> EmailStore.tryPending id store)
            let alerted = rowsWhere (function EmailStore.Alerted id -> Some id | _ -> None)
            let updated = rowsWhere (function EmailStore.Updated id -> Some id | _ -> None)
            let window = getWindow ()
            changes
            |> List.iter (function
                | EmailStore.Removed id -> window.RemoveEmail id
                | EmailStore.Alerted _ | EmailStore.Updated _ -> ())
            updated |> List.iter window.UpdateEmail
            // One ding per batch, not one per email.
            alerted |> List.iteri (fun i ea -> Notifications.fireEmailAlert cfg window (i = 0) ea)

        /// Fetch new mail and surface any that match a rule. Returns the
        /// error message on failure so the status indicator can show it.
        let pollEmails (now: DateTimeOffset) : Async<string option> =
            async {
                match mailSource with
                | None -> return None
                | Some mail ->
                    let since = lock stateLock (fun () -> emailState.Since)
                    let! result = mail.GetEmailsSince since
                    match result with
                    | Error msg ->
                        eprintfn "messages failed: %s" msg
                        return Some msg
                    | Ok batch ->
                        let changes =
                            lock stateLock (fun () ->
                                let incoming, s' =
                                    EmailRules.computeNew now emailRules batch emailState
                                emailState <- s'
                                let changes, store =
                                    EmailStore.receive cfg.KeepFinishedPullRequests incoming emailStore
                                store
                                |> EmailStore.withSince s'.Since
                                |> commitEmailStore now
                                changes)
                        if not (List.isEmpty changes) then
                            postToUi (fun () -> showRowChanges changes)
                        return None
            }

        let runTick () =
            async {
                let now = DateTimeOffset.Now
                let endT = now + TimeSpan.FromHours 24.0
                // Calendar and mail are independent: fetch them concurrently
                // so a slow one doesn't delay the other's alerts.
                let! mailPoll = Async.StartChild(pollEmails now)
                let! result = source.GetMeetingsInWindow(now, endT)
                let! emailError = mailPoll
                match result, emailError with
                | Error msg, _ ->
                    eprintfn "calendarView failed: %s" msg
                    postToUi (fun () -> setConnection (Disconnected msg))
                | Ok _, Some msg ->
                    postToUi (fun () -> setConnection (Disconnected $"Email: {msg}"))
                | Ok _, None ->
                    postToUi (fun () -> setConnection Connected)
                match result with
                | Error _ -> ()
                | Ok meetings ->
                    let snapshot = meetings
                    let pending =
                        lock stateLock (fun () ->
                            lastSnapshot <- snapshot
                            let pruned =
                                AlertEngine.pruneStale now snapshot state
                            let p, s =
                                AlertEngine.computePending
                                    now cfg.FinalReminderMinutes snapshot pruned
                            state <- s
                            p)
                    for pa in pending do
                        postToUi (fun () ->
                            let w = getWindow ()
                            Notifications.fireAlert cfg w pa (handleAlertAction pa))
            }

        let rec pollLoop () =
            async {
                // Run once immediately so the user doesn't wait a full
                // tick after opening the app.
                try
                    do! runTick ()
                with ex -> eprintfn "tick failed: %s" ex.Message
                let mutable keepGoing = true
                while keepGoing && not cts.IsCancellationRequested do
                    try
                        // Re-read the interval each cycle so a change made in
                        // Settings takes effect on the next tick, no restart.
                        let period =
                            TimeSpan.FromSeconds(float cfg.PollIntervalSeconds)
                        do! Task.Delay(period, cts.Token) |> Async.AwaitTask
                        try do! runTick ()
                        with ex -> eprintfn "tick failed: %s" ex.Message
                    with
                    | :? OperationCanceledException -> keepGoing <- false
                    | ex ->
                        eprintfn "poll loop error: %s" ex.Message
            }

        // Live-apply a config changed in the Settings window: adopt it as the
        // current config, persist it, push it into the reminders window, and
        // keep the tray menu checkmarks in sync.
        let applyChangedConfig (newCfg: Config.AppConfig) =
            cfg <- newCfg
            try Config.save cfg with _ -> ()
            reminderWindow |> Option.iter (fun w -> w.SetKeepOnTop cfg.KeepOnTop)
            keepOnTopItem.Checked <- cfg.KeepOnTop
            soundItem.Checked <- cfg.SoundEnabled
            soundFinalOnlyItem.Checked <- cfg.SoundOnFinalOnly
            soundFinalOnlyItem.Enabled <- cfg.SoundEnabled

        // Force an immediate poll instead of waiting for the next scheduled tick.
        let triggerCheckNow () =
            setConnection Connecting
            Async.Start(async {
                try do! runTick ()
                with ex -> eprintfn "manual refresh failed: %s" ex.Message
            }, cts.Token)

        // Sign out and immediately sign back in (new IDs / renewed consent),
        // letting the mail source prompt for Mail.Read again.
        let reconnect () =
            Async.StartImmediate(async {
                try
                    do! tokenProvider.SignOut()
                    let! _ = tokenProvider.GetAccessToken()
                    mailSource |> Option.iter (fun m -> m.ResetSignIn())
                    return ()
                with ex -> eprintfn "reconnect failed: %s" ex.Message
            })

        let signOut () =
            Async.StartImmediate(async {
                try do! tokenProvider.SignOut()
                with ex -> eprintfn "sign out failed: %s" ex.Message
            })

        let settingsCallbacks : SettingsWindow.Callbacks =
            { OnChanged = applyChangedConfig
              OnCheckNow = triggerCheckNow
              OnReconnect = reconnect
              OnSignOut = signOut
              DeviceNames = Notifications.Audio.deviceNames
              StatusText = fun () -> connectionText
              DryRun = dryRunEmails }

        // Open (or focus) the Settings window, replacing the old
        // open-config.json-in-an-editor behaviour. The window is seeded with
        // the current config and rebuilt whenever it has been closed, so it
        // always opens in sync. The tray's own quick toggles (keep-on-top,
        // sound) stay as a convenience and remain a second writer: a change
        // made through them while the window is already open is not reflected
        // in the open window's snapshot. Accepted — the paths rarely overlap.
        let openSettings () =
            let view =
                match settingsView with
                | Some v when v.IsOpen -> v
                | _ ->
                    let v = SettingsWindow.SettingsView(cfg, settingsCallbacks)
                    settingsView <- Some v
                    v
            view.Show()

        // ----- Construction -----
        do
            // The indicator doubles as a manual refresh: clicking it forces an
            // immediate poll instead of waiting for the next scheduled tick.
            statusItem.Click.Add(fun _ -> triggerCheckNow ())
            checkNowItem.Click.Add(fun _ -> triggerCheckNow ())

            upcomingItem.DropDownOpening.Add(fun _ -> refreshUpcomingMenu ())

            startupItem.Click.Add(fun _ ->
                try
                    Startup.setEnabled (not (Startup.isEnabled ()))
                    refreshStartupCheckmark ()
                with ex ->
                    MessageBox.Show(sprintf "Startup toggle failed: %s" ex.Message)
                    |> ignore)

            keepOnTopItem.CheckOnClick <- true
            keepOnTopItem.Checked <- cfg.KeepOnTop
            keepOnTopItem.Click.Add(fun _ -> applyKeepOnTop keepOnTopItem.Checked)

            soundItem.CheckOnClick <- true
            soundItem.Checked <- cfg.SoundEnabled
            soundItem.Click.Add(fun _ ->
                applySound soundItem.Checked
                // The final-only choice is meaningless when sound is off.
                soundFinalOnlyItem.Enabled <- soundItem.Checked)

            soundFinalOnlyItem.CheckOnClick <- true
            soundFinalOnlyItem.Checked <- cfg.SoundOnFinalOnly
            soundFinalOnlyItem.Enabled <- cfg.SoundEnabled
            soundFinalOnlyItem.Click.Add(fun _ ->
                applySoundFinalOnly soundFinalOnlyItem.Checked)

            settingsItem.Click.Add(fun _ -> openSettings ())

            reconnectItem.Click.Add(fun _ -> reconnect ())

            updateItem.Click.Add(fun _ ->
                match preparedUpdate with
                | Some _ -> applyPreparedUpdate ()
                | None -> runUpdateCheck true)

            exitItem.Click.Add(fun _ ->
                cts.Cancel()
                notifyIcon.Visible <- false
                Application.Exit())

            menu.Items.Add(statusItem :> ToolStripItem) |> ignore
            menu.Items.Add(new ToolStripSeparator() :> ToolStripItem) |> ignore
            menu.Items.Add(checkNowItem :> ToolStripItem) |> ignore
            menu.Items.Add(upcomingItem :> ToolStripItem) |> ignore
            menu.Items.Add(new ToolStripSeparator() :> ToolStripItem) |> ignore
            menu.Items.Add(startupItem :> ToolStripItem) |> ignore
            menu.Items.Add(keepOnTopItem :> ToolStripItem) |> ignore
            menu.Items.Add(soundItem :> ToolStripItem) |> ignore
            menu.Items.Add(soundFinalOnlyItem :> ToolStripItem) |> ignore
            menu.Items.Add(settingsItem :> ToolStripItem) |> ignore
            menu.Items.Add(reconnectItem :> ToolStripItem) |> ignore
            menu.Items.Add(updateItem :> ToolStripItem) |> ignore
            menu.Items.Add(new ToolStripSeparator() :> ToolStripItem) |> ignore
            menu.Items.Add(exitItem :> ToolStripItem) |> ignore

            notifyIcon.Icon <- trayIcon
            notifyIcon.Visible <- true
            notifyIcon.ContextMenuStrip <- menu
            // A single left-click opens Settings (when enabled); right-click
            // still shows the context menu.
            notifyIcon.MouseClick.Add(fun e ->
                if e.Button = MouseButtons.Left && cfg.TrayClickOpensSettings then
                    openSettings ())
            refreshStartupCheckmark ()
            // Seed the indicator (glyph + tray tooltip) until the first tick
            // resolves it to Connected / Not connected.
            setConnection Connecting

            // Bring back emails left unchecked last session (no chime: they
            // aren't new).
            for ea in emailStore.Pending do
                postToUi (fun () ->
                    Notifications.fireEmailAlert cfg (getWindow ()) false ea)

            // Kick off the polling loop.
            Async.Start(pollLoop (), cts.Token)

            // Quietly look for an update in the background; if one is found
            // it's downloaded and the menu flips to "Restart to apply update".
            runUpdateCheck false

        override this.Dispose(disposing: bool) =
            if disposing then
                try cts.Cancel() with _ -> ()
                try reminderWindow |> Option.iter (fun w -> w.Close()) with _ -> ()
                try notifyIcon.Dispose() with _ -> ()
                if ownsTrayIcon then (try trayIcon.Dispose() with _ -> ())
                try menu.Dispose() with _ -> ()
                try connectedDot.Dispose() with _ -> ()
                try connectingDot.Dispose() with _ -> ()
                try disconnectedDot.Dispose() with _ -> ()
                try cts.Dispose() with _ -> ()
            base.Dispose(disposing)
