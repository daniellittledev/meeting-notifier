namespace OutlookNotifier

open System
open System.Net.Http
open System.Threading
open System.Windows.Forms

/// Entry point — minimal wiring. Everything interesting lives in the
/// modules this composes.
module Program =

    [<System.Runtime.InteropServices.DllImport("kernel32.dll")>]
    extern bool private AttachConsole(int processId)

    let private attachParentConsole = -1

    let private defaultDiagnoseHours = 24

    type private DiagnoseArgs =
        { Hours: int
          /// A JSON file of rules to try in place of the configured ones.
          RulesFile: string option }

    /// `--diagnose [hours] [--rules file.json]`: print what the email rules
    /// see in the mailbox over the last `hours`, without starting the tray
    /// or raising reminders. Signs in silently with the cached account, so
    /// run the app normally once first. The report is also written next to
    /// the config.
    let private runDiagnose (args: DiagnoseArgs) : int =
        // A WinExe has no console of its own; borrow the terminal's.
        AttachConsole attachParentConsole |> ignore
        let hours = args.Hours
        let loaded = Config.loadOrDefault ()
        let cfg =
            match args.RulesFile with
            | Some path -> { loaded with EmailRules = Config.parseRules (IO.File.ReadAllText path) }
            | None -> loaded
        let since = DateTimeOffset.Now - TimeSpan.FromHours(float hours)
        let result =
            async {
                let! token = Auth.createProvider cfg
                use http = new HttpClient(Timeout = TimeSpan.FromSeconds 60.0)
                return!
                    GraphClient.diagnoseMail http token (List.ofArray cfg.EmailIncludedFolders) since
            }
            |> Async.RunSynchronously
        match result with
        | Error msg ->
            eprintfn "Diagnose failed: %s" msg
            1
        | Ok diagnosis ->
            let text =
                Diagnose.report
                    (List.ofArray cfg.EmailRules) (List.ofArray cfg.EmailIncludedFolders) since diagnosis
            let path = IO.Path.Combine(Config.appDataDir, "diagnose.txt")
            IO.File.WriteAllText(path, text)
            Console.Out.Write text
            Console.Out.WriteLine(sprintf "%sReport saved to %s" Environment.NewLine path)
            0

    let private parseDiagnoseArgs (argv: string[]) : DiagnoseArgs option =
        let rec parse args (acc: DiagnoseArgs) =
            match args with
            | [] -> acc
            | "--rules" :: path :: rest -> parse rest { acc with RulesFile = Some path }
            | h :: rest ->
                match Int32.TryParse h with
                | true, hours when hours > 0 -> parse rest { acc with Hours = hours }
                | _ -> parse rest acc
        match List.ofArray argv with
        | "--diagnose" :: rest ->
            Some(parse rest { Hours = defaultDiagnoseHours; RulesFile = None })
        | _ -> None

    [<EntryPoint; STAThread>]
    let main argv =
        // Must run before anything else: during install/update/uninstall
        // Velopack invokes the exe with hook arguments, services them, and
        // exits. On a normal launch this is a cheap no-op.
        Velopack.VelopackApp.Build().Run()

        match parseDiagnoseArgs argv with
        | Some args -> runDiagnose args
        | None ->

            Application.EnableVisualStyles()
            Application.SetCompatibleTextRenderingDefault(false)
            Application.SetHighDpiMode(HighDpiMode.SystemAware) |> ignore

            let loaded = Config.loadOrDefault ()

            // First run (or a config still missing its auth IDs): collect the
            // Azure AD values via a dialog rather than making the user hand-edit
            // JSON. None means the user cancelled, so there's nothing to run.
            let cfgOpt =
                if String.IsNullOrWhiteSpace loaded.ClientId
                   || String.IsNullOrWhiteSpace loaded.TenantId then
                    match SetupDialog.show loaded with
                    | Some(clientId, tenantId) ->
                        let updated =
                            { loaded with ClientId = clientId; TenantId = tenantId }
                        Config.save updated
                        Some updated
                    | None -> None
                else
                    Some loaded

            match cfgOpt with
            | None -> 0
            | Some cfg ->
                // Build the MSAL token provider synchronously on the UI thread
                // so first-run interactive login blocks the tray from appearing
                // until consent is granted.
                let tokenProvider =
                    Async.RunSynchronously(Auth.createProvider cfg)

                // Warm up the token on a background thread; if interactive
                // login is needed the system browser will pop. Failures here
                // are surfaced on the first poll tick.
                Async.Start(async {
                    try
                        let! _ = tokenProvider.GetAccessToken()
                        return ()
                    with ex ->
                        eprintfn "initial token acquisition failed: %s" ex.Message
                })

                let http = new HttpClient()
                http.Timeout <- TimeSpan.FromSeconds 30.0

                let source =
                    GraphClient.GraphCalendarSource(http, tokenProvider)
                    :> GraphClient.ICalendarSource

                // Only poll mail when there are rules to match against.
                let mailSource =
                    if List.isEmpty (EmailRules.activeRules cfg.EmailRules) then None
                    else
                        Some(GraphClient.GraphMailSource(
                            http, tokenProvider, List.ofArray cfg.EmailIncludedFolders)
                             :> GraphClient.IMailSource)

                // Install a WinForms sync context so we can Post onto the UI
                // thread from the background polling loop.
                let uiContext = WindowsFormsSynchronizationContext()
                SynchronizationContext.SetSynchronizationContext uiContext

                use tray =
                    new TrayApp.TrayContext(cfg, source, mailSource, tokenProvider, uiContext)
                Application.Run(tray)
                http.Dispose()
                0
