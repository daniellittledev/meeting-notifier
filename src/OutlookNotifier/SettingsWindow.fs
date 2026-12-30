namespace OutlookNotifier

open System
open System.Diagnostics
open System.Reflection
open System.Runtime.InteropServices
open System.Windows
open System.Windows.Automation
open System.Windows.Controls
open System.Windows.Controls.Primitives
open System.Windows.Documents
open System.Windows.Interop
open System.Windows.Markup
open System.Windows.Media
open Microsoft.Win32

/// The Windows 11-styled Settings window. Layout is built in code (like
/// ReminderWindow) so the wiring is compiler-checked; the Fluent look comes
/// from control templates parsed once from XAML. Every change is applied live
/// via `OnChanged`, which the tray uses to persist and push the new config
/// into the running app.
module SettingsWindow =

    open Fluent

    /// What the window needs from the host (the tray app) to apply changes and
    /// show live status.
    type Callbacks =
        { /// Persist + live-apply a changed config.
          OnChanged: Config.AppConfig -> unit
          /// Force an immediate poll ("Check now").
          OnCheckNow: unit -> unit
          /// Re-run interactive sign-in (new IDs / expired consent).
          OnReconnect: unit -> unit
          /// Sign out of the Microsoft account.
          OnSignOut: unit -> unit
          /// Friendly names of the active audio render devices.
          DeviceNames: unit -> string list
          /// A short connection-status line for the Account page.
          StatusText: unit -> string
          /// Scan the last N hours of mail with the given rules, raising no
          /// reminders, to see what they would pick up.
          DryRun: int -> Config.EmailRule list -> Async<Result<EmailRules.DryRunReport, string>> }


    let private hasText (s: string) = not (String.IsNullOrWhiteSpace s)

    /// A dry run only reads mail, so it may look further back than startup.
    let private dryRunMaxHours = 168

    /// Single reusable Settings window. All members run on the UI (STA) thread.
    type SettingsView(initial: Config.AppConfig, callbacks: Callbacks) =

        let palette = currentPalette ()
        let styles = loadStyles ()
        let style (key: string) = styles.[key] :?> Style
        let ui (x: #UIElement) = x :> UIElement

        let mutable cfg = initial
        let window = Window()

        // Push the latest config out to the host (persist + live-apply).
        let change (f: Config.AppConfig -> Config.AppConfig) =
            cfg <- f cfg
            callbacks.OnChanged cfg

        let applyTheme = Fluent.applyTheme palette

        // ----- text -----

        let pageTitle (s: string) =
            let t = text s 28.0 FontWeights.SemiBold palette.Text
            t.Margin <- Thickness(0.0, 0.0, 0.0, 16.0)
            ui t

        let sectionHeader (s: string) =
            let t = text s 14.0 FontWeights.SemiBold palette.Text
            t.Margin <- Thickness(2.0, 20.0, 2.0, 8.0)
            ui t

        let note = Fluent.note palette

        let glyphText (glyph: string) size =
            TextBlock(
                Text = glyph,
                FontFamily = Glyph.font,
                FontSize = size,
                VerticalAlignment = VerticalAlignment.Center)

        // ----- cards -----

        // The bordered surface every setting sits on. A sub-setting keeps the
        // same edges and indents its content to line up with its parent's
        // title (16 padding + 24 icon + 16 gap). Disabled cards dim.
        let cardShell (sub: bool) =
            let b =
                Border(
                    Background = brush palette.CardBg,
                    BorderBrush = brush palette.CardBorder,
                    BorderThickness = Thickness 1.0,
                    CornerRadius = CornerRadius 6.0,
                    MinHeight = 68.0,
                    Margin = Thickness(0.0, 0.0, 0.0, 4.0),
                    Padding = Thickness((if sub then 56.0 else 16.0), 12.0, 16.0, 12.0))
            b.IsEnabledChanged.Add(fun _ -> b.Opacity <- (if b.IsEnabled then 1.0 else 0.5))
            b

        let cardIcon (glyph: string) =
            let t = glyphText glyph 18.0
            t.Foreground <- brush palette.Text
            t.Width <- 24.0
            t.Margin <- Thickness(0.0, 0.0, 16.0, 0.0)
            t

        let titleBlock (title: string) (subtitle: string) =
            let texts = StackPanel(VerticalAlignment = VerticalAlignment.Center)
            texts.Children.Add(text title 14.0 FontWeights.Normal palette.Text) |> ignore
            if hasText subtitle then
                let s = text subtitle 12.0 FontWeights.Normal palette.Subtle
                s.Margin <- Thickness(0.0, 2.0, 0.0, 0.0)
                texts.Children.Add s |> ignore
            texts

        /// One setting: optional icon, title and subtitle on the left, its
        /// control right-aligned and vertically centred.
        let card (icon: string) (title: string) (subtitle: string) (control: UIElement) (sub: bool) =
            let border = cardShell sub
            let grid = Grid()
            grid.ColumnDefinitions.Add(ColumnDefinition(Width = GridLength.Auto))
            grid.ColumnDefinitions.Add(ColumnDefinition(Width = GridLength(1.0, GridUnitType.Star)))
            grid.ColumnDefinitions.Add(ColumnDefinition(Width = GridLength.Auto))
            if hasText icon then
                let i = cardIcon icon
                Grid.SetColumn(i, 0)
                grid.Children.Add i |> ignore
            let texts = titleBlock title subtitle
            Grid.SetColumn(texts, 1)
            grid.Children.Add texts |> ignore
            let host =
                ContentControl(
                    Content = control,
                    Focusable = false,
                    IsTabStop = false,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Margin = Thickness(16.0, 0.0, 0.0, 0.0))
            Grid.SetColumn(host, 2)
            grid.Children.Add host |> ignore
            border.Child <- grid
            border

        // ----- controls -----

        let button = Fluent.button styles

        let accentButton = Fluent.accentButton styles

        let iconButton (glyph: string) (name: string) (onClick: unit -> unit) =
            let b = Button(Content = glyph, Style = style "IconBtn", ToolTip = name)
            AutomationProperties.SetName(b, name)
            b.Click.Add(fun _ -> onClick ())
            b

        /// A Win11 toggle switch with its On/Off state label to the left.
        let toggle (name: string) (isOn: bool) (onChange: bool -> unit) =
            let state = text (if isOn then "On" else "Off") 14.0 FontWeights.Normal palette.Text
            state.Margin <- Thickness(0.0, 0.0, 12.0, 0.0)
            let tb = ToggleButton(IsChecked = Nullable isOn, Style = style "ToggleSwitch")
            AutomationProperties.SetName(tb, name)
            tb.Checked.Add(fun _ ->
                state.Text <- "On"
                onChange true)
            tb.Unchecked.Add(fun _ ->
                state.Text <- "Off"
                onChange false)
            let row = StackPanel(Orientation = Orientation.Horizontal)
            row.Children.Add state |> ignore
            row.Children.Add tb |> ignore
            ui row

        /// A combo over (label, value) pairs, calling back with the value.
        let combo (name: string) (items: (string * 'a) list) (selected: 'a) (onChange: 'a -> unit) =
            let cb = ComboBox(Style = style "Combo", Width = 200.0)
            AutomationProperties.SetName(cb, name)
            for (label, _) in items do
                cb.Items.Add label |> ignore
            cb.SelectedIndex <-
                items |> List.tryFindIndex (fun (_, v) -> v = selected) |> Option.defaultValue 0
            cb.SelectionChanged.Add(fun _ ->
                let i = cb.SelectedIndex
                if i >= 0 && i < List.length items then onChange (snd (List.item i items)))
            ui cb

        /// A number box: value with − / + buttons, clamped to [lo, hi].
        let stepper (name: string) (value: int) (lo: int) (hi: int) (unitLabel: string) (onChange: int -> unit) =
            let valueText = text "" 14.0 FontWeights.Normal palette.Text
            valueText.MinWidth <- 64.0
            valueText.TextAlignment <- TextAlignment.Center
            valueText.Margin <- Thickness(8.0, 0.0, 4.0, 0.0)
            let mutable v = value
            let render () = valueText.Text <- sprintf "%d %s" v unitLabel
            let set nv =
                let nv = max lo (min hi nv)
                if nv <> v then
                    v <- nv
                    render ()
                    onChange v
            let row = StackPanel(Orientation = Orientation.Horizontal)
            row.Children.Add valueText |> ignore
            row.Children.Add(iconButton Glyph.remove (sprintf "Decrease %s" name) (fun () -> set (v - 1))) |> ignore
            row.Children.Add(iconButton Glyph.add (sprintf "Increase %s" name) (fun () -> set (v + 1))) |> ignore
            render ()
            let box =
                Border(
                    Child = row,
                    Background = brush palette.ControlBg,
                    BorderBrush = brush palette.ControlBorder,
                    BorderThickness = Thickness 1.0,
                    CornerRadius = CornerRadius 4.0,
                    Height = 32.0,
                    Padding = Thickness(0.0, 1.0, 1.0, 1.0))
            ui box

        /// A Fluent slider with a live percentage readout.
        let volumeSlider (name: string) (minimum: float) (value: int) (onChange: int -> unit) =
            let slider =
                Slider(
                    Style = style "FluentSlider",
                    Minimum = minimum,
                    Maximum = 100.0,
                    Value = float value,
                    Width = 180.0,
                    SmallChange = 1.0,
                    LargeChange = 10.0,
                    IsMoveToPointEnabled = true,
                    VerticalAlignment = VerticalAlignment.Center)
            AutomationProperties.SetName(slider, name)
            let readout = text (sprintf "%d%%" (int slider.Value)) 14.0 FontWeights.Normal palette.Text
            readout.MinWidth <- 44.0
            readout.TextAlignment <- TextAlignment.Right
            readout.Margin <- Thickness(12.0, 0.0, 0.0, 0.0)
            slider.ValueChanged.Add(fun _ ->
                let v = int (Math.Round slider.Value)
                readout.Text <- sprintf "%d%%" v
                onChange v)
            let row = StackPanel(Orientation = Orientation.Horizontal)
            row.Children.Add slider |> ignore
            row.Children.Add readout |> ignore
            ui row

        let input = Fluent.input styles

        /// Keep `items` as is when `current` is already one of them, otherwise
        /// add it so the combo shows the stored value instead of a wrong one.
        let withCurrent (label: string) (current: 'a) (items: (string * 'a) list) =
            if items |> List.exists (fun (_, v) -> v = current) then items
            else items @ [ label, current ]

        // ----- dialogs -----

        let dialog (title: string) =
            let dlg =
                Window(
                    Title = title,
                    Width = 440.0,
                    SizeToContent = SizeToContent.Height,
                    ResizeMode = ResizeMode.NoResize,
                    ShowInTaskbar = false,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner)
            // Owner may only be a window that has been shown.
            if window.IsVisible then dlg.Owner <- window
            applyTheme dlg
            dlg

        let dialogButtons = Fluent.dialogButtons styles

        let labelled = Fluent.labelled palette

        let showInputDialog (title: string) (prompt: string) : string option =
            let dlg = dialog title
            let panel = StackPanel(Margin = Thickness 24.0)
            let box = input prompt ""
            labelled panel prompt box
            let mutable result = None
            let buttons, ok =
                dialogButtons "Add" (fun () ->
                    result <- Some(box.Text.Trim())
                    dlg.DialogResult <- Nullable true)
            ok.IsEnabled <- false
            box.TextChanged.Add(fun _ -> ok.IsEnabled <- hasText box.Text)
            panel.Children.Add buttons |> ignore
            dlg.Content <- panel
            box.Focus() |> ignore
            dlg.ShowDialog() |> ignore
            result

        let showRuleDialog (existing: Config.EmailRule) : Config.EmailRule option =
            let dlg = dialog "Email rule"
            let panel = StackPanel(Margin = Thickness 24.0)
            let nameBox = input "Name" existing.Name
            let fromBox = input "From contains" existing.From
            let recipBox = input "To or Cc contains" existing.RecipientContains
            let subjBox = input "Subject contains" existing.SubjectContains
            let bodyBox = input "Body contains" existing.BodyContains
            let excludeBox = input "Skip if subject starts with" existing.SubjectExcludesPrefix
            labelled panel "Name" nameBox
            labelled panel "From contains (sender address or name; comma-separated to match any)" fromBox
            labelled panel "To or Cc contains (recipient address or name; comma-separated to match any)" recipBox
            labelled panel "Subject contains (comma-separated to match any)" subjBox
            labelled panel "Body contains (start of the email; comma-separated to match any)" bodyBox
            labelled panel "Skip if subject starts with (e.g. Re:, Fwd:)" excludeBox
            let current () : Config.EmailRule =
                { Name = nameBox.Text.Trim()
                  From = fromBox.Text.Trim()
                  RecipientContains = recipBox.Text.Trim()
                  SubjectContains = subjBox.Text.Trim()
                  BodyContains = bodyBox.Text.Trim()
                  SubjectExcludesPrefix = excludeBox.Text.Trim()
                  Disabled = existing.Disabled }
            let hint = note "Set at least one of From, To/Cc, Subject or Body; every one you set must match."
            panel.Children.Add hint |> ignore
            let mutable result = None
            let buttons, save =
                dialogButtons "Save" (fun () ->
                    result <- Some(current ())
                    dlg.DialogResult <- Nullable true)
            // A rule with no matching criteria would match nothing (it's
            // ignored), so don't let one be saved. The exclusion doesn't count.
            let validate () = save.IsEnabled <- EmailRules.isActive (current ())
            for b in [ fromBox; recipBox; subjBox; bodyBox ] do
                b.TextChanged.Add(fun _ -> validate ())
            validate ()
            panel.Children.Add buttons |> ignore
            dlg.Content <- panel
            nameBox.Focus() |> ignore
            dlg.ShowDialog() |> ignore
            result

        /// Dry-run `rules` over the last N hours of mail and list what they
        /// would pick up, so a rule can be debugged against real mail.
        let showDryRunDialog (title: string) (rules: Config.EmailRule list) =
            let dlg = dialog title
            dlg.Width <- 820.0
            let panel = StackPanel(Margin = Thickness 24.0)
            let summary = text "" 14.0 FontWeights.SemiBold palette.Text
            summary.TextWrapping <- TextWrapping.Wrap
            summary.Margin <- Thickness(0.0, 16.0, 0.0, 8.0)
            let results = StackPanel()
            let resultsView =
                ScrollViewer(
                    Content = results,
                    MaxHeight = 420.0,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto)
            let mutable hours = cfg.EmailLookbackHours
            let statusLabel status =
                match status with
                | EmailRules.Pending -> "Pending"
                | EmailRules.CheckedOff -> "Checked off"
                | EmailRules.Grouped -> "Grouped"
                | EmailRules.Missed -> "Missed"
                | EmailRules.NotYetPolled -> "Not polled yet"
                | EmailRules.RuleNotLive -> "Rule not live"
            let row (m: EmailRules.DryRunMatch) =
                let g = Grid(Margin = Thickness(0.0, 0.0, 0.0, 8.0))
                for w in [ 110.0; 160.0; 0.0; 100.0 ] do
                    g.ColumnDefinitions.Add(
                        ColumnDefinition(
                            Width = (if w = 0.0 then GridLength(1.0, GridUnitType.Star) else GridLength w)))
                let e = m.Alert.Email
                let cells =
                    [ e.Received.LocalDateTime.ToString "ddd HH:mm", palette.Subtle
                      (if hasText e.FromName then e.FromName else e.FromAddress), palette.Text
                      sprintf "%s  (%s)" e.Subject m.Alert.RuleName, palette.Text
                      statusLabel m.Status,
                      (if m.Status = EmailRules.Missed then palette.Accent else palette.Subtle) ]
                cells
                |> List.iteri (fun i (s, c) ->
                    let t = text s 13.0 FontWeights.Normal c
                    t.TextTrimming <- TextTrimming.CharacterEllipsis
                    t.ToolTip <- s
                    t.Margin <- Thickness(0.0, 0.0, 12.0, 0.0)
                    Grid.SetColumn(t, i)
                    g.Children.Add t |> ignore)
                ui g
            // Each run renders only if it's still the latest, and labels its
            // own window, so a slow earlier scan can't overwrite a newer one.
            let mutable latestRun = 0
            let render (runHours: int) (report: Result<EmailRules.DryRunReport, string>) =
                results.Children.Clear()
                match report with
                | Error msg -> summary.Text <- sprintf "Dry run failed: %s" msg
                | Ok r ->
                    let missed =
                        r.Matches |> List.filter (fun m -> m.Status = EmailRules.Missed) |> List.length
                    summary.Text <-
                        sprintf "%d of %d emails from the last %d hours match.%s%s"
                            (List.length r.Matches) r.Scanned runHours
                            (if missed > 0 then sprintf " %d missed by the live app." missed else "")
                            (if r.Truncated then " Only the oldest emails were scanned: the window holds more than one fetch allows." else "")
                    for m in r.Matches do
                        results.Children.Add(row m) |> ignore
            let run () =
                latestRun <- latestRun + 1
                let thisRun = latestRun
                let runHours = hours
                summary.Text <- "Scanning..."
                results.Children.Clear()
                async {
                    let! report = callbacks.DryRun runHours rules
                    dlg.Dispatcher.Invoke(fun () ->
                        if thisRun = latestRun then render runHours report)
                }
                |> Async.Start
            let controls = StackPanel(Orientation = Orientation.Horizontal)
            let hoursLabel = text "Look back" 14.0 FontWeights.Normal palette.Text
            hoursLabel.VerticalAlignment <- VerticalAlignment.Center
            hoursLabel.Margin <- Thickness(0.0, 0.0, 12.0, 0.0)
            controls.Children.Add hoursLabel |> ignore
            controls.Children.Add(stepper "dry run hours" hours 1 dryRunMaxHours "h" (fun v -> hours <- v)) |> ignore
            let runButton = accentButton "Run" run
            runButton.Margin <- Thickness(12.0, 0.0, 0.0, 0.0)
            controls.Children.Add runButton |> ignore
            panel.Children.Add controls |> ignore
            panel.Children.Add(
                note "Nothing is surfaced or changed. Only scanned folders are searched, so mail outside them never shows here. \"Missed\" means the live app scanned past a match without surfacing it; \"Grouped\" means it was folded into its pull request; \"Rule not live\" means the rule is off or changed since startup.") |> ignore
            panel.Children.Add summary |> ignore
            panel.Children.Add resultsView |> ignore
            let close = button "Close" (fun () -> dlg.Close())
            close.IsCancel <- true
            close.HorizontalAlignment <- HorizontalAlignment.Right
            close.Margin <- Thickness(0.0, 16.0, 0.0, 0.0)
            panel.Children.Add close |> ignore
            dlg.Content <- panel
            dlg.Loaded.Add(fun _ -> run ())
            dlg.ShowDialog() |> ignore

        // ----- pages -----

        let mkPage (title: string) =
            let p = StackPanel(Margin = Thickness(28.0, 20.0, 28.0, 28.0))
            p.Children.Add(pageTitle title) |> ignore
            let sv =
                ScrollViewer(
                    Content = p,
                    Focusable = false,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto)
            sv, p

        let generalPage () =
            let sv, p = mkPage "General"
            p.Children.Add(
                card Glyph.pin "Keep alert windows on top"
                    "Reminder pop-ups stay above other apps until dismissed"
                    (toggle "Keep alert windows on top" cfg.KeepOnTop (fun v ->
                        change (fun c -> { c with KeepOnTop = v })))
                    false) |> ignore
            p.Children.Add(sectionHeader "Checking") |> ignore
            let pollItems =
                [ "30 seconds", 30; "1 minute", 60; "2 minutes", 120; "5 minutes", 300 ]
                |> withCurrent (sprintf "%d seconds" cfg.PollIntervalSeconds) cfg.PollIntervalSeconds
                |> List.sortBy snd
            p.Children.Add(
                card Glyph.sync "Check for new reminders every"
                    "How often Microsoft 365 is checked"
                    (combo "Check interval" pollItems cfg.PollIntervalSeconds (fun v ->
                        change (fun c -> { c with PollIntervalSeconds = v })))
                    false) |> ignore
            p.Children.Add(
                card Glyph.refresh "Check now"
                    "Poll immediately instead of waiting for the next check"
                    (ui (button "Check now" callbacks.OnCheckNow))
                    false) |> ignore
            p.Children.Add(sectionHeader "Tray icon") |> ignore
            p.Children.Add(
                card Glyph.monitor "When you click the tray icon"
                    "What a left-click on the tray icon does"
                    (combo "Tray icon click" [ "Open Settings", true; "Show menu only", false ]
                        cfg.TrayClickOpensSettings (fun v ->
                            change (fun c -> { c with TrayClickOpensSettings = v })))
                    false) |> ignore
            p.Children.Add(note "Changes are saved and applied as you make them.") |> ignore
            ui sv

        let meetingPage () =
            let sv, p = mkPage "Meeting reminders"
            p.Children.Add(
                card Glyph.clock "Final reminder"
                    "Minutes before start for the always-on final alert"
                    (stepper "final reminder" cfg.FinalReminderMinutes 1 60 "min" (fun v ->
                        change (fun c -> { c with FinalReminderMinutes = v })))
                    false) |> ignore
            p.Children.Add(
                note "The first reminder for each meeting uses its own Outlook reminder time. The final reminder always fires, even when the meeting's Outlook reminder is off.") |> ignore
            p.Children.Add(sectionHeader "Sound") |> ignore
            let finalOnly =
                card "" "Only chime on the final reminder" "Earlier meeting reminders appear silently"
                    (toggle "Only chime on the final reminder" cfg.SoundOnFinalOnly (fun v ->
                        change (fun c -> { c with SoundOnFinalOnly = v })))
                    true
            let volume =
                card "" "Volume" "Loudness of meeting reminder chimes"
                    (volumeSlider "Meeting reminder volume" 0.0 cfg.Volume (fun v ->
                        change (fun c -> { c with Volume = v })))
                    true
            // The sub-settings only mean something while the chime is on.
            let enableDependents on =
                finalOnly.IsEnabled <- on
                volume.IsEnabled <- on
            let sound =
                card Glyph.volume "Play a sound for meeting reminders" "Chime when a meeting reminder appears"
                    (toggle "Play a sound for meeting reminders" cfg.SoundEnabled (fun v ->
                        change (fun c -> { c with SoundEnabled = v })
                        enableDependents v))
                    false
            enableDependents cfg.SoundEnabled
            p.Children.Add sound |> ignore
            p.Children.Add finalOnly |> ignore
            p.Children.Add volume |> ignore
            let deviceItems =
                ("System default", "") :: (callbacks.DeviceNames () |> List.map (fun d -> d, d))
                |> withCurrent cfg.AudioDeviceName cfg.AudioDeviceName
            p.Children.Add(
                card Glyph.speakers "Output device" "Where meeting and email reminder sounds play"
                    (combo "Output device" deviceItems cfg.AudioDeviceName (fun v ->
                        change (fun c -> { c with AudioDeviceName = v })))
                    false) |> ignore
            ui sv

        let emailPage () =
            let sv, p = mkPage "Email reminders"
            p.Children.Add(
                note "Turn matching emails into check-off reminders. Changes to rules and folders take effect after a restart.") |> ignore

            // Rules: header row with the add button, then one card per rule.
            let header = Grid(Margin = Thickness(2.0, 20.0, 0.0, 8.0))
            header.ColumnDefinitions.Add(ColumnDefinition(Width = GridLength(1.0, GridUnitType.Star)))
            header.ColumnDefinitions.Add(ColumnDefinition(Width = GridLength.Auto))
            let headerText = text "Rules" 14.0 FontWeights.SemiBold palette.Text
            Grid.SetColumn(headerText, 0)
            header.Children.Add headerText |> ignore
            let rulesPanel = StackPanel()

            let rec renderRules () =
                rulesPanel.Children.Clear()
                if Array.isEmpty cfg.EmailRules then
                    rulesPanel.Children.Add(note "No rules yet. Add one to start matching emails.") |> ignore
                else
                    cfg.EmailRules
                    |> Array.iteri (fun i r ->
                        let criteria =
                            [ if hasText r.From then "From: " + r.From.Trim()
                              if hasText r.RecipientContains then "To/Cc: " + r.RecipientContains.Trim()
                              if hasText r.SubjectContains then "Subject: " + r.SubjectContains.Trim()
                              if hasText r.BodyContains then "Body: " + r.BodyContains.Trim()
                              if hasText r.SubjectExcludesPrefix then "Skip subject: " + r.SubjectExcludesPrefix.Trim() ]
                            |> String.concat "\n"
                        let name = EmailRules.label r
                        let actions = StackPanel(Orientation = Orientation.Horizontal)
                        let enabled =
                            toggle (sprintf "Enable %s" name) (EmailRules.isEnabled r) (fun on ->
                                change (fun c ->
                                    { c with
                                        EmailRules =
                                            c.EmailRules
                                            |> Array.updateAt i { c.EmailRules.[i] with Disabled = not on } }))
                        enabled.SetValue(FrameworkElement.MarginProperty, Thickness(0.0, 0.0, 12.0, 0.0))
                        let test = button "Test" (fun () -> showDryRunDialog (sprintf "Dry run: %s" name) [ r ])
                        test.Margin <- Thickness(0.0, 0.0, 8.0, 0.0)
                        AutomationProperties.SetName(test, sprintf "Test %s" name)
                        let edit = button "Edit" (fun () -> editRule (Some i))
                        edit.Margin <- Thickness(0.0, 0.0, 8.0, 0.0)
                        AutomationProperties.SetName(edit, sprintf "Edit %s" name)
                        let delete =
                            button "Delete" (fun () ->
                                change (fun c ->
                                    { c with EmailRules = c.EmailRules |> Array.removeAt i })
                                renderRules ())
                        AutomationProperties.SetName(delete, sprintf "Delete %s" name)
                        actions.Children.Add enabled |> ignore
                        actions.Children.Add test |> ignore
                        actions.Children.Add edit |> ignore
                        actions.Children.Add delete |> ignore
                        rulesPanel.Children.Add(card Glyph.mail name criteria (ui actions) false) |> ignore)

            and editRule (index: int option) =
                let existing =
                    match index with
                    | Some i when i < Array.length cfg.EmailRules -> cfg.EmailRules.[i]
                    | _ -> { Name = ""; From = ""; RecipientContains = ""; SubjectContains = ""; BodyContains = ""; SubjectExcludesPrefix = ""; Disabled = false }
                match showRuleDialog existing with
                | Some r ->
                    change (fun c ->
                        match index with
                        | Some i -> { c with EmailRules = c.EmailRules |> Array.updateAt i r }
                        | None -> { c with EmailRules = Array.append c.EmailRules [| r |] })
                    renderRules ()
                | None -> ()

            let headerActions = StackPanel(Orientation = Orientation.Horizontal)
            let testAll =
                button "Test enabled rules" (fun () ->
                    showDryRunDialog "Dry run: enabled rules" (EmailRules.enabledRules cfg.EmailRules))
            testAll.Margin <- Thickness(0.0, 0.0, 8.0, 0.0)
            headerActions.Children.Add testAll |> ignore
            headerActions.Children.Add(accentButton "Add rule" (fun () -> editRule None)) |> ignore
            Grid.SetColumn(headerActions, 1)
            header.Children.Add headerActions |> ignore
            p.Children.Add header |> ignore
            p.Children.Add rulesPanel |> ignore

            p.Children.Add(sectionHeader "Scanning") |> ignore
            p.Children.Add(
                card Glyph.history "Look back on startup"
                    "Every startup re-scans this far back, so overnight mail is never missed"
                    (stepper "look-back hours" cfg.EmailLookbackHours 1 Config.maxEmailLookbackHours "h" (fun v ->
                        change (fun c -> { c with EmailLookbackHours = v })))
                    false) |> ignore

            // Folders: title above a wrap of chips (Inbox is always scanned).
            let foldersPanel = WrapPanel(Margin = Thickness(0.0, 12.0, 0.0, 0.0))
            let chip (label: string) (glyph: string option) (onRemove: (unit -> unit) option) =
                let b =
                    Border(
                        Background = brush palette.ControlBg,
                        BorderBrush = brush palette.ControlBorder,
                        BorderThickness = Thickness 1.0,
                        CornerRadius = CornerRadius 15.0,
                        Height = 30.0,
                        Margin = Thickness(0.0, 0.0, 8.0, 8.0),
                        Padding = Thickness(12.0, 0.0, (if Option.isSome onRemove then 3.0 else 12.0), 0.0))
                let row = StackPanel(Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center)
                glyph
                |> Option.iter (fun g ->
                    let t = glyphText g 12.0
                    t.Foreground <- brush palette.Subtle
                    t.Margin <- Thickness(0.0, 0.0, 6.0, 0.0)
                    row.Children.Add t |> ignore)
                row.Children.Add(text label 14.0 FontWeights.Normal palette.Text) |> ignore
                onRemove
                |> Option.iter (fun f ->
                    let x = iconButton Glyph.close (sprintf "Remove %s" label) f
                    x.FontSize <- 10.0
                    x.MinWidth <- 24.0
                    x.MinHeight <- 24.0
                    x.Width <- 24.0
                    x.Height <- 24.0
                    x.Margin <- Thickness(4.0, 0.0, 0.0, 0.0)
                    row.Children.Add x |> ignore)
                b.Child <- row
                ui b

            let rec renderFolders () =
                foldersPanel.Children.Clear()
                foldersPanel.Children.Add(chip "Inbox" (Some Glyph.lock) None) |> ignore
                cfg.EmailIncludedFolders
                |> Array.iteri (fun i name ->
                    foldersPanel.Children.Add(
                        chip name None (Some (fun () ->
                            change (fun c ->
                                { c with EmailIncludedFolders = c.EmailIncludedFolders |> Array.removeAt i })
                            renderFolders ()))) |> ignore)
                let add = Button(Style = style "PillBtn")
                let content = StackPanel(Orientation = Orientation.Horizontal)
                let plus = glyphText Glyph.add 11.0
                plus.Margin <- Thickness(0.0, 0.0, 6.0, 0.0)
                content.Children.Add plus |> ignore
                content.Children.Add(TextBlock(Text = "Add folder", VerticalAlignment = VerticalAlignment.Center)) |> ignore
                add.Content <- content
                add.Margin <- Thickness(0.0, 0.0, 0.0, 8.0)
                AutomationProperties.SetName(add, "Add folder")
                add.Click.Add(fun _ ->
                    match showInputDialog "Add folder" "Folder name, as it appears in Outlook" with
                    | Some name when hasText name ->
                        change (fun c ->
                            { c with EmailIncludedFolders = Array.append c.EmailIncludedFolders [| name |] })
                        renderFolders ()
                    | _ -> ())
                foldersPanel.Children.Add add |> ignore

            let folders = cardShell false
            let foldersGrid = Grid()
            foldersGrid.ColumnDefinitions.Add(ColumnDefinition(Width = GridLength.Auto))
            foldersGrid.ColumnDefinitions.Add(ColumnDefinition(Width = GridLength(1.0, GridUnitType.Star)))
            let foldersIcon = cardIcon Glyph.folder
            foldersIcon.VerticalAlignment <- VerticalAlignment.Top
            foldersIcon.Margin <- Thickness(0.0, 2.0, 16.0, 0.0)
            Grid.SetColumn(foldersIcon, 0)
            let foldersStack = titleBlock "Folders to scan" "Scanned in addition to the Inbox"
            foldersStack.Children.Add foldersPanel |> ignore
            Grid.SetColumn(foldersStack, 1)
            foldersGrid.Children.Add foldersIcon |> ignore
            foldersGrid.Children.Add foldersStack |> ignore
            folders.Child <- foldersGrid
            p.Children.Add folders |> ignore

            p.Children.Add(sectionHeader "GitHub") |> ignore
            let removeFinishedTitle = "Automatically remove merged and closed pull requests"
            p.Children.Add(
                card Glyph.remove removeFinishedTitle
                    "When off, they stay in the list until you tick them off"
                    (toggle removeFinishedTitle (not cfg.KeepFinishedPullRequests) (fun remove ->
                        change (fun c -> { c with KeepFinishedPullRequests = not remove })))
                    false) |> ignore

            p.Children.Add(sectionHeader "Sound") |> ignore
            let emailVolume =
                card "" "Volume" "Loudness of the email reminder chime"
                    (volumeSlider "Email reminder volume" 1.0 cfg.EmailVolume (fun v ->
                        change (fun c -> { c with EmailVolume = v })))
                    true
            let emailSound =
                card Glyph.volume "Play a sound for email reminders"
                    "Email reminders are to-dos, so they're silent by default"
                    (toggle "Play a sound for email reminders" cfg.EmailSoundEnabled (fun v ->
                        change (fun c -> { c with EmailSoundEnabled = v })
                        emailVolume.IsEnabled <- v))
                    false
            emailVolume.IsEnabled <- cfg.EmailSoundEnabled
            p.Children.Add emailSound |> ignore
            p.Children.Add emailVolume |> ignore

            renderRules ()
            renderFolders ()
            ui sv

        let accountPage () =
            let sv, p = mkPage "Account"
            p.Children.Add(
                card Glyph.contact "Microsoft 365" (callbacks.StatusText ())
                    (ui (button "Sign out" callbacks.OnSignOut))
                    false) |> ignore
            p.Children.Add(sectionHeader "Microsoft Entra app registration") |> ignore
            let field (label: string) (value: string) (onChange: string -> unit) =
                // Indented like a sub-setting so the label lines up with the
                // titles of the icon cards around it.
                let border = cardShell true
                border.MinHeight <- 0.0
                let stack = StackPanel()
                let box = input label value
                box.Margin <- Thickness(0.0, 8.0, 0.0, 0.0)
                box.TextChanged.Add(fun _ -> onChange box.Text)
                stack.Children.Add(text label 14.0 FontWeights.Normal palette.Text) |> ignore
                stack.Children.Add box |> ignore
                border.Child <- stack
                border
            p.Children.Add(
                field "Application (client) ID" cfg.ClientId (fun v ->
                    change (fun c -> { c with ClientId = v.Trim() }))) |> ignore
            p.Children.Add(
                field "Directory (tenant) ID" cfg.TenantId (fun v ->
                    change (fun c -> { c with TenantId = v.Trim() }))) |> ignore
            let help = registrationHelp palette "These come from your Microsoft Entra app registration. "
            help.Margin <- Thickness(2.0, 4.0, 2.0, 0.0)
            p.Children.Add help |> ignore
            let reconnect =
                card Glyph.refresh "Reconnect to Microsoft 365" "Applies new IDs and renews consent"
                    (ui (button "Reconnect" callbacks.OnReconnect))
                    false
            reconnect.Margin <- Thickness(0.0, 16.0, 0.0, 4.0)
            p.Children.Add reconnect |> ignore
            ui sv

        let aboutPage () =
            let sv, p = mkPage "About"
            let version =
                match Assembly.GetExecutingAssembly().GetName().Version with
                | null -> "unknown"
                | v -> sprintf "%d.%d.%d" v.Major v.Minor v.Build
            p.Children.Add(
                card Glyph.info "Outlook Notifier" (sprintf "Version %s" version)
                    (ui (button "Release notes" (fun () ->
                        try
                            Process.Start(
                                ProcessStartInfo(
                                    "https://github.com/daniellittledev/meeting-notifier/releases",
                                    UseShellExecute = true))
                            |> ignore
                        with _ -> ())))
                    false) |> ignore
            ui sv

        // ----- nav + layout -----

        let pages =
            [ Glyph.settings, "General", generalPage
              Glyph.calendar, "Meeting reminders", meetingPage
              Glyph.mail, "Email reminders", emailPage
              Glyph.contact, "Account", accountPage
              Glyph.info, "About", aboutPage ]

        let contentHost = Grid()
        // Build every page up front and toggle visibility (cheap; keeps scroll).
        let builtPages =
            pages
            |> List.map (fun (_, _, build) ->
                let el = build ()
                el.Visibility <- Visibility.Collapsed
                contentHost.Children.Add el |> ignore
                el)

        let nav =
            ListBox(
                BorderThickness = Thickness 0.0,
                Background = Brushes.Transparent,
                FocusVisualStyle = null,
                ItemContainerStyle = style "NavItem",
                Margin = Thickness(8.0, 16.0, 8.0, 8.0))
        do
            for (glyph, label, _) in pages do
                let row = StackPanel(Orientation = Orientation.Horizontal)
                let icon = glyphText glyph 16.0
                icon.Margin <- Thickness(0.0, 0.0, 14.0, 0.0)
                row.Children.Add icon |> ignore
                row.Children.Add(TextBlock(Text = label, VerticalAlignment = VerticalAlignment.Center)) |> ignore
                let item = ListBoxItem(Content = row)
                AutomationProperties.SetName(item, label)
                nav.Items.Add item |> ignore
            nav.SelectionChanged.Add(fun _ ->
                builtPages
                |> List.iteri (fun i el ->
                    el.Visibility <- (if i = nav.SelectedIndex then Visibility.Visible else Visibility.Collapsed)))
            nav.SelectedIndex <- 0

        let root = Grid()
        do
            root.ColumnDefinitions.Add(ColumnDefinition(Width = GridLength 240.0))
            root.ColumnDefinitions.Add(ColumnDefinition(Width = GridLength(1.0, GridUnitType.Star)))
            Grid.SetColumn(nav, 0)
            Grid.SetColumn(contentHost, 1)
            root.Children.Add nav |> ignore
            root.Children.Add contentHost |> ignore

        do
            applyTheme window
            // Merged so the implicit ScrollBar style applies inside the window.
            window.Resources.MergedDictionaries.Add styles
            window.Title <- "Settings — Outlook Notifier"
            window.Width <- 860.0
            window.Height <- 680.0
            window.MinWidth <- 680.0
            window.MinHeight <- 480.0
            window.WindowStartupLocation <- WindowStartupLocation.CenterScreen
            window.Content <- root

        /// Show the window, bringing it to the front if already open.
        member _.Show() =
            if window.IsVisible then
                if window.WindowState = WindowState.Minimized then
                    window.WindowState <- WindowState.Normal
                window.Activate() |> ignore
            else
                window.Show()
                window.Activate() |> ignore

        /// True while the window is on screen.
        member _.IsOpen = window.IsVisible

        member _.Close() =
            try window.Close() with _ -> ()
