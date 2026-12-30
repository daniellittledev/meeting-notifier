namespace OutlookNotifier

open System
open System.IO
open System.Reflection
open System.Runtime.InteropServices
open System.Windows
open System.Windows.Controls
open System.Windows.Media
open System.Windows.Markup
open System.Windows.Interop
open System.Windows.Input
open System.Windows.Threading
open Microsoft.Win32
open OutlookNotifier.Domain

/// Light/dark palette picked from the Windows personalization setting.
module private ReminderTheme =

    type Palette =
        { IsDark: bool
          WindowBg: Color
          HeaderBg: Color
          Surface: Color
          Text: Color
          Subtle: Color
          Accent: Color
          ButtonBg: Color
          ButtonHover: Color }

    let private rgb (r, g, b) = Color.FromRgb(byte r, byte g, byte b)

    let private dark =
        { IsDark = true
          WindowBg = rgb (32, 32, 32)
          HeaderBg = rgb (43, 43, 43)
          Surface = rgb (43, 43, 43)
          Text = rgb (255, 255, 255)
          Subtle = rgb (170, 170, 170)
          Accent = rgb (96, 205, 255)
          ButtonBg = rgb (60, 60, 60)
          ButtonHover = rgb (75, 75, 75) }

    let private light =
        { IsDark = false
          WindowBg = rgb (243, 243, 243)
          HeaderBg = rgb (255, 255, 255)
          Surface = rgb (255, 255, 255)
          Text = rgb (26, 26, 26)
          Subtle = rgb (96, 96, 96)
          Accent = rgb (0, 95, 184)
          ButtonBg = rgb (225, 225, 225)
          ButtonHover = rgb (210, 210, 210) }

    let current () =
        let useLight =
            try
                use key =
                    Registry.CurrentUser.OpenSubKey(
                        @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize")
                match key with
                | null -> true
                | k ->
                    match k.GetValue "AppsUseLightTheme" with
                    | :? int as v -> v <> 0
                    | _ -> true
            with _ -> true
        if useLight then light else dark

/// Taskbar flashing + immersive dark title bar P/Invoke.
module private WindowInterop =

    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type FLASHWINFO =
        val mutable cbSize: uint32
        val mutable hwnd: IntPtr
        val mutable dwFlags: uint32
        val mutable uCount: uint32
        val mutable dwTimeout: uint32

    [<DllImport("user32.dll")>]
    extern bool FlashWindowEx(FLASHWINFO& pwfi)

    [<DllImport("dwmapi.dll")>]
    extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, int& value, int size)

    let private FLASHW_TRAY = 0x00000002u
    let private FLASHW_TIMERNOFG = 0x0000000Cu

    let flash (hwnd: IntPtr) =
        if hwnd <> IntPtr.Zero then
            let mutable info = Unchecked.defaultof<FLASHWINFO>
            info.cbSize <- uint32 (Marshal.SizeOf<FLASHWINFO>())
            info.hwnd <- hwnd
            info.dwFlags <- FLASHW_TRAY ||| FLASHW_TIMERNOFG
            info.uCount <- UInt32.MaxValue
            info.dwTimeout <- 0u
            FlashWindowEx(&info) |> ignore

    let setDarkTitleBar (hwnd: IntPtr) (dark: bool) =
        if hwnd <> IntPtr.Zero then
            // 20 = DWMWA_USE_IMMERSIVE_DARK_MODE (Win10 2004+/Win11)
            let mutable v = if dark then 1 else 0
            DwmSetWindowAttribute(hwnd, 20, &v, 4) |> ignore

/// Single reusable Outlook-styled reminders window. All members must be
/// called on the UI (STA) thread; TrayApp routes via its UI SynchronizationContext.
type ReminderWindow() =

    // Minutes before a meeting's start that Snooze (per-row and "all")
    // re-reminds at.
    let snoozeLeadMinutes = 2.0

    // Row geometry. Rows have a minimum height, and each section caps itself
    // at exactly `maxVisibleRows` rows before it starts scrolling.
    let windowWidth = 480.0
    let minRowHeight = 56.0
    let rowPadding = 9.0
    let titleLineHeight = 18.0
    let maxTitleLines = 2
    let iconSize = 20.0

    /// GitHub's Invertocat mark, drawn as a vector so it takes the theme colour.
    let gitHubMark =
        Geometry.Parse(
            "M8 0C3.58 0 0 3.58 0 8c0 3.54 2.29 6.53 5.47 7.59.4.07.55-.17.55-.38 0-.19-.01-.82-.01-1.49"
            + "-2.01.37-2.53-.49-2.69-.94-.09-.23-.48-.94-.82-1.13-.28-.15-.68-.52-.01-.53.63-.01 1.08.58 1.23.82"
            + ".72 1.21 1.87.87 2.33.66.07-.52.28-.87.51-1.07-1.78-.2-3.64-.89-3.64-3.95 0-.87.31-1.59.82-2.15"
            + "-.08-.2-.36-1.02.08-2.12 0 0 .67-.21 2.2.82.64-.18 1.32-.27 2-.27.68 0 1.36.09 2 .27"
            + " 1.53-1.04 2.2-.82 2.2-.82.44 1.1.16 1.92.08 2.12.51.56.82 1.27.82 2.15 0 3.07-1.87 3.75-3.65 3.95"
            + ".29.25.54.73.54 1.48 0 1.07-.01 1.93-.01 2.2 0 .21.15.46.55.38A8.013 8.013 0 0 0 16 8"
            + "c0-4.42-3.58-8-8-8z")
    let rowGap = 6.0
    let listBottomPad = 8.0
    let maxVisibleRows = 5
    // Title bar + footer, and each section's header, for the fit-to-screen
    // calculation when both sections are full.
    let chromeHeight = 40.0 + 48.0
    let sectionHeaderHeight = 32.0

    let palette = ReminderTheme.current ()
    let brush (c: Color) = SolidColorBrush c :> Brush

    let window = Window()
    let mutable reminders : ReminderList.ReminderList = ReminderList.empty
    let mutable meetingCallbacks : Map<MeetingId, AlertAction -> unit> = Map.empty
    // One handler for all email rows (set by the tray app), so a batch
    // action like "Dismiss all" reaches it as a single Done.
    let mutable onEmailAction : EmailAction -> unit = ignore
    let mutable keepOnTop = true
    let mutable hwnd = IntPtr.Zero
    // Set only during app shutdown so the Closing handler lets the window
    // actually close instead of minimising it.
    let mutable shuttingDown = false

    let loadShell () =
        let asm = Assembly.GetExecutingAssembly()
        let resName =
            asm.GetManifestResourceNames()
            |> Array.find (fun n -> n.EndsWith "ReminderShell.xaml")
        use s = asm.GetManifestResourceStream resName
        XamlReader.Load s :?> FrameworkElement

    let shell = loadShell ()
    let find name = shell.FindName name
    let meetingsHeader = find "MeetingsHeader" :?> FrameworkElement
    let meetingsCount = find "MeetingsCount" :?> TextBlock
    let meetingsScroll = find "MeetingsScroll" :?> ScrollViewer
    let meetingsPanel = find "MeetingsPanel" :?> StackPanel
    let emailsHeader = find "EmailsHeader" :?> FrameworkElement
    let emailsCount = find "EmailsCount" :?> TextBlock
    let emailsScroll = find "EmailsScroll" :?> ScrollViewer
    let emailsPanel = find "EmailsPanel" :?> StackPanel
    let dismissAllButton = shell.FindName "DismissAllButton" :?> Button
    let snoozeAllButton = shell.FindName "SnoozeAllButton" :?> Button

    // Ticks while the window is open to keep each row's "in N mins" countdown
    // honest without the user having to do anything.
    let countdownTimer = DispatcherTimer(Interval = TimeSpan.FromSeconds 30.0)

    let mkIconButton (glyph: string) (tip: string) =
        let b = Button()
        b.Content <- glyph
        b.FontFamily <- FontFamily "Segoe MDL2 Assets"
        b.FontSize <- 16.0
        b.Foreground <- brush palette.Text
        b.Background <- Brushes.Transparent
        b.BorderThickness <- Thickness 0.0
        b.Padding <- Thickness(8.0, 4.0, 8.0, 4.0)
        b.Margin <- Thickness(2.0, 0.0, 0.0, 0.0)
        b.Cursor <- Cursors.Hand
        b.ToolTip <- tip
        b

    /// Height of a section's first `maxVisibleRows` rows. Rows vary, as a
    /// pull request's name can wrap.
    let visibleRowsHeight (panel: StackPanel) =
        // The window's frame takes some of its width, so measure at the width
        // rows really get, once there is one, or a wrapped name is missed.
        let rowWidth = if panel.ActualWidth > 0.0 then panel.ActualWidth else windowWidth
        panel.Children
        |> Seq.cast<UIElement>
        |> Seq.truncate maxVisibleRows
        |> Seq.sumBy (fun row ->
            row.Measure(Size(rowWidth, Double.PositiveInfinity))
            row.DesiredSize.Height)

    /// Max height of one section's scroller: `maxVisibleRows` rows, shrunk
    /// evenly if the visible sections wouldn't otherwise fit on screen.
    let sectionCap (visibleSections: int) (panel: StackPanel) =
        let fullCap =
            visibleRowsHeight panel + listBottomPad
        let available =
            SystemParameters.WorkArea.Height * 0.9
            - chromeHeight
            - sectionHeaderHeight * float visibleSections
        let share = available / float (max 1 visibleSections)
        max (minRowHeight + rowGap + listBottomPad) (min fullCap share)

    let capSections () =
        let sections = [ meetingsScroll, meetingsPanel; emailsScroll, emailsPanel ]
        let visible = sections |> List.filter (fun (_, panel) -> panel.Children.Count > 0)
        for scroll, panel in visible do
            scroll.MaxHeight <- sectionCap (List.length visible) panel

    let position () =
        window.UpdateLayout()
        capSections ()
        window.UpdateLayout()
        let wa = SystemParameters.WorkArea
        window.Left <- wa.Right - window.ActualWidth - 12.0
        window.Top <- wa.Bottom - window.ActualHeight - 12.0

    let meetingCallback id =
        Map.tryFind id meetingCallbacks |> Option.defaultValue ignore

    let forgetCallback (key: ReminderList.ReminderKey) =
        match key with
        | ReminderList.MeetingKey id -> meetingCallbacks <- Map.remove id meetingCallbacks
        | ReminderList.EmailKey _ -> ()

    let shownEmails (rows: ReminderList.ReminderList) : ShownEmail list =
        rows
        |> List.choose (fun r ->
            match r.Key, r.Kind with
            | ReminderList.EmailKey id, ReminderList.EmailReminder(received, _) ->
                Some { Id = id; Received = received }
            | _ -> None)

    let rec render () =
        let meetings = ReminderList.meetingsBySoonest reminders
        let emails = ReminderList.emailsByNewest reminders
        let fill (panel: StackPanel) (rows: ReminderList.ReminderList) =
            panel.Children.Clear()
            for r in rows do
                panel.Children.Add(buildRow r) |> ignore
        let show (header: FrameworkElement) (scroll: ScrollViewer) (count: TextBlock) rows =
            let v = if List.isEmpty rows then Visibility.Collapsed else Visibility.Visible
            header.Visibility <- v
            scroll.Visibility <- v
            count.Text <- string (List.length rows)
        fill meetingsPanel meetings
        fill emailsPanel emails
        show meetingsHeader meetingsScroll meetingsCount meetings
        show emailsHeader emailsScroll emailsCount emails
        capSections ()
        // Snooze only applies to meetings; hide it when only emails remain.
        snoozeAllButton.Visibility <-
            if List.isEmpty meetings then Visibility.Collapsed else Visibility.Visible

    and removeReminder (key: ReminderList.ReminderKey) =
        reminders <- ReminderList.remove key reminders
        forgetCallback key
        if ReminderList.isEmpty reminders then
            window.Hide()
        else
            render ()
            position ()

    and buildIcon (icon: ReminderList.ReminderIcon) : FrameworkElement =
        let glyph text : FrameworkElement =
            TextBlock(
                Text = text,
                FontFamily = FontFamily "Segoe MDL2 Assets",
                FontSize = iconSize,
                Foreground = brush palette.Accent)
        let element =
            match icon with
            | ReminderList.CalendarIcon -> glyph "\uE787" // calendar glyph
            | ReminderList.MailIcon -> glyph "\uE715" // mail glyph
            | ReminderList.GitHubIcon ->
                System.Windows.Shapes.Path(
                    Data = gitHubMark,
                    Fill = brush palette.Accent,
                    Stretch = Stretch.Uniform,
                    Width = iconSize,
                    Height = iconSize)
        element.VerticalAlignment <- VerticalAlignment.Center
        element.Margin <- Thickness(2.0, 0.0, 10.0, 0.0)
        element

    and buildRow (r: ReminderList.Reminder) : UIElement =
        let border = Border()
        border.Background <- brush palette.Surface
        border.CornerRadius <- CornerRadius 6.0
        border.Margin <- Thickness(8.0, rowGap, 8.0, 0.0)
        border.Padding <- Thickness(10.0, rowPadding, 6.0, rowPadding)
        border.MinHeight <- minRowHeight

        let grid = Grid()
        grid.ColumnDefinitions.Add(ColumnDefinition(Width = GridLength.Auto))
        grid.ColumnDefinitions.Add(ColumnDefinition(Width = GridLength(1.0, GridUnitType.Star)))
        grid.ColumnDefinitions.Add(ColumnDefinition(Width = GridLength.Auto))

        let icon = buildIcon r.Icon
        Grid.SetColumn(icon, 0)

        let texts = StackPanel(Orientation = Orientation.Vertical, VerticalAlignment = VerticalAlignment.Center)
        let subject =
            TextBlock(
                Text = r.Subject,
                FontWeight = FontWeights.SemiBold,
                FontSize = 13.0,
                Foreground = brush palette.Text,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = r.Subject)
        // A pull request's name is what tells the rows apart, so give it more
        // room. The tooltip has the rest of a very long one.
        if Option.isSome r.Source then
            subject.TextWrapping <- TextWrapping.Wrap
            subject.LineHeight <- titleLineHeight
            subject.LineStackingStrategy <- LineStackingStrategy.BlockLineHeight
            subject.MaxHeight <- titleLineHeight * float maxTitleLines
        let timeParts =
            match r.Kind with
            | ReminderList.MeetingReminder(start, _) ->
                [ start.ToLocalTime().ToString "h:mm tt"
                  ReminderList.timeUntilText DateTimeOffset.Now start ]
            | ReminderList.EmailReminder(received, _) ->
                [ ReminderList.timeAgoText DateTimeOffset.Now received ]
        let subText =
            timeParts @ [ r.Subtitle ]
            |> List.filter (String.IsNullOrEmpty >> not)
            |> String.concat " · "
        let detailLine text =
            TextBlock(
                Text = text,
                FontSize = 12.0,
                Foreground = brush palette.Subtle,
                TextTrimming = TextTrimming.CharacterEllipsis)
        texts.Children.Add subject |> ignore
        r.Source |> Option.iter (fun source -> texts.Children.Add(detailLine source) |> ignore)
        texts.Children.Add(detailLine subText) |> ignore
        Grid.SetColumn(texts, 1)

        let actions = StackPanel(Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center)
        let addButton glyph tip (onClick: unit -> unit) =
            let b = mkIconButton glyph tip
            b.Click.Add(fun _ -> onClick ())
            actions.Children.Add b |> ignore

        match r.Key, r.Kind with
        | ReminderList.MeetingKey id, ReminderList.MeetingReminder(start, joinUrl) ->
            let onAction = meetingCallback id
            joinUrl
            |> Option.iter (fun url ->
                addButton "\uE714" "Join" (fun () -> // video glyph
                    onAction (Join url)
                    removeReminder r.Key))
            // Opening the chat keeps the row: the meeting still needs joining or dismissing.
            joinUrl
            |> Option.bind TeamsLink.chatUrl
            |> Option.iter (fun url ->
                addButton "\uE8BD" "Open meeting chat" (fun () -> onAction (OpenChat url))) // message glyph
            addButton "\uE823" "Snooze until 2 min before start" (fun () -> // clock glyph
                onAction (Snooze (start.AddMinutes(-snoozeLeadMinutes)))
                removeReminder r.Key)
            addButton "\uE894" "Dismiss" (fun () -> // clear glyph
                onAction Dismiss
                removeReminder r.Key)
        | ReminderList.EmailKey _, ReminderList.EmailReminder(_, webLink) ->
            // Opening keeps the row: it's a to-do until it's checked off.
            webLink
            |> Option.iter (fun url ->
                let tip = if GitHubMail.isPullRequestUrl url then "Open pull request" else "Open in Outlook"
                addButton "\uE8A7" tip (fun () -> onEmailAction (OpenEmail url))) // open-in-new-window glyph
            addButton "\uE73E" "Done" (fun () -> // checkmark glyph
                onEmailAction (Done(shownEmails [ r ]))
                removeReminder r.Key)
        | _ -> ()
        Grid.SetColumn(actions, 2)

        grid.Children.Add icon |> ignore
        grid.Children.Add texts |> ignore
        grid.Children.Add actions |> ignore
        border.Child <- grid
        border :> UIElement

    /// Dismiss every row: meetings are dismissed and emails checked off.
    let dismissAll () =
        meetingCallbacks |> Map.iter (fun _ cb -> cb Dismiss)
        match shownEmails reminders with
        | [] -> ()
        | shown -> onEmailAction (Done shown)
        reminders <- ReminderList.empty
        meetingCallbacks <- Map.empty
        window.Hide()

    /// Snooze every meeting row. Email rows can't be snoozed — they stay
    /// until checked off — so if any remain the window is minimised to the
    /// taskbar instead of hidden.
    let snoozeAll () =
        for r in ReminderList.meetings reminders do
            match r.Key, r.Kind with
            | ReminderList.MeetingKey id, ReminderList.MeetingReminder(start, _) ->
                meetingCallback id (Snooze (start.AddMinutes(-snoozeLeadMinutes)))
            | _ -> ()
        reminders <- ReminderList.emails reminders
        meetingCallbacks <- Map.empty
        if ReminderList.isEmpty reminders then
            window.Hide()
        else
            render ()
            window.WindowState <- WindowState.Minimized

    do
        window.Title <- "Reminders — Outlook Notifier"
        window.WindowStyle <- WindowStyle.SingleBorderWindow
        // CanMinimize gives a minimize button (no maximize). The minimize
        // button pushes the window aside (reminders stay pending), while the
        // title-bar X is repurposed to snooze-all (see Closing below).
        window.ResizeMode <- ResizeMode.CanMinimize
        window.ShowInTaskbar <- true
        window.Topmost <- keepOnTop
        window.Width <- windowWidth
        window.SizeToContent <- SizeToContent.Height
        // Sections cap themselves (see sectionCap); this is just a backstop.
        window.MaxHeight <- SystemParameters.WorkArea.Height * 0.9
        window.ShowActivated <- true
        window.Background <- brush palette.WindowBg
        window.Resources.["WindowBg"] <- brush palette.WindowBg
        window.Resources.["HeaderBg"] <- brush palette.HeaderBg
        window.Resources.["TextBrush"] <- brush palette.Text
        window.Resources.["SubtleBrush"] <- brush palette.Subtle
        window.Resources.["ButtonBg"] <- brush palette.ButtonBg
        window.Resources.["ButtonHoverBg"] <- brush palette.ButtonHover
        dismissAllButton.Click.Add(fun _ -> dismissAll ())
        snoozeAllButton.Click.Add(fun _ -> snoozeAll ())
        // Repurpose the title-bar X: snooze-all instead of closing, unless the
        // app is shutting down. Each pending reminder is re-armed for 2 minutes
        // before its start and the window hides.
        window.Closing.Add(fun e ->
            if not shuttingDown then
                e.Cancel <- true
                snoozeAll ())
        // Start in the empty state (sections and snooze-all hidden).
        render ()
        countdownTimer.Tick.Add(fun _ ->
            if window.IsVisible
               && window.WindowState <> WindowState.Minimized
               && not (ReminderList.isEmpty reminders) then
                render ())
        countdownTimer.Start()
        window.Content <- shell

    /// Show the window and flash the taskbar. `activate` pops it to the
    /// front and takes focus (meetings); without it the window is shown
    /// behind the current app so a background email doesn't steal focus.
    let showAndFlash (activate: bool) =
        window.ShowActivated <- activate
        if not window.IsVisible then window.Show()
        // A minimised window is still IsVisible, so restore it explicitly so
        // the next reminder pops it back to the foreground.
        if window.WindowState = WindowState.Minimized then
            window.WindowState <- WindowState.Normal
        hwnd <- WindowInteropHelper(window).Handle
        WindowInterop.setDarkTitleBar hwnd palette.IsDark
        position ()
        if activate then
            // Pop to front once even when not pinned, then settle to the pref.
            window.Topmost <- true
            window.Activate() |> ignore
            window.Topmost <- keepOnTop
        WindowInterop.flash hwnd

    member _.AddReminder(pa: PendingAlert, onAction: AlertAction -> unit) : unit =
        reminders <- ReminderList.add pa reminders
        meetingCallbacks <- Map.add pa.Meeting.Id onAction meetingCallbacks
        render ()
        showAndFlash true

    member _.SetEmailActionHandler(handler: EmailAction -> unit) : unit =
        onEmailAction <- handler

    member _.AddEmail(ea: EmailAlert) : unit =
        reminders <- ReminderList.addEmail ea reminders
        render ()
        showAndFlash false

    /// Refresh an email's row in place, without drawing attention to it.
    member _.UpdateEmail(ea: EmailAlert) : unit =
        reminders <- ReminderList.addEmail ea reminders
        render ()

    member _.RemoveEmail(id: EmailId) : unit =
        let key = ReminderList.EmailKey id
        if reminders |> List.exists (fun r -> r.Key = key) then removeReminder key

    member _.RemoveReminder(id: MeetingId) : unit = removeReminder (ReminderList.MeetingKey id)

    member _.DismissAll() : unit = dismissAll ()

    member _.SetKeepOnTop(v: bool) : unit =
        keepOnTop <- v
        window.Topmost <- v

    member _.Close() : unit =
        // Bypass the snooze-all-on-close handler so the window really closes
        // when the app is exiting.
        shuttingDown <- true
        try countdownTimer.Stop() with _ -> ()
        try window.Close() with _ -> ()
